namespace ITDesk.Protocols.Ssh;

public enum TransferStatus { Waiting, Running, Done, Failed, Canceled }

/// <summary>Eine Übertragung in der Warteschlange des Dateibrowsers.</summary>
public sealed class TransferItem
{
    internal TransferItem(string title, long total, Func<IProgress<long>, bool, CancellationToken, Task> work, Action? discard)
    {
        Title = title;
        Total = total;
        Work = work;
        Discard = discard;
    }

    public string Title { get; }

    /// <summary>Erwartete Gesamtgröße in Bytes (0 = unbekannt).</summary>
    public long Total { get; }

    /// <summary>Bisher übertragene Bytes (beim Fortsetzen inklusive des schon vorhandenen Teils).</summary>
    public long Transferred { get; internal set; }

    public TransferStatus Status { get; internal set; } = TransferStatus.Waiting;
    public string? Error { get; internal set; }

    /// <summary>Abgebrochene oder fehlgeschlagene Übertragungen lassen sich fortsetzen.</summary>
    public bool CanResume => Status is TransferStatus.Failed or TransferStatus.Canceled;

    /// <summary>Wird ausgeführt, wenn die Übertragung erfolgreich war (z. B. Ansicht aktualisieren).</summary>
    public Action? Completed { get; init; }

    internal Func<IProgress<long>, bool, CancellationToken, Task> Work { get; }
    internal Action? Discard { get; }
    internal bool Resume { get; set; }
    internal CancellationTokenSource? Cts { get; set; }
}

/// <summary>
/// Übertragungen nacheinander ausführen: Ein Fehler hält die Schlange nicht an, Abgebrochenes oder Fehlgeschlagenes lässt
/// sich fortsetzen (die Arbeit bekommt dann <c>resume = true</c> und setzt bei der Teildatei fort).
/// <see cref="Changed"/> kommt aus beliebigen Threads.
/// </summary>
public sealed class TransferQueue
{
    private readonly Lock _lock = new();
    private readonly List<TransferItem> _items = [];
    private Task _runner = Task.CompletedTask;
    private bool _running;

    /// <summary>Zustand oder Fortschritt eines Eintrags hat sich geändert (null = Liste selbst geändert).</summary>
    public event Action<TransferItem?>? Changed;

    public IReadOnlyList<TransferItem> Items
    {
        get { lock (_lock) return [.. _items]; }
    }

    public bool IsBusy
    {
        get { lock (_lock) return _running; }
    }

    public TransferItem Enqueue(string title, long total, Func<IProgress<long>, bool, CancellationToken, Task> work, Action? discard = null, Action? completed = null)
    {
        var item = new TransferItem(title, total, work, discard) { Completed = completed };
        lock (_lock) _items.Add(item);
        Changed?.Invoke(null);
        Kick();
        return item;
    }

    /// <summary>Laufende Übertragung abbrechen bzw. wartende gar nicht erst starten.</summary>
    public void Cancel(TransferItem item)
    {
        lock (_lock)
        {
            if (item.Status == TransferStatus.Running) item.Cts?.Cancel();
            else if (item.Status == TransferStatus.Waiting) item.Status = TransferStatus.Canceled;
            else return;
        }
        Changed?.Invoke(item);
    }

    public void CancelAll()
    {
        foreach (var item in Items) Cancel(item);
    }

    /// <summary>Abgebrochene oder fehlgeschlagene Übertragung erneut einreihen; sie setzt beim vorhandenen Teil fort.</summary>
    public void Resume(TransferItem item)
    {
        lock (_lock)
        {
            if (!item.CanResume || !_items.Contains(item)) return;
            item.Status = TransferStatus.Waiting;
            item.Error = null;
            item.Resume = true;
        }
        Changed?.Invoke(item);
        Kick();
    }

    /// <summary>Eintrag entfernen. Unfertige Übertragungen räumen ihre Teildatei auf.</summary>
    public void Remove(TransferItem item)
    {
        lock (_lock)
        {
            if (item.Status == TransferStatus.Running || !_items.Remove(item)) return;
        }
        if (item.Status != TransferStatus.Done) DiscardQuietly(item);
        Changed?.Invoke(null);
    }

    /// <summary>Erledigte Einträge aus der Liste nehmen.</summary>
    public void ClearFinished()
    {
        lock (_lock) _items.RemoveAll(i => i.Status == TransferStatus.Done);
        Changed?.Invoke(null);
    }

    /// <summary>Wartet, bis nichts mehr läuft oder wartet.</summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task runner;
            lock (_lock)
            {
                if (!_running) return;
                runner = _runner;
            }
            await runner.ConfigureAwait(false);
        }
    }

    private void Kick()
    {
        lock (_lock)
        {
            if (_running) return;
            _running = true;
            _runner = Task.Run(RunLoopAsync);
        }
    }

    private async Task RunLoopAsync()
    {
        while (true)
        {
            TransferItem item;
            CancellationTokenSource cts;
            lock (_lock)
            {
                var next = _items.FirstOrDefault(i => i.Status == TransferStatus.Waiting);
                if (next is null)
                {
                    _running = false;
                    return;
                }
                item = next;
                item.Status = TransferStatus.Running;
                item.Cts = cts = new CancellationTokenSource();
            }
            Changed?.Invoke(item);

            var progress = new Reporter(n =>
            {
                item.Transferred = n;
                Changed?.Invoke(item);
            });
            try
            {
                await item.Work(progress, item.Resume, cts.Token).ConfigureAwait(false);
                item.Status = TransferStatus.Done;
                if (item.Total > 0) item.Transferred = Math.Max(item.Transferred, item.Total);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                item.Status = TransferStatus.Canceled;
            }
            catch (Exception ex)
            {
                item.Status = TransferStatus.Failed;
                item.Error = ex.Message;
            }
            finally
            {
                lock (_lock) item.Cts = null;
                cts.Dispose();
            }
            Changed?.Invoke(item);
            if (item.Status == TransferStatus.Done)
            {
                try { item.Completed?.Invoke(); }
                catch (Exception) { /* Nacharbeit (z. B. Ansicht aktualisieren) darf die Schlange nicht anhalten */ }
            }
        }
    }

    private static void DiscardQuietly(TransferItem item)
    {
        try { item.Discard?.Invoke(); }
        catch (IOException) { /* Teildatei evtl. schon weg oder gesperrt */ }
        catch (UnauthorizedAccessException) { }
    }

    // Kein Progress<T>: der würde den Synchronisationskontext einfangen; die Oberfläche marschalliert selbst.
    private sealed class Reporter(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
