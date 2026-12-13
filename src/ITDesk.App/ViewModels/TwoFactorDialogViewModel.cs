using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Services;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

public enum TwoFactorDialogMode { Unlock, Setup, Disable }

/// <summary>
/// Zwei-Faktor-Sperre beim Start: Code abfragen (Unlock), einrichten (Setup: Schlüssel, Wiederherstellungscodes, Probe-Code)
/// oder ausschalten (Disable: aktueller Code nötig).
/// </summary>
public sealed partial class TwoFactorDialogViewModel : DialogViewModel
{
    private readonly TwoFactorConfig _config;
    private readonly Func<string, Task>? _copy;
    private int _failures;
    private bool _keyAccepted;
    private bool _autoStarted;

    private TwoFactorDialogViewModel(TwoFactorDialogMode mode, TwoFactorConfig config, IReadOnlyList<string> recovery, Func<string, Task>? copy)
    {
        Mode = mode;
        _config = config;
        _copy = copy;
        RecoveryCodes = recovery;
    }

    public static TwoFactorDialogViewModel ForUnlock(TwoFactorConfig config) => new(TwoFactorDialogMode.Unlock, config, [], null);

    public static TwoFactorDialogViewModel ForDisable(TwoFactorConfig config) => new(TwoFactorDialogMode.Disable, config, [], null);

    public static TwoFactorDialogViewModel ForSetup(Func<string, Task>? copy)
    {
        var (config, codes) = TwoFactorLock.Create();
        return new(TwoFactorDialogMode.Setup, config, codes, copy);
    }

    public TwoFactorDialogMode Mode { get; }
    public bool IsSetup => Mode == TwoFactorDialogMode.Setup;

    public override string Title => Mode switch
    {
        TwoFactorDialogMode.Setup => "Anmeldung mit zweitem Faktor einrichten",
        TwoFactorDialogMode.Disable => "Zweiten Faktor ausschalten",
        _ => "IT-Desk entsperren",
    };

    public override string ConfirmText => Mode switch
    {
        TwoFactorDialogMode.Setup => "Einschalten",
        TwoFactorDialogMode.Disable => "Ausschalten",
        _ => "Entsperren",
    };

    public override bool IsDanger => Mode == TwoFactorDialogMode.Disable;

    public string Instruction => Mode switch
    {
        TwoFactorDialogMode.Setup =>
            "Beim Öffnen fragt IT-Desk dann nach einem Code aus deiner Authenticator-App (z. B. Microsoft oder Google Authenticator). "
            + "Füge in der App ein neues Konto hinzu und gib diesen Schlüssel ein. Gilt nur auf diesem Rechner und für dein Windows-Konto.",
        TwoFactorDialogMode.Disable => "Gib einen aktuellen Code aus der Authenticator-App oder einen Wiederherstellungscode ein.",
        _ => HasSecurityKeys
            ? "Berühre deinen Sicherheitsschlüssel oder gib den Code aus deiner Authenticator-App ein. Ohne beides: einen Wiederherstellungscode (XXXX-XXXX)."
            : "Gib den Code aus deiner Authenticator-App ein. Ohne App: einen der Wiederherstellungscodes (Format XXXX-XXXX).",
    };

    /// <summary>Registrierte Sicherheitsschlüssel (YubiKey, Windows Hello) können statt des Codes verwendet werden.</summary>
    public bool HasSecurityKeys => !IsSetup && _config.SecurityKeys.Count > 0 && WebAuthn.IsAvailable;

    /// <summary>Beim Entsperren gleich nach dem Schlüssel fragen (einmal); Abbrechen führt zur Code-Eingabe.</summary>
    public void AutoStartSecurityKey()
    {
        if (_autoStarted || Mode != TwoFactorDialogMode.Unlock || !HasSecurityKeys) return;
        _autoStarted = true;
        UseSecurityKeyCommand.Execute(null);
    }

    [RelayCommand]
    private async Task UseSecurityKey()
    {
        if (!OperatingSystem.IsWindows() || !HasSecurityKeys || IsBusy) return;
        Error = null;
        IsBusy = true;
        try
        {
            var clientData = SecurityKeys.ClientData(SecurityKeys.NewChallenge());
            var allowed = _config.SecurityKeys.Select(k => Convert.FromBase64String(k.CredentialId)).ToList();
            var answer = await WebAuthn.AssertAsync(clientData, allowed);
            _keyAccepted = SecurityKeys.Accept(_config, answer.CredentialId, answer.AuthenticatorData, clientData, answer.Signature);
            if (!_keyAccepted) Error = "Der Schlüssel wurde nicht erkannt.";
        }
        catch (WebAuthnException ex)
        {
            Error = ex.Cancelled ? "Kein Schlüssel verwendet. Gib stattdessen den Code ein." : ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
        if (_keyAccepted) await ConfirmCommand.ExecuteAsync(null);
    }

    public string SetupKey => TwoFactorLock.SetupKey(_config);
    public IReadOnlyList<string> RecoveryCodes { get; }
    public string RecoveryText => string.Join("   ", RecoveryCodes);

    [ObservableProperty] public partial string Code { get; set; } = "";

    [RelayCommand]
    private Task CopyKey() => _copy?.Invoke(TwoFactorLock.SetupUri(_config, Environment.MachineName)) ?? Task.CompletedTask;

    [RelayCommand]
    private Task CopyRecovery() => _copy?.Invoke(string.Join(Environment.NewLine, RecoveryCodes)) ?? Task.CompletedTask;

    protected override async Task<bool> ValidateAsync()
    {
        // Bremse gegen Durchprobieren: ab dem dritten Fehlversuch wachsende Wartezeit.
        if (!_keyAccepted && _failures >= 3) await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(_failures - 2, 5))));
        var outcome = _keyAccepted ? TwoFactorOutcome.Ok : TwoFactorLock.Check(_config, Code, DateTimeOffset.UtcNow);
        if (outcome is TwoFactorOutcome.Ok or TwoFactorOutcome.OkRecovery)
        {
            switch (Mode)
            {
                case TwoFactorDialogMode.Setup: TwoFactorStore.Enable(_config); break;
                case TwoFactorDialogMode.Disable: TwoFactorStore.Disable(); break;
                default: TwoFactorStore.Save(_config); break; // letzter Zeitschritt bzw. verbrauchter Wiederherstellungscode
            }
            if (outcome == TwoFactorOutcome.OkRecovery && Mode == TwoFactorDialogMode.Unlock)
                RecoveryUsed = true;
            return true;
        }
        _failures++;
        Code = "";
        Error = outcome == TwoFactorOutcome.Reused
            ? "Dieser Code wurde schon verwendet. Warte auf den nächsten."
            : IsSetup ? "Der Code passt nicht. Prüfe den Schlüssel in der App und die Uhrzeit des Rechners." : "Falscher Code.";
        return false;
    }

    /// <summary>Beim Entsperren wurde ein Wiederherstellungscode verbraucht.</summary>
    public bool RecoveryUsed { get; private set; }

    public int RecoveryLeft => _config.RecoveryHashes.Count;
}
