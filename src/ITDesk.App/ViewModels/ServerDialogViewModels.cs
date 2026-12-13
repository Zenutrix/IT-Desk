using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;
using ITDesk.Crypto;
using ITDesk.Data.Server;

namespace ITDesk.App.ViewModels;

/// <summary>Auswahl der Transportverschlüsselung.</summary>
public sealed record TlsOption(TlsMode Mode, string Name)
{
    public static IReadOnlyList<TlsOption> All { get; } =
    [
        new(TlsMode.Pinned, "Verschlüsselt, Zertifikat per Fingerabdruck (empfohlen)"),
        new(TlsMode.VerifyFull, "Verschlüsselt, Zertifikat über eigene Zertifizierungsstelle"),
        new(TlsMode.Require, "Verschlüsselt, Zertifikat nicht prüfen (nicht empfohlen)"),
        new(TlsMode.Disable, "Unverschlüsselt (nur Test / localhost)"),
    ];

    public static TlsOption For(TlsMode mode) => All.First(o => o.Mode == mode);
}

/// <summary>Auswahl des Datenbankservers.</summary>
public sealed record ServerKindOption(ServerKind Kind, string Name, string Versions)
{
    /// <summary>Original-Logo des Datenbankservers.</summary>
    public Avalonia.Media.IImage? Logo => Controls.VendorLogo.For(Kind);

    public static IReadOnlyList<ServerKindOption> All { get; } =
    [
        new(ServerKind.PostgreSql, "PostgreSQL", "Version 14 bis 18"),
        new(ServerKind.SqlServer, "Microsoft SQL Server", "2016 SP1 bis 2025, auch Express"),
    ];

