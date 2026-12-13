using CommunityToolkit.Mvvm.ComponentModel;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Bitwarden anmelden bzw. entsperren. Das Master-Passwort geht nur an die Bitwarden-CLI und wird nicht gespeichert.</summary>
public sealed partial class BitwardenUnlockDialogViewModel(BitwardenState state, string? email, Func<BitwardenUnlockDialogViewModel, Task<string?>> unlock)
    : DialogViewModel
{
    public bool NeedsLogin { get; } = state == BitwardenState.Unauthenticated;
    public override string Title => NeedsLogin ? "Bei Bitwarden anmelden" : "Bitwarden entsperren";
    public override string ConfirmText => NeedsLogin ? "Anmelden" : "Entsperren";
    public string Hint => NeedsLogin
        ? "IT-Desk meldet die Bitwarden-CLI einmalig an. Das Master-Passwort wird nicht gespeichert – nach einem Neustart von IT-Desk fragt der nächste Abgleich wieder."
        : "Zum Abgleichen braucht IT-Desk dein Bitwarden-Master-Passwort. Es wird nicht gespeichert.";

    [ObservableProperty] public partial string Email { get; set; } = email ?? "";
    [ObservableProperty] public partial string Password { get; set; } = "";

    /// <summary>Code aus der Authenticator-App (nur bei der Anmeldung, wenn das Konto zweistufig gesichert ist).</summary>
    [ObservableProperty] public partial string Code { get; set; } = "";

    protected override async Task<bool> ValidateAsync()
    {
        if (NeedsLogin && !Services.BitwardenCli.IsSafeEmail(Email.Trim()))
        {
            Error = "Bitte die E-Mail-Adresse des Bitwarden-Kontos eingeben.";
            return false;
        }
        if (Password.Length == 0)
        {
            Error = "Bitte das Bitwarden-Master-Passwort eingeben.";
            return false;
        }
        Error = await unlock(this);
        if (Error is null) return true;
        Password = "";
        return false;
    }
}
