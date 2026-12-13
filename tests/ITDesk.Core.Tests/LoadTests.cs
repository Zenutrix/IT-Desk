using System.Diagnostics;
using ITDesk.Core;
using ITDesk.Data.Sqlite;
using Xunit.Abstractions;

namespace ITDesk.Core.Tests;

/// <summary>
/// Last mit 10.000 Sitzungen in 200 Ordnern: Anlegen, Öffnen, Laden, Passwörter lesen, Sicherung und Wiederherstellung.
/// Die Grenzen sind großzügig (etwa das Zehnfache der Messung auf einem Entwicklerrechner), damit langsame CI-Runner nicht
/// scheitern – sie sollen Ausreißer zeigen, etwa versehentlich quadratischen Aufwand. Messwerte stehen in der Testausgabe.
/// </summary>
public sealed class LoadTests(ITestOutputHelper output) : IDisposable
{
    private const int EntryCount = 10_000;
    private const int FolderCount = 200;
    private const string Pw = "Last-Test-Passwort-1";
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"itdesk-load-{Guid.NewGuid():N}.itdesk");
    private readonly string _backup = Path.Combine(Path.GetTempPath(), $"itdesk-load-bak-{Guid.NewGuid():N}.itdesk");
    private readonly string _restore = Path.Combine(Path.GetTempPath(), $"itdesk-load-res-{Guid.NewGuid():N}.itdesk");

    public void Dispose()
    {
        foreach (var p in new[] { _file, _backup, _restore })
            foreach (var f in new[] { p, p + "-wal", p + "-shm" })
                if (File.Exists(f)) File.Delete(f);
    }

    /// <summary>Füllt eine Datenquelle: Ordner in zwei Ebenen, Sitzungen mit Passwort, jede zehnte mit Einmalcode.</summary>
    internal static async Task FillAsync(IDataSource ds, int entries, int folders)
    {
        using var batch = (ds as IBatchWrites)?.BeginBatch();
        var list = new List<Folder>();
        for (var i = 0; i < folders; i++)
        {
            var f = new Folder { Name = $"Kunde {i:000}", ParentId = i >= 20 ? list[i % 20].Id : null };
            await ds.SaveFolderAsync(f);
            list.Add(f);
        }
        for (var i = 0; i < entries; i++)
        {
            var e = new Entry
            {
                Name = $"Server {i:00000}", Type = i % 3 == 0 ? ConnectionType.Rdp : ConnectionType.Ssh,
                Host = $"srv{i:00000}.kunde{i % folders:000}.test", Username = "admin", FolderId = list[i % folders].Id,
            };
            await ds.SaveEntryAsync(e, PasswordChange.Set($"pw-{i}"),
                i % 10 == 0 ? PasswordChange.Set("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP") : PasswordChange.Keep);
        }
        batch?.Commit();
    }

    private async Task<TimeSpan> MeasureAsync(string what, TimeSpan limit, Func<Task> action)
    {
        var sw = Stopwatch.StartNew();
        await action();
        sw.Stop();
        output.WriteLine($"{what}: {sw.Elapsed.TotalMilliseconds:0} ms (Grenze {limit.TotalMilliseconds:0} ms)");
        Assert.True(sw.Elapsed < limit, $"{what} dauerte {sw.Elapsed.TotalMilliseconds:0} ms, Grenze {limit.TotalMilliseconds:0} ms.");
        return sw.Elapsed;
    }

    [Fact]
    public async Task Ten_thousand_entries_in_a_file_stay_fast()
    {
        await MeasureAsync("Anlegen (10.000)", TimeSpan.FromSeconds(10), async () =>
        {
            await using var ds = await ItDeskFile.CreateAsync(_file, Pw);
            await FillAsync(ds, EntryCount, FolderCount);
        });

        await using var file = await ItDeskFile.OpenAsync(_file, Pw);
        IReadOnlyList<Entry> entries = [];
        await MeasureAsync("Laden (Ordner und Sitzungen)", TimeSpan.FromSeconds(3), async () =>
        {
            Assert.Equal(FolderCount, (await file.GetFoldersAsync()).Count);
            entries = await file.GetEntriesAsync();
        });
        Assert.Equal(EntryCount, entries.Count);

        await MeasureAsync("1.000 Passwörter entschlüsseln", TimeSpan.FromSeconds(2), async () =>
        {
            foreach (var e in entries.Take(1000)) Assert.NotNull(await file.GetPasswordAsync(e.Id));
        });

        // Suche über alle Namen und Hosts, wie sie die Oberfläche je Tastendruck durchläuft
        await MeasureAsync("Suche über 10.000 Sitzungen (100 Abfragen)", TimeSpan.FromSeconds(2), () =>
        {
            for (var q = 0; q < 100; q++)
            {
                var term = $"kunde{q:000}";
                var hits = entries.Count(e => e.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || (e.Host?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
                Assert.Equal(EntryCount / FolderCount, hits);
            }
            return Task.CompletedTask;
        });

        BackupResult result = null!;
        await MeasureAsync("Sicherung erstellen", TimeSpan.FromSeconds(40), async () =>
            result = await BackupFileWriter.WriteAsync(file, _backup, Pw));
        Assert.Equal(EntryCount, result.Entries);

        await MeasureAsync("Sicherung einspielen", TimeSpan.FromSeconds(40), async () =>
        {
            await using var bak = await ItDeskFile.OpenAsync(_backup, Pw);
            await using var target = await ItDeskFile.CreateAsync(_restore, Pw);
            await DataSourceBackup.CopyAsync(bak, target);
        });
        await using var restored = await ItDeskFile.OpenAsync(_restore, Pw);
        var copy = await restored.GetEntriesAsync();
        Assert.Equal(EntryCount, copy.Count);
        Assert.Equal("pw-9999", await restored.GetPasswordAsync(copy.Single(e => e.Name == "Server 09999").Id));
    }

    [Fact]
    public async Task Memory_for_ten_thousand_loaded_entries_stays_bounded()
    {
        await using (var ds = await ItDeskFile.CreateAsync(_file, Pw))
            await FillAsync(ds, EntryCount, FolderCount);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetTotalMemory(forceFullCollection: true);
        await using var file = await ItDeskFile.OpenAsync(_file, Pw);
        var entries = await file.GetEntriesAsync();
        var after = GC.GetTotalMemory(forceFullCollection: true);
        var mb = (after - before) / 1024.0 / 1024.0;
        output.WriteLine($"Speicher für 10.000 geladene Sitzungen: {mb:0.0} MB (Grenze 40 MB)");
        Assert.Equal(EntryCount, entries.Count);
        Assert.True(mb < 40, $"10.000 Sitzungen belegen {mb:0.0} MB.");
        GC.KeepAlive(entries);
    }
}
