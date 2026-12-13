using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Services;
using ITDesk.Core;
using ITDesk.Data.Server;

namespace ITDesk.App.ViewModels;

/// <summary>
/// Optionaler Abgleich mit Bitwarden: IT-Desk schreibt Zugangsdaten in einen Bitwarden-Ordner (Standard „IT-Desk“), damit die
/// Browser-Erweiterung von Bitwarden Webseiten ausfüllt. Nur in diese Richtung; IT-Desk bleibt führend.
/// </summary>
public partial class MainViewModel
{
    private BitwardenCli? _bitwarden;
    private DispatcherTimer? _bitwardenTimer;
    private readonly SyncSchedule _bitwardenSchedule = new();

    /// <summary>Abbruch des laufenden Abgleichs (Sperren, Schließen, Deaktivieren, Wechsel der Datenquelle).</summary>
    private CancellationTokenSource? _bitwardenCts;

    /// <summary>
    /// Zu welcher Datenquelle <see cref="_entries"/> vollständig geladen ist. Beim Öffnen zeigt <c>_source</c> schon auf die
    /// neue Quelle, während die Einträge noch laden – ein Abgleich in diesem Moment sähe „keine Einträge“ und würde alle
    /// Logins dieser Quelle in Bitwarden löschen.
    /// </summary>
    private IDataSource? _entriesFrom;

    /// <summary>Beim Schließen, Sperren, Ausschalten und Wechseln: vorgemerkten Abgleich verwerfen, laufenden abbrechen.</summary>
    private void CancelBitwardenSync()
    {
        _bitwardenTimer?.Stop();
        _entriesFrom = null;
        _bitwardenCts?.Cancel();
        _bitwardenSchedule.Reset();
    }

    /// <summary>Werkzeuge → „Mit Bitwarden abgleichen“ und der Knopf in den Einstellungen.</summary>
    [RelayCommand]
    private async Task SyncBitwarden()
    {
        var cfg = _settings.Bitwarden;
        if (!cfg.Enabled)
        {
            await OpenSettings("passwords");
            return;
        }
        if (_source is null) return;
        if (BitwardenCli.Find(cfg.CliPath) is not { } exe)
        {
            StatusText = "Die Bitwarden-CLI (bw) wurde nicht gefunden – siehe Einstellungen → Passwortmanager.";
            return;
        }
        if (_bitwarden?.Executable != exe) _bitwarden = new BitwardenCli(exe);
        if (!await UnlockBitwardenAsync(_bitwarden, cfg)) return;
        await RunBitwardenSyncAsync(quiet: false);
    }

