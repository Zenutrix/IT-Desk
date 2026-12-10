using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;
using ITDesk.Core;
using ITDesk.Protocols.Ssh;

namespace ITDesk.App.ViewModels;

/// <summary>Zeile im SFTP-Browser.</summary>
public sealed record SftpRow(RemoteFile File)
{
    public string Name => File.Name;
    public Geometry Icon => File.IsDirectory ? Icons.Folder : Icons.File;
    public IBrush? IconBrush => File.IsDirectory ? Icons.FolderBrush : null;
    public string SizeText => File.IsDirectory ? "" : SftpTabViewModel.FormatSize(File.Size);
    public string ModifiedText => File.Modified.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    public string Permissions => File.Permissions;
}

/// <summary>Zeile der Übertragungs-Warteschlange.</summary>
public sealed partial class TransferRow(TransferItem item, SftpTabViewModel owner) : ObservableObject
{
    public TransferItem Item { get; } = item;
    public string Title => Item.Title;

    [ObservableProperty] public partial string StatusText { get; set; } = "";
    [ObservableProperty] public partial double Progress { get; set; }
    [ObservableProperty] public partial bool CanCancel { get; set; }
    [ObservableProperty] public partial bool CanResume { get; set; }
    [ObservableProperty] public partial bool CanRemove { get; set; }
    [ObservableProperty] public partial IBrush? StatusBrush { get; set; }

    /// <summary>Anzeige aus dem Zustand der Warteschlange übernehmen (UI-Thread).</summary>
    public void Refresh()
    {
        var i = Item;
        Progress = i.Total > 0 ? Math.Min(100, i.Transferred * 100.0 / i.Total) : i.Status == TransferStatus.Done ? 100 : 0;
        var amount = i.Total > 0 ? $"{SftpTabViewModel.FormatSize(i.Transferred)} von {SftpTabViewModel.FormatSize(i.Total)}" : SftpTabViewModel.FormatSize(i.Transferred);
        StatusText = i.Status switch
        {
            TransferStatus.Waiting => "Wartet",
            TransferStatus.Running => amount,
            TransferStatus.Done => "Fertig",
            TransferStatus.Canceled => $"Abgebrochen bei {amount}",
            TransferStatus.Failed => $"Fehler: {i.Error}",
            _ => "",
        };
        StatusBrush = i.Status switch
        {
            TransferStatus.Done => Controls.Palette.Success,
            TransferStatus.Failed => Controls.Palette.Error,
            TransferStatus.Running => Controls.Palette.Pending,
            _ => Controls.Palette.Neutral,
        };
        CanCancel = i.Status is TransferStatus.Waiting or TransferStatus.Running;
        CanResume = i.CanResume;
        CanRemove = i.Status != TransferStatus.Running;
    }

    [RelayCommand] private void Cancel() => owner.Queue.Cancel(Item);
    [RelayCommand] private void Resume() => owner.ResumeTransfer(Item);
    [RelayCommand] private void Remove() => owner.Queue.Remove(Item);
}

/// <summary>
/// Dateibrowser über SFTP: Verzeichnisse durchsuchen, Dateien hoch- und herunterladen, Ordner anlegen,
/// umbenennen und löschen. Nutzt dieselbe Anmeldung wie das SSH-Terminal (Schlüssel, Agent, Jump-Host, OTP).
/// </summary>
public sealed partial class SftpTabViewModel : TabViewModel
{
    private static readonly IBrush ConnectingBrush = Controls.Palette.Pending;
    private static readonly IBrush ConnectedBrush = Controls.Palette.Success;
    private static readonly IBrush FailedBrush = Controls.Palette.Error;

    private readonly Guid? _entryId;
    private readonly SshConnectOptions _template;
    private string? _username;
    private string? _password;
    private IRemoteFileSystem? _session;
    private bool _disposed;

