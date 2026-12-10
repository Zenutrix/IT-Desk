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