    public static ServerKindOption For(ServerKind kind) => All.First(o => o.Kind == kind);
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
    protected ServerDialogBase(ServerProfile? preset, ServerKind kind = ServerKind.PostgreSql)
    {
        KindOption = ServerKindOption.For(preset?.Kind ?? kind);
        Port = ServerProfile.DefaultPortFor(Kind).ToString(CultureInfo.InvariantCulture);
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
    public IReadOnlyList<ServerKindOption> KindOptions => ServerKindOption.All;

    /// <summary>Art des Datenbankservers (PostgreSQL oder SQL Server).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Kind), nameof(IsSqlServer), nameof(Product), nameof(SetupAccountHint), nameof(ConnectIntro),
        nameof(SetupIntro), nameof(SetupAccountText), nameof(ScriptToolTip), nameof(SupportedVersions))]
    public partial ServerKindOption KindOption { get; set; }

    public ServerKind Kind => KindOption.Kind;
    public bool IsSqlServer => Kind == ServerKind.SqlServer;
    public string Product => ServerProfile.ProductName(Kind);
    public string SetupAccountHint => ServerProviders.IsAvailable(Kind) ? ServerProviders.For(Kind).SetupAccount : "";
    public string SupportedVersions => ServerProviders.IsAvailable(Kind) ? "Unterstützt: " + ServerProviders.For(Kind).SupportedVersions : "";

    public string ConnectIntro => $"Team-Datenquelle auf einem {Product}-Server. Inhalte bleiben Ende-zu-Ende verschlüsselt – der Server sieht keine Passwörter oder Hosts.";

    public string SetupIntro => IsSqlServer
        ? "Bereitet eine SQL-Server-Datenbank für IT-Desk vor: eigenständige Datenbank (Contained), Schema, Rollen, Rechte und den ersten Administrator. Anleitung: docs/SQLSERVER-SETUP.md."
        : "Bereitet eine (meist leere) PostgreSQL-Datenbank für IT-Desk vor: Schema, Rollen, Rechte und den ersten Administrator. Anleitung: docs/SERVER-SETUP.md.";

    public string SetupAccountText => IsSqlServer
        ? "Konto mit sysadmin-Rechten (z. B. sa) – nötig, um Contained-Datenbanken zu erlauben und die Datenbank anzulegen. Wird nur für die Einrichtung verwendet und nicht gespeichert."
        : "Superuser (z. B. postgres) oder Eigentümer der Datenbank mit CREATEROLE. Wird nur für die Einrichtung verwendet und nicht gespeichert.";

    public string ScriptToolTip => IsSqlServer
        ? "Alternative: Skript erzeugen, das ein Datenbank-Administrator selbst mit sqlcmd oder SSMS (SQLCMD-Modus) einspielt"
        : "Alternative: Skript erzeugen, das ein Datenbank-Administrator selbst mit psql einspielt";

    partial void OnKindOptionChanged(ServerKindOption oldValue, ServerKindOption newValue)
    {
        if (oldValue is null) return;
        // Standard-Port mitwechseln, solange der Benutzer keinen eigenen eingetragen hat.
        if (Port.Trim() == ServerProfile.DefaultPortFor(oldValue.Kind).ToString(CultureInfo.InvariantCulture))
            Port = ServerProfile.DefaultPortFor(newValue.Kind).ToString(CultureInfo.InvariantCulture);
        KindChanged(oldValue.Kind, newValue.Kind);
    }

    protected virtual void KindChanged(ServerKind oldKind, ServerKind newKind) { }

    [ObservableProperty]
    public partial string Host { get; set; } = "";

    /// <summary>Lokaler Server (z. B. Docker-Testserver): Verkehr verlässt den Rechner nicht, meist ohne TLS.</summary>
    public static bool IsLoopback(string host) =>
        host.Trim().ToLowerInvariant() is "localhost" or "127.0.0.1" or "::1" or "[::1]";

    partial void OnHostChanged(string value)
    {
        if (_tlsChosen) return;
        _autoTls = true;
        Tls = TlsOption.For(IsLoopback(value) ? TlsMode.Disable : TlsMode.Pinned);
        _autoTls = false;
    }

    partial void OnTlsChanged(TlsOption value)
    {
        if (!_autoTls) _tlsChosen = true; // Auswahl des Benutzers nicht mehr überschreiben
    }

    [ObservableProperty]
    public partial string Port { get; set; } = "";

    [ObservableProperty]
    public partial string Database { get; set; } = "itdesk";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnencrypted))]
    public partial TlsOption Tls { get; set; } = TlsOption.All[0];

    public bool IsUnencrypted => Tls.Mode == TlsMode.Disable;

    // ───────────── Verbindungscode und Zertifikat ─────────────

    /// <summary>Fingerabdruck aus einem eingefügten Verbindungscode: Passt das Zertifikat dazu, ist keine Rückfrage nötig.</summary>
    private string? _codeFingerprint;

    /// <summary>Eingefügter Verbindungscode (vom Einrichtungsskript oder als Einladung vom Administrator).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCode))]
    public partial string ConnectionCodeText { get; set; } = "";

    /// <summary>Rückmeldung zum Code: erkannt (Ziel) oder unlesbar.</summary>
    [ObservableProperty]
    public partial string? CodeHint { get; set; }

    public bool HasCode => _codeFingerprint is not null;

    partial void OnConnectionCodeTextChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) { _codeFingerprint = null; CodeHint = null; return; }
        if (!ConnectionCode.TryParse(value, out var code))
        {
            _codeFingerprint = null;
            CodeHint = "Das ist kein gültiger Verbindungscode. Er beginnt mit itdesk://verbinden?";
            return;
        }
        _codeFingerprint = code.Fingerprint;
        KindOption = ServerKindOption.For(code.Kind);
        Host = code.Host;
        Port = code.Port.ToString(CultureInfo.InvariantCulture);
        Database = code.Database;
        Tls = TlsOption.For(TlsMode.Pinned);
        _tlsChosen = true;
        if (code.User is not null) CodeUser(code.User);
        CertificatePending = false;
        CodeHint = $"Erkannt: {ServerProfile.ProductName(code.Kind)} auf {code.Host}:{code.Port}, Datenbank {code.Database}. Dem Zertifikat wird vertraut, wenn der Fingerabdruck passt.";
    }

    /// <summary>Benutzername aus einer Einladung übernehmen (nur beim Verbinden).</summary>
    protected virtual void CodeUser(string user) { }

    private byte[]? _pendingCertificate;
    private ServerProfile? _pendingProfile;

    /// <summary>Das Zertifikat des Servers muss bestätigt werden (erstes Verbinden ohne Code oder geändertes Zertifikat).</summary>
    [ObservableProperty]
    public partial bool CertificatePending { get; set; }

    /// <summary>Der Server zeigte schon einmal ein anderes Zertifikat (deutlichere Warnung).</summary>
    [ObservableProperty]
    public partial bool CertificateChanged { get; set; }

    /// <summary>Fingerabdruck zum Vergleichen, in Vierergruppen.</summary>
    [ObservableProperty]
    public partial string? PendingFingerprint { get; set; }

    /// <summary>Zweite Stufe der Bestätigung: „Wirklich vertrauen?“</summary>
    [ObservableProperty]
    public partial bool TrustSecondStep { get; set; }

    /// <summary>
    /// Vor dem Verbinden: Bei „Fingerabdruck“ muss das Zertifikat des Servers vertraut sein. Passt es zum Verbindungscode,
    /// wird es still übernommen; sonst zeigt der Dialog den Fingerabdruck und fragt zweimal nach.
    /// </summary>
    protected async Task<bool> EnsureCertificateAsync(ServerProfile profile)
    {
        if (profile.Tls != TlsMode.Pinned) return true;
        var trusted = ServerCertificates.TrustedFingerprint(profile);
        if (trusted is not null && (_codeFingerprint is null || ServerCertificates.Matches(trusted, _codeFingerprint))) return true;
        byte[] der;
        try { der = await ServerCertificates.FetchAsync(profile); }
        catch (DataSourceException ex) { Error = ex.Message; return false; }
        return AcceptOrAsk(profile, der, changed: trusted is not null);
    }

    /// <summary>Server meldet ein (anderes) Zertifikat: übernehmen, wenn es zum Code passt, sonst nachfragen.</summary>
    protected bool AcceptOrAsk(ServerProfile profile, byte[] der, bool changed)
    {
        var fp = ServerCertificates.Fingerprint(der);
        if (_codeFingerprint is not null)
        {
            if (ServerCertificates.Matches(fp, _codeFingerprint))
            {
                ServerCertificates.Trust(profile, der);
                return true;
            }
            Error = "Der Server zeigt ein anderes Zertifikat als im Verbindungscode angegeben. Verbinde dich nicht und frag deinen " +
                    "Administrator: Entweder ist der Code veraltet, oder jemand schaltet sich dazwischen.";
            return false;
        }
        _pendingCertificate = der;
        _pendingProfile = profile;
        PendingFingerprint = ServerCertificates.Format(fp);
        CertificateChanged = changed;
        TrustSecondStep = false;
        CertificatePending = true;
        Error = null;
        return false;
    }

    /// <summary>Erster Klick: zweite Rückfrage zeigen. Zweiter Klick: Zertifikat merken und erneut versuchen.</summary>
    [RelayCommand]
    private async Task TrustCertificate()
    {
        if (!TrustSecondStep) { TrustSecondStep = true; return; }
        if (_pendingCertificate is null || _pendingProfile is null) return;
        ServerCertificates.Trust(_pendingProfile, _pendingCertificate);
        _pendingCertificate = null;
        _pendingProfile = null;
        CertificatePending = false;
        TrustSecondStep = false;
        await ConfirmCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void RejectCertificate()
    {
        _pendingCertificate = null;
        _pendingProfile = null;
        CertificatePending = false;
        TrustSecondStep = false;
        Error = "Nicht verbunden. Frag deinen Administrator nach dem Verbindungscode oder dem richtigen Fingerabdruck.";
    }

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
        return new ServerProfile(host, port, db, user.Trim(), Tls.Mode, Kind);
    }

    /// <summary>Aktuelle Eingaben als Vorlage für einen anderen Dialog (ohne Prüfung).</summary>
    public ServerProfile? Draft(string user) =>
        int.TryParse(Port, out var p) && Host.Trim().Length > 0 ? new ServerProfile(Host.Trim(), p, Database.Trim(), user, Tls.Mode, Kind) : null;
}

