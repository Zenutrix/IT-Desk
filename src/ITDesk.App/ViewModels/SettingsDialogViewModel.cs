using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;

namespace ITDesk.App.ViewModels;

/// <summary>Bereich links im Einstellungsfenster.</summary>
public sealed record SettingsSection(string Key, string Title, Geometry Icon);

/// <summary>
/// Aktion, die nach dem Schließen der Einstellungen startet. Es kann immer nur ein Dialog offen sein,
/// darum öffnen Einrichten, Passwort ändern und der Hervorhebungs-Editor erst danach.
/// </summary>
public enum SettingsFollowUp
{
    None,
    CheckForUpdates,
    EditHighlighting,
    TwoFactor,
    SecurityKeys,
    ChangeServerPassword,
    ForgetPassword,
    SyncBitwarden,
}

/// <summary>Einstellungsfenster (Werkzeuge → Einstellungen, Strg+,): alles, was man einstellt, an einem Ort.</summary>
public sealed partial class SettingsDialogViewModel : DialogViewModel
{
    public SettingsDialogViewModel(TerminalSettingsDialogViewModel terminal, string theme, bool compactToolbar, string? section = null)
    {
        Terminal = terminal;
        ThemeSystem = theme is not ("Light" or "Dark");
        ThemeLight = theme == "Light";
        ThemeDark = theme == "Dark";
        CompactToolbar = compactToolbar;
        StandardToolbar = !compactToolbar;
        SelectedSection = Sections.FirstOrDefault(s => s.Key == section) ?? Sections[0];
    }

    public override string Title => "Einstellungen";
    public override Thickness ContentPadding => new(0);

