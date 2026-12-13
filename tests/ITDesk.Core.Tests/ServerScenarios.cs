using ITDesk.Data.Server;

namespace ITDesk.Core.Tests;

/// <summary>Integrationsszenarien, die gegen jeden Servertyp laufen.</summary>
public static class ServerScenarios
{
    public const string AdminPw = "Admin-Passwort-1";

    private static async Task<(ITestServer Server, string Admin)> SetUpAsync(Func<ITestServer> create)
    {
        var server = create();
        var admin = server.Login("admin");
        await server.Provider.SetupAsync(server.Setup, server.SuperPassword, admin, AdminPw);
        return (server, admin);
    }

    public static async Task Probe_Setup_And_Bootstrap(Func<ITestServer> create)
    {
        await using var server = create();
        var probe = await server.Provider.ProbeAsync(server.Setup, server.SuperPassword);
        Assert.Equal(ServerStatus.DatabaseMissing, probe.Status);
        Assert.True(probe.CanSetUp);

        var admin = server.Login("admin");
        await server.Provider.SetupAsync(server.Setup, server.SuperPassword, admin, AdminPw);
        Assert.Equal(ServerStatus.Ready, (await server.Provider.ProbeAsync(server.Setup, server.SuperPassword)).Status);

        // Einrichtung erneut ausführen ist harmlos (Migrationen schon da).
        await server.Provider.SetupAsync(server.Setup, server.SuperPassword, null, null);

        // Noch nie auf diesem Rechner angemeldet: falsches Passwort und Konto aus älterer Version sind nicht unterscheidbar.
        await Assert.ThrowsAsync<LegacyLoginException>(() => ServerDataSource.OpenAsync(server.As(admin), "falsches-passwort"));
        // Konto des Datenbankservers: Das Passwort geht nur mit Zustimmung hinaus, dann lehnt IT-Desk das Konto ab.
        await Assert.ThrowsAsync<LegacyLoginException>(() => ServerDataSource.OpenAsync(server.Setup, server.SuperPassword));
        await Assert.ThrowsAsync<DataSourceException>(() => ServerDataSource.OpenAsync(server.Setup, server.SuperPassword, allowLegacyLogin: true));

        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            Assert.Equal(ServerRole.Admin, ds.Role);
            Assert.False(ds.MustChangePassword);
            Assert.Empty(await ds.GetEntriesAsync());
        }
        // Danach ist klar: Das Konto nutzt das abgeleitete Login – falsches Passwort ist einfach falsch.
        await Assert.ThrowsAsync<WrongPasswordException>(() => ServerDataSource.OpenAsync(server.As(admin), "falsches-passwort"));
        // Zweite Anmeldung nutzt den bei der ersten erzeugten Team-Schlüssel.
        await using var again = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.Single(await again.GetUsersAsync());
    }

    public static async Task NotSetUp_Database_Is_Reported(Func<ITestServer> create)
    {
        await using var server = create();
        await server.CreateEmptyDatabaseAsync();
        Assert.Equal(ServerStatus.NotSetUp, (await server.Provider.ProbeAsync(server.Setup, server.SuperPassword)).Status);
        await Assert.ThrowsAsync<LegacyLoginException>(() => ServerDataSource.OpenAsync(server.Setup, server.SuperPassword));
        await Assert.ThrowsAsync<ServerNotSetUpException>(() => ServerDataSource.OpenAsync(server.Setup, server.SuperPassword, allowLegacyLogin: true));
    }

    public static async Task Outdated_Schema_Is_Reported_With_Changes(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var ready = await server.Provider.ProbeAsync(server.Setup, server.SuperPassword);
        Assert.Equal(ServerStatus.Ready, ready.Status);
        // Jede Migration ab Stand 2 hat eine Beschreibung für den Assistenten, lückenlos bis zum aktuellen Stand.
        Assert.Equal(Enumerable.Range(2, ready.SchemaVersion - 1), server.Provider.SchemaChanges.Select(c => c.Version));

        await server.ExecAsSuperAsync("UPDATE itdesk.schema_info SET schema_version = schema_version - 1 WHERE id = 1");
        var probe = await server.Provider.ProbeAsync(server.Setup, server.SuperPassword);
        Assert.Equal(ServerStatus.NeedsUpgrade, probe.Status);
        Assert.Equal(ready.SchemaVersion - 1, probe.SchemaVersion);
        var pending = server.Provider.SchemaChanges.Where(c => c.Version > probe.SchemaVersion).ToList();
        Assert.Contains("Sicherung", Assert.Single(pending).Text);

        var ex = await Assert.ThrowsAsync<SchemaOutdatedException>(() => ServerDataSource.OpenAsync(server.As(admin), AdminPw));
        Assert.Equal(probe.SchemaVersion, ex.ServerVersion);
        Assert.Equal(ready.SchemaVersion, ex.RequiredVersion);
    }

    public static async Task Skipped_Schema_Updates_Are_Applied_Step_By_Step(Func<ITestServer> create)
    {
        await using var server = create();
        // Alte Installation: nur Schema-Stand 2. Wer mehrere Updates übersprungen hat, bekommt alle in einem Lauf nachgereicht.
        await server.SetUpSchemaAsync(2);
        var old = await server.Provider.ProbeAsync(server.Setup, server.SuperPassword);
        Assert.Equal(ServerStatus.NeedsUpgrade, old.Status);
        Assert.Equal(2, old.SchemaVersion);
        var pending = server.Provider.SchemaChanges.Where(c => c.Version > old.SchemaVersion).Select(c => c.Version).ToList();
        Assert.True(pending.Count >= 2);

        var steps = new List<string>();
        await server.Provider.SetupAsync(server.Setup, server.SuperPassword, null, null, new SyncProgress(steps.Add));
        var now = await server.Provider.ProbeAsync(server.Setup, server.SuperPassword);
        Assert.Equal(ServerStatus.Ready, now.Status);
        Assert.Equal(pending[^1], now.SchemaVersion);
        // Jeder fehlende Stand wurde einzeln und in Reihenfolge eingespielt.
        Assert.Equal(pending.Select(v => $"Schema-Stand {v} wird eingerichtet …"), steps.Where(s => s.StartsWith("Schema-Stand", StringComparison.Ordinal)));

        // Danach lässt sich ganz normal ein Administrator anlegen und anmelden.
        var admin = server.Login("admin");
        await server.Provider.SetupAsync(server.Setup, server.SuperPassword, admin, AdminPw);
        await using var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.Equal(ServerRole.Admin, ds.Role);
    }

    public static async Task Older_Program_Never_Changes_A_Newer_Schema(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        // Die Datenbank ist neuer als dieses Programm, verlangt aber keine neuere Version: Arbeiten geht weiter …
        await server.ExecAsSuperAsync("UPDATE itdesk.schema_info SET schema_version = schema_version + 1 WHERE id = 1");
        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
            Assert.Equal(ServerRole.Admin, ds.Role);
        // … aber einrichten oder „aktualisieren“ darf es nicht.
        var probe = await server.Provider.ProbeAsync(server.Setup, server.SuperPassword);
        Assert.Equal(ServerStatus.ClientTooOld, probe.Status);
        Assert.False(probe.CanSetUp);
        await Assert.ThrowsAsync<DataSourceSetupException>(() => server.Provider.SetupAsync(server.Setup, server.SuperPassword, null, null));

        // Auch wenn nur eine unbekannte Migration eingetragen ist, bricht der Lauf ab, bevor er etwas ändert.
        await server.ExecAsSuperAsync("UPDATE itdesk.schema_info SET schema_version = schema_version - 1 WHERE id = 1");
        await server.ExecAsSuperAsync("INSERT INTO itdesk.migrations(version, checksum) VALUES (999, 'zukunft')");
        var ex = await Assert.ThrowsAsync<DataSourceSetupException>(() => server.Provider.SetupAsync(server.Setup, server.SuperPassword, null, null));
        Assert.Contains("999", ex.Message);
    }

    /// <summary>Fortschritt synchron sammeln (Progress&lt;T&gt; meldet über den Thread-Pool und käme zu spät).</summary>
    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    public static async Task Crud_Conflicts_And_Library(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);

        var folder = new Folder { Name = "Kunden" };
        await ds.SaveFolderAsync(folder);
        var sub = new Folder { Name = "Unterordner", ParentId = folder.Id };
        await ds.SaveFolderAsync(sub);
        var entry = new Entry { Name = "Server 1", FolderId = sub.Id, Type = ConnectionType.Ssh, Host = "10.0.0.1", Username = "root" };
        await ds.SaveEntryAsync(entry, PasswordChange.Set("geheim"), PasswordChange.Set("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP"));
        Assert.True(entry.HasPassword);
        Assert.Equal("geheim", await ds.GetPasswordAsync(entry.Id));
        Assert.StartsWith("otpauth://", await ds.GetOtpAsync(entry.Id));

        var loaded = Assert.Single(await ds.GetEntriesAsync());
        Assert.Equal("10.0.0.1", loaded.Host);
        Assert.True(loaded.HasOtp);

        // Veraltete Version → Konflikt, Version des Objekts bleibt unverändert.
        var stale = loaded.Clone();
        loaded.Notes = "neu";
        await ds.SaveEntryAsync(loaded, PasswordChange.Keep);
        var staleVersion = stale.Version;
        await Assert.ThrowsAsync<ConflictException>(() => ds.SaveEntryAsync(stale, PasswordChange.Keep));
        Assert.Equal(staleVersion, stale.Version);
        Assert.Equal("geheim", await ds.GetPasswordAsync(entry.Id));

        // Bibliothek
        var key = new SshKey { Name = "Deploy" };
        await ds.SaveSshKeyAsync(key, new SshKeySecret("-----BEGIN OPENSSH PRIVATE KEY-----\nx\n-----END OPENSSH PRIVATE KEY-----", "pp"));
        Assert.Equal("pp", (await ds.GetSshKeySecretAsync(key.Id))!.Passphrase);
        var set1 = new HighlightSet { Name = "A", IsDefault = true };
        var set2 = new HighlightSet { Name = "B", IsDefault = true };
        await ds.SaveHighlightSetAsync(set1);
        await ds.SaveHighlightSetAsync(set2);
        var sets = await ds.GetHighlightSetsAsync();
        Assert.Single(sets, s => s.IsDefault);
        Assert.True(sets.Single(s => s.Id == set2.Id).IsDefault);

        // Ordner löschen entfernt Unterordner und Sitzungen.
        await ds.DeleteFolderAsync(folder.Id);
        Assert.Empty(await ds.GetFoldersAsync());
        Assert.Empty(await ds.GetEntriesAsync());
        Assert.Null(await ds.GetPasswordAsync(entry.Id));
    }

    public static async Task Users_Roles_PasswordChange_And_Removal_With_KeyRotation(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        var entry = new Entry { Name = "Firewall", Type = ConnectionType.Ssh, Host = "fw" };
        await adminDs.SaveEntryAsync(entry, PasswordChange.Set("fw-pass"));

        var anna = server.Login("anna");
        var bert = server.Login("bert");
        await adminDs.CreateUserAsync(anna, "Anna Muster", ServerRole.User, "Start-Anna-1");
        await adminDs.CreateUserAsync(bert, null, ServerRole.ReadOnly, "Start-Bert-1");
        await Assert.ThrowsAsync<DataSourceException>(() => adminDs.CreateUserAsync(anna, null, ServerRole.User, "Noch-ein-PW-1"));
        Assert.Equal(3, (await adminDs.GetUsersAsync()).Count);

        // Anna: Erstanmeldung, muss Passwort ändern, kann bearbeiten.
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
        {
            Assert.True(annaDs.MustChangePassword);
            Assert.Equal(ServerRole.User, annaDs.Role);
            Assert.Equal("fw-pass", await annaDs.GetPasswordAsync(entry.Id));
            await Assert.ThrowsAsync<WrongPasswordException>(() => annaDs.ChangeOwnPasswordAsync("falsch-falsch", "Anna-Eigenes-1"));
            await annaDs.ChangeOwnPasswordAsync("Start-Anna-1", "Anna-Eigenes-1");
            Assert.False(annaDs.MustChangePassword);
            await annaDs.SaveFolderAsync(new Folder { Name = "Von Anna" }); // neue Verbindung mit neuem Passwort
            await Assert.ThrowsAsync<DataSourceException>(() => annaDs.GetUsersAsync());
        }
        await Assert.ThrowsAsync<WrongPasswordException>(() => ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"));

        // Bert: nur lesen – Client und Server verweigern Schreiben.
        await using var bertDs = await ServerDataSource.OpenAsync(server.As(bert), "Start-Bert-1");
        Assert.Equal(ServerRole.ReadOnly, bertDs.Role);
        Assert.Equal("fw-pass", await bertDs.GetPasswordAsync(entry.Id));
        await Assert.ThrowsAsync<DataSourceException>(() => bertDs.SaveFolderAsync(new Folder { Name = "x" }));

        // Rolle ändern wirkt beim nächsten Abgleich (in der App sofort per Benachrichtigung).
        await adminDs.SetUserRoleAsync(bert, ServerRole.User);
        await bertDs.SyncNowAsync();
        Assert.Single(await bertDs.GetEntriesAsync());
        Assert.Equal(ServerRole.User, bertDs.Role);
        await bertDs.SaveFolderAsync(new Folder { Name = "Von Bert" });

        // Letzter Admin darf sich nicht herabstufen.
        await Assert.ThrowsAsync<DataSourceException>(() => adminDs.SetUserRoleAsync(admin, ServerRole.User));

        // Anna entfernen → Schlüsselwechsel; Admin und Bert (offene Sitzung) lesen weiter, Anna kommt nicht mehr rein.
        await adminDs.RemoveUserAsync(anna);
        await bertDs.SyncNowAsync();
        Assert.Equal("fw-pass", await adminDs.GetPasswordAsync(entry.Id));
        Assert.Equal("fw-pass", await bertDs.GetPasswordAsync(entry.Id));
        Assert.Equal(2, (await bertDs.GetFoldersAsync()).Count); // „Von Anna“ + „Von Bert“ nach Neuverschlüsselung lesbar
        await Assert.ThrowsAnyAsync<Exception>(() => ServerDataSource.OpenAsync(server.As(anna), "Anna-Eigenes-1"));

        // Passwort zurücksetzen: Bert bekommt neue Schlüssel und muss wieder ändern.
        await adminDs.ResetUserPasswordAsync(bert, "Reset-Bert-12");
        await using var bert2 = await ServerDataSource.OpenAsync(server.As(bert), "Reset-Bert-12");
        Assert.True(bert2.MustChangePassword);
        Assert.Equal("fw-pass", await bert2.GetPasswordAsync(entry.Id));
    }

    public static async Task Old_Client_Sees_Nothing(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
            await ds.SaveFolderAsync(new Folder { Name = "Daten" });

        Assert.Equal(0L, await server.CountFoldersAsync(admin, AdminPw, 0));
        Assert.Equal(0L, await server.CountFoldersAsync(admin, AdminPw, server.ClientSchema - 1)); // vor den Ordnerberechtigungen
        Assert.Equal(1L, await server.CountFoldersAsync(admin, AdminPw, server.ClientSchema));
    }

    public static async Task Attachments_Roundtrip(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
            await AttachmentScenarios.Attachments_Roundtrip_And_Follow_Entry(ds);

        // Zweiter Client (eigene lokale Kopie) sieht Anhänge samt Inhalt.
        Guid entryId, docId;
        await using (var a = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            var entry = new Entry { Name = "Drucker", Type = ConnectionType.Web, Url = "https://drucker" };
            await a.SaveEntryAsync(entry, PasswordChange.Keep);
            var doc = new Attachment { EntryId = entry.Id, Name = "Treiber.txt" };
            await a.SaveAttachmentAsync(doc, "v1.2"u8.ToArray());
            (entryId, docId) = (entry.Id, doc.Id);
        }
        LocalCache.Delete(LocalCache.PathFor(server.As(admin)));
        await using var b = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.Equal("Treiber.txt", Assert.Single(await b.GetAttachmentsAsync(entryId)).Name);
        Assert.Equal("v1.2"u8.ToArray(), await b.GetAttachmentContentAsync(docId));
    }

    public static async Task Outdated_Client_Opens_Copy_ReadOnly(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using (var online = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
            await online.SaveFolderAsync(new Folder { Name = "Kunden" });

        // Die Datenbank verlangt inzwischen eine neuere IT-Desk-Version.
        await server.ExecAsSuperAsync($"UPDATE itdesk.schema_info SET min_client_schema = {server.ClientSchema + 1} WHERE id = 1");

        // Falsches Passwort bleibt falsch – die Kopie öffnet nur mit dem richtigen.
        await Assert.ThrowsAsync<WrongPasswordException>(() => ServerDataSource.OpenAsync(server.As(admin), "falsches-passwort"));

        await using var ro = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.Equal(DataSourceState.Offline, ro.State);
        Assert.NotNull(ro.OutdatedClient);
        Assert.False(ro.CanEdit);
        Assert.Equal("Kunden", Assert.Single(await ro.GetFoldersAsync()).Name);
        await Assert.ThrowsAsync<ClientTooOldException>(() => ro.SaveFolderAsync(new Folder { Name = "Neu" }));
        await Assert.ThrowsAsync<ClientTooOldException>(() => ro.SyncNowAsync());
        Assert.Equal(0, ro.PendingChanges);

        // Ohne lokale Kopie (z. B. anderer Rechner): wie bisher Update verlangen.
        await ro.DisposeAsync();
        LocalCache.Delete(LocalCache.PathFor(server.As(admin)));
        await Assert.ThrowsAsync<ClientTooOldException>(() => ServerDataSource.OpenAsync(server.As(admin), AdminPw));
    }

    public static async Task Changes_From_Others_Raise_RemoteChanged(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var a = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        await using var b = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownChanges = 0;
        a.RemoteChanged += () => tcs.TrySetResult();
        b.RemoteChanged += () => Interlocked.Increment(ref ownChanges);
        await Task.Delay(1000); // Listener verbunden

        await b.SaveFolderAsync(new Folder { Name = "Neu" });
        var done = await Task.WhenAny(tcs.Task, Task.Delay(10000)); // SQL Server: Abfrage alle 3 s
        Assert.Same(tcs.Task, done);
        await Task.Delay(4000);
        Assert.Equal(0, ownChanges); // eigene Änderungen lösen kein Neuladen aus
    }

    public static async Task Work_Offline_On_Request_And_Reconnect(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var proxy = TcpProxy.Start(server.Host, server.Port);
        await using var ds = await ServerDataSource.OpenAsync(server.As(admin) with { Port = proxy.Port }, AdminPw);
        Assert.Equal(DataSourceState.Online, ds.State);

        await ds.SetWorkOfflineAsync(true);
        Assert.True(ds.IsWorkingOffline);
        Assert.Equal(DataSourceState.Offline, ds.State);
        var folder = new Folder { Name = "Offline angelegt" };
        await ds.SaveFolderAsync(folder);
        Assert.Equal(1, ds.PendingChanges);
        // Bewusst offline: kein Abgleich und keine Server-Vorgänge, auch wenn der Server erreichbar wäre.
        await Assert.ThrowsAsync<DataSourceException>(() => ds.SyncNowAsync());
        await Assert.ThrowsAsync<DataSourceException>(() => ds.GetUsersAsync());
        await using (var check = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
            Assert.Empty(await check.GetFoldersAsync());

        // Wieder online: Vorgemerktes wird übertragen.
        await ds.SetWorkOfflineAsync(false);
        for (var i = 0; i < 100 && (ds.State != DataSourceState.Online || ds.PendingChanges > 0); i++) await Task.Delay(100);
        Assert.Equal(DataSourceState.Online, ds.State);
        Assert.Equal(0, ds.PendingChanges);
        await using var after = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.Equal("Offline angelegt", Assert.Single(await after.GetFoldersAsync()).Name);
    }

    public static async Task Offline_Copy_Writes_And_Reconnect(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var proxy = TcpProxy.Start(server.Host, server.Port);
        var profile = server.As(admin) with { Port = proxy.Port };

        var folder = new Folder { Name = "Kunden" };
        var entry = new Entry { Name = "Router", FolderId = folder.Id, Type = ConnectionType.Ssh, Host = "10.0.0.1" };
        await using (var online = await ServerDataSource.OpenAsync(profile, AdminPw))
        {
            await online.SaveFolderAsync(folder);
            await online.SaveEntryAsync(entry, PasswordChange.Set("router-pw"));
            Assert.Equal(0, online.PendingChanges);
        }

        // Server weg: die lokale Kopie öffnet mit demselben Passwort.
        proxy.Stop();
        await Assert.ThrowsAsync<WrongPasswordException>(() => ServerDataSource.OpenAsync(profile, "falsches-passwort"));
        await using var off = await ServerDataSource.OpenAsync(profile, AdminPw);
        Assert.Equal(DataSourceState.Offline, off.State);
        Assert.Equal("router-pw", await off.GetPasswordAsync(entry.Id));

        var loaded = Assert.Single(await off.GetEntriesAsync());
        loaded.Notes = "offline geändert";
        await off.SaveEntryAsync(loaded, PasswordChange.Set("neues-pw"));
        var newFolder = new Folder { Name = "Offline angelegt" };
        await off.SaveFolderAsync(newFolder);
        var temp = new Folder { Name = "Nur kurz" };
        await off.SaveFolderAsync(temp);
        await off.DeleteFolderAsync(temp.Id); // nie übertragen → einfach weg
        Assert.Equal(2, off.PendingChanges);
        Assert.Equal(2, (await off.GetFoldersAsync()).Count);

        // Server wieder da → Abgleich überträgt alles.
        proxy.Resume();
        await off.SyncNowAsync();
        Assert.Equal(DataSourceState.Online, off.State);
        Assert.Equal(0, off.PendingChanges);

        // Kontrolle mit einem zweiten Client (direkt, eigene lokale Kopie).
        await using var check = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.Equal("offline geändert", Assert.Single(await check.GetEntriesAsync()).Notes);
        Assert.Equal("neues-pw", await check.GetPasswordAsync(entry.Id));
        Assert.Equal(["Kunden", "Offline angelegt"], (await check.GetFoldersAsync()).Select(f => f.Name).Order());

        // Änderung des zweiten Clients kommt beim nächsten Abgleich an; Löschen wird übertragen.
        await check.DeleteFolderAsync(folder.Id);
        await off.SyncNowAsync();
        Assert.Empty(await off.GetEntriesAsync());
        Assert.Equal("Offline angelegt", Assert.Single(await off.GetFoldersAsync()).Name);
    }

    public static async Task Offline_Edit_And_Delete_Never_Lose_Work(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var proxy = TcpProxy.Start(server.Host, server.Port);
        await using var a = await ServerDataSource.OpenAsync(server.As(admin) with { Port = proxy.Port }, AdminPw);
        await using var b = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);

        var editedByA = new Entry { Name = "Wird von B gelöscht", Type = ConnectionType.Ssh, Host = "h1" };
        var deletedByA = new Entry { Name = "Wird von A gelöscht", Type = ConnectionType.Ssh, Host = "h2" };
        await a.SaveEntryAsync(editedByA, PasswordChange.Set("pw1"));
        await a.SaveEntryAsync(deletedByA, PasswordChange.Set("pw2"));
        await b.SyncNowAsync();

        // A offline: ändert die eine Sitzung, löscht die andere. B online: löscht die erste, ändert die zweite.
        await a.SetWorkOfflineAsync(true);
        var mine = (await a.GetEntriesAsync()).Single(e => e.Id == editedByA.Id);
        mine.Notes = "offline von A";
        await a.SaveEntryAsync(mine, PasswordChange.Keep);
        await a.DeleteEntryAsync(deletedByA.Id);

        await b.DeleteEntryAsync(editedByA.Id);
        var theirs = (await b.GetEntriesAsync()).Single(e => e.Id == deletedByA.Id);
        theirs.Notes = "online von B";
        await b.SaveEntryAsync(theirs, PasswordChange.Keep);

        await a.SetWorkOfflineAsync(false);
        for (var i = 0; i < 100 && (a.State != DataSourceState.Online || a.PendingChanges > 0); i++) await Task.Delay(100);
        Assert.Equal(0, a.PendingChanges);
        await b.SyncNowAsync();

        foreach (var ds in new[] { a, b })
        {
            var entries = await ds.GetEntriesAsync();
            // Die offline geänderte Sitzung geht nicht verloren, obwohl B sie gelöscht hat …
            var kept = Assert.Single(entries, e => e.Notes == "offline von A");
            Assert.Equal("pw1", await ds.GetPasswordAsync(kept.Id));
            // … und das offline Löschen von A wirft die neuere Änderung von B nicht weg.
            Assert.Single(entries, e => e.Notes == "online von B");
        }
    }

    public static async Task Offline_Copy_Expires_After_Policy_Days(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var proxy = TcpProxy.Start(server.Host, server.Port);
        var anna = server.Login("anna");
        await using (var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            Assert.Null(adminDs.MaxOfflineDays);
            await adminDs.SaveFolderAsync(new Folder { Name = "Kunden" });
            await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
            await adminDs.SetMaxOfflineDaysAsync(3);
            Assert.Equal(3, adminDs.MaxOfflineDays);
            var audit = await adminDs.GetAuditAsync(new AuditQuery(Tables: ["policy"]));
            Assert.Contains(audit.Records, i => i.Item == "max_offline_days=3");
        }
        var annaProfile = server.As(anna) with { Port = proxy.Port };
        await using (var annaDs = await ServerDataSource.OpenAsync(annaProfile, "Start-Anna-1"))
        {
            Assert.Equal(3, annaDs.MaxOfflineDays);
            await Assert.ThrowsAsync<DataSourceException>(() => annaDs.SetMaxOfflineDaysAsync(1));
        }

        proxy.Stop();
        try
        {
            // Zwei Tage ohne Verbindung: Die Kopie öffnet noch.
            ServerDataSource.TestNow.Value = DateTimeOffset.UtcNow.AddDays(2);
            await using (var off = await ServerDataSource.OpenAsync(annaProfile, "Start-Anna-1"))
                Assert.Single(await off.GetFoldersAsync());
            // Vier Tage: abgelaufen – die Kopie wird gelöscht und öffnet auch danach nicht mehr.
            ServerDataSource.TestNow.Value = DateTimeOffset.UtcNow.AddDays(4);
            await Assert.ThrowsAsync<OfflineCopyExpiredException>(() => ServerDataSource.OpenAsync(annaProfile, "Start-Anna-1"));
            ServerDataSource.TestNow.Value = null;
            await Assert.ThrowsAnyAsync<DataSourceException>(() => ServerDataSource.OpenAsync(annaProfile, "Start-Anna-1"));
        }
        finally
        {
            ServerDataSource.TestNow.Value = null;
        }

        // Mit Verbindung geht es ganz normal weiter.
        proxy.Resume();
        await using var back = await ServerDataSource.OpenAsync(annaProfile, "Start-Anna-1");
        Assert.Single(await back.GetFoldersAsync());
    }

    public static async Task Password_Manager_Sync_Needs_Team_Policy(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var anna = server.Login("anna");
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
        await using var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1");

        // Standard: Team-Passwörter gehen nicht in private Tresore.
        Assert.False(annaDs.AllowsPasswordManager);
        await Assert.ThrowsAsync<DataSourceException>(() => annaDs.SetAllowPasswordManagerAsync(true));

        await adminDs.SetAllowPasswordManagerAsync(true);
        Assert.True(adminDs.AllowsPasswordManager);
        await annaDs.SyncNowAsync();
        Assert.True(annaDs.AllowsPasswordManager);
        var audit = await adminDs.GetAuditAsync(new AuditQuery(Tables: ["policy"]));
        Assert.Contains(audit.Records, i => i.Item == "allow_password_manager=1");

        await adminDs.SetAllowPasswordManagerAsync(false);
        await annaDs.SyncNowAsync();
        Assert.False(annaDs.AllowsPasswordManager);
    }

    public static async Task Offline_Expiry_Keeps_Unsent_Changes(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var proxy = TcpProxy.Start(server.Host, server.Port);
        var anna = server.Login("anna");
        await using (var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
            await adminDs.SetMaxOfflineDaysAsync(3);
        }
        var annaProfile = server.As(anna) with { Port = proxy.Port };
        await using (var annaDs = await ServerDataSource.OpenAsync(annaProfile, "Start-Anna-1")) { }

        proxy.Stop();
        try
        {
            // Unterwegs gearbeitet, dann zu lange ohne Verbindung.
            ServerDataSource.TestNow.Value = DateTimeOffset.UtcNow.AddDays(2);
            await using (var off = await ServerDataSource.OpenAsync(annaProfile, "Start-Anna-1"))
                await off.SaveFolderAsync(new Folder { Name = "Unterwegs angelegt" });
            ServerDataSource.TestNow.Value = DateTimeOffset.UtcNow.AddDays(4);
            var ex = await Assert.ThrowsAsync<OfflineCopyExpiredException>(() => ServerDataSource.OpenAsync(annaProfile, "Start-Anna-1"));
            Assert.True(ex.KeptUnsentChanges);
            // Weiter gesperrt, aber nicht gelöscht.
            await Assert.ThrowsAsync<OfflineCopyExpiredException>(() => ServerDataSource.OpenAsync(annaProfile, "Start-Anna-1"));
        }
        finally
        {
            ServerDataSource.TestNow.Value = null;
        }

        // Mit Verbindung wird das Vorgemerkte übertragen.
        proxy.Resume();
        await using (var back = await ServerDataSource.OpenAsync(annaProfile, "Start-Anna-1"))
            Assert.Contains(await back.GetFoldersAsync(), f => f.Name == "Unterwegs angelegt");
        await using var check = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.Contains(await check.GetFoldersAsync(), f => f.Name == "Unterwegs angelegt");
    }

    public static async Task Backups_Need_Admin_And_Connection_And_Alert_Other_Admins(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var second = server.Login("zweitadmin");
        var anna = server.Login("anna");
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        await adminDs.CreateUserAsync(second, null, ServerRole.Admin, "Start-Zweit-1");
        await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
        await using var secondDs = await ServerDataSource.OpenAsync(server.As(second), "Start-Zweit-1");
        var alerts = new List<BackupAlert>();
        secondDs.BackupAlerts += a => { lock (alerts) alerts.AddRange(a); };

        Assert.True(adminDs.CanBackup);
        await adminDs.LogBackupAsync("backup");
        await secondDs.SyncNowAsync();
        lock (alerts) Assert.Equal(admin, Assert.Single(alerts).Login);
        // Nur einmal melden.
        await secondDs.SyncNowAsync();
        lock (alerts) Assert.Single(alerts);
        // Die eigene Sicherung meldet IT-Desk nicht zurück.
        await secondDs.LogBackupAsync("restore");
        await secondDs.SyncNowAsync();
        lock (alerts) Assert.Single(alerts);

        // Normale Benutzer dürfen keine Sicherung ziehen – auch nicht am Client vorbei direkt am Server.
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
        {
            Assert.False(annaDs.CanBackup);
            await Assert.ThrowsAsync<DataSourceException>(() => annaDs.LogBackupAsync("backup"));
        }
        // Offline: keine Sicherung (sie würde nicht protokolliert).
        await adminDs.SetWorkOfflineAsync(true);
        Assert.False(adminDs.CanBackup);
        await Assert.ThrowsAsync<DataSourceException>(() => adminDs.LogBackupAsync("backup"));
        await adminDs.SetWorkOfflineAsync(false);

        var audit = await secondDs.GetAuditAsync(new AuditQuery(Tables: ["backups"]));
        Assert.Equal(2, audit.Records.Count);

        // Ausgang protokollieren: Ein Eintrag vorher allein sagt nicht, ob die Sicherung geklappt hat.
        await adminDs.LogBackupResultAsync("backup", ok: true);
        await adminDs.LogBackupResultAsync("restore", ok: false);
        var results = await secondDs.GetAuditAsync(new AuditQuery(Tables: [ServerDataSource.BackupResultsTable]));
        Assert.Equal(["restore-failed", "backup-ok"], results.Records.Select(r => r.Item).ToArray());
        // Ergebnisse lösen keinen zweiten Hinweis bei den anderen Administratoren aus (auch nicht bei älteren Clients).
        await secondDs.SyncNowAsync();
        lock (alerts) Assert.Single(alerts);
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
            await Assert.ThrowsAsync<DataSourceException>(() => annaDs.LogBackupResultAsync("backup", ok: true));
    }

    public static async Task Backup_Service_Problems_Reach_All_Users(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var anna = server.Login("anna");
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
        await using var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1");
        var annaSeen = new List<BackupServiceAlert>();
        var adminSeen = new List<BackupServiceAlert>();
        annaDs.BackupServiceAlert += a => { lock (annaSeen) annaSeen.Add(a); };
        adminDs.BackupServiceAlert += a => { lock (adminSeen) adminSeen.Add(a); };
        var now = DateTimeOffset.UtcNow;

        async Task ReportAsync(string job, BackupProblem problem, int failedTargets, DateTimeOffset? nextDue)
        {
            await using var conn = await server.OpenSuperAsync();
            await BackupStatusReport.WriteAsync(conn, job, problem, failedTargets, DateTimeOffset.UtcNow, nextDue);
        }

        // Erfolg mit nächstem Lauf in der Zukunft: kein Hinweis.
        await ReportAsync("nachts01", BackupProblem.None, 0, now.AddHours(20));
        await annaDs.SyncNowAsync();
        lock (annaSeen) Assert.Empty(annaSeen);

        // Fehlschlag, gleich danach läuft ein anderer Auftrag erfolgreich. Der Erfolg darf den Fehlschlag nicht verdecken:
        // Alle bekommen den Hinweis – genau einmal.
        await ReportAsync("nachts01", BackupProblem.Targets, 1, now.AddHours(1));
        await ReportAsync("mittags2", BackupProblem.None, 0, now.AddHours(20));
        await annaDs.SyncNowAsync();
        await annaDs.SyncNowAsync();
        await adminDs.SyncNowAsync();
        lock (annaSeen)
        {
            var alert = Assert.Single(annaSeen);
            Assert.Equal(BackupProblem.Targets, alert.Problem);
            Assert.Equal(1, alert.FailedTargets);
        }
        lock (adminSeen) Assert.False(Assert.Single(adminSeen).Overdue);

        // Derselbe Auftrag scheitert erneut, diesmal an der Datenbank: neuer Hinweis.
        await ReportAsync("nachts01", BackupProblem.Dump, 0, now.AddHours(1));
        await annaDs.SyncNowAsync();
        lock (annaSeen)
        {
            Assert.Equal(2, annaSeen.Count);
            Assert.Equal(BackupProblem.Dump, annaSeen[1].Problem);
        }
        await ReportAsync("mittags2", BackupProblem.None, 0, now.AddHours(20));
        await annaDs.SyncNowAsync();
        lock (annaSeen) Assert.Equal(2, annaSeen.Count); // schon gemeldet

        // Letzter Erfolg, aber der nächste Lauf ist längst überfällig (Dienst läuft nicht mehr): ebenfalls ein Hinweis.
        await ReportAsync("nachts01", BackupProblem.None, 0, now.AddHours(-8));
        await annaDs.SyncNowAsync();
        await annaDs.SyncNowAsync();
        lock (annaSeen)
        {
            Assert.Equal(3, annaSeen.Count);
            Assert.True(annaSeen[2].Overdue);
        }

        // Wieder pünktlich: kein weiterer Hinweis.
        await ReportAsync("nachts01", BackupProblem.None, 0, now.AddHours(20));
        await annaDs.SyncNowAsync();
        lock (annaSeen) Assert.Equal(3, annaSeen.Count);

        // Nur IDs, keine Freitexte: Hostnamen oder Pfade gehören nicht unverschlüsselt in die Datenbank.
        await Assert.ThrowsAsync<ArgumentException>(() => ReportAsync("SFTP user@host:/pfad", BackupProblem.None, 0, null));
    }

    public static async Task Offline_Conflict_Keeps_Copy(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var proxy = TcpProxy.Start(server.Host, server.Port);
        await using var a = await ServerDataSource.OpenAsync(server.As(admin) with { Port = proxy.Port }, AdminPw);
        await using var b = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        var notices = new List<string>();
        a.Notice += n => { lock (notices) notices.Add(n); };

        var entry = new Entry { Name = "Firewall", Type = ConnectionType.Ssh, Host = "fw" };
        await a.SaveEntryAsync(entry, PasswordChange.Set("fw-pw"));
        var folder = new Folder { Name = "Alt" };
        await a.SaveFolderAsync(folder);
        await b.SyncNowAsync();

        // A verliert die Verbindung und ändert offline; B ändert gleichzeitig online.
        proxy.Stop();
        var mine = Assert.Single(await a.GetEntriesAsync());
        mine.Notes = "von A";
        await a.SaveEntryAsync(mine, PasswordChange.Keep);
        Assert.Equal(DataSourceState.Offline, a.State);
        var myFolder = Assert.Single(await a.GetFoldersAsync());
        myFolder.Name = "Von A umbenannt";
        await a.SaveFolderAsync(myFolder);

        var theirs = Assert.Single(await b.GetEntriesAsync());
        theirs.Notes = "von B";
        await b.SaveEntryAsync(theirs, PasswordChange.Keep);
        var theirFolder = Assert.Single(await b.GetFoldersAsync());
        theirFolder.Name = "Von B umbenannt";
        await b.SaveFolderAsync(theirFolder);

        proxy.Resume();
        await a.SyncNowAsync();
        Assert.Equal(0, a.PendingChanges);

        // Sitzung: Server-Fassung bleibt, die eigene liegt als Kopie daneben (mit Passwort). Ordner: Server gewinnt.
        var entries = await a.GetEntriesAsync();
        Assert.Equal(2, entries.Count);
        Assert.Equal("von B", entries.Single(e => e.Id == entry.Id).Notes);
        var copy = entries.Single(e => e.Id != entry.Id);
        Assert.Contains("Konflikt", copy.Name);
        Assert.Equal("von A", copy.Notes);
        Assert.Equal("fw-pw", await a.GetPasswordAsync(copy.Id));
        Assert.Equal("Von B umbenannt", Assert.Single(await a.GetFoldersAsync()).Name);
        lock (notices) Assert.Equal(2, notices.Count);

        await b.SyncNowAsync();
        Assert.Equal(2, (await b.GetEntriesAsync()).Count);
    }

    public static async Task Folder_Acl_Restricts_Inherits_And_Is_Enforced_By_Server(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);

        // Kunden ─┬─ Kunde A ── Intern  (Sitzung „A-Server“)
        //         └─ Kunde B            (Sitzung „B-Server“)
        var kunden = new Folder { Name = "Kunden" };
        var a = new Folder { Name = "Kunde A", ParentId = kunden.Id };
        var aSub = new Folder { Name = "Intern", ParentId = a.Id };
        var b = new Folder { Name = "Kunde B", ParentId = kunden.Id };
        foreach (var f in (Folder[])[kunden, a, aSub, b]) await adminDs.SaveFolderAsync(f);
        var aEntry = new Entry { Name = "A-Server", FolderId = aSub.Id, Type = ConnectionType.Ssh, Host = "a" };
        var bEntry = new Entry { Name = "B-Server", FolderId = b.Id, Type = ConnectionType.Ssh, Host = "b" };
        await adminDs.SaveEntryAsync(aEntry, PasswordChange.Set("a-pw"));
        await adminDs.SaveEntryAsync(bEntry, PasswordChange.Set("b-pw"));

        var anna = server.Login("anna");
        var bert = server.Login("bert");
        await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
        await adminDs.CreateUserAsync(bert, null, ServerRole.User, "Start-Bert-1");
        await using var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1");
        await using var bertDs = await ServerDataSource.OpenAsync(server.As(bert), "Start-Bert-1");
        Assert.Equal(4, (await bertDs.GetFoldersAsync()).Count); // ohne Berechtigung: Rolle gilt, alles sichtbar
        Assert.Equal(4L, await server.CountFoldersAsync(bert, "Start-Bert-1", server.ClientSchema));

        // „Kunde A nur für Anna“, „Kunde B“: Anna nur lesen, Bert bearbeiten.
        await adminDs.SetFolderAclAsync(a.Id, [new FolderAclMember(anna, CanEdit: true)]);
        await adminDs.SetFolderAclAsync(b.Id, [new FolderAclMember(anna, CanEdit: false), new FolderAclMember(bert, CanEdit: true)]);
        var acls = await adminDs.GetFolderAclsAsync();
        Assert.Equal(2, acls.Count);
        Assert.Equal(2, acls.Single(x => x.FolderId == b.Id).Members.Count);

        // Bert: Kunde A samt Unterordner und Sitzung verschwinden (auch aus der lokalen Kopie), Server liefert sie nicht.
        await bertDs.SyncNowAsync();
        Assert.Equal(["Kunde B", "Kunden"], (await bertDs.GetFoldersAsync()).Select(f => f.Name).Order());
        Assert.Equal("B-Server", Assert.Single(await bertDs.GetEntriesAsync()).Name);
        Assert.Null(await bertDs.GetPasswordAsync(aEntry.Id));
        Assert.Equal(2L, await server.CountFoldersAsync(bert, "Start-Bert-1", server.ClientSchema));
        Assert.True(bertDs.CanEditIn(b.Id));

        // Anna: sieht alles, darf in Kunde B aber nur lesen – der Client meldet es, der Server lehnt es auch ab.
        await annaDs.SyncNowAsync();
        Assert.Equal(4, (await annaDs.GetFoldersAsync()).Count);
        Assert.False(annaDs.CanEditIn(b.Id));
        Assert.True(annaDs.CanEditIn(a.Id));
        var annaB = (await annaDs.GetEntriesAsync()).Single(e => e.Id == bEntry.Id);
        annaB.Notes = "von Anna";
        await Assert.ThrowsAsync<DataSourceException>(() => annaDs.SaveEntryAsync(annaB, PasswordChange.Keep));
        await Assert.ThrowsAsync<DataSourceException>(() => annaDs.SaveFolderAsync(new Folder { Name = "x", ParentId = b.Id }));

        // Vererbung auch für Neues: Annas neuer Ordner in Kunde A bleibt für Bert unsichtbar.
        var annaNew = new Folder { Name = "Neu von Anna", ParentId = a.Id };
        await annaDs.SaveFolderAsync(annaNew);
        await bertDs.SyncNowAsync();
        Assert.DoesNotContain(await bertDs.GetFoldersAsync(), f => f.Id == annaNew.Id);

        // Bert darf „Kunden“ nicht löschen: darin liegt Kunde A, den er nicht sieht (er bliebe sonst verwaist zurück).
        await Assert.ThrowsAsync<DataSourceException>(() => bertDs.DeleteFolderAsync(kunden.Id));
        await adminDs.SyncNowAsync();
        Assert.Contains(await adminDs.GetFoldersAsync(), f => f.Id == kunden.Id);
        Assert.Contains(await adminDs.GetFoldersAsync(), f => f.Id == a.Id);

        // Verschieben in einen eingeschränkten Ordner nimmt die Sitzung bei Bert aus der lokalen Kopie.
        await adminDs.SyncNowAsync();
        var moved = (await adminDs.GetEntriesAsync()).Single(e => e.Id == bEntry.Id);
        moved.FolderId = a.Id;
        await adminDs.SaveEntryAsync(moved, PasswordChange.Keep);
        await bertDs.SyncNowAsync();
        Assert.Empty(await bertDs.GetEntriesAsync());

        // Einschränkung aufheben → Bert sieht Kunde A wieder.
        await adminDs.SetFolderAclAsync(a.Id, null);
        await bertDs.SyncNowAsync();
        Assert.Equal(5, (await bertDs.GetFoldersAsync()).Count);
        Assert.Equal("a-pw", await bertDs.GetPasswordAsync(aEntry.Id));

        // Leere Mitgliederliste = nur Administratoren; Rollenwechsel zum Admin zeigt wieder alles.
        await adminDs.SetFolderAclAsync(a.Id, []);
        await bertDs.SyncNowAsync();
        Assert.Equal(2, (await bertDs.GetFoldersAsync()).Count);
        await adminDs.SetUserRoleAsync(bert, ServerRole.Admin);
        await bertDs.SyncNowAsync();
        Assert.Equal(5, (await bertDs.GetFoldersAsync()).Count);

        // Benutzer entfernen nimmt ihn aus den Berechtigungen; der Ordner bleibt eingeschränkt (nicht plötzlich offen).
        await adminDs.RemoveUserAsync(anna);
        var remaining = (await adminDs.GetFolderAclsAsync()).Single(x => x.FolderId == b.Id);
        Assert.Equal(bert, Assert.Single(remaining.Members).Login);

        // Nicht-Administratoren dürfen Berechtigungen nicht ändern – auch nicht direkt am Client vorbei.
        await adminDs.SetUserRoleAsync(bert, ServerRole.User);
        await bertDs.SyncNowAsync();
        await Assert.ThrowsAsync<DataSourceException>(() => bertDs.SetFolderAclAsync(b.Id, null));
    }

    public static async Task Folder_Acl_Groups_Grant_Access_And_Are_Enforced_By_Server(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);

        var kunde = new Folder { Name = "Kunde A" };
        var offen = new Folder { Name = "Allgemein" };
        foreach (var f in (Folder[])[kunde, offen]) await adminDs.SaveFolderAsync(f);
        var entry = new Entry { Name = "A-Server", FolderId = kunde.Id, Type = ConnectionType.Ssh, Host = "a" };
        await adminDs.SaveEntryAsync(entry, PasswordChange.Set("a-pw"));

        var anna = server.Login("anna");
        var bert = server.Login("bert");
        var carl = server.Login("carl");
        await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
        await adminDs.CreateUserAsync(bert, null, ServerRole.User, "Start-Bert-1");
        await adminDs.CreateUserAsync(carl, null, ServerRole.User, "Start-Carl-1");
        await using var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1");
        await using var bertDs = await ServerDataSource.OpenAsync(server.As(bert), "Start-Bert-1");
        await using var carlDs = await ServerDataSource.OpenAsync(server.As(carl), "Start-Carl-1");

        // Gruppe „Techniker“ (Anna, Bert) bekommt Kunde A nur lesend; Carl ist nicht drin.
        var techniker = Guid.NewGuid();
        await adminDs.SaveGroupAsync(techniker, "Techniker", [anna, bert]);
        await adminDs.SetFolderAclAsync(kunde.Id, [], [new FolderAclGroup(techniker, CanEdit: false)]);

        var group = Assert.Single(await adminDs.GetGroupsAsync());
        Assert.Equal("Techniker", group.Name);
        Assert.Equal([anna, bert], group.Members.Order());
        var acl = Assert.Single(await adminDs.GetFolderAclsAsync());
        Assert.Empty(acl.Members);
        Assert.Equal(new FolderAclGroup(techniker, false), Assert.Single(acl.Groups));

        await annaDs.SyncNowAsync();
        await bertDs.SyncNowAsync();
        await carlDs.SyncNowAsync();
        Assert.Equal(2, (await annaDs.GetFoldersAsync()).Count);
        Assert.Equal("a-pw", await bertDs.GetPasswordAsync(entry.Id));
        Assert.Equal(["Allgemein"], (await carlDs.GetFoldersAsync()).Select(f => f.Name));
        Assert.Empty(await carlDs.GetEntriesAsync());
        Assert.Equal(1L, await server.CountFoldersAsync(carl, "Start-Carl-1", server.ClientSchema));
        Assert.Equal(2L, await server.CountFoldersAsync(anna, "Start-Anna-1", server.ClientSchema));

        // Über die Gruppe nur lesen – der Server lehnt Änderungen ab.
        Assert.False(annaDs.CanEditIn(kunde.Id));
        var annaEntry = (await annaDs.GetEntriesAsync()).Single();
        annaEntry.Notes = "von Anna";
        await Assert.ThrowsAsync<DataSourceException>(() => annaDs.SaveEntryAsync(annaEntry, PasswordChange.Keep));

        // Direkt eingetragen mit „darf ändern“: Es gilt das stärkere Recht.
        await adminDs.SetFolderAclAsync(kunde.Id, [new FolderAclMember(anna, CanEdit: true)], [new FolderAclGroup(techniker, CanEdit: false)]);
        await annaDs.SyncNowAsync();
        Assert.True(annaDs.CanEditIn(kunde.Id));
        annaEntry = (await annaDs.GetEntriesAsync()).Single();
        annaEntry.Notes = "von Anna";
        await annaDs.SaveEntryAsync(annaEntry, PasswordChange.Keep);

        // Bert verlässt die Gruppe → Kunde A verschwindet bei ihm, auch aus der lokalen Kopie.
        await adminDs.SaveGroupAsync(techniker, "Techniker Innendienst", [anna]);
        await bertDs.SyncNowAsync();
        Assert.Equal(["Allgemein"], (await bertDs.GetFoldersAsync()).Select(f => f.Name));
        Assert.Null(await bertDs.GetPasswordAsync(entry.Id));

        // Team-Schlüssel wechseln: Der (verschlüsselte) Gruppenname bleibt lesbar.
        await adminDs.RotateKeyAsync();
        Assert.Equal("Techniker Innendienst", Assert.Single(await adminDs.GetGroupsAsync()).Name);

        // Protokoll nennt die Gruppe beim Namen.
        var log = await adminDs.GetAuditAsync(new AuditQuery(Tables: ["groups", "group_members", "acl_groups"]));
        Assert.True(log.Total >= 4);
        Assert.Contains(log.Records, r => r.Table == "acl_groups" && adminDs.DescribeAuditItem(r).Contains("Techniker Innendienst"));
        Assert.Contains(log.Records, r => r.Table == "group_members" && r.Operation == "DELETE" && adminDs.DescribeAuditItem(r).EndsWith(bert));

        // Gruppe löschen: Freigabe weg, Ordner bleibt eingeschränkt (direkt eingetragene Anna sieht ihn weiter).
        await adminDs.DeleteGroupAsync(techniker);
        acl = Assert.Single(await adminDs.GetFolderAclsAsync());
        Assert.Empty(acl.Groups);
        Assert.Equal(anna, Assert.Single(acl.Members).Login);
        await carlDs.SyncNowAsync();
        Assert.Single(await carlDs.GetFoldersAsync());

        // Nur Administratoren verwalten Gruppen.
        await Assert.ThrowsAsync<DataSourceException>(() => carlDs.GetGroupsAsync());
        await Assert.ThrowsAsync<DataSourceException>(() => carlDs.SaveGroupAsync(Guid.NewGuid(), "Hack", [carl]));
        await Assert.ThrowsAsync<ArgumentException>(() => adminDs.SetFolderAclAsync(kunde.Id, null, [new FolderAclGroup(Guid.NewGuid(), true)]));
    }

    public static async Task Audit_Log_Filter_And_Paging(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        var folder = new Folder { Name = "Protokoll-Ordner" };
        await adminDs.SaveFolderAsync(folder);
        var entry = new Entry { Name = "Protokoll-Server", FolderId = folder.Id, Type = ConnectionType.Ssh, Host = "p" };
        await adminDs.SaveEntryAsync(entry, PasswordChange.Keep);
        entry.Notes = "geändert";
        await adminDs.SaveEntryAsync(entry, PasswordChange.Keep);
        var anna = server.Login("anna");
        await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
        await adminDs.SetFolderAclAsync(folder.Id, [new FolderAclMember(anna, true)]);
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
        {
            await annaDs.SaveEntryAsync(new Entry { Name = "Von Anna", FolderId = folder.Id, Type = ConnectionType.Ssh, Host = "x" }, PasswordChange.Keep);
            await Assert.ThrowsAsync<DataSourceException>(() => annaDs.GetAuditAsync(new AuditQuery()));
        }
        await adminDs.SyncNowAsync();

        var all = await adminDs.GetAuditAsync(new AuditQuery());
        Assert.True(all.Total >= 7);
        Assert.Equal(all.Total, all.Records.Count);
        Assert.True(all.Records.Zip(all.Records.Skip(1)).All(p => p.First.Id > p.Second.Id)); // neueste zuerst

        // Annas erste Anmeldung legt zusätzlich ihren Signaturschlüssel ab (users); hier zählen nur ihre Einträge.
        var byAnna = await adminDs.GetAuditAsync(new AuditQuery(Login: anna, Tables: ["entries"]));
        Assert.Equal(1, byAnna.Total);
        Assert.Equal("Von Anna", adminDs.DescribeAuditItem(Assert.Single(byAnna.Records)));
        Assert.Contains(await adminDs.GetAuditLoginsAsync(), l => l == anna);

        var entries = await adminDs.GetAuditAsync(new AuditQuery(Tables: ["entries"], Item: entry.Id.ToString()));
        Assert.Equal(["UPDATE", "INSERT"], entries.Records.Select(r => r.Operation));
        Assert.Equal("Protokoll-Server", adminDs.DescribeAuditItem(entries.Records[0]));

        var acl = await adminDs.GetAuditAsync(new AuditQuery(Tables: ["acl_folders", "acl_members"]));
        Assert.Equal(2, acl.Total);
        Assert.Contains(acl.Records, r => adminDs.DescribeAuditItem(r) == $"Protokoll-Ordner – {anna}");

        var page1 = await adminDs.GetAuditAsync(new AuditQuery(Limit: 2));
        var page2 = await adminDs.GetAuditAsync(new AuditQuery(Offset: 2, Limit: 2));
        Assert.Equal(all.Total, page1.Total);
        Assert.Equal(all.Records.Skip(2).Take(2).Select(r => r.Id), page2.Records.Select(r => r.Id));
        Assert.Equal(2, page1.Records.Count);

        var future = await adminDs.GetAuditAsync(new AuditQuery(From: DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal(0, future.Total);
        var past = await adminDs.GetAuditAsync(new AuditQuery(To: DateTimeOffset.UtcNow.AddHours(1), From: DateTimeOffset.UtcNow.AddHours(-1)));
        Assert.Equal(all.Total, past.Total);
    }

    public static async Task Connections_Are_Logged_Per_User_In_The_Chain(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        var entry = new Entry { Name = "Kunden-Server", Type = ConnectionType.Rdp, Host = "k" };
        await adminDs.SaveEntryAsync(entry, PasswordChange.Keep);
        var other = new Entry { Name = "Anderer", Type = ConnectionType.Rdp, Host = "a" };
        await adminDs.SaveEntryAsync(other, PasswordChange.Keep);
        var anna = server.Login("anna");
        await adminDs.CreateUserAsync(anna, null, ServerRole.ReadOnly, "Start-Anna-1");
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
        {
            Assert.True(await annaDs.LogConnectionAsync(entry.Id)); // auch mit Leserechten
            Assert.True(await annaDs.LogConnectionAsync(Guid.NewGuid())); // unbekannte Sitzung: kein Eintrag
        }
        Assert.True(await adminDs.LogConnectionAsync(entry.Id));
        Assert.True(await adminDs.LogConnectionAsync(other.Id));

        var log = await adminDs.GetAuditAsync(new AuditQuery(Tables: [ServerDataSource.ConnectionsTable], Item: entry.Id.ToString()));
        Assert.Equal([admin, anna], log.Records.Select(r => r.Login));
        Assert.All(log.Records, r => Assert.Equal("CONNECT", r.Operation));
        Assert.Equal("Kunden-Server", adminDs.DescribeAuditItem(log.Records[0]));
        Assert.Equal(3, (await adminDs.GetAuditAsync(new AuditQuery(Tables: [ServerDataSource.ConnectionsTable]))).Total);
        Assert.Equal(AuditChainStatus.Intact, (await adminDs.VerifyAuditAsync(null)).Status);
    }

    public static async Task Backup_Restores_Into_Empty_Server(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var path = Path.Combine(Path.GetTempPath(), $"itdesk-srvbak-{Guid.NewGuid():N}.itdesk");
        try
        {
            var folder = new Folder { Name = "Kunde" };
            var entry = new Entry { Name = "DC01", Type = ConnectionType.Rdp, Host = "dc01", FolderId = folder.Id };
            await using (var file = await ITDesk.Data.Sqlite.ItDeskFile.CreateAsync(path, "Sicherung-Passwort-1"))
            {
                await file.SaveFolderAsync(folder);
                await file.SaveEntryAsync(entry, PasswordChange.Set("dc-pw"));
                await file.SaveAttachmentAsync(new Attachment { EntryId = entry.Id, Name = "Notiz.txt" }, "x"u8.ToArray());
            }
            await using (var file = await ITDesk.Data.Sqlite.ItDeskFile.OpenAsync(path, "Sicherung-Passwort-1"))
            await using (var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
            {
                var result = await DataSourceBackup.CopyAsync(file, adminDs);
                Assert.Equal(1, result.Entries);
                Assert.Equal(1, result.Attachments);
                // Noch einmal ohne Fortsetzen: nicht leer.
                await Assert.ThrowsAsync<InvalidOperationException>(() => DataSourceBackup.CopyAsync(file, adminDs));
                // Fortsetzen (z. B. nach abgebrochener Verbindung): legt nichts doppelt an und ändert nichts Vorhandenes.
                var present = Assert.Single(await adminDs.GetEntriesAsync());
                present.Notes = "inzwischen ergänzt";
                await adminDs.SaveEntryAsync(present, PasswordChange.Keep);
                var resumed = await DataSourceBackup.ResumeAsync(file, adminDs);
                Assert.True(resumed.Resumed >= 3);
                Assert.Equal("inzwischen ergänzt", Assert.Single(await adminDs.GetEntriesAsync()).Notes);
            }
            await using (var file = await ITDesk.Data.Sqlite.ItDeskFile.OpenAsync(path, "Sicherung-Passwort-1"))
            await using (var again = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
            {
                Assert.Equal(folder.Id, Assert.Single(await again.GetEntriesAsync()).FolderId);
                Assert.Equal("dc-pw", await again.GetPasswordAsync(entry.Id));
                Assert.Single(await again.GetAttachmentsAsync(entry.Id));

                // Inzwischen Gelöschtes holt das Fortsetzen nicht zurück.
                await again.DeleteEntryAsync(entry.Id);
                var afterDelete = await DataSourceBackup.ResumeAsync(file, again);
                Assert.True(afterDelete.Skipped >= 1);
                Assert.Empty(await again.GetEntriesAsync());
                // Eigene Daten im Ziel: Dann bleibt es beim Nein, auch beim Fortsetzen.
                await again.SaveFolderAsync(new Folder { Name = "Eigener Ordner" });
                await Assert.ThrowsAsync<InvalidOperationException>(() => DataSourceBackup.ResumeAsync(file, again));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Zurückgehaltener Abgleich: Viele Änderungen landen erst in der lokalen Kopie und gehen dann in einem Vorgang an den
    /// Server. Ohne Abschluss wird nichts verworfen – die Änderungen bleiben vorgemerkt und gehen mit dem nächsten Abgleich raus.
    /// </summary>
    public static async Task Deferred_Sync_Sends_Everything_At_Once(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        // Über eine eigene Verbindung zählen (SQL Server: mit Client-Kennung, sonst blendet die Zeilensicherheit alles aus).
        Task<long> OnServerAsync() => server.CountFoldersAsync(admin, AdminPw, server.ClientSchema);

        IDeferredSync deferrable = ds;
        await using (var deferral = deferrable.DeferSync())
        {
            for (var i = 0; i < 50; i++) await ds.SaveFolderAsync(new Folder { Name = $"Gebündelt {i}" });
            Assert.Equal(50, (await ds.GetFoldersAsync()).Count); // lokal sofort sichtbar
            Assert.Equal(0, await OnServerAsync());                // aber noch nicht übertragen
            await deferral.CompleteAsync();
            Assert.Equal(0, ds.PendingChanges);
            Assert.Equal(50, await OnServerAsync());
        }

        // Ohne Abschluss: nichts verworfen, der nächste Abgleich überträgt es.
        await using (deferrable.DeferSync())
            await ds.SaveFolderAsync(new Folder { Name = "Ohne Abschluss" });
        await ds.SyncNowAsync();
        Assert.Equal(51, await OnServerAsync());

        // Danach wird wieder sofort übertragen.
        await ds.SaveFolderAsync(new Folder { Name = "Einzeln" });
        Assert.Equal(52, await OnServerAsync());

        // Reißt die Verbindung beim Abschluss ab, darf das nicht als Erfolg durchgehen (sonst meldet etwa das
        // Einspielen „fertig“, obwohl nichts angekommen ist). Vorgemerkt bleibt es trotzdem.
        await using var proxy = TcpProxy.Start(server.Host, server.Port);
        await using var viaProxy = await ServerDataSource.OpenAsync(server.As(admin) with { Port = proxy.Port }, AdminPw);
        await using (var deferral = ((IDeferredSync)viaProxy).DeferSync())
        {
            for (var i = 0; i < 5; i++) await viaProxy.SaveFolderAsync(new Folder { Name = $"Abgerissen {i}" });
            proxy.Stop();
            await Assert.ThrowsAsync<SyncIncompleteException>(() => deferral.CompleteAsync());
        }
        Assert.Equal(5, viaProxy.PendingChanges);
        proxy.Resume();
        await viaProxy.SyncNowAsync();
        Assert.Equal(57, await OnServerAsync());
    }

    /// <summary>
    /// Last auf dem Server: 10.000 Sitzungen per Wiederherstellung einspielen (gebündelt übertragen), danach ein Gerät ohne
    /// lokale Kopie, das alles lädt. Grenzen etwa das Zehnfache der Messung (docs/MESSUNGEN.md).
    /// </summary>
    public static async Task Ten_Thousand_Entries_Restore_And_Load(Func<ITestServer> create)
    {
        const int count = 10_000;
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var path = Path.Combine(Path.GetTempPath(), $"itdesk-srvload-{Guid.NewGuid():N}.itdesk");
        try
        {
            await using (var file = await ITDesk.Data.Sqlite.ItDeskFile.CreateAsync(path, "Last-Sicherung-1"))
                await LoadTests.FillAsync(file, count, 200);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            await using (var file = await ITDesk.Data.Sqlite.ItDeskFile.OpenAsync(path, "Last-Sicherung-1"))
            await using (var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
            {
                Assert.Equal(count, (await DataSourceBackup.CopyAsync(file, adminDs)).Entries);
                Assert.Equal(0, adminDs.PendingChanges);
            }
            Console.WriteLine($"MESSUNG {server.GetType().Name}: Einspielen {sw.Elapsed.TotalSeconds:0.0} s");
            Assert.True(sw.Elapsed < TimeSpan.FromMinutes(3), $"Einspielen von {count} Sitzungen dauerte {sw.Elapsed.TotalSeconds:0} s.");

            // Neues Gerät: ohne lokale Kopie, alles kommt vom Server.
            ServerTestEnvironment.CleanCache(server, [admin]);
            sw.Restart();
            await using (var fresh = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
            {
                var entries = await fresh.GetEntriesAsync();
                Assert.Equal(count, entries.Count);
                Assert.Equal("pw-9999", await fresh.GetPasswordAsync(entries.Single(e => e.Name == "Server 09999").Id));
            }
            Console.WriteLine($"MESSUNG {server.GetType().Name}: Laden {sw.Elapsed.TotalSeconds:0.0} s");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"Laden von {count} Sitzungen dauerte {sw.Elapsed.TotalSeconds:0.0} s.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    public static async Task Audit_Chain_Detects_Tampering(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        var folder = new Folder { Name = "Kette – Ordner ä€😀" };
        await adminDs.SaveFolderAsync(folder);
        var entry = new Entry { Name = "Kette", FolderId = folder.Id, Type = ConnectionType.Ssh, Host = "k" };
        await adminDs.SaveEntryAsync(entry, PasswordChange.Keep);
        entry.Notes = "2";
        await adminDs.SaveEntryAsync(entry, PasswordChange.Keep);
        var anna = server.Login("anna");
        await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
        await adminDs.SetFolderAclAsync(folder.Id, [new FolderAclMember(anna, true)]);

        var ok = await adminDs.VerifyAuditAsync(null);
        Assert.Equal(AuditChainStatus.Intact, ok.Status);
        Assert.True(ok.Checked >= 6, ok.Message);
        var anchor = ok.Latest!;

        // Weitere Änderung: Kette wächst, der alte Anker bleibt gültig.
        entry.Notes = "3";
        await adminDs.SaveEntryAsync(entry, PasswordChange.Keep);
        var grown = await adminDs.VerifyAuditAsync(anchor);
        Assert.Equal(AuditChainStatus.Intact, grown.Status);
        Assert.Equal(ok.Checked + 1, grown.Checked);

        // Jemand mit Datenbankrechten ändert eine Zeile direkt.
        await server.ExecAsSuperAsync("UPDATE itdesk.audit SET login = 'mallory' WHERE seq = 3");
        var broken = await adminDs.VerifyAuditAsync(anchor);
        Assert.Equal(AuditChainStatus.Broken, broken.Status);
        Assert.Equal(3, broken.FirstBadSeq);
    }

    /// <summary>Manipulation direkt in der Datenbank (SQL Server: Row-Level-Security gilt auch für sa, daher kurz aus).</summary>
    private static Task TamperAsync(ITestServer server, string sql) => server.ExecAsSuperAsync(sql);

    /// <summary>Login-Passwort direkt auf dem Server setzen (wie bei einem Konto aus älteren Versionen bzw. einem böswilligen Betreiber).</summary>
    private static Task SetServerLoginPasswordAsync(ITestServer server, string login, string password) => server.ExecAsSuperAsync(server is SqlTestServer
        ? $"ALTER USER [{login}] WITH PASSWORD = '{password}'"
        : $"ALTER ROLE \"{login}\" PASSWORD '{password}'");

    public static async Task Legacy_Login_Only_With_Consent_And_Never_After_Migration(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var anna = server.Login("anna");
        await using (var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
            await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");

        // Konto aus einer älteren Version: Das Login nutzt noch das Passwort selbst.
        await SetServerLoginPasswordAsync(server, anna, "Start-Anna-1");

        // Ohne Zustimmung geht das Passwort nie an den Server.
        await Assert.ThrowsAsync<LegacyLoginException>(() => ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"));

        // Mit Zustimmung: einmal anmelden und das Login umstellen.
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1", allowLegacyLogin: true)) { }
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1")) { }

        // Ein Betreiber stellt das Login zurück, um das Passwort abzugreifen: Nach der Umstellung gibt es keinen Rückfall mehr,
        // auch nicht mit Zustimmung.
        await SetServerLoginPasswordAsync(server, anna, "Start-Anna-1");
        await Assert.ThrowsAsync<WrongPasswordException>(() => ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1", allowLegacyLogin: true));
    }

    public static async Task Removed_User_Delivered_By_Server_Blocks_Rotation(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var anna = server.Login("anna");
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1")) { }

        // Böswilliger Server: Beim Entfernen bleibt Annas Zeile stehen (Trigger verhindert das Löschen).
        await TamperAsync(server, server is SqlTestServer
            ? "EXEC('CREATE TRIGGER itdesk.trg_keep_users ON itdesk.users INSTEAD OF DELETE AS BEGIN SET NOCOUNT ON; END')"
            : "CREATE FUNCTION itdesk.keep_users() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NULL; END $$; " +
              "CREATE TRIGGER trg_keep_users BEFORE DELETE ON itdesk.users FOR EACH ROW EXECUTE FUNCTION itdesk.keep_users()");

        var refused = await Assert.ThrowsAsync<DataSourceException>(() => adminDs.RemoveUserAsync(anna));
        Assert.Contains(anna, refused.Message);
    }

    public static async Task Key_Chain_And_Key_Proofs_Stop_Substituted_Keys(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var anna = server.Login("anna");
        var bert = server.Login("bert");
        await using (var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            await adminDs.SaveFolderAsync(new Folder { Name = "Daten" });
            await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
            await adminDs.CreateUserAsync(bert, null, ServerRole.User, "Start-Bert-1");

            // Schlüsselwechsel verlängert die Kette; Anna (erste Anmeldung danach) und offene Sitzungen folgen ihr.
            await adminDs.RotateKeyAsync();
            await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
            {
                Assert.Single(await annaDs.GetFoldersAsync());
                await adminDs.RotateKeyAsync();
                await annaDs.SyncNowAsync();
                Assert.Single(await annaDs.GetFoldersAsync());
            }

            // Betreiber tauscht Annas öffentlichen Schlüssel gegen Berts: Beim nächsten Wechsel bekäme Bert sonst Annas Zugang.
            await TamperAsync(server, $"UPDATE itdesk.users SET public_key = (SELECT public_key FROM itdesk.users WHERE login = '{bert}') WHERE login = '{anna}'");
            var refused = await Assert.ThrowsAsync<DataSourceException>(() => adminDs.RotateKeyAsync());
            Assert.Contains(anna, refused.Message);

            // Abhilfe laut Meldung: Passwort zurücksetzen erzeugt einen neuen, bestätigten Schlüssel.
            await adminDs.ResetUserPasswordAsync(anna, "Reset-Anna-12");
            await adminDs.RotateKeyAsync();
        }

        // Betreiber entfernt die Kette: Wer sie kannte, verweigert – auch der Administrator legt dann keine neue an.
        await TamperAsync(server, "DELETE FROM itdesk.key_chain");
        await Assert.ThrowsAsync<TeamKeyChangedException>(() => ServerDataSource.OpenAsync(server.As(admin), AdminPw));
        await Assert.ThrowsAsync<TeamKeyChangedException>(() => ServerDataSource.OpenAsync(server.As(anna), "Reset-Anna-12"));

        // Nur auf ausdrücklichen Wunsch (Datenbank neu eingerichtet) wird der Schlüssel neu übernommen: Der Administrator
        // beginnt eine neue Kette, Anna kennt aber noch das alte Glied, bis auch sie bestätigt.
        ServerDataSource.ForgetTeamKey(server.As(admin));
        await using (var adminAgain = await ServerDataSource.OpenAsync(server.As(admin), AdminPw)) { }
        await Assert.ThrowsAsync<TeamKeyChangedException>(() => ServerDataSource.OpenAsync(server.As(anna), "Reset-Anna-12"));
        ServerDataSource.ForgetTeamKey(server.As(anna));
        await using var annaTrusting = await ServerDataSource.OpenAsync(server.As(anna), "Reset-Anna-12");
        Assert.Single(await annaTrusting.GetFoldersAsync());
    }

    // ───────────── Administrator-Signaturschlüssel ─────────────

    /// <summary>Binärwert als SQL-Literal für den jeweiligen Server.</summary>
    private static string Bin(ITestServer server, byte[] value) => server is SqlTestServer
        ? "0x" + Convert.ToHexString(value)
        : "'\\x" + Convert.ToHexString(value) + "'::bytea";

    public static async Task Setup_Creates_Admin_Log_And_Signed_Chain(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var anna = server.Login("anna");
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.True(adminDs.IsConfirmedAdmin);
        Assert.NotNull(adminDs.OwnFingerprint);
        await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");

        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
        {
            Assert.False(annaDs.IsConfirmedAdmin);
            Assert.NotNull(annaDs.OwnFingerprint); // bei der ersten Anmeldung selbst erzeugt
        }

        var users = await adminDs.GetUsersAsync();
        var adminRow = users.Single(u => u.Login == admin);
        Assert.True(adminRow.ConfirmedAdmin);
        Assert.Equal(adminDs.OwnFingerprint, adminRow.Fingerprint);
        Assert.False(users.Single(u => u.Login == anna).ConfirmedAdmin);

        // Zweite Anmeldung prüft gegen den gemerkten Stand.
        await using var again = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.True(again.IsConfirmedAdmin);
    }

    public static async Task Tampered_Admin_Log_Is_Rejected(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw)) { }

        // Betreiber hängt einen Administrator mit erfundener Signatur an.
        await TamperAsync(server, "INSERT INTO itdesk.admin_log(seq, action, login, signing_key, prev_hash, signer, signature) VALUES " +
            $"(2, 'add', 'eve', {Bin(server, new byte[32])}, {Bin(server, new byte[32])}, '{admin}', {Bin(server, new byte[64])})");
        await Assert.ThrowsAsync<TeamKeyChangedException>(() => ServerDataSource.OpenAsync(server.As(admin), AdminPw));
    }

    public static async Task Schema4_Database_Gets_Admin_Log_On_First_Admin_Login(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var anna = server.Login("anna");
        var carl = server.Login("carl");
        await using (var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            await adminDs.SaveFolderAsync(new Folder { Name = "Daten" });
            await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
            await adminDs.CreateUserAsync(carl, null, ServerRole.Admin, "Start-Carl-1");
        }

        // Zustand wie nach der Migration einer Datenbank aus 0.1.0-beta.1: nichts signiert, keine Signaturschlüssel.
        await TamperAsync(server, "DELETE FROM itdesk.key_chain; DELETE FROM itdesk.admin_log; " +
            "UPDATE itdesk.users SET key_proof = NULL, key_proof_by = NULL, signing_key = NULL, signing_private = NULL");
        ServerDataSource.ForgetTeamKey(server.As(admin));

        // Ein normaler Benutzer vor dem ersten Administrator: nichts zu prüfen, nichts zu merken.
        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
            Assert.Single(await annaDs.GetFoldersAsync());

        // Der erste Administrator bestätigt die Benutzer ausdrücklich; vorher wird nichts unterschrieben.
        var ask = await Assert.ThrowsAsync<StartTrustRequiredException>(() => ServerDataSource.OpenAsync(server.As(admin), AdminPw));
        Assert.Equal(new[] { anna, carl }.Order(), ask.Logins.Order());

        // Schiebt der Betreiber inzwischen eine Zeile nach, passt die bestätigte Liste nicht mehr: erneute Rückfrage.
        var mallory = server.Login("mallory");
        await TamperAsync(server, "INSERT INTO itdesk.users(login, role, public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation) " +
            $"SELECT '{mallory}', 'user', public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation FROM itdesk.users WHERE login = '{anna}'");
        var again = await Assert.ThrowsAsync<StartTrustRequiredException>(() => ServerDataSource.OpenAsync(server.As(admin), AdminPw, confirmedUsers: ask.Logins));
        Assert.Contains(mallory, again.Logins);
        await TamperAsync(server, $"DELETE FROM itdesk.users WHERE login = '{mallory}'");

        // Eine Groß-/Kleinschreib-Variante (am Schema vorbei eingefügt) taucht in keiner Liste auf und würde sonst ungesehen
        // bestätigt: Anmeldung bricht ab, statt zu fragen oder zu unterschreiben.
        var sql = server is SqlTestServer;
        var ghost = anna.ToUpperInvariant();
        if (sql)
        {
            // SQL Server vergleicht Logins ohne Groß-/Kleinschreibung: Der Primärschlüssel lässt die Variante gar nicht erst zu.
            await Assert.ThrowsAnyAsync<Exception>(() => TamperAsync(server, "ALTER TABLE itdesk.users NOCHECK CONSTRAINT ck_users_login; " +
                "INSERT INTO itdesk.users(login, role, public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation) " +
                $"SELECT '{ghost}', 'user', public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation FROM itdesk.users WHERE login = '{anna}'"));
            await TamperAsync(server, "ALTER TABLE itdesk.users WITH CHECK CHECK CONSTRAINT ck_users_login");
        }
        else
        {
            await TamperAsync(server, "ALTER TABLE itdesk.users DROP CONSTRAINT users_login_check; " +
                "INSERT INTO itdesk.users(login, role, public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation) " +
                $"SELECT '{ghost}', 'user', public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation FROM itdesk.users WHERE login = '{anna}'");
            await Assert.ThrowsAsync<TeamKeyChangedException>(() => ServerDataSource.OpenAsync(server.As(admin), AdminPw, confirmedUsers: ask.Logins));
            await TamperAsync(server, $"DELETE FROM itdesk.users WHERE login = '{ghost}'; " +
                "ALTER TABLE itdesk.users ADD CONSTRAINT users_login_check CHECK (login ~ '^[a-z][a-z0-9._-]{1,62}$')");
        }

        await using (var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw, confirmedUsers: ask.Logins))
        {
            Assert.True(adminDs.IsConfirmedAdmin);
            Assert.False((await adminDs.GetUsersAsync()).Single(u => u.Login == carl).ConfirmedAdmin);
            await adminDs.RotateKeyAsync(); // alle Benutzer sind bestätigt
        }

        await using (var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1"))
            Assert.Single(await annaDs.GetFoldersAsync());
        await using var carlDs = await ServerDataSource.OpenAsync(server.As(carl), "Start-Carl-1");
        Assert.False(carlDs.IsConfirmedAdmin);
        await Assert.ThrowsAsync<DataSourceException>(() => carlDs.CreateUserAsync(server.Login("dora"), null, ServerRole.User, "Start-Dora-1"));
    }

    public static async Task Removed_User_Cannot_Smuggle_Key_With_Old_Proof(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var bert = server.Login("bert");
        var mallory = server.Login("mallory");
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        await adminDs.CreateUserAsync(bert, null, ServerRole.User, "Start-Bert-1");
        await using (var bertDs = await ServerDataSource.OpenAsync(server.As(bert), "Start-Bert-1")) { }
        await adminDs.RemoveUserAsync(bert);

        // bert kennt den alten Team-Schlüssel und bestätigt mit dem Betreiber zusammen einen eigenen Schlüssel.
        var material = ITDesk.Crypto.TeamCrypto.AddSigningKey(ITDesk.Crypto.TeamCrypto.CreateUserKeys("Mallory-Pass-1", 8 * 1024, 1), "Mallory-Pass-1");
        using var fake = ITDesk.Crypto.TeamCrypto.Unlock(material, "Mallory-Pass-1");
        var proof = ITDesk.Crypto.UserKeyProof.Sign(fake, mallory, fake.PublicKey);
        await TamperAsync(server, "INSERT INTO itdesk.users(login, role, public_key, private_key, kdf_salt, kdf_mem, kdf_passes, vault_key, key_generation, key_proof, key_proof_by) " +
            $"SELECT '{mallory}', 'user', {Bin(server, fake.PublicKey)}, {Bin(server, new byte[48])}, {Bin(server, new byte[16])}, 8192, 1, " +
            $"{Bin(server, new byte[80])}, key_generation, {Bin(server, proof)}, '{bert}' FROM itdesk.vault WHERE id = 1");

        var refused = await Assert.ThrowsAsync<DataSourceException>(() => adminDs.RotateKeyAsync());
        Assert.Contains(mallory, refused.Message);

        // Auch im Namen eines echten Administrators hilft die Signatur nicht.
        await TamperAsync(server, $"UPDATE itdesk.users SET key_proof_by = '{admin}' WHERE login = '{mallory}'");
        refused = await Assert.ThrowsAsync<DataSourceException>(() => adminDs.RotateKeyAsync());
        Assert.Contains(mallory, refused.Message);
    }

    public static async Task Promotion_Needs_Fingerprint_And_Causes_No_False_Alarm(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var carol = server.Login("carol");
        var dave = server.Login("dave");
        var erin = server.Login("erin");
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        await adminDs.SaveFolderAsync(new Folder { Name = "Daten" });
        await adminDs.CreateUserAsync(carol, null, ServerRole.User, "Start-Carol-1");
        await adminDs.CreateUserAsync(dave, null, ServerRole.User, "Start-Dave-1");
        await using (var daveDs = await ServerDataSource.OpenAsync(server.As(dave), "Start-Dave-1")) { } // danach „offline“

        // Befördern ändert nur die Rolle; Bestätigung erst mit dem Fingerabdruck, den carol nennt.
        await adminDs.SetUserRoleAsync(carol, ServerRole.Admin);
        await using var carolDs = await ServerDataSource.OpenAsync(server.As(carol), "Start-Carol-1");
        Assert.False(carolDs.IsConfirmedAdmin);
        await Assert.ThrowsAsync<DataSourceException>(() => adminDs.ConfirmAdminAsync(carol, "0000-0000-0000-0000"));
        await adminDs.ConfirmAdminAsync(carol, carolDs.OwnFingerprint!.ToLowerInvariant());
        await Assert.ThrowsAsync<DataSourceException>(() => adminDs.ConfirmAdminAsync(carol, carolDs.OwnFingerprint!)); // schon bestätigt
        await carolDs.SyncNowAsync();
        Assert.True(carolDs.IsConfirmedAdmin);
        // Sich selbst herabstufen geht nicht (seine Bestätigungen würden sonst ungültig).
        await Assert.ThrowsAsync<DataSourceException>(() => carolDs.SetUserRoleAsync(carol, ServerRole.User));

        // carol legt einen Benutzer an und wechselt den Schlüssel.
        await carolDs.CreateUserAsync(erin, null, ServerRole.User, "Start-Erin-1");
        await carolDs.RotateKeyAsync();
        await using (var daveDs = await ServerDataSource.OpenAsync(server.As(dave), "Start-Dave-1"))
            Assert.Single(await daveDs.GetFoldersAsync());

        // Herabstufen: Ihre Bestätigungen werden neu unterschrieben, der nächste Wechsel klappt für alle.
        await adminDs.SetUserRoleAsync(carol, ServerRole.User);
        Assert.False((await adminDs.GetUsersAsync()).Single(u => u.Login == carol).ConfirmedAdmin);
        await adminDs.RotateKeyAsync();
        await using (var erinDs = await ServerDataSource.OpenAsync(server.As(erin), "Start-Erin-1"))
            Assert.Single(await erinDs.GetFoldersAsync());
        await using (var daveDs = await ServerDataSource.OpenAsync(server.As(dave), "Start-Dave-1"))
            Assert.Single(await daveDs.GetFoldersAsync());
        await carolDs.SyncNowAsync();
        Assert.False(carolDs.IsConfirmedAdmin);
    }

    public static async Task Unconfirmed_Admin_Cannot_Sign(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var carol = server.Login("carol");
        var anna = server.Login("anna");
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        await adminDs.CreateUserAsync(carol, null, ServerRole.Admin, "Start-Carol-1");
        await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
        await using var carolDs = await ServerDataSource.OpenAsync(server.As(carol), "Start-Carol-1");
        Assert.True(carolDs.IsAdmin);
        Assert.False(carolDs.IsConfirmedAdmin);
        await Assert.ThrowsAsync<DataSourceException>(() => carolDs.CreateUserAsync(server.Login("dora"), null, ServerRole.User, "Start-Dora-1"));
        await Assert.ThrowsAsync<DataSourceException>(() => carolDs.ResetUserPasswordAsync(anna, "Reset-Anna-12"));
        await Assert.ThrowsAsync<DataSourceException>(() => carolDs.SetUserRoleAsync(anna, ServerRole.ReadOnly));
        await Assert.ThrowsAsync<DataSourceException>(() => carolDs.RemoveUserAsync(anna));
        await Assert.ThrowsAsync<DataSourceException>(() => carolDs.RotateKeyAsync());
        await Assert.ThrowsAsync<DataSourceException>(() => carolDs.ConfirmAdminAsync(carol, carolDs.OwnFingerprint!));
    }

    public static async Task Admin_Password_Reset_Drops_Confirmation(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        var carol = server.Login("carol");
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        await adminDs.CreateUserAsync(carol, null, ServerRole.Admin, "Start-Carol-1");
        string first;
        await using (var carolDs = await ServerDataSource.OpenAsync(server.As(carol), "Start-Carol-1"))
        {
            first = carolDs.OwnFingerprint!;
            await adminDs.ConfirmAdminAsync(carol, first);
        }
        Assert.True((await adminDs.GetUsersAsync()).Single(u => u.Login == carol).ConfirmedAdmin);

        await adminDs.ResetUserPasswordAsync(carol, "Reset-Carol-12");
        var row = (await adminDs.GetUsersAsync()).Single(u => u.Login == carol);
        Assert.False(row.ConfirmedAdmin);
        Assert.Null(row.Fingerprint);

        await using var carol2 = await ServerDataSource.OpenAsync(server.As(carol), "Reset-Carol-12");
        Assert.False(carol2.IsConfirmedAdmin);
        Assert.NotEqual(first, carol2.OwnFingerprint);
        await Assert.ThrowsAsync<DataSourceException>(() => adminDs.ConfirmAdminAsync(carol, first));
        await adminDs.ConfirmAdminAsync(carol, carol2.OwnFingerprint!);
        await adminDs.RotateKeyAsync();
    }

    public static async Task Ssh_Key_Bound_To_Folder_Follows_Folder_Acl(Func<ITestServer> create)
    {
        var (server, admin) = await SetUpAsync(create);
        await using var _ = server;
        await using var adminDs = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        var secretFolder = new Folder { Name = "Kunde A" };
        await adminDs.SaveFolderAsync(secretFolder);
        var anna = server.Login("anna");
        var bert = server.Login("bert");
        await adminDs.CreateUserAsync(anna, null, ServerRole.User, "Start-Anna-1");
        await adminDs.CreateUserAsync(bert, null, ServerRole.User, "Start-Bert-1");
        await adminDs.SetFolderAclAsync(secretFolder.Id, [new FolderAclMember(anna, CanEdit: true)]);

        var pem = "-----BEGIN OPENSSH PRIVATE KEY-----\nx\n-----END OPENSSH PRIVATE KEY-----";
        var bound = new SshKey { Name = "Kunde-A-Root", FolderId = secretFolder.Id };
        var shared = new SshKey { Name = "Alle" };
        await adminDs.SaveSshKeyAsync(bound, new SshKeySecret(pem, null));
        await adminDs.SaveSshKeyAsync(shared, new SshKeySecret(pem, null));
        Assert.Equal(secretFolder.Id, (await adminDs.GetSshKeysAsync()).Single(k => k.Id == bound.Id).FolderId);

        await using var annaDs = await ServerDataSource.OpenAsync(server.As(anna), "Start-Anna-1");
        await using var bertDs = await ServerDataSource.OpenAsync(server.As(bert), "Start-Bert-1");
        Assert.Equal(2, (await annaDs.GetSshKeysAsync()).Count);
        Assert.NotNull(await annaDs.GetSshKeySecretAsync(bound.Id));

        // Bert sieht den gebundenen Schlüssel nicht – der Server liefert ihn gar nicht aus.
        Assert.Equal("Alle", Assert.Single(await bertDs.GetSshKeysAsync()).Name);
        Assert.Null(await bertDs.GetSshKeySecretAsync(bound.Id));

        // Bert kann auch keinen Schlüssel in den Ordner legen: Der Server lehnt ab (je nachdem, ob gerade ein Abgleich im
        // Hintergrund läuft, kommt das als Fehler oder als Hinweis an), der Schlüssel landet nirgends.
        var injected = new SshKey { Name = "Eingeschleust", FolderId = secretFolder.Id };
        try { await bertDs.SaveSshKeyAsync(injected, new SshKeySecret(pem, null)); }
        catch (DataSourceException) { }
        await adminDs.SyncNowAsync();
        Assert.DoesNotContain(await adminDs.GetSshKeysAsync(), k => k.Id == injected.Id);
        Assert.DoesNotContain(await bertDs.GetSshKeysAsync(), k => k.Id == injected.Id);

        // Zuordnung auf einen gesperrten Ordner nimmt den Schlüssel bei Bert aus der lokalen Kopie.
        var sharedNow = (await adminDs.GetSshKeysAsync()).Single(k => k.Id == shared.Id);
        sharedNow.FolderId = secretFolder.Id;
        await adminDs.SaveSshKeyAsync(sharedNow, null);
        await bertDs.SyncNowAsync();
        Assert.Empty(await bertDs.GetSshKeysAsync());

        // Bindung lösen → wieder für alle.
        var boundNow = (await adminDs.GetSshKeysAsync()).Single(k => k.Id == bound.Id);
        boundNow.FolderId = null;
        await adminDs.SaveSshKeyAsync(boundNow, null);
        await bertDs.SyncNowAsync();
        Assert.Equal("Kunde-A-Root", Assert.Single(await bertDs.GetSshKeysAsync()).Name);
        Assert.NotNull(await bertDs.GetSshKeySecretAsync(bound.Id));
    }
}
