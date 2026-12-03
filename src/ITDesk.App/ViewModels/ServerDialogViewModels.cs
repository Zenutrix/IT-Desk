using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;
using ITDesk.Crypto;
using ITDesk.Data.PostgreSql;

namespace ITDesk.App.ViewModels;

/// <summary>Auswahl der Transportverschlüsselung.</summary>
public sealed record TlsOption(TlsMode Mode, string Name)
{
    public static IReadOnlyList<TlsOption> All { get; } =
    [
        new(TlsMode.VerifyFull, "Verschlüsselt, Zertifikat prüfen (empfohlen)"),
        new(TlsMode.Require, "Verschlüsselt, Zertifikat nicht prüfen"),
        new(TlsMode.Disable, "Unverschlüsselt (nur Test / localhost)"),
    ];

    public static TlsOption For(TlsMode mode) => All.First(o => o.Mode == mode);
}

public sealed record RoleOption(ServerRole Role, string Name, string Hint)
{
    public static IReadOnlyList<RoleOption> All { get; } =
    [
        new(ServerRole.ReadOnly, "Nur lesen", "Sitzungen sehen und verbinden"),
        new(ServerRole.User, "Bearbeiten", "Sitzungen, Ordner und Bibliothek ändern"),
        new(ServerRole.Admin, "Administrator", "zusätzlich Benutzer und Rechte verwalten"),
    ];

    public static RoleOption For(ServerRole role) => All.First(o => o.Role == role);
}

/// <summary>Gemeinsame Felder für Server-Adresse, Datenbank und TLS.</summary>
public abstract partial class ServerDialogBase : DialogViewModel
{
    protected ServerDialogBase(ServerProfile? preset)
    {
        if (preset is null) return;
        Host = preset.Host;
        Port = preset.Port.ToString(CultureInfo.InvariantCulture);
        Database = preset.Database;
        Tls = TlsOption.For(preset.Tls);
        _tlsChosen = true;
    }

    private bool _tlsChosen;
    private bool _autoTls;

    public IReadOnlyList<TlsOption> TlsOptions => TlsOption.All;

    [ObservableProperty]
    public partial string Host { get; set; } = "";

    /// <summary>Lokaler Server (z. B. Docker-Testserver): Verkehr verlässt den Rechner nicht, meist ohne TLS.</summary>
    public static bool IsLoopback(string host) =>
        host.Trim().ToLowerInvariant() is "localhost" or "127.0.0.1" or "::1" or "[::1]";

    partial void OnHostChanged(string value)
    {
        if (_tlsChosen) return;
        _autoTls = true;
        Tls = TlsOption.For(IsLoopback(value) ? TlsMode.Disable : TlsMode.VerifyFull);
        _autoTls = false;
    }

    partial void OnTlsChanged(TlsOption value)
    {
        if (!_autoTls) _tlsChosen = true; // Auswahl des Benutzers nicht mehr überschreiben
    }

