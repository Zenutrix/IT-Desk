using ITDesk.Core;

namespace ITDesk.Core.Tests;

/// <summary>Ablauf des Bitwarden-Abgleichs mit einem Tresor im Speicher: Abbruch, Wiederaufnahme, Löschschutz, Nachziehen.</summary>
public sealed class BitwardenSyncServiceTests
{
    private const string Source = "quelle-a";

    /// <summary>Tresor im Speicher. <see cref="BeforeWrite"/> sieht jede Schreib- oder Löschoperation vorher.</summary>
    private sealed class FakeVault : IPasswordVault
    {
        public Dictionary<string, VaultLogin> Items { get; } = [];
        public Action<string>? BeforeWrite { get; set; }
        public int Writes { get; private set; }
        private int _next;

        public Task SyncAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<string> EnsureFolderAsync(string name, CancellationToken ct) => Task.FromResult("ordner");
        public Task<List<VaultLogin>> ListLoginsAsync(CancellationToken ct) => Task.FromResult(Items.Values.ToList());

        public Task CreateAsync(VaultLogin login, string folderId, CancellationToken ct)
        {
            Write("create", ct);
            var id = $"i{++_next}";
            Items[id] = login with { Id = id };
            return Task.CompletedTask;
        }

        public Task EditAsync(VaultLogin login, string folderId, CancellationToken ct)
        {
            Write("edit", ct);
            Items[login.Id!] = login;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string id, CancellationToken ct)
        {
            Write("delete", ct);
            Items.Remove(id);
            return Task.CompletedTask;
        }

        private void Write(string op, CancellationToken ct)
        {
            BeforeWrite?.Invoke(op);
            ct.ThrowIfCancellationRequested();
            Writes++;
        }
    }

    private static Entry Web(string name, string? password = "pw") => new()
    {
        Name = name, Type = ConnectionType.Web, Url = $"https://{name.ToLowerInvariant()}.test", Username = "admin", HasPassword = password is not null,
    };

    private static VaultSyncRequest Request(IReadOnlyList<Entry> entries, Func<Guid, string?>? password = null) => new(
        entries,
        (id, _) => Task.FromResult(password is null ? "pw" : password(id)),
        (_, _) => Task.FromResult<string?>(null),
        Source, "IT-Desk", WebOnly: true);

