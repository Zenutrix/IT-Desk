using System.Text;
using ITDesk.Core;
using ITDesk.Data.Sqlite;

namespace ITDesk.Core.Tests;

public sealed class ItDeskFileTests : IDisposable
{
    private const string Pw = "Test-Passwort-123";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"itdesk-test-{Guid.NewGuid():N}.itdesk");

    public void Dispose()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    [Fact]
    public async Task Batch_speichert_viele_Eintraege_in_einem_Schreibvorgang()
    {
        await using (var file = await ItDeskFile.CreateAsync(_path, Pw))
        {
            var folder = new Folder { Name = "Import" };
            using (var batch = ((IBatchWrites)file).BeginBatch())
            {
                await file.SaveFolderAsync(folder);
                for (var i = 0; i < 1000; i++)
                    await file.SaveEntryAsync(new Entry { Name = $"E{i}", Type = ConnectionType.Ssh, Host = "h.test", FolderId = folder.Id },
                        PasswordChange.Set($"pw{i}"));
                batch.Commit();
            }
        }
        await using (var file = await ItDeskFile.OpenAsync(_path, Pw))
        {
            var entries = await file.GetEntriesAsync();
            Assert.Equal(1000, entries.Count);
            Assert.Equal("pw7", await file.GetPasswordAsync(entries.Single(e => e.Name == "E7").Id));
        }
    }

    [Fact]
    public async Task Batch_ohne_Commit_wird_verworfen()
    {
        await using var file = await ItDeskFile.CreateAsync(_path, Pw);
        using (((IBatchWrites)file).BeginBatch())
            await file.SaveEntryAsync(new Entry { Name = "weg", Type = ConnectionType.Ssh, Host = "h.test" }, PasswordChange.Keep);
        Assert.Empty(await file.GetEntriesAsync());
        // Danach geht normales Speichern wieder.
        await file.SaveEntryAsync(new Entry { Name = "da", Type = ConnectionType.Ssh, Host = "h.test" }, PasswordChange.Keep);
        Assert.Single(await file.GetEntriesAsync());
    }

    [Fact]
    public async Task Create_save_reopen_roundtrip()
    {
        var folder = new Folder { Name = "Kunden" };
        var sub = new Folder { Name = "Beispiel GmbH" };
        var entry = new Entry { Name = "DC01", Type = ConnectionType.Rdp, Host = "10.0.0.10", Username = "admin", Domain = "beispiel.local" };

        await using (var file = await ItDeskFile.CreateAsync(_path, Pw))
        {
            await file.SaveFolderAsync(folder);
            sub.ParentId = folder.Id;
            await file.SaveFolderAsync(sub);
            entry.FolderId = sub.Id;
            await file.SaveEntryAsync(entry, PasswordChange.Set("S3cret!"));
        }

        await using (var file = await ItDeskFile.OpenAsync(_path, Pw))
        {
            var folders = await file.GetFoldersAsync();
            var entries = await file.GetEntriesAsync();
            Assert.Equal(2, folders.Count);
            var e = Assert.Single(entries);
            Assert.Equal("DC01", e.Name);
            Assert.Equal(sub.Id, e.FolderId);
            Assert.Equal("beispiel.local", e.Domain);
            Assert.True(e.HasPassword);
            Assert.Equal(1, e.Version);
            Assert.Equal("S3cret!", await file.GetPasswordAsync(e.Id));
        }
    }

    [Fact]
    public async Task Sort_order_roundtrips_and_stays_encrypted()
    {
        var folder = new Folder { Name = "Kunden", SortOrder = 20 };
        var entry = new Entry { Name = "DC01", Type = ConnectionType.Rdp, Host = "10.0.0.10", SortOrder = 30 };
        await using (var file = await ItDeskFile.CreateAsync(_path, Pw))
        {
            await file.SaveFolderAsync(folder);
            await file.SaveEntryAsync(entry, PasswordChange.Keep);
        }
        await using (var file = await ItDeskFile.OpenAsync(_path, Pw))
        {
            Assert.Equal(20, Assert.Single(await file.GetFoldersAsync()).SortOrder);
            Assert.Equal(30, Assert.Single(await file.GetEntriesAsync()).SortOrder);
        }
        // Feld steht nur im verschlüsselten Inhalt, nicht im Klartext der Datei.
        Assert.DoesNotContain("SortOrder", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(_path)));
    }

    [Fact]
    public async Task Icon_and_color_roundtrip_and_invalid_keys_fall_back_to_default()
    {
        var folder = new Folder { Name = "Kunden", Icon = "building", Color = "amber" };
        var entry = new Entry { Name = "FW", Type = ConnectionType.Web, Url = "https://192.0.2.1", Icon = "firewall", Color = "red" };
        var odd = new Entry { Name = "X", Type = ConnectionType.Ssh, Host = "h", Icon = "../böse", Color = new string('a', 40) };

        await using (var file = await ItDeskFile.CreateAsync(_path, Pw))
        {
            await file.SaveFolderAsync(folder);
            await file.SaveEntryAsync(entry, PasswordChange.Keep);
            await file.SaveEntryAsync(odd, PasswordChange.Keep);
            Assert.Equal(DataSourceState.Local, file.State);
            Assert.Equal(0, file.PendingChanges);
        }

        await using (var file = await ItDeskFile.OpenAsync(_path, Pw))
        {
            var f = Assert.Single(await file.GetFoldersAsync());
            Assert.Equal(("building", "amber"), (f.Icon, f.Color));
            var entries = (await file.GetEntriesAsync()).ToDictionary(e => e.Name);
            Assert.Equal(("firewall", "red"), (entries["FW"].Icon, entries["FW"].Color));
            Assert.Null(entries["X"].Icon);
            Assert.Null(entries["X"].Color);
        }
    }

    [Fact]
    public async Task Icon_image_roundtrips_and_oversized_images_are_dropped()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        var ok = new Entry { Name = "Web", Type = ConnectionType.Web, Url = "https://192.0.2.1", IconImage = png };
        var big = new Entry { Name = "Big", Type = ConnectionType.Web, Url = "https://192.0.2.2", IconImage = new byte[Entry.MaxIconImageBytes + 1] };
        await using (var file = await ItDeskFile.CreateAsync(_path, Pw))
        {
            await file.SaveEntryAsync(ok, PasswordChange.Keep);
            await file.SaveEntryAsync(big, PasswordChange.Keep);
        }
        await using (var file = await ItDeskFile.OpenAsync(_path, Pw))
        {
            var e = (await file.GetEntriesAsync()).ToDictionary(x => x.Name);
            Assert.Equal(png, e["Web"].IconImage);
            Assert.Null(e["Big"].IconImage);
        }
    }

    [Fact]
    public async Task Wrong_password_is_rejected()
    {
        await (await ItDeskFile.CreateAsync(_path, Pw)).DisposeAsync();
        await Assert.ThrowsAsync<WrongPasswordException>(() => ItDeskFile.OpenAsync(_path, "anderes-passwort"));
    }

    [Fact]
    public async Task Content_is_not_stored_in_plaintext()
    {
        await using (var file = await ItDeskFile.CreateAsync(_path, Pw))
        {
            await file.SaveFolderAsync(new Folder { Name = "GeheimerOrdnerName" });
            await file.SaveEntryAsync(new Entry { Name = "GeheimeSitzung", Host = "geheimer-host.example" }, PasswordChange.Set("GeheimesPasswort"));
        }

        var raw = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(_path));
        Assert.DoesNotContain("GeheimerOrdnerName", raw);
        Assert.DoesNotContain("GeheimeSitzung", raw);
        Assert.DoesNotContain("geheimer-host", raw);
        Assert.DoesNotContain("GeheimesPasswort", raw);
    }

    [Fact]
    public async Task Deleting_folder_removes_subtree_and_entries()
    {
        await using var file = await ItDeskFile.CreateAsync(_path, Pw);
        var root = new Folder { Name = "A" };
        await file.SaveFolderAsync(root);
        var child = new Folder { Name = "B", ParentId = root.Id };
        await file.SaveFolderAsync(child);
        var keep = new Folder { Name = "C" };
        await file.SaveFolderAsync(keep);
        await file.SaveEntryAsync(new Entry { Name = "x", FolderId = child.Id }, PasswordChange.Set("pw"));
        await file.SaveEntryAsync(new Entry { Name = "y", FolderId = keep.Id }, PasswordChange.Keep);

        await file.DeleteFolderAsync(root.Id);

        var folder = Assert.Single(await file.GetFoldersAsync());
        Assert.Equal("C", folder.Name);
        Assert.Equal("y", Assert.Single(await file.GetEntriesAsync()).Name);
    }

    [Fact]
    public async Task Password_keep_and_clear()
    {
        await using var file = await ItDeskFile.CreateAsync(_path, Pw);
        var e = new Entry { Name = "srv" };
        await file.SaveEntryAsync(e, PasswordChange.Set("eins"));
        e.Host = "neu";
        await file.SaveEntryAsync(e, PasswordChange.Keep);
        Assert.Equal("eins", await file.GetPasswordAsync(e.Id));
        await file.SaveEntryAsync(e, PasswordChange.Clear);
        Assert.Null(await file.GetPasswordAsync(e.Id));
        Assert.False((await file.GetEntriesAsync())[0].HasPassword);
    }

    [Fact]
    public async Task Non_itdesk_file_is_rejected()
    {
        await File.WriteAllTextAsync(_path, "kein sqlite");
        await Assert.ThrowsAnyAsync<Exception>(() => ItDeskFile.OpenAsync(_path, Pw));
    }
}