    [ObservableProperty]
    public partial string Port { get; set; } = ServerProfile.DefaultPort.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    public partial string Database { get; set; } = "itdesk";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnencrypted))]
    public partial TlsOption Tls { get; set; } = TlsOption.All[0];

    public bool IsUnencrypted => Tls.Mode == TlsMode.Disable;

    /// <summary>Profil aus den Eingaben; bei Fehler wird <see cref="DialogViewModel.Error"/> gesetzt und null geliefert.</summary>
    protected ServerProfile? BuildProfile(string user)
    {
        var host = Host.Trim();
        if (host.Length == 0) { Error = "Bitte den Servernamen oder die IP-Adresse eingeben."; return null; }
        if (!int.TryParse(Port.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        { Error = "Der Port muss zwischen 1 und 65535 liegen."; return null; }
        var db = Database.Trim();
        if (db.Length == 0) { Error = "Bitte den Namen der Datenbank eingeben."; return null; }
        if (string.IsNullOrWhiteSpace(user)) { Error = "Bitte den Benutzernamen eingeben."; return null; }
        return new ServerProfile(host, port, db, user.Trim(), Tls.Mode);
    }

    /// <summary>Aktuelle Eingaben als Vorlage für einen anderen Dialog (ohne Prüfung).</summary>
    public ServerProfile? Draft(string user) =>
        int.TryParse(Port, out var p) && Host.Trim().Length > 0 ? new ServerProfile(Host.Trim(), p, Database.Trim(), user, Tls.Mode) : null;
}

/// <summary>Datei → Mit Server verbinden … (Team-Datenbank).</summary>
public sealed partial class ServerConnectDialogViewModel : ServerDialogBase
{
    public ServerConnectDialogViewModel(ServerProfile? preset) : base(preset)
    {
        if (preset is not null) Username = preset.Username;
        HasPreset = preset is not null;
        RememberPassword = preset is not null && Services.CredentialStore.Has(preset.ToLocation());
    }

    public override string Title => "Mit Server verbinden";
    public override string ConfirmText => "Verbinden";
    public bool HasPreset { get; }

    [ObservableProperty]
    public partial string Username { get; set; } = "";

    [ObservableProperty]
    public partial string Password { get; set; } = "";

    /// <summary>Passwort auf diesem Gerät merken (Windows: DPAPI) – dann öffnet die Datenquelle beim Start ohne Eingabe.</summary>
    [ObservableProperty]
    public partial bool RememberPassword { get; set; }

    public bool CanRemember => Services.CredentialStore.IsSupported;

    /// <summary>Server erreichbar, aber IT-Desk dort nicht eingerichtet → „Server einrichten …“ anbieten.</summary>
    [ObservableProperty]
    public partial bool NeedsSetup { get; set; }

    /// <summary>Der Benutzer möchte statt zu verbinden den Server einrichten.</summary>
    public bool SetupRequested { get; private set; }

    /// <summary>Geöffnete Datenquelle nach erfolgreicher Anmeldung.</summary>
    public PgDataSource? Opened { get; private set; }

    [RelayCommand]
    private void RequestSetup()
    {
        SetupRequested = true;
        CancelCommand.Execute(null);
    }

    protected override async Task<bool> ValidateAsync()
    {
        NeedsSetup = false;
        if (BuildProfile(Username.Trim().ToLowerInvariant()) is not { } profile) return false;
        if (Password.Length == 0) { Error = "Bitte das Passwort eingeben."; return false; }
        try
        {
            Opened = await PgDataSource.OpenAsync(profile, Password);
            if (RememberPassword && CanRemember) Services.CredentialStore.Set(Opened.Location, Password);
            else Services.CredentialStore.Forget(Opened.Location);
            Password = "";
            return true;
        }
        catch (ServerNotSetUpException ex)
        {
            Error = ex.Message + " Du kannst die Datenbank jetzt einrichten (Einrichtungskonto, z. B. postgres, nötig).";
            NeedsSetup = true;
        }
        catch (DataSourceSetupException ex)
        {
            Error = ex.Message;
            NeedsSetup = true;
        }
        catch (WrongPasswordException ex)
        {
            Error = ex.Message;
            Password = "";
        }
        catch (Exception ex) when (ex is DataSourceException or ArgumentException or InvalidDataSourceException)
        {
            Error = ex.Message;
        }
        return false;
    }
}

/// <summary>Assistent: leere PostgreSQL-Datenbank für IT-Desk einrichten (Schema, Rollen, erster Administrator).</summary>
public sealed partial class ServerSetupDialogViewModel : ServerDialogBase
{
    private readonly Func<string, Task<string?>> _pickScriptTarget;

    public ServerSetupDialogViewModel(ServerProfile? preset, Func<string, Task<string?>> pickScriptTarget) : base(preset)
    {
        _pickScriptTarget = pickScriptTarget;
        if (preset is not null && preset.Username != "postgres" && ServerProfile.IsValidLogin(preset.Username))
            AdminLogin = preset.Username;
    }

    public override string Title => "Server einrichten";
    public override string ConfirmText => "Einrichten";
    public override Avalonia.Thickness ContentPadding => new(0);

    [ObservableProperty]
    public partial string SetupUser { get; set; } = "postgres";

    [ObservableProperty]
    public partial string SetupPassword { get; set; } = "";

    [ObservableProperty]
    public partial string AdminLogin { get; set; } = "";

    [ObservableProperty]
    public partial string AdminPassword { get; set; } = "";

    [ObservableProperty]
    public partial string AdminPasswordRepeat { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AdminMask))]
    public partial bool RevealAdminPassword { get; set; }

    public char AdminMask => RevealAdminPassword ? '\0' : '●';

    /// <summary>Ergebnis der Prüfung „Verbindung prüfen“.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProbe))]
    public partial string? ProbeText { get; set; }

    [ObservableProperty]
    public partial bool ProbeOk { get; set; }

    public bool HasProbe => ProbeText is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    public partial string? ProgressText { get; set; }

    public bool HasProgress => ProgressText is not null;

    [ObservableProperty]
    public partial bool IsChecking { get; set; }

    /// <summary>Profil des neuen Administrators (für die anschließende Anmeldung).</summary>
    public ServerProfile? AdminProfile { get; private set; }

    [RelayCommand]
    private void GenerateAdminPassword()
    {
        AdminPassword = AdminPasswordRepeat = PasswordGenerator.Generate(new PasswordOptions(Length: 20));
        RevealAdminPassword = true;
    }

    [RelayCommand]
    private async Task Check()
    {
        Error = null;
        if (BuildProfile(SetupUser) is not { } profile) return;
        IsChecking = true;
        try
        {
            var probe = await PgSetup.ProbeAsync(profile, SetupPassword);
            ProbeOk = probe.CanSetUp && probe.Status is not ServerStatus.ClientTooOld;
            ProbeText = $"PostgreSQL {probe.ServerVersion}{(probe.IsSuperuser ? " · Superuser" : "")}: {probe.Hint}"
                + (probe.Status == ServerStatus.Ready ? " „Einrichten“ legt nur den Administrator an, falls angegeben." : "");
        }
        catch (Exception ex)
        {
            ProbeOk = false;
            ProbeText = ex.Message;
        }
        finally
        {
            IsChecking = false;
        }
    }

    [RelayCommand]
    private async Task SaveScript()
    {
        Error = null;
        if (!CheckAdmin()) return;
        var path = await _pickScriptTarget($"itdesk-setup-{Database.Trim()}.sql");
        if (path is null) return;
        try
        {
            await File.WriteAllTextAsync(path, PgSetup.GenerateScript(Database.Trim(), AdminLogin.Trim(), AdminPassword));
            ProbeOk = true;
            ProbeText = $"SQL-Skript gespeichert: {path}. Es enthält nur den Hash des Administrator-Passworts. Nach dem Einspielen mit „Mit Server verbinden“ als {AdminLogin.Trim()} anmelden.";
        }
        catch (Exception ex)
        {
            Error = $"Speichern fehlgeschlagen: {ex.Message}";
        }
    }

    private bool CheckAdmin()
    {
        var login = AdminLogin.Trim();
        if (!ServerProfile.IsValidLogin(login))
        { Error = "Administrator: nur Kleinbuchstaben, Ziffern, Punkt, Bindestrich und Unterstrich, beginnend mit einem Buchstaben (z. B. admin.anna)."; return false; }
        if (login == SetupUser.Trim()) { Error = "Der IT-Desk-Administrator muss ein eigenes Konto sein, nicht das Einrichtungskonto."; return false; }
        if (AdminPassword.Length < Vault.MinPasswordLength) { Error = $"Das Administrator-Passwort braucht mindestens {Vault.MinPasswordLength} Zeichen."; return false; }
        if (AdminPassword != AdminPasswordRepeat) { Error = "Die Administrator-Passwörter stimmen nicht überein."; return false; }
        return true;
    }

    /// <summary>Nur aktualisiert (kein neuer Administrator angegeben).</summary>
    public bool UpgradedOnly { get; private set; }

    protected override async Task<bool> ValidateAsync()
    {
        // Ohne Administrator-Passwort: nur Schema einrichten/aktualisieren – geht nur bei einer schon eingerichteten Datenbank.
        var withAdmin = AdminPassword.Length > 0 || AdminPasswordRepeat.Length > 0;
        if (BuildProfile(SetupUser) is not { } profile || (withAdmin && !CheckAdmin())) return false;
        if (SetupPassword.Length == 0) { Error = "Bitte das Passwort des Einrichtungskontos eingeben."; return false; }
        var progress = new Progress<string>(s => ProgressText = s);
        try
        {
            if (!withAdmin)
            {
                var probe = await PgSetup.ProbeAsync(profile, SetupPassword);
                if (probe.Status is not (ServerStatus.Ready or ServerStatus.NeedsUpgrade))
                {
                    Error = "Für eine neue Einrichtung bitte einen Administrator mit Passwort angeben.";
                    return false;
                }
            }
            await PgSetup.SetupAsync(profile, SetupPassword, withAdmin ? AdminLogin.Trim() : null, withAdmin ? AdminPassword : null, progress);
            AdminProfile = withAdmin ? profile.WithUser(AdminLogin.Trim()) : null;
            UpgradedOnly = !withAdmin;
            SetupPassword = "";
            return true;
        }
        catch (Exception ex) when (ex is DataSourceException or ArgumentException or WrongPasswordException)
        {
            ProgressText = null;
            Error = ex.Message;
            return false;
        }
    }
}