    [Fact]
    public async Task Cancelling_during_writes_stops_before_the_next_write()
    {
        var vault = new FakeVault();
        using var cts = new CancellationTokenSource();
        var creates = 0;
        // Nach dem zweiten Anlegen wird gesperrt.
        vault.BeforeWrite = _ => { if (++creates == 3) cts.Cancel(); };
        var entries = Enumerable.Range(1, 5).Select(i => Web($"Portal{i}")).ToList();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new BitwardenSyncService(vault).RunAsync(Request(entries), confirmDeletes: null, ct: cts.Token));
        Assert.Equal(2, vault.Items.Count);
        Assert.Equal(2, vault.Writes);
    }

    [Fact]
    public async Task Next_run_after_an_interrupted_one_ends_consistent()
    {
        var vault = new FakeVault();
        var entries = Enumerable.Range(1, 4).Select(i => Web($"Portal{i}")).ToList();
        using (var cts = new CancellationTokenSource())
        {
            var n = 0;
            vault.BeforeWrite = _ => { if (++n == 3) cts.Cancel(); };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new BitwardenSyncService(vault).RunAsync(Request(entries), null, ct: cts.Token));
        }
        // Ein Login hat Bitwarden doppelt angelegt (Antwort ging beim Abbruch verloren), eins ist veraltet.
        var first = vault.Items.Values.First();
        vault.Items["dup"] = first with { Id = "dup" };
        vault.Items[first.Id!] = first with { Password = "alt" };
        vault.BeforeWrite = null;
        entries.RemoveAt(3); // inzwischen gelöscht

        var result = await new BitwardenSyncService(vault).RunAsync(Request(entries), _ => Task.FromResult(true));
        Assert.Equal(VaultSyncOutcome.Done, result.Outcome);
        var mine = vault.Items.Values.Where(l => l.SourceKey == Source).ToList();
        Assert.Equal(entries.Select(e => e.Id.ToString()).Order(), mine.Select(l => l.ItDeskId).Order());
        Assert.All(mine, l => Assert.Equal("pw", l.Password));

        // Danach ist nichts mehr zu tun.
        var again = await new BitwardenSyncService(vault).RunAsync(Request(entries), null);
        Assert.True(again.Plan.IsEmpty);
    }

    [Fact]
    public async Task Deleting_every_login_of_a_small_set_is_never_done_silently()
    {
        var vault = new FakeVault();
        var entries = new List<Entry> { Web("A"), Web("B") };
        await new BitwardenSyncService(vault).RunAsync(Request(entries), null);
        Assert.Equal(2, vault.Items.Count);

        // Im Hintergrund: anhalten.
        var quiet = await new BitwardenSyncService(vault).RunAsync(Request([]), confirmDeletes: null);
        Assert.Equal(VaultSyncOutcome.HeldBack, quiet.Outcome);
        Assert.Equal(2, vault.Items.Count);
        // Von Hand, abgelehnt: nichts löschen.
        var declined = await new BitwardenSyncService(vault).RunAsync(Request([]), _ => Task.FromResult(false));
        Assert.Equal(VaultSyncOutcome.Declined, declined.Outcome);
        Assert.Equal(2, vault.Items.Count);
        // Bestätigt: löschen.
        var confirmed = await new BitwardenSyncService(vault).RunAsync(Request([]), _ => Task.FromResult(true));
        Assert.Equal(VaultSyncOutcome.Done, confirmed.Outcome);
        Assert.Empty(vault.Items);
    }

    [Fact]
    public async Task Removing_one_of_several_logins_needs_no_confirmation()
    {
        var vault = new FakeVault();
        var entries = new List<Entry> { Web("A"), Web("B"), Web("C") };
        await new BitwardenSyncService(vault).RunAsync(Request(entries), null);
        var result = await new BitwardenSyncService(vault).RunAsync(Request(entries.Take(2).ToList()), null);
        Assert.Equal(VaultSyncOutcome.Done, result.Outcome);
        Assert.Equal(2, vault.Items.Count);
    }

    [Fact]
    public async Task Unreadable_password_stops_before_any_write()
    {
        var vault = new FakeVault();
        var entries = new List<Entry> { Web("A"), Web("B") };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new BitwardenSyncService(vault).RunAsync(Request(entries, id => id == entries[1].Id ? null : "pw"), null));
        Assert.Equal(0, vault.Writes);
    }

    [Fact]
    public void Changes_during_a_run_are_picked_up_once_without_looping()
    {
        var schedule = new SyncSchedule();
        Assert.True(schedule.ShouldRun("s1"));
        schedule.Started();
        Assert.False(schedule.ShouldRun("s2")); // läuft gerade
        // Während des Laufs geändert: danach genau einmal nachziehen.
        Assert.True(schedule.Finished(ok: true, startedWith: "s1", now: "s2"));
        Assert.True(schedule.ShouldRun("s2"));
        schedule.Started();
        Assert.False(schedule.Finished(ok: true, startedWith: "s2", now: "s2"));
        Assert.False(schedule.ShouldRun("s2")); // nichts geändert: kein weiterer Lauf
    }

    [Fact]
    public void Failed_or_cancelled_runs_are_retried_on_the_next_occasion_but_not_automatically()
    {
        var schedule = new SyncSchedule();
        schedule.Started();
        Assert.False(schedule.Finished(ok: false, startedWith: "s1", now: "s2")); // kein sofortiger Neustart
        Assert.True(schedule.ShouldRun("s1"));                                    // aber beim nächsten Anlass
        schedule.Started();
        schedule.Finished(ok: true, startedWith: "s1", now: "s1");
        schedule.Reset(); // z. B. Datenquelle gewechselt
        Assert.True(schedule.ShouldRun("s1"));
    }
}