/// <summary>Mit einem Team-Server verbinden (Datenquelle → Hinzufügen → Team-Server).</summary>
public sealed partial class ServerConnectDialogViewModel : ServerDialogBase
{
    public ServerConnectDialogViewModel(ServerProfile? preset, ServerKind kind = ServerKind.PostgreSql) : base(preset, kind)
    {
        if (preset is not null) Username = preset.Username;
        HasPreset = preset is not null;
        RememberPassword = preset is not null && Services.CredentialStore.Has(preset.ToLocation());
    }

    public override string Title => "Mit Server verbinden";

    protected override void CodeUser(string user) => Username = user;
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
    public ServerDataSource? Opened { get; private set; }

    /// <summary>Die Datenbank verlangt eine neuere Programmversion (Dialog schließt, das Hauptfenster bietet das Update an).</summary>
    public ClientTooOldException? UpdateRequired { get; private set; }

    /// <summary>
    /// Die Datenbank ist älter als dieses Programm: Der Dialog schließt, das Hauptfenster führt durch die Aktualisierung und meldet
    /// danach mit <see cref="LoginAfterUpgrade"/> an (nur im Speicher, nie gespeichert).
    /// </summary>
    public SchemaOutdatedException? UpgradeRequired { get; private set; }

    public string? LoginAfterUpgrade { get; private set; }

    [RelayCommand]
    private void RequestSetup()
    {
        SetupRequested = true;
        CancelCommand.Execute(null);
    }

    /// <summary>Der Team-Schlüssel auf dem Server ist nicht über die Schlüsselkette bestätigt.</summary>
    [ObservableProperty]
    public partial bool KeyChanged { get; set; }

    /// <summary>Nur auf ausdrücklichen Wunsch: Vertrauen zurücksetzen und mit dem Schlüssel auf dem Server neu anmelden.</summary>
    [RelayCommand]
    private void TrustNewKey()
    {
        if (BuildProfile(Username.Trim().ToLowerInvariant()) is not { } profile) return;
        ServerDataSource.ForgetTeamKey(profile);
        KeyChanged = false;
        Error = "Der bisherige Team-Schlüssel ist vergessen. Klick auf „Verbinden“, um den Schlüssel auf dem Server zu übernehmen.";
    }

    /// <summary>Der Server lehnt das abgeleitete Login ab: falsches Passwort oder Konto aus einer älteren Version.</summary>
    [ObservableProperty]
    public partial bool LegacyLogin { get; set; }

    private bool _allowLegacyLogin;

    /// <summary>Nur auf ausdrücklichen Wunsch: einmal mit dem alten Verfahren anmelden und das Login dabei umstellen.</summary>
    [RelayCommand]
    private async Task AllowLegacyLogin()
    {
        _allowLegacyLogin = true;
        try { await ConfirmCommand.ExecuteAsync(null); }
        finally { _allowLegacyLogin = false; }
    }

    /// <summary>
    /// Übergang einer älteren Datenbank: Diese Benutzer würden als erster Administrator bestätigt. Erst nach ausdrücklicher
    /// Zustimmung (<see cref="ConfirmTrustUsersCommand"/>) geht die Liste an den Server.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrustUsers))]
    public partial IReadOnlyList<string>? TrustUsers { get; set; }

    public bool HasTrustUsers => TrustUsers is { Count: > 0 };

    private IReadOnlyList<string>? _confirmedUsers;

    [RelayCommand]
    private async Task ConfirmTrustUsers()
    {
        _confirmedUsers = TrustUsers;
        try { await ConfirmCommand.ExecuteAsync(null); }
        finally { _confirmedUsers = null; }
    }