    public SftpTabViewModel(MainViewModel main, Guid? entryId, string name, SshConnectOptions options) : base(main)
    {
        _entryId = entryId;
        _template = options;
        _username = options.Username.Length > 0 ? options.Username : null;
        _password = options.Password;
        Title = $"{name} (Dateien)";
        ToolTip = $"SFTP: {Target}";
        Queue.Changed += item => Dispatcher.UIThread.Post(() => OnQueueChanged(item));
    }

    /// <summary>Übertragungen laufen nacheinander; Abgebrochenes und Fehlgeschlagenes lässt sich fortsetzen.</summary>
    public TransferQueue Queue { get; } = new();

    public ObservableCollection<TransferRow> Transfers { get; } = [];

    public bool HasTransfers => Transfers.Count > 0;

    /// <summary>Protokoll der aktuellen Sitzung (SFTP, SCP-Rückfall, FTP, FTPS).</summary>
    public string Protocol => _session?.Protocol ?? ProtocolName;

    /// <summary>
    /// Eigener Verbindungsaufbau (z. B. FTP/FTPS) statt SFTP: bekommt Benutzername und Passwort, liefert die
    /// verbundene Sitzung. Anmeldefehler meldet <see cref="IsAuthenticationError"/>.
    /// </summary>
    public Func<string, string?, Task<IRemoteFileSystem>>? Connector { get; init; }

    /// <summary>Erkennt beim eigenen Verbindungsaufbau falsche Zugangsdaten (dann erneut fragen).</summary>
    public Func<Exception, bool>? IsAuthenticationError { get; init; }

    /// <summary>Protokoll für Titel/Tooltip, solange keine Sitzung besteht.</summary>
    public string ProtocolName { get; init; } = "SFTP";

    /// <summary>Standard-Port des Protokolls (wird in der Zieladresse weggelassen).</summary>
    public int DefaultPort { get; init; } = 22;

    /// <summary>Liefert den aktuellen Einmalcode der Sitzung (TOTP).</summary>
    public Func<Task<string?>>? OtpCode { get; init; }

    public override Geometry Icon => Icons.Folder;
    public override bool HasState => true;
    public override IBrush? StateBrush => State switch
    {
        SessionState.Connecting => ConnectingBrush,
        SessionState.Connected => ConnectedBrush,
        SessionState.Failed => FailedBrush,
        _ => Controls.Palette.Neutral,
    };

    public string Target => $"{(_username is { Length: > 0 } u ? u + "@" : "")}{_template.Host}{(_template.Port != DefaultPort ? $":{_template.Port}" : "")}";

