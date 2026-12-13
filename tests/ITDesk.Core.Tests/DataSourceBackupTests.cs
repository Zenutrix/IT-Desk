using ITDesk.Core;
using ITDesk.Data.Sqlite;

namespace ITDesk.Core.Tests;

public sealed class DataSourceBackupTests : IDisposable
{
    private const string Pw = "Test-Passwort-123";
    private const string BackupPw = "Sicherung-Passwort-456";
    private readonly string _source = Path.Combine(Path.GetTempPath(), $"itdesk-src-{Guid.NewGuid():N}.itdesk");
    private readonly string _backup = Path.Combine(Path.GetTempPath(), $"itdesk-bak-{Guid.NewGuid():N}.itdesk");
    private readonly string _restore = Path.Combine(Path.GetTempPath(), $"itdesk-res-{Guid.NewGuid():N}.itdesk");

    public void Dispose()
    {
        foreach (var p in new[] { _source, _backup, _restore })
            if (File.Exists(p)) File.Delete(p);
    }

    private static async Task<(Folder Parent, Folder Child, Entry Jump, Entry Web, SshKey Key, Attachment Doc, HighlightSet Set)> FillAsync(IDataSource ds)
    {
        var parent = new Folder { Name = "Kunde A" };
        var child = new Folder { Name = "Server", ParentId = parent.Id };
        // Kind zuerst speichern: Die Sicherung muss die Reihenfolge selbst herstellen
        await ds.SaveFolderAsync(parent);
        await ds.SaveFolderAsync(child);
        var set = new HighlightSet { Name = "Fehler rot", Rules = [new HighlightRule { Pattern = "error" }] };
        await ds.SaveHighlightSetAsync(set);
        var key = new SshKey { Name = "Admin-Schlüssel", KeyType = "ssh-ed25519", PublicKey = "ssh-ed25519 AAAA test", Fingerprint = "SHA256:x" };
        await ds.SaveSshKeyAsync(key, new SshKeySecret("-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----", "geheim"));
        var jump = new Entry { Name = "Jump", Type = ConnectionType.Ssh, Host = "jump.test", FolderId = child.Id, Username = "root" };
        await ds.SaveEntryAsync(jump, PasswordChange.Set("jump-pw"), PasswordChange.Set("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP"));
        var web = new Entry { Name = "Portal", Type = ConnectionType.Web, Url = "https://portal.test", FolderId = parent.Id, JumpHostId = jump.Id };
        await ds.SaveEntryAsync(web, PasswordChange.Set("web-pw"));
        var doc = new Attachment { EntryId = jump.Id, Name = "Handbuch.txt" };
        await ds.SaveAttachmentAsync(doc, "Inhalt"u8.ToArray());
        return (parent, child, jump, web, key, doc, set);
    }

    [Fact]
    public async Task Backup_copies_everything_including_secrets_and_keeps_ids()
    {
        await using var src = await ItDeskFile.CreateAsync(_source, Pw);
        var (parent, child, jump, web, key, doc, set) = await FillAsync(src);

        await using (var bak = await ItDeskFile.CreateAsync(_backup, BackupPw))
        {
            var result = await DataSourceBackup.CopyAsync(src, bak);
            Assert.Equal(new BackupResult(Folders: 2, Entries: 2, SshKeys: 1, Attachments: 1, HighlightSets: 1), result);
        }

        await using var copy = await ItDeskFile.OpenAsync(_backup, BackupPw);
        var folders = await copy.GetFoldersAsync();
        Assert.Equal(child.ParentId, folders.Single(f => f.Id == child.Id).ParentId);
        var entries = await copy.GetEntriesAsync();
        Assert.Equal(jump.Id, entries.Single(e => e.Id == web.Id).JumpHostId);
        Assert.Equal("jump-pw", await copy.GetPasswordAsync(jump.Id));
        Assert.Equal("web-pw", await copy.GetPasswordAsync(web.Id));
        Assert.Equal("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP", await copy.GetOtpAsync(jump.Id));
        Assert.Null(await copy.GetOtpAsync(web.Id));
        Assert.Equal("geheim", (await copy.GetSshKeySecretAsync(key.Id))!.Passphrase);
        var att = Assert.Single(await copy.GetAttachmentsAsync(jump.Id));
        Assert.Equal(doc.Id, att.Id);
        Assert.Equal("Inhalt"u8.ToArray(), await copy.GetAttachmentContentAsync(doc.Id));
        Assert.Equal("error", Assert.Single(await copy.GetHighlightSetsAsync(), s => s.Id == set.Id).Rules[0].Pattern);
        Assert.Equal(parent.Name, folders.Single(f => f.Id == parent.Id).Name);
    }