    public IReadOnlyList<SettingsSection> Sections { get; } =
    [
        new("appearance", "Darstellung", Icons.Eye),
        new("terminal", "Terminal", Icons.Terminal),
        new("security", "Sicherheit", Icons.Shield),
        new("passwords", "Passwortmanager", Icons.Key),
        new("updates", "Updates", Icons.Download),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAppearance), nameof(IsTerminal), nameof(IsSecurity), nameof(IsPasswords), nameof(IsUpdates))]
    public partial SettingsSection SelectedSection { get; set; }

    public bool IsAppearance => SelectedSection.Key == "appearance";
    public bool IsTerminal => SelectedSection.Key == "terminal";
    public bool IsSecurity => SelectedSection.Key == "security";
    public bool IsUpdates => SelectedSection.Key == "updates";
    public bool IsPasswords => SelectedSection.Key == "passwords";

    // ---- Darstellung ----
    [ObservableProperty] public partial bool ThemeSystem { get; set; }
    [ObservableProperty] public partial bool ThemeLight { get; set; }
    [ObservableProperty] public partial bool ThemeDark { get; set; }
    [ObservableProperty] public partial bool StandardToolbar { get; set; }
    [ObservableProperty] public partial bool CompactToolbar { get; set; }

    public string Theme => ThemeLight ? "Light" : ThemeDark ? "Dark" : "System";

    // ---- Terminal ----
    public TerminalSettingsDialogViewModel Terminal { get; }

    // ---- Sicherheit ----
    public bool TwoFactorSupported { get; init; }
    public bool TwoFactorEnabled { get; init; }
    public string TwoFactorStatus => TwoFactorEnabled
        ? "Eingeschaltet: Beim Start fragt IT-Desk nach dem Code aus deiner Authenticator-App."
        : "Ausgeschaltet. Mit zweitem Faktor fragt IT-Desk beim Start zusätzlich nach einem Code aus deiner Authenticator-App.";
    public string TwoFactorButton => TwoFactorEnabled ? "Ausschalten …" : "Einrichten …";

    /// <summary>Sicherheitsschlüssel (YubiKey, Windows Hello) – nur mit eingeschalteter Sperre.</summary>
    public bool SecurityKeysSupported { get; init; }
    public int SecurityKeyCount { get; init; }
    public bool CanManageSecurityKeys => TwoFactorEnabled && SecurityKeysSupported;
    public string SecurityKeyStatus => SecurityKeyCount switch
    {
        0 => "Noch keiner registriert. Mit YubiKey oder Windows Hello genügt beim Start ein Berühren statt des Codes.",
        1 => "1 Schlüssel registriert. Beim Start genügt Berühren; der Code geht weiterhin.",
        _ => $"{SecurityKeyCount} Schlüssel registriert. Beim Start genügt Berühren; der Code geht weiterhin.",
    };
    public bool IsServerSource { get; init; }
    public bool HasRememberedPassword { get; init; }

    // ---- Passwortmanager (Bitwarden) ----
    [ObservableProperty] public partial bool BitwardenEnabled { get; set; }
    [ObservableProperty] public partial string BitwardenEmail { get; set; } = "";
    [ObservableProperty] public partial string BitwardenServer { get; set; } = "";
    [ObservableProperty] public partial string BitwardenFolder { get; set; } = "IT-Desk";
    [ObservableProperty] public partial bool BitwardenWebOnly { get; set; } = true;
    [ObservableProperty] public partial bool BitwardenAll { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BitwardenCliStatus))]
    public partial string BitwardenCliPath { get; set; } = "";

    public string BitwardenCliStatus => Services.BitwardenCli.Find(BitwardenCliPath.Trim()) is { } found
        ? $"Gefunden: {found}"
        : BitwardenCliPath.Trim().Length > 0
            ? "Unter diesem Pfad liegt keine Bitwarden-CLI."
            : "Nicht gefunden. Installieren: „winget install Bitwarden.CLI“ oder von bitwarden.com/help/cli herunterladen. Danach IT-Desk neu starten.";

    public void LoadBitwarden(Services.BitwardenSettings s)
    {
        BitwardenEnabled = s.Enabled;
        BitwardenEmail = s.Email ?? "";
        BitwardenServer = s.ServerUrl ?? "";
        BitwardenFolder = s.FolderName;
        BitwardenWebOnly = s.WebOnly;
        BitwardenAll = !s.WebOnly;
        BitwardenCliPath = s.CliPath ?? "";
    }

    public void SaveBitwarden(Services.BitwardenSettings s)
    {
        s.Enabled = BitwardenEnabled;
        s.Email = BitwardenEmail.Trim() is { Length: > 0 } e ? e : null;
        s.ServerUrl = BitwardenServer.Trim() is { Length: > 0 } u ? u : null;
        s.FolderName = BitwardenFolder.Trim() is { Length: > 0 } f ? f : "IT-Desk";
        s.WebOnly = !BitwardenAll;
        s.CliPath = BitwardenCliPath.Trim() is { Length: > 0 } p ? p : null;
    }

    protected override Task<bool> ValidateAsync()
    {
        if (BitwardenEnabled && BitwardenServer.Trim() is { Length: > 0 } url && !Services.BitwardenCli.IsSafeServerUrl(url.TrimEnd('/')))
        {
            SelectedSection = Sections.First(s => s.Key == "passwords");
            Error = "Die Server-Adresse für Bitwarden muss mit https:// beginnen und darf nur Host, Port und Pfad enthalten.";
            return Task.FromResult(false);
        }
        if (BitwardenEnabled && BitwardenEmail.Trim() is { Length: > 0 } mail && !Services.BitwardenCli.IsSafeEmail(mail))
        {
            SelectedSection = Sections.First(s => s.Key == "passwords");
            Error = "Bitte eine gültige E-Mail-Adresse für Bitwarden eingeben.";
            return Task.FromResult(false);
        }
        return Task.FromResult(true);
    }

    // ---- Updates ----
    public string VersionText { get; init; } = "";
    [ObservableProperty] public partial bool BetaChannel { get; set; }
    public bool CanChangeChannel { get; init; } = true;
    public string ChannelNote => CanChangeChannel ? "" : "Der Update-Kanal ist von deiner IT fest vorgegeben.";
    public bool HasStagedUpdate { get; init; }
    [ObservableProperty] public partial bool InstallOnExit { get; set; }

    /// <summary>Was nach dem Speichern noch geöffnet werden soll.</summary>
    public SettingsFollowUp FollowUp { get; private set; }

    /// <summary>Speichert und schließt; danach öffnet das Hauptfenster den gewünschten Dialog.</summary>
    [RelayCommand]
    private void SaveAndRun(string action)
    {
        FollowUp = Enum.TryParse<SettingsFollowUp>(action, out var a) ? a : SettingsFollowUp.None;
        ConfirmCommand.Execute(null);
    }
}