    protected override async Task<bool> ValidateAsync()
    {
        if (BuildProfile(Username.Trim().ToLowerInvariant()) is not { } profile) return false;
        // Erst prüfen, dann Hinweise zurücksetzen: Sonst verschwindet der Umstellungs-Hinweis bei leerem Passwortfeld
        // (z. B. nach fehlgeschlagener Anmeldung mit gemerktem Passwort) und muss erneut ausgelöst werden.
        if (Password.Length == 0) { Error = "Bitte das Passwort eingeben."; return false; }
        NeedsSetup = false;
        KeyChanged = false;
        LegacyLogin = false;
        var confirmed = _confirmedUsers;
        TrustUsers = null;
        if (!await EnsureCertificateAsync(profile)) return false;
        try
        {
            Opened = await ServerDataSource.OpenAsync(profile, Password, allowLegacyLogin: _allowLegacyLogin, confirmedUsers: confirmed);
            if (RememberPassword && CanRemember) Services.CredentialStore.Set(Opened.Location, Password);
            else Services.CredentialStore.Forget(Opened.Location);
            Password = "";
            return true;
        }
        catch (ServerNotSetUpException ex)
        {
            Error = ex.Message + $" Du kannst die Datenbank jetzt einrichten (Einrichtungskonto, z. B. {SetupAccountHint}, nötig).";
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
        catch (ClientTooOldException ex)
        {
            Password = "";
            UpdateRequired = ex;
            CancelCommand.Execute(null);
        }
        catch (SchemaOutdatedException ex)
        {
            UpgradeRequired = ex;
            LoginAfterUpgrade = Password;
            Password = "";
            CancelCommand.Execute(null);
        }
        catch (TeamKeyChangedException ex)
        {
            Error = ex.Message;
            KeyChanged = true;
        }
        catch (LegacyLoginException ex)
        {
            Error = ex.Message;
            LegacyLogin = true;
        }
        catch (StartTrustRequiredException ex)
        {
            Error = ex.Message;
            TrustUsers = ex.Logins;
        }
        catch (ServerCertificateException ex) when (ex.Presented is not null)
        {
            if (AcceptOrAsk(profile, ex.Presented, ex.Changed)) return await ValidateAsync();
            if (CertificatePending) Error = ex.Message;
        }
        catch (Exception ex) when (ex is DataSourceException or ArgumentException or InvalidDataSourceException)
        {
            Error = ex.Message;
        }
        return false;
    }
}

/// <summary>Datenquellen verwalten → Bearbeiten: Server, Port, Datenbank, Benutzer und TLS ändern (ohne zu verbinden).</summary>
public sealed partial class ServerEditDialogViewModel : ServerDialogBase
{
    public ServerEditDialogViewModel(ServerProfile profile) : base(profile) => Username = profile.Username;

    public override string Title => "Datenquelle bearbeiten";
    public override string ConfirmText => "Speichern";

    [ObservableProperty]
    public partial string Username { get; set; } = "";

    /// <summary>Geänderte Verbindung nach „Speichern“.</summary>
    public ServerProfile? Changed { get; private set; }

    protected override Task<bool> ValidateAsync()
    {
        Changed = BuildProfile(Username.Trim().ToLowerInvariant());
        return Task.FromResult(Changed is not null);
    }
}

/// <summary>Schritte des Einrichtungs-Assistenten.</summary>
public enum SetupStep { Server, Account, Admin, Upgrade }

/// <summary>Ein Punkt der Schrittanzeige im Kopf des Assistenten.</summary>
public sealed record SetupStepItem(string Number, string Label, bool IsCurrent, bool IsDone);

/// <summary>
/// Geführter Assistent: Datenbank für IT-Desk einrichten (Schema, Rollen, erster Administrator) oder eine eingerichtete
/// Datenbank auf den aktuellen Schema-Stand bringen. Schritte: Server → Einrichtungskonto (prüft automatisch) →
/// Administrator bzw. Aktualisieren, je nachdem, was die Prüfung ergibt.
/// </summary>
public sealed partial class ServerSetupDialogViewModel : ServerDialogBase
{
    private readonly Func<string, Task<string?>> _pickScriptTarget;

    /// <param name="upgrade">Aus der Anmeldung heraus: Datenbank ist veraltet, Serverangaben stehen schon fest.</param>
    public ServerSetupDialogViewModel(ServerProfile? preset, Func<string, Task<string?>> pickScriptTarget, ServerKind kind = ServerKind.PostgreSql,
        bool upgrade = false)
        : base(preset, kind)
    {
        _pickScriptTarget = pickScriptTarget;
        IsUpgradeMode = upgrade && preset is not null;
        SetupUser = SetupAccountHint;
        if (preset is not null && preset.Username != SetupUser && ServerProfile.IsValidLogin(preset.Username))
            AdminLogin = preset.Username;
        else
            AdminLogin = SuggestAdminLogin();
        RememberPassword = Services.CredentialStore.IsSupported;
        Step = IsUpgradeMode ? SetupStep.Account : SetupStep.Server;
    }

    /// <summary>Vorschlag für den ersten Administrator aus dem Windows-Benutzernamen, z. B. <c>admin.anna</c>.</summary>
    private static string SuggestAdminLogin()
    {
        var name = new string(Environment.UserName.ToLowerInvariant().Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-').ToArray());
        var login = name.Length > 0 && name[0] is >= 'a' and <= 'z' ? "admin." + name : "itdesk.admin";
        return ServerProfile.IsValidLogin(login) ? login : "itdesk.admin";
    }

    protected override void KindChanged(ServerKind oldKind, ServerKind newKind)
    {
        // Einrichtungskonto mitwechseln (postgres <-> sa), solange es der Standard war.
        if (SetupUser.Trim() == ServerProviders.For(oldKind).SetupAccount) SetupUser = SetupAccountHint;
        ProbeText = null;
    }

    public bool IsUpgradeMode { get; }

    public override string Title => IsUpgradeMode ? "Datenbank aktualisieren" : "Server einrichten";
    public override Avalonia.Thickness ContentPadding => new(0);

    // ───────────── Schritte ─────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStepServer), nameof(IsStepAccount), nameof(IsStepAdmin), nameof(IsStepUpgrade), nameof(CanGoBack),
        nameof(PrimaryText), nameof(StepTitle), nameof(StepHint), nameof(Steps), nameof(ShowScriptButton))]
    public partial SetupStep Step { get; set; }

