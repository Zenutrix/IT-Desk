using System.Collections.ObjectModel;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Services;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Ein registrierter Sicherheitsschlüssel in der Liste.</summary>
public sealed class SecurityKeyRow(SecurityKeyInfo key, IRelayCommand<SecurityKeyRow?> remove)
{
    public SecurityKeyInfo Key { get; } = key;
    public string Name => Key.Name;
    public string Detail => $"Hinzugefügt am {Key.Added.ToLocalTime():d}";
    public IRelayCommand<SecurityKeyRow?> RemoveCommand { get; } = remove;
}

/// <summary>
/// Sicherheitsschlüssel (YubiKey u. a., Windows Hello) für die Zwei-Faktor-Sperre verwalten (Einstellungen → Sicherheit).
/// Änderungen gelten sofort. Code aus der Authenticator-App und Wiederherstellungscodes bleiben gültig, damit ein
/// verlorener Schlüssel nie aussperrt.
/// </summary>
public sealed partial class SecurityKeysDialogViewModel : DialogViewModel
{
    private readonly TwoFactorConfig _config;

    public SecurityKeysDialogViewModel(TwoFactorConfig config)
    {
        _config = config;
        foreach (var k in config.SecurityKeys) Keys.Add(new SecurityKeyRow(k, RemoveCommand));
    }

    public override string Title => "Sicherheitsschlüssel";
    public override string ConfirmText => "Fertig";

    public ObservableCollection<SecurityKeyRow> Keys { get; } = [];
    public bool HasKeys => Keys.Count > 0;

    [ObservableProperty] public partial string NewName { get; set; } = "YubiKey";
    [ObservableProperty] public partial string? Info { get; set; }

    [RelayCommand]
    private async Task Add()
    {
        if (!OperatingSystem.IsWindows() || IsBusy) return;
        Error = null;
        Info = "Windows fragt jetzt nach dem Schlüssel: einstecken und berühren.";
        IsBusy = true;
        try
        {
            var existing = _config.SecurityKeys.Select(k => Convert.FromBase64String(k.CredentialId)).ToList();
            var userName = Environment.UserName;
            var answer = await WebAuthn.RegisterAsync(RandomNumberGenerator.GetBytes(16), $"IT-Desk ({userName})", existing);
            var key = SecurityKeys.ParseRegistration(answer.AuthenticatorData, answer.CredentialId, NewName);

            // Probe wie beim Einrichten des Codes: erst speichern, wenn die Anmeldung auf diesem Rechner wirklich klappt.
            Info = "Zur Kontrolle: Berühre den Schlüssel noch einmal.";
            var probe = new TwoFactorConfig { SecurityKeys = [key] };
            var clientData = SecurityKeys.ClientData(SecurityKeys.NewChallenge());
            var check = await WebAuthn.AssertAsync(clientData, [answer.CredentialId]);
            if (!SecurityKeys.Accept(probe, check.CredentialId, check.AuthenticatorData, clientData, check.Signature))
                throw new SecurityKeyException("Die Probe-Anmeldung hat nicht geklappt. Der Schlüssel wurde nicht übernommen.");

            _config.SecurityKeys.Add(key);
            TwoFactorStore.Save(_config);
            Keys.Add(new SecurityKeyRow(key, RemoveCommand));
            OnPropertyChanged(nameof(HasKeys));
            Info = $"„{key.Name}“ ist registriert. Beim nächsten Start genügt Berühren.";
        }
        catch (WebAuthnException ex)
        {
            Info = null;
            Error = ex.Message;
        }
        catch (SecurityKeyException ex)
        {
            Info = null;
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Remove(SecurityKeyRow? row)
    {
        if (row is null) return;
        _config.SecurityKeys.Remove(row.Key);
        TwoFactorStore.Save(_config);
        Keys.Remove(row);
        OnPropertyChanged(nameof(HasKeys));
        Info = $"„{row.Name}“ entfernt.";
    }
}
