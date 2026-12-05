using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Services;

namespace ITDesk.App.ViewModels;

/// <summary>Zwei-Faktor-Sperre beim Öffnen von IT-Desk (Extras → Anmeldung mit zweitem Faktor).</summary>
public partial class MainViewModel
{
    public bool TwoFactorSupported => TwoFactorStore.IsSupported;

    public string TwoFactorMenuText => TwoFactorStore.IsEnabled
        ? "Anmeldung mit zweitem Faktor ausschalten …"
        : "Anmeldung mit zweitem Faktor einrichten …";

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

    [RelayCommand]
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
        OnPropertyChanged(nameof(TwoFactorMenuText));
    }
}
