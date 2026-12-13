using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Services;

namespace ITDesk.App.ViewModels;

/// <summary>Zwei-Faktor-Sperre beim Öffnen von IT-Desk (Einstellungen → Sicherheit).</summary>
public partial class MainViewModel
{
    public bool TwoFactorSupported => TwoFactorStore.IsSupported;

    /// <summary>Beim Start: Code abfragen, bevor eine Datenquelle (evtl. mit gemerktem Passwort) geöffnet wird. False = beendet.</summary>
    private async Task<bool> UnlockTwoFactorAsync()
    {
        if (TwoFactorStore.Load() is not { } config) return true;
        var dlg = TwoFactorDialogViewModel.ForUnlock(config);
        if (await ShowDialogAsync(dlg))
        {
            if (dlg.RecoveryUsed)
                StatusText = $"Mit Wiederherstellungscode entsperrt – noch {dlg.RecoveryLeft} übrig. Richte die App bei Bedarf neu ein.";
            return true;
        }
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
        return false;
    }

    private async Task ManageSecurityKeys()
    {
        if (TwoFactorStore.Load() is not { } config) return;
        await ShowDialogAsync(new SecurityKeysDialogViewModel(config));
        var count = config.SecurityKeys.Count;
        StatusText = count == 0 ? "Keine Sicherheitsschlüssel registriert." : $"{count} Sicherheitsschlüssel registriert.";
    }

    private async Task ToggleTwoFactor()
    {
        if (TwoFactorStore.Load() is { } config)
        {
            if (!await ShowDialogAsync(TwoFactorDialogViewModel.ForDisable(config))) return;
            StatusText = "Anmeldung mit zweitem Faktor ist ausgeschaltet.";
        }
        else
        {
            if (!await ShowDialogAsync(TwoFactorDialogViewModel.ForSetup(CopySensitiveAsync))) return;
            StatusText = "Anmeldung mit zweitem Faktor ist eingeschaltet. Beim nächsten Start fragt IT-Desk nach dem Code.";
        }
    }
}