/// <summary>Eigenes Passwort ändern (Server-Datenquelle); bei der Erstanmeldung verpflichtend angeboten.</summary>
public sealed partial class ChangePasswordDialogViewModel(PgDataSource source, bool forced) : DialogViewModel
{
    public override string Title => forced ? "Eigenes Passwort festlegen" : "Passwort ändern";
    public override string ConfirmText => "Passwort ändern";
    public string Account => $"{source.Login} · {source.Profile.DisplayName}";
    public string Hint => forced
        ? "Du meldest dich zum ersten Mal mit dem Startpasswort des Administrators an. Lege jetzt ein eigenes Passwort fest – es gilt für die Anmeldung am Server und schützt deinen persönlichen Schlüssel."
        : "Das Passwort gilt für die Anmeldung am Server und schützt deinen persönlichen Schlüssel. Niemand sonst kennt es – auch der Administrator nicht.";

    [ObservableProperty]
    public partial string CurrentPassword { get; set; } = "";

    [ObservableProperty]
    public partial string NewPassword { get; set; } = "";

    [ObservableProperty]
    public partial string NewPasswordRepeat { get; set; } = "";

    protected override async Task<bool> ValidateAsync()
    {
        if (CurrentPassword.Length == 0) { Error = "Bitte das bisherige Passwort eingeben."; return false; }
        if (NewPassword.Length < Vault.MinPasswordLength) { Error = $"Das neue Passwort braucht mindestens {Vault.MinPasswordLength} Zeichen."; return false; }
        if (NewPassword != NewPasswordRepeat) { Error = "Die neuen Passwörter stimmen nicht überein."; return false; }
        try
        {
            await source.ChangeOwnPasswordAsync(CurrentPassword, NewPassword);
            // Gemerktes Passwort mitziehen, sonst schlägt die nächste automatische Anmeldung fehl.
            if (Services.CredentialStore.Has(source.Location)) Services.CredentialStore.Set(source.Location, NewPassword);
            return true;
        }
        catch (Exception ex) when (ex is WrongPasswordException or DataSourceException or ArgumentException)
        {
            Error = ex.Message;
            return false;
        }
    }
}