    [Fact]
    public async Task Restore_refuses_a_target_that_already_has_data()
    {
        await using var src = await ItDeskFile.CreateAsync(_source, Pw);
        await FillAsync(src);
        await using var target = await ItDeskFile.CreateAsync(_restore, Pw);
        await target.SaveFolderAsync(new Folder { Name = "Schon da" });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DataSourceBackup.CopyAsync(src, target));
        Assert.Contains("leer", ex.Message, StringComparison.Ordinal);
        Assert.Single(await target.GetFoldersAsync());
    }

    [Fact]
    public async Task Backup_reports_progress()
    {
        await using var src = await ItDeskFile.CreateAsync(_source, Pw);
        await FillAsync(src);
        await using var bak = await ItDeskFile.CreateAsync(_backup, BackupPw);
        var steps = new List<string>();
        await DataSourceBackup.CopyAsync(src, bak, new SyncProgress(steps.Add));
        Assert.Contains(steps, s => s.Contains("Sitzungen", StringComparison.Ordinal));
    }

    private static async Task AssertEmptyAsync(IDataSource ds)
    {
        Assert.Empty(await ds.GetFoldersAsync());
        Assert.Empty(await ds.GetEntriesAsync());
        Assert.Empty(await ds.GetSshKeysAsync());
        Assert.Empty(await ds.GetHighlightSetsAsync());
    }

    [Fact]
    public async Task Missing_attachment_content_stops_the_backup_before_anything_is_written()
    {
        await using var file = await ItDeskFile.CreateAsync(_source, Pw);
        await FillAsync(file);
        var src = new Wrapped(file) { AttachmentContent = _ => null };
        await using var bak = await ItDeskFile.CreateAsync(_backup, BackupPw);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DataSourceBackup.CopyAsync(src, bak));
        Assert.Contains("Handbuch.txt", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Jump", ex.Message, StringComparison.Ordinal);
        await AssertEmptyAsync(bak);
    }

    [Fact]
    public async Task Unreadable_password_stops_the_backup()
    {
        await using var file = await ItDeskFile.CreateAsync(_source, Pw);
        var (_, _, jump, _, _, _, _) = await FillAsync(file);
        var src = new Wrapped(file) { Password = id => id == jump.Id ? null : file.GetPasswordAsync(id).Result };
        await using var bak = await ItDeskFile.CreateAsync(_backup, BackupPw);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DataSourceBackup.CopyAsync(src, bak));
        Assert.Contains("Jump", ex.Message, StringComparison.Ordinal);
        await AssertEmptyAsync(bak);
    }

    [Fact]
    public async Task Failed_restore_into_a_file_leaves_nothing_behind()
    {
        await using var src = await ItDeskFile.CreateAsync(_source, Pw);
        await FillAsync(src);
        await using (var file = await ItDeskFile.CreateAsync(_restore, Pw))
        {
            var saves = 0;
            var target = new WrappedWithBatch(file) { BeforeSaveEntry = _ => { if (++saves == 2) throw new IOException("Platte voll"); } };
            await Assert.ThrowsAsync<IOException>(() => DataSourceBackup.CopyAsync(src, target));
        }
        // Auch Regelsets und SSH-Schlüssel sind wieder weg: Das Einspielen lässt sich einfach wiederholen.
        await using var check = await ItDeskFile.OpenAsync(_restore, Pw);
        await AssertEmptyAsync(check);
        var result = await DataSourceBackup.CopyAsync(src, check);
        Assert.Equal(2, result.Entries);
    }

    [Fact]
    public async Task Interrupted_restore_without_transactions_can_be_continued()
    {
        // Team-Server: kein Bündeln möglich, gelöschte IDs lassen sich dort nicht neu anlegen. Darum: fortsetzen statt aufräumen.
        await using var src = await ItDeskFile.CreateAsync(_source, Pw);
        var (_, _, jump, web, key, doc, set) = await FillAsync(src);
        await using var file = await ItDeskFile.CreateAsync(_restore, Pw);
        var saves = 0;
        var flaky = new Wrapped(file) { BeforeSaveEntry = _ => { if (++saves == 2) throw new IOException("Verbindung weg"); } };
        await Assert.ThrowsAsync<IOException>(() => DataSourceBackup.CopyAsync(src, flaky));
        Assert.Single(await file.GetEntriesAsync()); // halber Stand

        // Ohne ausdrückliches Fortsetzen bleibt es beim „nicht leer“ – gleiche IDs allein reichen nicht.
        await Assert.ThrowsAsync<InvalidOperationException>(() => DataSourceBackup.CopyAsync(src, file));
        var result = await DataSourceBackup.ResumeAsync(src, file);
        Assert.True(result.Resumed > 0);
        Assert.Equal(2, (await file.GetEntriesAsync()).Count);
        Assert.Equal("web-pw", await file.GetPasswordAsync(web.Id));
        Assert.Equal("jump-pw", await file.GetPasswordAsync(jump.Id));
        Assert.Equal("Inhalt"u8.ToArray(), await file.GetAttachmentContentAsync(doc.Id));
        Assert.Single(await file.GetAttachmentsAsync(jump.Id));
        Assert.Equal("geheim", (await file.GetSshKeySecretAsync(key.Id))!.Passphrase);
        Assert.Single(await file.GetHighlightSetsAsync(), s => s.Id == set.Id);
    }

    [Fact]
    public async Task Resume_never_overwrites_what_was_changed_in_the_target_meanwhile()
    {
        await using var src = await ItDeskFile.CreateAsync(_source, Pw);
        var (_, _, jump, web, _, _, _) = await FillAsync(src);
        await using var file = await ItDeskFile.CreateAsync(_restore, Pw);
        var saves = 0;
        var flaky = new Wrapped(file) { BeforeSaveEntry = _ => { if (++saves == 2) throw new IOException("Verbindung weg"); } };
        await Assert.ThrowsAsync<IOException>(() => DataSourceBackup.CopyAsync(src, flaky));

        // Zwischendurch arbeitet jemand mit dem halb eingespielten Eintrag weiter.
        var present = Assert.Single(await file.GetEntriesAsync());
        present.Name = "Inzwischen umbenannt";
        await file.SaveEntryAsync(present, PasswordChange.Clear);

        var result = await DataSourceBackup.ResumeAsync(src, file);
        var entries = await file.GetEntriesAsync();
        Assert.Equal(2, entries.Count);
        var kept = entries.Single(e => e.Id == present.Id);
        Assert.Equal("Inzwischen umbenannt", kept.Name);   // nicht zurückgesetzt
        Assert.False(kept.HasPassword);                     // auch das Passwort nicht
        var missing = entries.Single(e => e.Id != present.Id);
        Assert.Equal(missing.Id == jump.Id ? "jump-pw" : "web-pw", await file.GetPasswordAsync(missing.Id));
        Assert.True(result.Resumed > 0);
    }

    [Fact]
    public async Task Restored_entries_without_password_or_code_get_none()
    {
        await using var src = await ItDeskFile.CreateAsync(_source, Pw);
        var plain = new Entry { Name = "Ohne Passwort", Type = ConnectionType.Ssh, Host = "h" };
        await src.SaveEntryAsync(plain, PasswordChange.Keep);
        await using var target = await ItDeskFile.CreateAsync(_restore, Pw);
        await DataSourceBackup.CopyAsync(src, target);
        var copy = Assert.Single(await target.GetEntriesAsync());
        Assert.False(copy.HasPassword);
        Assert.False(copy.HasOtp);
        Assert.Null(await target.GetPasswordAsync(copy.Id));
    }

    [Fact]
    public async Task Fingerprint_identifies_one_backup_file()
    {
        await using var src = await ItDeskFile.CreateAsync(_source, Pw);
        await FillAsync(src);
        await using (var bak = await ItDeskFile.CreateAsync(_backup, BackupPw))
            await DataSourceBackup.CopyAsync(src, bak);
        string first;
        await using (var bak = await ItDeskFile.OpenAsync(_backup, BackupPw))
            first = await DataSourceBackup.FingerprintAsync(bak);
        await using (var bak = await ItDeskFile.OpenAsync(_backup, BackupPw))
            Assert.Equal(first, await DataSourceBackup.FingerprintAsync(bak));

        // Eine spätere Sicherung derselben Quelle ist eine andere Sicherung.
        await Task.Delay(20);
        await using var later = await ItDeskFile.CreateAsync(_restore, BackupPw);
        await DataSourceBackup.CopyAsync(src, later);
        Assert.NotEqual(first, await DataSourceBackup.FingerprintAsync(later));
    }

    [Fact]
    public void Restore_journal_matches_backup_and_target_and_forgets_stale_marks()
    {
        var marks = new List<RestoreMark>();
        var now = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        RestoreJournal.Begin(marks, "fp-1", @"C:\Daten\Team.itdesk", now);
        RestoreJournal.Begin(marks, "fp-1", @"C:\Daten\Team.itdesk", now); // doppelt: nur ein Vermerk
        Assert.Single(marks);

        Assert.True(RestoreJournal.IsPending(marks, "fp-1", @"c:\daten\team.itdesk", now.AddHours(2)));
        Assert.False(RestoreJournal.IsPending(marks, "fp-2", @"C:\Daten\Team.itdesk", now));   // andere Sicherung
        Assert.False(RestoreJournal.IsPending(marks, "fp-1", @"C:\Daten\Andere.itdesk", now)); // anderes Ziel

        // Veraltet: zählt nicht mehr und wird aufgeräumt.
        Assert.False(RestoreJournal.IsPending(marks, "fp-1", @"C:\Daten\Team.itdesk", now + RestoreJournal.MaxAge + TimeSpan.FromMinutes(1)));
        Assert.Empty(marks);

        RestoreJournal.Begin(marks, "fp-1", "pg://server/itdesk", now);
        RestoreJournal.Complete(marks, "fp-1", "pg://server/itdesk");
        Assert.Empty(marks);
    }

    [Fact]
    public async Task Backup_file_is_written_via_its_own_temp_file_and_leaves_foreign_files_alone()
    {
        await using var src = await ItDeskFile.CreateAsync(_source, Pw);
        await FillAsync(src);
        // Eine fremde Datei mit dem früher verwendeten Temp-Namen und eine ältere Sicherung gleichen Namens
        File.WriteAllText(_backup + ".tmp", "fremd");
        File.WriteAllText(_backup, "alte Sicherung");
        try
        {
            var result = await BackupFileWriter.WriteAsync(src, _backup, BackupPw);
            Assert.Equal(2, result.Entries);
            Assert.Equal("fremd", File.ReadAllText(_backup + ".tmp"));
            await using (var copy = await ItDeskFile.OpenAsync(_backup, BackupPw))
                Assert.Equal(2, (await copy.GetEntriesAsync()).Count);
            Assert.Empty(LeftoverTemps());
        }
        finally
        {
            File.Delete(_backup + ".tmp");
        }
    }

    [Fact]
    public async Task Failed_backup_keeps_the_older_file_and_removes_only_its_own_temp_file()
    {
        await using var file = await ItDeskFile.CreateAsync(_source, Pw);
        await FillAsync(file);
        File.WriteAllText(_backup, "alte Sicherung");
        var src = new Wrapped(file) { AttachmentContent = _ => null };
        await Assert.ThrowsAsync<InvalidOperationException>(() => BackupFileWriter.WriteAsync(src, _backup, BackupPw));
        Assert.Equal("alte Sicherung", File.ReadAllText(_backup));
        Assert.Empty(LeftoverTemps());
    }

    private string[] LeftoverTemps() =>
        Directory.GetFiles(Path.GetDirectoryName(_backup)!, "*" + Path.GetFileName(_backup) + "*.tmp")
            .Where(f => !f.EndsWith(Path.GetFileName(_backup) + ".tmp", StringComparison.Ordinal)).ToArray();

    /// <summary>Datenquelle, die an einzelnen Stellen fehlt oder scheitert (für Abbruch- und Lückentests).</summary>
    private class Wrapped(IDataSource inner) : IDataSource
    {
        public Func<Guid, byte[]?>? AttachmentContent { get; init; }
        public Func<Guid, string?>? Password { get; init; }
        public Action<Entry>? BeforeSaveEntry { get; init; }
        protected IDataSource Inner => inner;

        public string DisplayName => inner.DisplayName;
        public string Location => inner.Location;
        public DataSourceState State => inner.State;
        public int PendingChanges => inner.PendingChanges;
        public event Action? StateChanged { add { } remove { } }
        public event Action? RemoteChanged { add { } remove { } }
        public Task<IReadOnlyList<Folder>> GetFoldersAsync(CancellationToken ct = default) => inner.GetFoldersAsync(ct);
        public Task<IReadOnlyList<Entry>> GetEntriesAsync(CancellationToken ct = default) => inner.GetEntriesAsync(ct);
        public Task SaveFolderAsync(Folder folder, CancellationToken ct = default) => inner.SaveFolderAsync(folder, ct);
        public Task DeleteFolderAsync(Guid folderId, CancellationToken ct = default) => inner.DeleteFolderAsync(folderId, ct);
        public Task SaveEntryAsync(Entry entry, PasswordChange password, PasswordChange otp = default, CancellationToken ct = default)
        {
            BeforeSaveEntry?.Invoke(entry);
            return inner.SaveEntryAsync(entry, password, otp, ct);
        }
        public Task DeleteEntryAsync(Guid entryId, CancellationToken ct = default) => inner.DeleteEntryAsync(entryId, ct);
        public Task<string?> GetPasswordAsync(Guid entryId, CancellationToken ct = default) =>
            Password is null ? inner.GetPasswordAsync(entryId, ct) : Task.FromResult(Password(entryId));
        public Task<string?> GetOtpAsync(Guid entryId, CancellationToken ct = default) => inner.GetOtpAsync(entryId, ct);
        public Task<IReadOnlyList<SshKey>> GetSshKeysAsync(CancellationToken ct = default) => inner.GetSshKeysAsync(ct);
        public Task SaveSshKeyAsync(SshKey key, SshKeySecret? secret, CancellationToken ct = default) => inner.SaveSshKeyAsync(key, secret, ct);
        public Task DeleteSshKeyAsync(Guid keyId, CancellationToken ct = default) => inner.DeleteSshKeyAsync(keyId, ct);
        public Task<SshKeySecret?> GetSshKeySecretAsync(Guid keyId, CancellationToken ct = default) => inner.GetSshKeySecretAsync(keyId, ct);
        public Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(Guid entryId, CancellationToken ct = default) => inner.GetAttachmentsAsync(entryId, ct);
        public Task SaveAttachmentAsync(Attachment attachment, byte[]? content, CancellationToken ct = default) => inner.SaveAttachmentAsync(attachment, content, ct);
        public Task<byte[]?> GetAttachmentContentAsync(Guid attachmentId, CancellationToken ct = default) =>
            AttachmentContent is null ? inner.GetAttachmentContentAsync(attachmentId, ct) : Task.FromResult(AttachmentContent(attachmentId));
        public Task DeleteAttachmentAsync(Guid attachmentId, CancellationToken ct = default) => inner.DeleteAttachmentAsync(attachmentId, ct);
        public Task<IReadOnlyList<HighlightSet>> GetHighlightSetsAsync(CancellationToken ct = default) => inner.GetHighlightSetsAsync(ct);
        public Task SaveHighlightSetAsync(HighlightSet set, CancellationToken ct = default) => inner.SaveHighlightSetAsync(set, ct);
        public Task DeleteHighlightSetAsync(Guid setId, CancellationToken ct = default) => inner.DeleteHighlightSetAsync(setId, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask; // die innere Quelle gehört dem Test
    }

    private sealed class WrappedWithBatch(ItDeskFile inner) : Wrapped(inner), IBatchWrites
    {
        public IWriteBatch BeginBatch() => inner.BeginBatch();
    }

    /// <summary>Progress ohne SynchronizationContext-Umweg (Progress&lt;T&gt; meldet sonst verzögert).</summary>
    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