    public bool IsStepServer => Step == SetupStep.Server;
    public bool IsStepAccount => Step == SetupStep.Account;
    public bool IsStepAdmin => Step == SetupStep.Admin;
    public bool IsStepUpgrade => Step == SetupStep.Upgrade;
    public bool CanGoBack => Step != SetupStep.Server && !(IsUpgradeMode && Step == SetupStep.Account);

    public string PrimaryText => Step switch
    {
        SetupStep.Server => "Weiter",
        SetupStep.Account => "Prüfen und weiter",
        SetupStep.Upgrade => "Jetzt aktualisieren",
        _ => IsAlreadySetUp ? (AdminPassword.Length > 0 ? "Administrator anlegen" : "Fertig") : "Einrichten",
    };

    public string StepTitle => Step switch
    {
        SetupStep.Server => "Wo läuft der Datenbankserver?",
        SetupStep.Account => IsUpgradeMode ? "Mit dem Einrichtungskonto anmelden" : "Mit welchem Konto darf IT-Desk einrichten?",
        SetupStep.Upgrade => "Diese Änderungen werden eingespielt",
        _ => IsAlreadySetUp ? "IT-Desk ist hier schon eingerichtet" : "Dein IT-Desk-Administrator",
    };

    public string StepHint => Step switch
    {
        SetupStep.Server => $"Server, Port und Name der Datenbank. Gibt es die Datenbank noch nicht, legt IT-Desk sie an.",
        SetupStep.Account => IsUpgradeMode
            ? $"Die Datenbank „{Database}“ auf {Host} ist älter als diese IT-Desk-Version und muss einmal aktualisiert werden. Dafür braucht es das Einrichtungskonto des Datenbankservers ({SetupAccountHint} o. Ä.). Hast du es nicht, brich ab und bitte die zuständige Person – bis dahin öffnet IT-Desk die Datenbank nicht."
            : SetupAccountText,
        SetupStep.Upgrade => "Alles läuft in einer einzigen Transaktion: Klappt etwas nicht, bleibt die Datenbank unverändert. Eure Einträge bleiben erhalten.",
        _ => IsAlreadySetUp
            ? "Die Datenbank ist eingerichtet und aktuell. Du kannst hier einen weiteren Administrator anlegen oder mit „Fertig“ schließen."
            : "Eigenes Konto für die tägliche Arbeit. Sein Passwort schützt auch seinen persönlichen Schlüssel, bei der ersten Anmeldung entsteht der Team-Schlüssel. Weitere Benutzer legst du danach unter Team → Benutzer & Rechte an.",
    };

    public IReadOnlyList<SetupStepItem> Steps
    {
        get
        {
            var third = Step == SetupStep.Upgrade || IsUpgradeMode ? "Aktualisieren" : "Administrator";
            var order = new[] { SetupStep.Server, SetupStep.Account, Step == SetupStep.Upgrade ? SetupStep.Upgrade : SetupStep.Admin };
            var labels = new[] { "Server", "Einrichtungskonto", third };
            var current = Array.IndexOf(order, Step);
            return [.. labels.Select((l, i) => new SetupStepItem((i + 1).ToString(CultureInfo.InvariantCulture), l, i == current, i < current))];
        }
    }

    public bool ShowScriptButton => Step == SetupStep.Admin && !IsAlreadySetUp || ShowScriptOffer;

    /// <summary>Das Einrichtungskonto darf nicht einrichten – das Skript für den DBA ist der andere Weg.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowScriptButton))]
    public partial bool ShowScriptOffer { get; set; }

    [RelayCommand]
    private void Back()
    {
        if (!CanGoBack || IsBusy) return;
        Error = null;
        ProgressText = null;
        Step = Step == SetupStep.Account ? SetupStep.Server : SetupStep.Account;
    }

    // ───────────── Eingaben ─────────────

    /// <summary>Administrator-Passwort auf diesem Gerät merken (nach der Einrichtung direkt angemeldet, beim Start ohne Eingabe).</summary>
    [ObservableProperty]
    public partial bool RememberPassword { get; set; }

    public bool CanRemember => Services.CredentialStore.IsSupported;

    /// <summary>Passwort des neuen Administrators für die anschließende Anmeldung.</summary>
    public string? AdminPasswordForLogin { get; private set; }

    [ObservableProperty]
    public partial string SetupUser { get; set; } = "";

    [ObservableProperty]
    public partial string SetupPassword { get; set; } = "";