    public ObservableCollection<SftpRow> Items { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateBrush), nameof(IsConnected), nameof(IsOffline))]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand), nameof(UpCommand), nameof(HomeCommand), nameof(RefreshCommand),
        nameof(UploadCommand), nameof(NewFolderCommand))]
    public partial SessionState State { get; set; } = SessionState.Disconnected;

    public bool IsConnected => State == SessionState.Connected;
    public bool IsOffline => State is SessionState.Disconnected or SessionState.Failed;

    [ObservableProperty] public partial string CurrentPath { get; set; } = "";
    [ObservableProperty] public partial string PathInput { get; set; } = "";
    [ObservableProperty] public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadCommand), nameof(DeleteCommand), nameof(RenameCommand), nameof(ChangePermissionsCommand))]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    public partial SftpRow? Selected { get; set; }

    public bool HasSelection => Selected is not null;

    // ---- Übertragung ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsTransferring { get; set; }

    public bool IsIdle => !IsTransferring;

    [ObservableProperty] public partial double TransferProgress { get; set; }
    [ObservableProperty] public partial string TransferText { get; set; } = "";

    // ---- Inline-Eingabe (neuer Ordner / umbenennen) ----
    [ObservableProperty] public partial bool IsNaming { get; set; }
    [ObservableProperty] public partial string NameInput { get; set; } = "";
    [ObservableProperty] public partial string NamingLabel { get; set; } = "";
    private RemoteFile? _renaming;
    private bool _editingMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteText))]
    public partial bool ConfirmDelete { get; set; }

    public string DeleteText => ConfirmDelete ? "Wirklich löschen?" : "Löschen";

    partial void OnSelectedChanged(SftpRow? value) => ConfirmDelete = false;

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };

    // ───────────────────────────── Verbinden ─────────────────────────────

    public async Task StartAsync()
    {
        if (_disposed || State == SessionState.Connecting) return;

        if (string.IsNullOrEmpty(_username))
        {
            var dlg = new CredentialsDialogViewModel(Target, null, null, canSave: false);
            if (!await Main.ShowDialogAsync(dlg)) { Fail("Anmeldung abgebrochen."); return; }
            _username = dlg.Username;
            _password = dlg.Password.Length > 0 ? dlg.Password : null;
            OnPropertyChanged(nameof(Target));
        }

        State = SessionState.Connecting;
        StatusText = $"Verbinde mit {Target} …";
        ToolTip = $"{ProtocolName}: {Target}";

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var session = await ConnectSessionAsync();
                if (_disposed) { session.Dispose(); return; }
                _session = session;
                ToolTip = $"{session.Protocol}: {Target}";
                OnPropertyChanged(nameof(Protocol));
                State = SessionState.Connected;
                await NavigateAsync(string.IsNullOrEmpty(CurrentPath) ? session.HomeDirectory : CurrentPath);
                if (session.Protocol == "SCP") StatusText += " · Server ohne SFTP – Übertragung über die SSH-Shell (SCP-Rückfall)";
                return;
            }
            catch (Exception ex) when (IsAuthFailure(ex) && attempt < 3 && !_disposed)
            {
                var message = _password is null ? "Bitte Passwort eingeben." : "Anmeldung fehlgeschlagen – bitte erneut versuchen.";
                var dlg = new CredentialsDialogViewModel(Target, _username, message, canSave: _entryId is not null);
                if (!await Main.ShowDialogAsync(dlg)) { Fail("Anmeldung abgebrochen."); return; }
                _username = dlg.Username;
                _password = dlg.Password.Length > 0 ? dlg.Password : null;
                if (dlg.SavePassword && _password is not null && _entryId is { } id) await Main.SaveSessionPasswordAsync(id, _password);
            }
            catch (Exception ex)
            {
                if (!_disposed) Fail(ex is SshConnectException or IOException ? ex.Message : $"Verbindung fehlgeschlagen: {ex.Message}");
                return;
            }
        }
    }

    private bool IsAuthFailure(Exception ex) =>
        ex is SshConnectException { Kind: SshErrorKind.Authentication, JumpHost: null } || IsAuthenticationError?.Invoke(ex) == true;

    /// <summary>SFTP; meldet der Server kein SFTP-Subsystem, über die SSH-Shell (SCP-Rückfall). Oder der eigene Connector.</summary>
    private async Task<IRemoteFileSystem> ConnectSessionAsync()
    {
        if (Connector is { } connect) return await connect(_username!, _password);
        var options = _template with { Username = _username!, Password = _password };
        var sftp = new SftpSession { VerifyHostKey = VerifyHostKeyAsync, Prompt = PromptAsync };
        sftp.Info += (text, warn) => Dispatcher.UIThread.Post(() => StatusText = text);
        try
        {
            await sftp.ConnectAsync(options);
            return sftp;
        }
        catch (Exception ex) when (ShellFileSession.IsMissingSftp(ex))
        {
            sftp.Dispose();
            StatusText = "Kein SFTP auf dem Server – versuche die Übertragung über die SSH-Shell …";
        }
        catch
        {
            sftp.Dispose();
            throw;
        }
        var shell = new ShellFileSession { VerifyHostKey = VerifyHostKeyAsync, Prompt = PromptAsync };
        shell.Info += (text, warn) => Dispatcher.UIThread.Post(() => StatusText = text);
        try
        {
            await shell.ConnectAsync(options);
            return shell;
        }
        catch
        {
            shell.Dispose();
            throw;
        }
    }

    private void Fail(string message)
    {
        State = SessionState.Failed;
        StatusText = message;
    }

    [RelayCommand(CanExecute = nameof(IsOffline))]
    private Task Reconnect() => StartAsync();

    private Task<bool> VerifyHostKeyAsync(HostKeyInfo key) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var store = Main.KnownHosts;
            var status = store.Check(key);
            if (status == HostKeyStatus.Trusted) return true;
            var dlg = new HostKeyDialogViewModel(key, status == HostKeyStatus.Changed, store.KnownFingerprint(key));
            if (!await Main.ShowDialogAsync(dlg)) return false;
            store.Trust(key);
            return true;
        });

    private Task<string?> PromptAsync(SshPrompt prompt) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (!prompt.Echo && OtpCode is not null && Totp.LooksLikeOtpPrompt(prompt.Prompt) &&
                prompt.Host == _template.Host.Trim().Trim('[', ']') && await OtpCode() is { } code)
                return code;

            // Rückfrage eines Jump-Hosts: nicht mit den Anmeldedaten des Ziels verwechseln.
            if (prompt.Host != _template.Host.Trim().Trim('[', ']'))
            {
                var hopDlg = new PromptDialogViewModel($"Jump-Host {prompt.Host}", prompt.Instruction, prompt.Prompt, prompt.Echo);
                return await Main.ShowDialogAsync(hopDlg) ? hopDlg.Answer : null;
            }

            if (!prompt.Echo && _password is null && prompt.Prompt.Contains("pass", StringComparison.OrdinalIgnoreCase))
            {
                var cred = new CredentialsDialogViewModel(Target, _username, "Bitte Passwort eingeben.", canSave: _entryId is not null);
                if (!await Main.ShowDialogAsync(cred)) return null;
                _password = cred.Password;
                if (cred.SavePassword && _entryId is { } id) await Main.SaveSessionPasswordAsync(id, _password);
                return _password;
            }

            var dlg = new PromptDialogViewModel(Target, prompt.Instruction, prompt.Prompt, prompt.Echo);
            return await Main.ShowDialogAsync(dlg) ? dlg.Answer : null;
        });

    // ───────────────────────────── Navigation ─────────────────────────────

    public async Task NavigateAsync(string path)
    {
        if (_session is not { } s) return;
        try
        {
            var resolved = await s.ResolveAsync(path);
            var list = await s.ListAsync(resolved);
            Items.Clear();
            foreach (var f in list) Items.Add(new SftpRow(f));
            CurrentPath = resolved;
            PathInput = resolved;
            var dirs = list.Count(f => f.IsDirectory);
            StatusText = $"{dirs} Ordner, {list.Count - dirs} Dateien";
        }
        catch (Exception ex)
        {
            PathInput = CurrentPath;
            HandleError(ex, "Verzeichnis kann nicht geöffnet werden");
        }
    }

    private void HandleError(Exception ex, string what)
    {
        if (_session is { IsConnected: false })
        {
            _session.Dispose();
            _session = null;
            Fail($"Verbindung getrennt: {ex.Message}");
            return;
        }
        StatusText = $"{what}: {ex.Message}";
    }

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private Task Up() => NavigateAsync(RemotePath.Parent(CurrentPath));

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private Task Home() => NavigateAsync("~");

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private Task Refresh() => NavigateAsync(CurrentPath);

    [RelayCommand]
    private Task GoToPath() => NavigateAsync(PathInput);

    /// <summary>Doppelklick: Ordner öffnen, Datei herunterladen.</summary>
    public async Task OpenAsync(SftpRow row)
    {
        if (row.File.IsDirectory) await NavigateAsync(row.File.FullPath);
        else await DownloadAsync(row);
    }

    // ───────────────────────────── Übertragung ─────────────────────────────

    private bool CanTransfer() => IsConnected;
    private bool CanTransferSelected() => CanTransfer() && Selected is not null;

    /// <summary>Sitzung zum Zeitpunkt der Ausführung (nach „Erneut verbinden“ die neue).</summary>
    private IRemoteFileSystem LiveSession() =>
        _session is { IsConnected: true } s ? s : throw new IOException("Nicht verbunden – bitte erneut verbinden und dann fortsetzen.");

    [RelayCommand(CanExecute = nameof(CanTransferSelected))]
    private Task Download() => Selected is { } row ? DownloadAsync(row) : Task.CompletedTask;

    private async Task DownloadAsync(SftpRow row)
    {
        if (_session is not { } s || Main.Host is null) return;
        if (row.File.IsDirectory)
        {
            if (row.File.IsSymlink) { StatusText = "Verlinkte Ordner werden nicht heruntergeladen."; return; }
            var folder = await Main.Host.PickFolderAsync($"Zielordner für „{row.Name}“ wählen");
            if (folder is null) return;
            var localDir = Path.Combine(folder, RemotePath.SafeLocalName(row.Name));
            if (Directory.Exists(localDir))
            {
                var confirm = new ConfirmDialogViewModel("Ordner zusammenführen?", $"„{localDir}“ existiert bereits. Vorhandene Dateien gleichen Namens werden ersetzt.", "Fortfahren", danger: true);
                if (!await Main.ShowDialogAsync(confirm)) return;
            }
            long total;
            try { total = await s.RemoteSizeAsync(row.File.FullPath); }
            catch (Exception ex) { HandleError(ex, "Ordner kann nicht gelesen werden"); return; }
            var remoteDir = row.File.FullPath;
            Queue.Enqueue($"↓ Ordner {row.Name}", total,
                (p, resume, ct) => LiveSession().DownloadDirectoryAsync(remoteDir, localDir, p, ct, resume),
                discard: () => PartialTransfer.DiscardAll(localDir),
                completed: () => Dispatcher.UIThread.Post(() => StatusText = $"Ordner „{row.Name}“ gespeichert unter {localDir}"));
            return;
        }

        var target = await Main.Host.PickDownloadTargetAsync(RemotePath.SafeLocalName(row.Name));
        if (target is null) return;
        var remote = row.File.FullPath;
        Queue.Enqueue($"↓ {row.Name}", row.File.Size,
            (p, resume, ct) => LiveSession().DownloadAsync(remote, target, p, ct, resume),
            discard: () => PartialTransfer.Discard(target),
            completed: () => Dispatcher.UIThread.Post(() => StatusText = $"„{row.Name}“ gespeichert unter {target}"));
    }

    [RelayCommand(CanExecute = nameof(CanTransfer))]
    private async Task Upload()
    {
        if (Main.Host is null) return;
        var files = await Main.Host.PickFilesAsync("Dateien hochladen");
        if (files.Count > 0) await UploadFilesAsync(files);
    }

    /// <summary>Lokale Dateien in das aktuelle Verzeichnis hochladen (auch per Drag &amp; Drop). Sie kommen in die Warteschlange.</summary>
    public async Task UploadFilesAsync(IReadOnlyList<string> paths)
    {
        if (!CanTransfer()) return;
        var dir = CurrentPath;
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!RemotePath.IsValidName(name)) continue;
            var remote = RemotePath.Combine(dir, name);
            if (Directory.Exists(path))
            {
                if (Items.Any(i => i.Name == name))
                {
                    var merge = new ConfirmDialogViewModel("Ordner zusammenführen?", $"„{name}“ existiert bereits in {dir}. Inhalte hochladen und gleichnamige Dateien ersetzen?", "Hochladen", danger: true);
                    if (!await Main.ShowDialogAsync(merge)) continue;
                }
                Queue.Enqueue($"↑ Ordner {name}", SftpSession.LocalSize(path),
                    (p, resume, ct) => LiveSession().UploadDirectoryAsync(path, remote, p, ct, resume),
                    completed: () => RefreshIfIn(dir));
                continue;
            }
            if (!File.Exists(path)) continue;
            if (Items.Any(i => i.Name == name))
            {
                var confirm = new ConfirmDialogViewModel("Datei ersetzen?", $"„{name}“ existiert bereits in {dir}. Ersetzen?", "Ersetzen", danger: true);
                if (!await Main.ShowDialogAsync(confirm)) continue;
            }
            Queue.Enqueue($"↑ {name}", new FileInfo(path).Length,
                (p, resume, ct) => LiveSession().UploadAsync(path, remote, p, ct, resume),
                completed: () => RefreshIfIn(dir));
        }
    }

    // Nach einem Upload die Liste neu laden, wenn der Ordner noch angezeigt wird.
    private void RefreshIfIn(string dir) => Dispatcher.UIThread.Post(async () =>
    {
        if (!_disposed && IsConnected && CurrentPath == dir) await NavigateAsync(dir);
    });

    /// <summary>Fortsetzen: erst wieder verbinden, falls die Verbindung weg ist.</summary>
    public void ResumeTransfer(TransferItem item)
    {
        if (!IsConnected) { StatusText = "Bitte erst erneut verbinden, dann fortsetzen."; return; }
        Queue.Resume(item);
    }

    private void OnQueueChanged(TransferItem? item)
    {
        if (_disposed) return;
        if (item is null)
        {
            // Liste geändert: Zeilen abgleichen.
            var items = Queue.Items;
            for (var i = Transfers.Count - 1; i >= 0; i--)
                if (!items.Contains(Transfers[i].Item)) Transfers.RemoveAt(i);
            foreach (var it in items)
                if (Transfers.All(r => r.Item != it)) Transfers.Add(new TransferRow(it, this));
            foreach (var r in Transfers) r.Refresh();
            OnPropertyChanged(nameof(HasTransfers));
        }
        else
        {
            Transfers.FirstOrDefault(r => r.Item == item)?.Refresh();
            if (item.Status == TransferStatus.Failed && _session is { IsConnected: false })
                HandleError(new IOException(item.Error ?? "Verbindung getrennt"), "Übertragung fehlgeschlagen");
        }

        var running = Queue.Items.FirstOrDefault(i => i.Status == TransferStatus.Running);
        IsTransferring = Queue.IsBusy;
        if (running is not null)
        {
            TransferProgress = running.Total > 0 ? Math.Min(100, running.Transferred * 100.0 / running.Total) : 0;
            var waiting = Queue.Items.Count(i => i.Status == TransferStatus.Waiting);
            TransferText = $"{running.Title} – {FormatSize(running.Transferred)} von {FormatSize(running.Total)}" + (waiting > 0 ? $" · {waiting} weitere in der Warteschlange" : "");
        }
        else if (!Queue.IsBusy)
        {
            var failed = Queue.Items.Count(i => i.CanResume);
            if (failed > 0) StatusText = failed == 1 ? "1 Übertragung nicht abgeschlossen – in der Liste fortsetzen oder entfernen." : $"{failed} Übertragungen nicht abgeschlossen – in der Liste fortsetzen oder entfernen.";
        }
    }

    /// <summary>Laufende Übertragung abbrechen (sie bleibt zum Fortsetzen in der Liste).</summary>
    [RelayCommand]
    private void CancelTransfer()
    {
        if (Queue.Items.FirstOrDefault(i => i.Status == TransferStatus.Running) is { } running) Queue.Cancel(running);
    }

    [RelayCommand]
    private void ClearFinishedTransfers() => Queue.ClearFinished();

    // ───────────────────────────── Dateiaktionen ─────────────────────────────

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private void NewFolder()
    {
        _renaming = null;
        _editingMode = false;
        NamingLabel = "Neuer Ordner:";
        NameInput = "";
        IsNaming = true;
    }

    [RelayCommand(CanExecute = nameof(CanTransferSelected))]
    private void Rename()
    {
        if (Selected is null) return;
        _renaming = Selected.File;
        _editingMode = false;
        NamingLabel = "Umbenennen in:";
        NameInput = Selected.Name;
        IsNaming = true;
    }

    /// <summary>Rechte ändern (chmod): oktal oder im ls-Format.</summary>
    [RelayCommand(CanExecute = nameof(CanTransferSelected))]
    private void ChangePermissions()
    {
        if (Selected is null || Selected.File.IsSymlink) { StatusText = "Rechte von Links werden nicht geändert."; return; }
        _renaming = Selected.File;
        _editingMode = true;
        NamingLabel = $"Rechte für „{Selected.Name}“ (z. B. 644 oder rw-r--r--):";
        NameInput = RemotePath.ToOctal(Selected.File.Permissions);
        IsNaming = true;
    }

    [RelayCommand]
    private void CancelNaming() => IsNaming = false;

    [RelayCommand]
    private async Task ApplyNaming()
    {
        if (_session is not { } s) return;
        if (_editingMode && _renaming is { } target)
        {
            if (!RemotePath.TryParseMode(NameInput, out var mode)) { StatusText = "Ungültige Rechte – bitte z. B. 644, 0755 oder rwxr-xr-x eingeben."; return; }
            try
            {
                await s.ChangePermissionsAsync(target.FullPath, mode);
                StatusText = $"Rechte von „{target.Name}“ auf {Convert.ToString(mode, 8).PadLeft(3, '0')} gesetzt.";
                IsNaming = false;
                await NavigateAsync(CurrentPath);
                Selected = Items.FirstOrDefault(i => i.Name == target.Name);
            }
            catch (Exception ex) { HandleError(ex, "Rechte ändern fehlgeschlagen"); }
            return;
        }
        var name = NameInput.Trim();
        if (!RemotePath.IsValidName(name)) { StatusText = "Ungültiger Name (keine „/“, nicht „.“ oder „..“)."; return; }
        try
        {
            if (_renaming is { } file)
            {
                if (name != file.Name) await s.RenameAsync(file.FullPath, RemotePath.Combine(RemotePath.Parent(file.FullPath), name));
                StatusText = $"Umbenannt in „{name}“.";
            }
            else
            {
                await s.CreateDirectoryAsync(RemotePath.Combine(CurrentPath, name));
                StatusText = $"Ordner „{name}“ angelegt.";
            }
            IsNaming = false;
            await NavigateAsync(CurrentPath);
            Selected = Items.FirstOrDefault(i => i.Name == name);
        }
        catch (Exception ex) { HandleError(ex, "Aktion fehlgeschlagen"); }
    }

    [RelayCommand(CanExecute = nameof(CanTransferSelected))]
    private async Task Delete()
    {
        if (_session is not { } s || Selected is not { } row) return;
        if (!ConfirmDelete)
        {
            ConfirmDelete = true;
            StatusText = row.File.IsDirectory && !row.File.IsSymlink
                ? $"Ordner „{row.Name}“ wird samt Inhalt gelöscht. Zum Bestätigen erneut klicken."
                : $"„{row.Name}“ löschen? Zum Bestätigen erneut klicken.";
            return;
        }
        ConfirmDelete = false;
        try
        {
            StatusText = $"Lösche {row.Name} …";
            await s.DeleteAsync(row.File);
            StatusText = $"„{row.Name}“ gelöscht.";
        }
        catch (Exception ex) { HandleError(ex, "Löschen fehlgeschlagen"); }
        await NavigateAsync(CurrentPath);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task CopyPath()
    {
        if (Selected is { } row && Main.Host is not null) await Main.Host.SetClipboardTextAsync(row.File.FullPath);
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Queue.CancelAll();
        _session?.Dispose();
        _session = null;
        _password = null;
        base.Dispose();
    }
}