/// <summary>Zeile der Benutzerverwaltung.</summary>
public sealed partial class ServerUserRow : ObservableObject
{
    private readonly ServerUsersDialogViewModel _owner;
    private bool _loading = true;

    public ServerUserRow(ServerUsersDialogViewModel owner, ServerUser user, bool isSelf)
    {
        _owner = owner;
        User = user;
        IsSelf = isSelf;
        SelectedRole = RoleOption.For(user.Role);
        _loading = false;
    }

    public ServerUser User { get; private set; }
    public string Login => User.Login;
    public string Name => User.DisplayName ?? User.Login;
    public bool HasDisplayName => User.DisplayName is not null;
    public bool IsSelf { get; }
    public bool IsOther => !IsSelf;
    public string Details => (IsSelf ? "Du · " : "")
        + (User.MustChangePassword ? "Startpasswort noch nicht geändert · " : "")
        + $"angelegt {User.CreatedAt.ToLocalTime():dd.MM.yyyy} von {User.CreatedBy}";
    public IReadOnlyList<RoleOption> Roles => RoleOption.All;

    [ObservableProperty]
    public partial RoleOption SelectedRole { get; set; }

    async partial void OnSelectedRoleChanged(RoleOption oldValue, RoleOption newValue)
    {
        if (_loading || oldValue is null || oldValue == newValue) return;
        if (!await _owner.ChangeRoleAsync(this, newValue.Role))
        {
            _loading = true;
            SelectedRole = oldValue;
            _loading = false;
        }
        else
        {
            User = User with { Role = newValue.Role };
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoveText))]
    public partial bool ConfirmRemove { get; set; }

    public string RemoveText => ConfirmRemove ? "Wirklich entfernen?" : "Entfernen";

    [RelayCommand]
    private async Task Remove()
    {
        if (!ConfirmRemove) { ConfirmRemove = true; return; }
        ConfirmRemove = false;
        await _owner.RemoveAsync(this);
    }

    [RelayCommand]
    private Task ResetPassword() => _owner.ResetPasswordAsync(this);
}

/// <summary>Extras → Benutzer & Rechte … (nur Administratoren einer Server-Datenquelle).</summary>
public sealed partial class ServerUsersDialogViewModel : DialogViewModel
{
    private readonly PgDataSource _source;
    private readonly Func<string?, Task> _copy;