    [ObservableProperty]
    public partial string AdminLogin { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrimaryText))]
    public partial string AdminPassword { get; set; } = "";

    [ObservableProperty]
    public partial string AdminPasswordRepeat { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AdminMask))]
    public partial bool RevealAdminPassword { get; set; }

    public char AdminMask => RevealAdminPassword ? '\0' : '●';

    /// <summary>Ergebnis der Prüfung des Einrichtungskontos (Version, Rechte).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProbe))]
    public partial string? ProbeText { get; set; }

    [ObservableProperty]
    public partial bool ProbeOk { get; set; }

    public bool HasProbe => ProbeText is not null;

    /// <summary>Die Datenbank ist schon eingerichtet und aktuell (Administrator anlegen ist dann freiwillig).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrimaryText), nameof(StepTitle), nameof(StepHint), nameof(ShowScriptButton))]
    public partial bool IsAlreadySetUp { get; set; }

    /// <summary>Die Datenbank existiert noch nicht und wird angelegt.</summary>
    [ObservableProperty]
    public partial bool CreatesDatabase { get; set; }

    /// <summary>Ausstehende Schema-Änderungen (Schritt „Aktualisieren“).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LocksOutOlderClients))]
    public partial IReadOnlyList<SchemaChange> UpgradeChanges { get; set; } = [];

    public bool LocksOutOlderClients => UpgradeChanges.Any(c => c.LocksOutOlderClients);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    public partial string? ProgressText { get; set; }

    public bool HasProgress => ProgressText is not null;

    /// <summary>Profil des neuen Administrators (für die anschließende Anmeldung).</summary>
    public ServerProfile? AdminProfile { get; private set; }

    /// <summary>Nur aktualisiert bzw. schon aktuell (kein neuer Administrator angelegt).</summary>
    public bool UpgradedOnly { get; private set; }

    [RelayCommand]
    private void GenerateAdminPassword()
    {
        AdminPassword = AdminPasswordRepeat = PasswordGenerator.Generate(new PasswordOptions(Length: 20));
        RevealAdminPassword = true;
    }

    [RelayCommand]
    private async Task SaveScript()
    {
        Error = null;
        if (!CheckAdmin()) return;
        var path = await _pickScriptTarget(ServerProviders.For(Kind).ScriptFileName);
        if (path is null) return;
        try
        {
            var login = AdminLogin.Trim();
            var script = await Task.Run(() => ServerProviders.For(Kind).GenerateScript(Database.Trim(), login, AdminPassword));
            await File.WriteAllTextAsync(path, script);
            ProbeOk = true;
            if (IsSqlServer)
            {
                // Der DBA bekommt nur das abgeleitete Login-Passwort, nie das Passwort des Administrators.
                var dbPassword = await Task.Run(() => ITDesk.Crypto.DbCredential.Derive(AdminPassword, login));
                ProbeText = $"SQL-Skript gespeichert: {path}. Der DBA übergibt beim Ausführen dieses Login-Passwort: sqlcmd -v ITDESK_ADMIN_PASSWORD=\"{dbPassword}\". " +
                            $"Es ist aus deinem Passwort abgeleitet und verrät es nicht. Danach mit „Mit Server verbinden“ als {login} mit deinem eigenen Passwort anmelden.";
            }
            else
                ProbeText = $"SQL-Skript gespeichert: {path}. Es enthält nur einen Hash, der aus deinem Passwort abgeleitet ist. Nach dem Einspielen mit „Mit Server verbinden“ als {login} anmelden.";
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
        if (string.Equals(login, SetupUser.Trim(), StringComparison.OrdinalIgnoreCase)) { Error = "Der IT-Desk-Administrator muss ein eigenes Konto sein, nicht das Einrichtungskonto."; return false; }
        if (AdminPassword.Length < Vault.MinPasswordLength) { Error = $"Das Administrator-Passwort braucht mindestens {Vault.MinPasswordLength} Zeichen."; return false; }
        if (AdminPassword != AdminPasswordRepeat) { Error = "Die Administrator-Passwörter stimmen nicht überein."; return false; }
        return true;
    }

    protected override async Task<bool> ValidateAsync()
    {
        switch (Step)
        {
            case SetupStep.Server:
                if (BuildProfile(SetupUser.Trim().Length > 0 ? SetupUser : SetupAccountHint) is not { } serverProfile) return false;
                if (!await EnsureCertificateAsync(serverProfile)) return false;
                ProbeText = null;
                Step = SetupStep.Account;
                return false;

            case SetupStep.Account:
                return await ProbeAndAdvanceAsync();

            case SetupStep.Upgrade:
                return await RunSetupAsync(withAdmin: false);

            default:
                var withAdmin = !IsAlreadySetUp || AdminPassword.Length > 0 || AdminPasswordRepeat.Length > 0;
                if (!withAdmin)
                {
                    UpgradedOnly = true;
                    SetupPassword = "";
                    return true;
                }
                if (!CheckAdmin()) return false;
                return await RunSetupAsync(withAdmin: true);
        }
    }

    /// <summary>Prüft das Einrichtungskonto und wählt den nächsten Schritt nach dem Zustand der Datenbank.</summary>
    private async Task<bool> ProbeAndAdvanceAsync()
    {
        if (BuildProfile(SetupUser) is not { } profile) return false;
        if (SetupPassword.Length == 0) { Error = "Bitte das Passwort des Einrichtungskontos eingeben."; return false; }
        ShowScriptOffer = false;
        ProgressText = "Verbindung wird geprüft …";
        ServerProbe probe;
        try
        {
            probe = await ServerProviders.For(Kind).ProbeAsync(profile, SetupPassword);
        }
        catch (Exception ex) when (ex is DataSourceException or ArgumentException or WrongPasswordException)
        {
            ProgressText = null;
            ProbeOk = false;
            ProbeText = null;
            Error = ex.Message;
            return false;
        }
        ProgressText = null;
        var version = IsSqlServer ? probe.ServerVersion : $"PostgreSQL {probe.ServerVersion}";
        ProbeText = $"{version}{(probe.IsSuperuser ? (IsSqlServer ? " · sysadmin" : " · Superuser") : "")} – {probe.Hint}";

        if (probe.Status == ServerStatus.ClientTooOld)
        {
            ProbeOk = false;
            Error = probe.Hint;
            return false;
        }
        if (!probe.CanSetUp)
        {
            ProbeOk = false;
            ShowScriptOffer = !IsUpgradeMode && probe.Status is ServerStatus.NotSetUp or ServerStatus.DatabaseMissing;
            Error = (probe.Hint ?? "Dieses Konto darf IT-Desk nicht einrichten.")
                    + (ShowScriptOffer ? " Alternativ kann ein Datenbank-Administrator das SQL-Skript einspielen." : "");
            return false;
        }
        ProbeOk = true;
        switch (probe.Status)
        {
            case ServerStatus.NeedsUpgrade:
                UpgradeChanges = [.. ServerProviders.For(Kind).SchemaChanges.Where(c => c.Version > probe.SchemaVersion)];
                Step = SetupStep.Upgrade;
                return false;
            case ServerStatus.Ready when IsUpgradeMode:
                // Inzwischen hat jemand anderes aktualisiert: nichts zu tun, gleich anmelden.
                UpgradedOnly = true;
                SetupPassword = "";
                return true;
            case ServerStatus.Ready:
                IsAlreadySetUp = true;
                CreatesDatabase = false;
                Step = SetupStep.Admin;
                return false;
            default:
                IsAlreadySetUp = false;
                CreatesDatabase = probe.Status == ServerStatus.DatabaseMissing;
                Step = SetupStep.Admin;
                return false;
        }
    }

    private async Task<bool> RunSetupAsync(bool withAdmin)
    {
        if (BuildProfile(SetupUser) is not { } profile) return false;
        if (SetupPassword.Length == 0) { Error = "Bitte das Passwort des Einrichtungskontos eingeben."; Step = SetupStep.Account; return false; }
        var progress = new Progress<string>(s => ProgressText = s);
        try
        {
            ProgressText = withAdmin ? "Einrichtung startet …" : "Aktualisierung startet …";
            await ServerProviders.For(Kind).SetupAsync(profile, SetupPassword, withAdmin ? AdminLogin.Trim() : null, withAdmin ? AdminPassword : null, progress);
            AdminProfile = withAdmin ? profile.WithUser(AdminLogin.Trim()) : null;
            AdminPasswordForLogin = withAdmin ? AdminPassword : null;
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
public sealed partial class ChangePasswordDialogViewModel(ServerDataSource source, bool forced) : DialogViewModel
{
    public override string Title => forced ? "Eigenes Passwort festlegen" : "Passwort ändern";
    public override string ConfirmText => "Passwort ändern";
    public string Account => $"{source.Login} · {source.Profile.DisplayName}";
    public string Hint => forced
        ? "Du meldest dich zum ersten Mal mit dem Startpasswort des Administrators an. Lege jetzt ein eigenes Passwort fest – es gilt für die Anmeldung am Server und schützt deinen persönlichen Schlüssel."
        : "Das Passwort gilt für die Anmeldung am Server und schützt deinen persönlichen Schlüssel. Niemand sonst kennt es – auch der Administrator nicht.";

    /// <summary>„Mein Konto“: eigener Fingerabdruck, den man beim Befördern zum Administrator nennt.</summary>
    public string? Fingerprint => source.OwnFingerprint;
    public bool HasFingerprint => Fingerprint is not null;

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

    // ── Administrator-Bestätigung ──
    public bool IsAdminRow => User.Role == ServerRole.Admin;
    public string? AdminStatus => !IsAdminRow ? null
        : User.ConfirmedAdmin ? $"Bestätigter Administrator · Fingerabdruck {User.Fingerprint}"
        // Den Fingerabdruck eines unbestätigten Kontos nicht zeigen: Er stammt aus der Datenbank und soll vom Benutzer selbst kommen.
        : User.Fingerprint is not null ? "Noch nicht bestätigt · Lass dir den Fingerabdruck vom Benutzer nennen"
        : "Noch nicht bestätigt · Fingerabdruck entsteht bei der ersten Anmeldung";
    public bool HasAdminStatus => AdminStatus is not null;
    public bool NeedsConfirmation => IsAdminRow && !User.ConfirmedAdmin;
    public Avalonia.Media.FontWeight StatusWeight => NeedsConfirmation ? Avalonia.Media.FontWeight.SemiBold : Avalonia.Media.FontWeight.Normal;

    /// <summary>Bestätigen geht, wenn ein Fingerabdruck vorliegt und das eigene Konto bestätigt ist.</summary>
    public bool CanConfirm => NeedsConfirmation && User.Fingerprint is not null && IsOther && _owner.CanSign;

    /// <summary>Fingerabdruck, den der Benutzer selbst nennt (nicht vom Bildschirm abschreiben).</summary>
    [ObservableProperty]
    public partial string ConfirmFingerprint { get; set; } = "";

    [RelayCommand]
    private Task Confirm() => _owner.ConfirmAdminAsync(this, ConfirmFingerprint);
    public IReadOnlyList<RoleOption> Roles => RoleOption.All;

    /// <summary>Die eigene Rolle ändert ein anderer Administrator (sonst entfielen die eigenen Bestätigungen).</summary>
    public bool CanChangeRole => IsOther;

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

/// <summary>Team → Benutzer & Rechte … (nur Administratoren einer Server-Datenquelle).</summary>
public sealed partial class ServerUsersDialogViewModel : DialogViewModel
{
    private readonly ServerDataSource _source;
    private readonly Func<string?, Task> _copy;
    private readonly Func<string, Task>? _copyPlain;

    /// <summary>Download-Seite für Einladungen.</summary>
    public const string DownloadUrl = "https://schoepf-tirol.at/Project/IT%20Desk/download.html";

    public ServerUsersDialogViewModel(ServerDataSource source, Func<string?, Task> copy, Func<string, Task>? copyPlain = null)
    {
        _source = source;
        _copy = copy;
        _copyPlain = copyPlain;
        NewPassword = NewStartPassword();
        _ = LoadAsync();
    }

    public override string Title => "Benutzer & Rechte";
    public override string ConfirmText => "Schließen";
    public override Avalonia.Thickness ContentPadding => new(0);
    public string SourceText => $"{_source.Profile.DisplayName} · angemeldet als {_source.Login}";

    /// <summary>Eigenes Konto darf signieren (Benutzer anlegen, zurücksetzen, Rollen ändern, entfernen, bestätigen).</summary>
    public bool CanSign => _source.IsConfirmedAdmin;
    public bool CannotSign => !CanSign;

    /// <summary>Mit nur einem bestätigten Administrator gibt es nach dessen Ausfall keinen Weg zurück außer neu einzurichten.</summary>
    public bool FewConfirmedAdmins => CanSign && Users.Count(u => u.User.ConfirmedAdmin) < 2;
    public string OwnFingerprintText => _source.OwnFingerprint is { } fp ? $"Dein Fingerabdruck: {fp}" : "";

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

    /// <summary>Login, für das gerade ein Startpasswort vergeben wurde (für die Einladung).</summary>
    private string? _issuedLogin;

    /// <summary>
    /// Einladung zum Weitergeben: Download, Verbindungscode mit Login, Ablauf. Ohne Passwort – das geht getrennt weiter.
    /// Nur mit angeheftetem Zertifikat (sonst gäbe es keinen Fingerabdruck für den Code).
    /// </summary>
    public string? InvitationText => _issuedLogin is { } login && Invitation(_source.Profile, login) is { } code
        ? $"""
          Du hast Zugang zur IT-Desk-Datenbank „{_source.Profile.Database}“.

          1. IT-Desk installieren: {DownloadUrl}
          2. In IT-Desk: Team-Server → „Mit vorhandener Team-Datenbank verbinden“ und diesen Verbindungscode einfügen:
             {code}
          3. Mit deinem Startpasswort anmelden (bekommst du getrennt) und ein eigenes Passwort festlegen.
          """
        : null;

    public bool HasInvitation => InvitationText is not null;

    internal static string? Invitation(ServerProfile profile, string login) =>
        profile.Tls == TlsMode.Pinned && ServerCertificates.TrustedFingerprint(profile) is { } fp
            ? new ConnectionCode(profile.Kind, profile.Host, profile.Port, profile.Database, fp, login).ToString()
            : null;

    [RelayCommand]
    private async Task CopyInvitation()
    {
        if (InvitationText is not { } text) return;
        if (_copyPlain is not null) await _copyPlain(text);
        else await _copy(text);
        Notice = "Einladung kopiert. Schick sie per Mail oder Chat, das Startpasswort getrennt (z. B. mündlich oder per SMS).";
    }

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
            OnPropertyChanged(nameof(CanSign));
            OnPropertyChanged(nameof(CannotSign));
            OnPropertyChanged(nameof(FewConfirmedAdmins));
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
            _issuedLogin = login;
            IssuedPassword = NewPassword;
            OnPropertyChanged(nameof(InvitationText));
            OnPropertyChanged(nameof(HasInvitation));
            NewLogin = NewDisplayName = "";
            NewPassword = NewStartPassword();
            await LoadAsync();
        });
    }

    internal async Task<bool> ChangeRoleAsync(ServerUserRow row, ServerRole role)
    {
        Error = null;
        Notice = null;
        var wasAdmin = row.User.Role == ServerRole.Admin;
        var ok = await RunAsync(() => _source.SetUserRoleAsync(row.Login, role));
        if (!ok) return false;
        Notice = role == ServerRole.Admin && !wasAdmin
            ? $"„{row.Login}“ ist jetzt Administrator, muss aber noch bestätigt werden: Lass dir den Fingerabdruck von „{row.Login}“ nennen " +
              "(steht bei ihm unter Passwort ändern → Mein Konto) und trag ihn in seiner Zeile ein."
            : $"„{row.Login}“ hat jetzt die Rolle „{RoleOption.For(role).Name}“.";
        await LoadAsync();
        return true;
    }

    internal async Task ConfirmAdminAsync(ServerUserRow row, string fingerprint)
    {
        Error = null;
        Notice = null;
        if (string.IsNullOrWhiteSpace(fingerprint)) { Error = $"Bitte den Fingerabdruck eintragen, den dir „{row.Login}“ nennt."; return; }
        if (await RunAsync(async () => { await _source.ConfirmAdminAsync(row.Login, fingerprint); await LoadAsync(); }))
            Notice = $"„{row.Login}“ ist jetzt bestätigter Administrator.";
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
            _issuedLogin = row.Login;
            IssuedPassword = pw;
            OnPropertyChanged(nameof(InvitationText));
            OnPropertyChanged(nameof(HasInvitation));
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
