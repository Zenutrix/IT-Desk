using ITDesk.Protocols.Ssh;
using Xunit;

namespace ITDesk.Core.Tests;

/// <summary>Warteschlange des Dateibrowsers: nacheinander, Fehler halten die Schlange nicht an, Abbrechen und Fortsetzen.</summary>
public class TransferQueueTests
{
    [Fact]
    public async Task Laeuft_nacheinander_in_Reihenfolge()
    {
        var queue = new TransferQueue();
        var log = new List<string>();
        var running = 0;
        var maxParallel = 0;
        foreach (var name in new[] { "a", "b", "c" })
            queue.Enqueue(name, 10, async (p, resume, ct) =>
            {
                maxParallel = Math.Max(maxParallel, Interlocked.Increment(ref running));
                await Task.Delay(20, ct);
                p.Report(10);
                log.Add(name);
                Interlocked.Decrement(ref running);
            });
        await queue.WhenIdleAsync();
        Assert.Equal(["a", "b", "c"], log);
        Assert.Equal(1, maxParallel);
        Assert.All(queue.Items, i => Assert.Equal(TransferStatus.Done, i.Status));
        Assert.All(queue.Items, i => Assert.Equal(10, i.Transferred));
    }

    [Fact]
    public async Task Fehler_markiert_Eintrag_und_naechster_laeuft_weiter()
    {
        var queue = new TransferQueue();
        var bad = queue.Enqueue("kaputt", 1, (_, _, _) => throw new IOException("Verbindung weg"));
        var good = queue.Enqueue("gut", 1, (_, _, _) => Task.CompletedTask);
        await queue.WhenIdleAsync();
        Assert.Equal(TransferStatus.Failed, bad.Status);
        Assert.Equal("Verbindung weg", bad.Error);
        Assert.True(bad.CanResume);
        Assert.Equal(TransferStatus.Done, good.Status);
    }

    [Fact]
    public async Task Abbrechen_und_Fortsetzen_setzt_mit_resume_fort()
    {
        var queue = new TransferQueue();
        var started = new TaskCompletionSource();
        var resumes = new List<bool>();
        var item = queue.Enqueue("gross", 100, async (p, resume, ct) =>
        {
            resumes.Add(resume);
            if (!resume)
            {
                p.Report(40);
                started.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            p.Report(100);
        });
        await started.Task;
        queue.Cancel(item);
        await queue.WhenIdleAsync();
        Assert.Equal(TransferStatus.Canceled, item.Status);
        Assert.Equal(40, item.Transferred);

        queue.Resume(item);
        await queue.WhenIdleAsync();
        Assert.Equal(TransferStatus.Done, item.Status);
        Assert.Equal([false, true], resumes);
    }

    [Fact]
    public async Task Wartender_Eintrag_laesst_sich_abbrechen_ohne_zu_laufen()
    {
        var queue = new TransferQueue();
        var gate = new TaskCompletionSource();
        var first = queue.Enqueue("erst", 1, (_, _, ct) => gate.Task.WaitAsync(ct));
        var ran = false;
        var second = queue.Enqueue("dann", 1, (_, _, _) => { ran = true; return Task.CompletedTask; });
        queue.Cancel(second);
        gate.SetResult();
        await queue.WhenIdleAsync();
        Assert.Equal(TransferStatus.Done, first.Status);
        Assert.Equal(TransferStatus.Canceled, second.Status);
        Assert.False(ran);
    }

    [Fact]
    public async Task Entfernen_raeumt_unfertige_Teildatei_auf_fertige_nicht()
    {
        var queue = new TransferQueue();
        var discarded = new List<string>();
        var done = queue.Enqueue("fertig", 1, (_, _, _) => Task.CompletedTask, discard: () => discarded.Add("fertig"));
        var failed = queue.Enqueue("kaputt", 1, (_, _, _) => throw new IOException("x"), discard: () => discarded.Add("kaputt"));
        await queue.WhenIdleAsync();
        queue.Remove(done);
        queue.Remove(failed);
        Assert.Equal(["kaputt"], discarded);
        Assert.Empty(queue.Items);
    }

    [Fact]
    public async Task Erledigte_entfernen_behaelt_offene()
    {
        var queue = new TransferQueue();
        queue.Enqueue("ok", 1, (_, _, _) => Task.CompletedTask);
        var bad = queue.Enqueue("kaputt", 1, (_, _, _) => throw new IOException("x"));
        await queue.WhenIdleAsync();
        queue.ClearFinished();
        Assert.Equal([bad], queue.Items);
    }
}
