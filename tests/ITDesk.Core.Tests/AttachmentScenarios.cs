using ITDesk.Data.Sqlite;
using Microsoft.Data.Sqlite;

namespace ITDesk.Core.Tests;

/// <summary>Dokument-Anhänge: gleiches Verhalten für die .itdesk-Datei und Server-Datenquellen.</summary>
public static class AttachmentScenarios
{
    public static async Task Attachments_Roundtrip_And_Follow_Entry(IDataSource ds)
    {
        var folder = new Folder { Name = "Kunden" };
        var other = new Folder { Name = "Archiv" };
        await ds.SaveFolderAsync(folder);
        await ds.SaveFolderAsync(other);
        var router = new Entry { Name = "Router", FolderId = folder.Id, Type = ConnectionType.Ssh, Host = "10.0.0.1" };
        var switchEntry = new Entry { Name = "Switch", FolderId = folder.Id, Type = ConnectionType.Ssh, Host = "10.0.0.2" };
        await ds.SaveEntryAsync(router, PasswordChange.Keep);
        await ds.SaveEntryAsync(switchEntry, PasswordChange.Keep);

        byte[] pdf = [0x25, 0x50, 0x44, 0x46, 1, 2, 3];
        var doc = new Attachment { EntryId = router.Id, Name = "Handbuch.pdf" };
        await ds.SaveAttachmentAsync(doc, pdf);
        Assert.Equal(pdf.Length, doc.Size);

        var listed = Assert.Single(await ds.GetAttachmentsAsync(router.Id));
        Assert.Equal("Handbuch.pdf", listed.Name);
        Assert.Equal(pdf.Length, listed.Size);
        Assert.Equal(pdf, await ds.GetAttachmentContentAsync(doc.Id));
        Assert.Empty(await ds.GetAttachmentsAsync(switchEntry.Id));

        // Umbenennen ohne neuen Inhalt behält den Inhalt.
        listed.Name = "Anleitung.pdf";
        await ds.SaveAttachmentAsync(listed, null);
        Assert.Equal("Anleitung.pdf", Assert.Single(await ds.GetAttachmentsAsync(router.Id)).Name);
        Assert.Equal(pdf, await ds.GetAttachmentContentAsync(doc.Id));

        // Zu groß oder ohne Namen: abgelehnt.
        await Assert.ThrowsAsync<ArgumentException>(() => ds.SaveAttachmentAsync(
            new Attachment { EntryId = router.Id, Name = "riesig.iso" }, new byte[Attachment.MaxBytes + 1]));
        await Assert.ThrowsAsync<ArgumentException>(() => ds.SaveAttachmentAsync(new Attachment { EntryId = router.Id, Name = " " }, [1]));
        await Assert.ThrowsAsync<ArgumentException>(() => ds.SaveAttachmentAsync(new Attachment { EntryId = Guid.NewGuid(), Name = "x.txt" }, [1]));

        // Eintrag verschieben: Anhang bleibt dabei.
        router.FolderId = other.Id;
        await ds.SaveEntryAsync(router, PasswordChange.Keep);
        Assert.Single(await ds.GetAttachmentsAsync(router.Id));

        // Einzelner Anhang löschen.
        var second = new Attachment { EntryId = switchEntry.Id, Name = "Konfig.txt" };
        await ds.SaveAttachmentAsync(second, "hostname sw1"u8.ToArray());
        await ds.DeleteAttachmentAsync(second.Id);
        Assert.Empty(await ds.GetAttachmentsAsync(switchEntry.Id));
        Assert.Null(await ds.GetAttachmentContentAsync(second.Id));

        // Eintrag löschen nimmt seine Anhänge mit.
        await ds.DeleteEntryAsync(router.Id);
        Assert.Empty(await ds.GetAttachmentsAsync(router.Id));
        Assert.Null(await ds.GetAttachmentContentAsync(doc.Id));

        // Ordner löschen ebenso (Einträge darin samt Anhängen).
        var third = new Attachment { EntryId = switchEntry.Id, Name = "Plan.png" };
        await ds.SaveAttachmentAsync(third, [9, 9]);
        await ds.DeleteFolderAsync(folder.Id);
        Assert.Null(await ds.GetAttachmentContentAsync(third.Id));
    }
}

public sealed class ItDeskFileAttachmentTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"itdesk-att-{Guid.NewGuid():N}.itdesk");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_path)) File.Delete(_path);
    }

    [Fact]
    public async Task Attachments_in_file()
    {
        await using (var ds = await ItDeskFile.CreateAsync(_path, "Test-Passwort-123"))
            await AttachmentScenarios.Attachments_Roundtrip_And_Follow_Entry(ds);
    }

    [Fact]
    public async Task Attachment_survives_reopen()
    {
        var entry = new Entry { Name = "Server", Type = ConnectionType.Rdp, Host = "srv" };
        var doc = new Attachment { EntryId = entry.Id, Name = "Notiz.txt" };
        await using (var ds = await ItDeskFile.CreateAsync(_path, "Test-Passwort-123"))
        {
            await ds.SaveEntryAsync(entry, PasswordChange.Keep);
            await ds.SaveAttachmentAsync(doc, "geheim"u8.ToArray());
        }
        SqliteConnection.ClearAllPools();
        await using (var again = await ItDeskFile.OpenAsync(_path, "Test-Passwort-123"))
            Assert.Equal("geheim"u8.ToArray(), await again.GetAttachmentContentAsync(doc.Id));
        SqliteConnection.ClearAllPools();
        // Inhalt liegt verschlüsselt in der Datei, nicht im Klartext.
        Assert.DoesNotContain("geheim", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(_path)), StringComparison.Ordinal);
    }
}
