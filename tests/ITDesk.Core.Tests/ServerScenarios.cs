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

        await Assert.ThrowsAsync<WrongPasswordException>(() => ServerDataSource.OpenAsync(server.As(admin), "falsches-passwort"));
        await Assert.ThrowsAsync<DataSourceException>(() => ServerDataSource.OpenAsync(server.Setup, server.SuperPassword));

        await using (var ds = await ServerDataSource.OpenAsync(server.As(admin), AdminPw))
        {
            Assert.Equal(ServerRole.Admin, ds.Role);
            Assert.False(ds.MustChangePassword);
            Assert.Empty(await ds.GetEntriesAsync());
        }
        // Zweite Anmeldung nutzt den bei der ersten erzeugten Team-Schlüssel.
        await using var again = await ServerDataSource.OpenAsync(server.As(admin), AdminPw);
        Assert.Single(await again.GetUsersAsync());
    }

    public static async Task NotSetUp_Database_Is_Reported(Func<ITestServer> create)
    {
        await using var server = create();
        await server.CreateEmptyDatabaseAsync();
        Assert.Equal(ServerStatus.NotSetUp, (await server.Provider.ProbeAsync(server.Setup, server.SuperPassword)).Status);
        await Assert.ThrowsAsync<ServerNotSetUpException>(() => ServerDataSource.OpenAsync(server.Setup, server.SuperPassword));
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

        var byAnna = await adminDs.GetAuditAsync(new AuditQuery(Login: anna));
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
}