    public ServerUsersDialogViewModel(PgDataSource source, Func<string?, Task> copy)
    {
        _source = source;
        _copy = copy;
        NewPassword = NewStartPassword();
        _ = LoadAsync();
    }

    public override string Title => "Benutzer & Rechte";
    public override string ConfirmText => "Schließen";
    public override Avalonia.Thickness ContentPadding => new(0);
    public string SourceText => $"{_source.Profile.DisplayName} · angemeldet als {_source.Login}";

    public ObservableCollection<ServerUserRow> Users { get; } = [];
    public IReadOnlyList<RoleOption> Roles => RoleOption.All;

    [ObservableProperty]
    public partial bool IsWorking { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string? Notice { get; set; }

    public bool HasNotice => Notice is not null;

    /// <summary>Gerade vergebenes Startpasswort (einmalig angezeigt, zum Weitergeben).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIssued))]
    public partial string? IssuedPassword { get; set; }

    [ObservableProperty]
    public partial string IssuedFor { get; set; } = "";

    public bool HasIssued => IssuedPassword is not null;

    [ObservableProperty]
    public partial string NewLogin { get; set; } = "";

    [ObservableProperty]
    public partial string NewDisplayName { get; set; } = "";

    [ObservableProperty]
    public partial RoleOption NewRole { get; set; } = RoleOption.For(ServerRole.User);

    [ObservableProperty]
    public partial string NewPassword { get; set; }

    private static string NewStartPassword() => PasswordGenerator.Generate(new PasswordOptions(Length: 16, Symbols: false));

    [RelayCommand]
    private void RegeneratePassword() => NewPassword = NewStartPassword();

    [RelayCommand]
    private Task CopyIssued() => _copy(IssuedPassword);

    [RelayCommand]
    private void DismissIssued() => IssuedPassword = null;

    private async Task LoadAsync()
    {
        IsWorking = true;
        try
        {
            var users = await _source.GetUsersAsync();
            Users.Clear();
            foreach (var u in users) Users.Add(new ServerUserRow(this, u, u.Login == _source.Login));
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand]
    private async Task CreateUser()
    {
        Error = null;
        Notice = null;
        var login = NewLogin.Trim().ToLowerInvariant();
        if (!ServerProfile.IsValidLogin(login))
        { Error = "Benutzername: nur Kleinbuchstaben, Ziffern, Punkt, Bindestrich und Unterstrich, beginnend mit einem Buchstaben (z. B. anna.muster)."; return; }
        if (NewPassword.Length < Vault.MinPasswordLength) { Error = $"Das Startpasswort braucht mindestens {Vault.MinPasswordLength} Zeichen."; return; }
        await RunAsync(async () =>
        {
            await _source.CreateUserAsync(login, NewDisplayName, NewRole.Role, NewPassword);
            IssuedFor = $"Startpasswort für „{login}“";
            IssuedPassword = NewPassword;
            NewLogin = NewDisplayName = "";
            NewPassword = NewStartPassword();
            await LoadAsync();
        });
    }

    internal async Task<bool> ChangeRoleAsync(ServerUserRow row, ServerRole role)
    {
        Error = null;
        Notice = null;
        var ok = await RunAsync(() => _source.SetUserRoleAsync(row.Login, role));
        if (ok) Notice = $"„{row.Login}“ hat jetzt die Rolle „{RoleOption.For(role).Name}“.";
        return ok;
    }

    internal async Task ResetPasswordAsync(ServerUserRow row)
    {
        Error = null;
        Notice = null;
        var pw = NewStartPassword();
        await RunAsync(async () =>
        {
            await _source.ResetUserPasswordAsync(row.Login, pw);
            IssuedFor = $"Neues Startpasswort für „{row.Login}“";
            IssuedPassword = pw;
            await LoadAsync();
        });
    }

    internal async Task RemoveAsync(ServerUserRow row)
    {
        Error = null;
        Notice = "Benutzer wird entfernt und der Team-Schlüssel erneuert – alle Einträge werden neu verschlüsselt …";
        if (await RunAsync(async () => { await _source.RemoveUserAsync(row.Login); await LoadAsync(); }))
            Notice = $"„{row.Login}“ wurde entfernt. Der Team-Schlüssel wurde erneuert; „{row.Login}“ kann auch mit einem alten Schlüssel keine neuen Daten mehr lesen.";
        else
            Notice = null;
    }

    private async Task<bool> RunAsync(Func<Task> action)
    {
        IsWorking = true;
        try
        {
            await action();
            return true;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return false;
        }
        finally
        {
            IsWorking = false;
        }
    }
}