    private async Task<bool> UnlockBitwardenAsync(BitwardenCli cli, BitwardenSettings cfg)
    {
        try
        {
            StatusText = "Bitwarden wird geprüft …";
            var (state, email, _) = await cli.StatusAsync(CancellationToken.None);
            if (state == BitwardenState.Unlocked && cli.Session is not null) return true;
            var dlg = new BitwardenUnlockDialogViewModel(state, email ?? cfg.Email, async d =>
            {
                try
                {
                    if (state == BitwardenState.Unauthenticated)
                    {
                        if (!string.IsNullOrWhiteSpace(cfg.ServerUrl)) await cli.ConfigServerAsync(cfg.ServerUrl.Trim().TrimEnd('/'), CancellationToken.None);
                        await cli.LoginAsync(d.Email.Trim(), d.Password, d.Code, CancellationToken.None);
                        cfg.Email = d.Email.Trim();
                        _settings.Save();
                    }
                    else
                    {
                        await cli.UnlockAsync(d.Password, CancellationToken.None);
                    }
                    return null;
                }
                catch (BitwardenException ex)
                {
                    return ex.Message;
                }
            });
            if (await ShowDialogAsync(dlg)) return true;
            StatusText = "Abgleich mit Bitwarden abgebrochen.";
            return false;
        }
        catch (BitwardenException ex)
        {
            StatusText = $"Bitwarden: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Nach Änderungen automatisch nachziehen, sobald Bitwarden in dieser Sitzung einmal entsperrt wurde (nie mit Rückfrage).
    /// Aufgerufen aus <see cref="RebuildTree"/>; <see cref="SyncSchedule"/> verhindert Abgleiche ohne Änderung und Schleifen.
    /// </summary>
    private void QueueBitwardenSync()
    {
        if (!_settings.Bitwarden.Enabled || _bitwarden?.Session is null || _source is null) return;
        if (_source is ServerDataSource { AllowsPasswordManager: false }) return;
        if (!_bitwardenSchedule.ShouldRun(Stamp())) return;
        _bitwardenTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, async (s, _) =>
        {
            ((DispatcherTimer)s!).Stop();
            await RunBitwardenSyncAsync(quiet: true);
        });
        _bitwardenTimer.Stop();
        _bitwardenTimer.Start();
    }

    private string Stamp()
    {
        long versions = 0, latest = 0;
        foreach (var e in _entries.Values)
        {
            versions += e.Version;
            latest = Math.Max(latest, e.UpdatedAt.UtcTicks);
        }
        return $"{_source?.Location}|{_entries.Count}|{versions}|{latest}|{_settings.Bitwarden.WebOnly}|{_settings.Bitwarden.FolderName}";
    }

    /// <summary>Den Ablauf erledigt <see cref="BitwardenSyncService"/>; hier nur Auslöser, Rückfrage, Abbruch und Meldungen.</summary>
    private async Task RunBitwardenSyncAsync(bool quiet)
    {
        if (_bitwarden is not { Session: not null } cli || _source is not { } source) return;
        if (_bitwardenSchedule.IsRunning)
        {
            if (!quiet) StatusText = "Der Abgleich mit Bitwarden läuft bereits.";
            return;
        }
        if (!ReferenceEquals(_entriesFrom, source)) return; // Einträge noch nicht (vollständig) geladen
        if (source is ServerDataSource { AllowsPasswordManager: false })
        {
            // Team-Passwörter nur mit Erlaubnis der Administratoren in private Tresore (Team → Richtlinien).
            if (!quiet) StatusText = "Für diese Team-Datenbank ist der Abgleich mit Bitwarden nicht erlaubt. Ein Administrator kann ihn unter Team → Richtlinien freigeben.";
            return;
        }

        var cfg = _settings.Bitwarden;
        var stamp = Stamp();
        using var cts = new CancellationTokenSource();
        _bitwardenCts = cts;
        _bitwardenSchedule.Started();
        var ok = false;
        try
        {
            if (!quiet) StatusText = "Bitwarden: Tresor wird abgeglichen …";
            var sourceKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.Location.ToLowerInvariant())))[..12].ToLowerInvariant();
            var request = new VaultSyncRequest([.. _entries.Values], source.GetPasswordAsync, source.GetOtpAsync,
                sourceKey, cfg.FolderName, cfg.WebOnly);
            Func<SyncPlan, Task<bool>>? confirm = quiet ? null : async plan =>
                await ShowDialogAsync(new ConfirmDialogViewModel("Logins löschen?",
                    $"{DeleteText(plan)}\n\nDas passiert, wenn du die Sitzungen in IT-Desk gelöscht hast. Wenn nicht, brich ab und prüfe die Datenquelle. " +
                    "In Bitwarden lassen sich gelöschte Einträge 30 Tage lang aus dem Papierkorb wiederherstellen.",
                    "Trotzdem abgleichen", danger: true)) && !cts.IsCancellationRequested;

            var result = await new BitwardenSyncService(cli).RunAsync(request, confirm,
                new Progress<string>(s => StatusText = $"Bitwarden: {s}"), cts.Token);
            var plan = result.Plan;
            switch (result.Outcome)
            {
                case VaultSyncOutcome.HeldBack:
                    StatusText = $"{DeleteText(plan)} Im Hintergrund angehalten – starte den Abgleich unter Werkzeuge, um ihn zu bestätigen.";
                    break;
                case VaultSyncOutcome.Declined:
                    StatusText = "Abgleich mit Bitwarden abgebrochen.";
                    break;
                default:
                    ok = true;
                    if (!quiet || !plan.IsEmpty)
                        StatusText = plan.IsEmpty
                            ? $"Bitwarden ist auf dem Stand ({result.Wanted} Logins im Ordner „{cfg.FolderName}“)."
                            : $"Bitwarden abgeglichen: {plan.Create.Count} neu, {plan.Update.Count} geändert, {plan.Delete.Count} in den Papierkorb.";
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Gesperrt, geschlossen, ausgeschaltet oder gewechselt. Der nächste Lauf plant aus dem Tresor-Stand neu.
            StatusText = "Abgleich mit Bitwarden abgebrochen.";
        }
        catch (Exception ex) when (ex is BitwardenException or IOException or InvalidOperationException)
        {
            StatusText = $"Abgleich mit Bitwarden fehlgeschlagen: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_bitwardenCts, cts)) _bitwardenCts = null;
            // Während des Laufs geändert: genau einmal nachziehen (nicht nach Fehler oder Abbruch – keine Schleife).
            if (_bitwardenSchedule.Finished(ok, stamp, Stamp()) && !cts.IsCancellationRequested) QueueBitwardenSync();
        }
    }

    private static string DeleteText(SyncPlan plan) => plan.Delete.Count >= plan.Existing
        ? $"Der Abgleich würde alle {plan.Existing} Logins dieser Datenquelle in Bitwarden in den Papierkorb verschieben."
        : $"Der Abgleich würde {plan.Delete.Count} von {plan.Existing} Logins dieser Datenquelle in Bitwarden in den Papierkorb verschieben.";
}
