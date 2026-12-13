using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Media;
using ITDesk.App.Controls;
using ITDesk.Core;
using ITDesk.Crypto;
using ITDesk.Protocols.Ssh;

namespace ITDesk.App.ViewModels;

/// <summary>Basis für Dialoge, die als Overlay im Hauptfenster erscheinen.</summary>
public abstract partial class DialogViewModel : ViewModelBase
{
    private readonly TaskCompletionSource<bool> _result = new();

    public Task<bool> Result => _result.Task;
    public abstract string Title { get; }
    public virtual string ConfirmText => "Speichern";
    public virtual bool IsDanger => false;

    /// <summary>Innenabstand des Dialograhmens; große Dialoge mit eigener Kopf-/Fußzeile setzen 0.</summary>
    public virtual Avalonia.Thickness ContentPadding => new(24, 20);

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    public partial bool IsBusy { get; set; }

    private bool CanConfirm() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task Confirm()
    {
        Error = null;
        IsBusy = true;
        try
        {
            if (await ValidateAsync()) _result.TrySetResult(true);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => _result.TrySetResult(false);

    /// <summary>Prüft die Eingaben. Bei Fehler <see cref="Error"/> setzen und false liefern.</summary>
    protected virtual Task<bool> ValidateAsync() => Task.FromResult(true);
}

/// <summary>Neue Datei anlegen (Passwort + Bestätigung) oder Datei entsperren.</summary>
public sealed partial class PasswordDialogViewModel : DialogViewModel
{
    private readonly Func<string, Task<string?>>? _unlock;

    private PasswordDialogViewModel(string filePath, bool isCreate, Func<string, Task<string?>>? unlock, bool isBackup = false)
    {
        FilePath = filePath;
        IsCreate = isCreate;
        _unlock = unlock;
        IsBackup = isBackup;
    }

    /// <summary>Passwort für eine neue Sicherung bzw. zum Entsperren einer Sicherung, die eingespielt werden soll.</summary>
    public static PasswordDialogViewModel ForBackup(string path) => new(path, true, null, isBackup: true);
    public static PasswordDialogViewModel ForRestore(string path, Func<string, Task<string?>> unlock) => new(path, false, unlock, isBackup: true);

    /// <summary>Sicherung: nichts merken, eigene Texte.</summary>
    public bool IsBackup { get; }

    /// <summary>Dialog zum Anlegen einer neuen Datei.</summary>
    public static PasswordDialogViewModel ForCreate(string path) => new(path, true, null);

    /// <summary>Dialog zum Entsperren; <paramref name="unlock"/> liefert eine Fehlermeldung oder null bei Erfolg.</summary>
    public static PasswordDialogViewModel ForUnlock(string path, Func<string, Task<string?>> unlock) => new(path, false, unlock);

    public string FilePath { get; }
    public string FileName => Path.GetFileName(FilePath);
    public bool IsCreate { get; }
    public override string Title => (IsBackup, IsCreate) switch
    {
        (true, true) => "Sicherung erstellen",
        (true, false) => "Sicherung einspielen",
        (false, true) => "Neue IT-Desk-Datei",
        _ => "Datei entsperren",
    };
    public override string ConfirmText => (IsBackup, IsCreate) switch
    {
        (true, true) => "Sichern",
        (true, false) => "Weiter",
        (false, true) => "Anlegen",
        _ => "Entsperren",
    };
    public string Hint => (IsBackup, IsCreate) switch
    {
        (true, true) => "Die Sicherung enthält alles, auch Passwörter, Einmalcodes, SSH-Schlüssel und Anhänge. Sie wird mit diesem " +
            "Passwort verschlüsselt (Argon2id, AES-256) und lässt sich in IT-Desk wie jede Datei öffnen. Ohne das Passwort ist sie " +
            "wertlos – es kann nicht wiederhergestellt werden.",
        (true, false) => "Gib das Passwort der Sicherung ein.",
        (false, true) => "Das Master-Passwort verschlüsselt alle Inhalte der Datei. Es kann nicht wiederhergestellt werden – gut aufbewahren!",
        _ => "Gib das Master-Passwort für diese Datei ein.",
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StrengthText))]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial string PasswordRepeat { get; set; } = "";

    /// <summary>Master-Passwort auf diesem Gerät merken (Windows: DPAPI) – dann öffnet die Datei beim Start ohne Eingabe.</summary>
    [ObservableProperty]
    public partial bool RememberPassword { get; set; }

    public bool CanRemember => !IsBackup && Services.CredentialStore.IsSupported;

    public string StrengthText
    {
        get
        {
            if (!IsCreate || Password.Length == 0) return "";
            var classes = new[] { Password.Any(char.IsLower), Password.Any(char.IsUpper), Password.Any(char.IsDigit), Password.Any(c => !char.IsLetterOrDigit(c)) }.Count(b => b);
            return Password.Length < Vault.MinPasswordLength ? $"Zu kurz (mindestens {Vault.MinPasswordLength} Zeichen)"
                : Password.Length >= 16 && classes >= 3 ? "Stark"
                : Password.Length >= 12 && classes >= 2 ? "Gut"
                : "Schwach – länger oder gemischter wählen";
        }
    }

    protected override async Task<bool> ValidateAsync()
    {
        if (IsCreate)
        {
            if (Password.Length < Vault.MinPasswordLength) { Error = $"Das Master-Passwort braucht mindestens {Vault.MinPasswordLength} Zeichen."; return false; }
            if (Password != PasswordRepeat) { Error = "Die Passwörter stimmen nicht überein."; return false; }
            return true;
        }

        if (Password.Length == 0) { Error = "Bitte Master-Passwort eingeben."; return false; }
        var error = await _unlock!(Password);
        if (error is null) return true;
        Error = error;
        Password = "";
        return false;
    }
}

public sealed partial class FolderDialogViewModel : DialogViewModel
{
    public FolderDialogViewModel(bool isNew, string name, IReadOnlyList<FolderOption> parents, FolderOption selected, string? icon = null, string? color = null)
    {
        IsNew = isNew;
        Name = name;
        Parents = parents;
        SelectedParent = selected;
        IconChoices = IconCatalog.ChoicesWithDefault(Icons.FolderClosed, "Ordner (Standard)");
        ColorChoices = IconCatalog.ColorsWithDefault(IconCatalog.FolderDefault);
        SelectedIcon = IconChoices.FirstOrDefault(c => c.Key == icon) ?? IconChoices[0];
        SelectedColor = ColorChoices.FirstOrDefault(c => c.Key == color) ?? ColorChoices[0];
    }

    public IReadOnlyList<IconChoice> IconChoices { get; }
    public IReadOnlyList<ColorChoice> ColorChoices { get; }

    // ---- Hervorhebung für SSH-Sitzungen im Ordner ----

    public IReadOnlyList<HighlightOption> HighlightOptions { get; private set; } = [];
    public bool HasHighlightOptions => HighlightOptions.Count > 0;
    [ObservableProperty] public partial HighlightOption? SelectedHighlight { get; set; }

    /// <summary>Auswahl der Regelsets anbieten (vor dem Anzeigen aufrufen).</summary>
    public void SetHighlight(IReadOnlyList<HighlightSet> sets, HighlightMode mode, Guid? setId)
    {
        HighlightOptions = [new HighlightOption(HighlightMode.Default, null, "Wie übergeordneter Ordner bzw. Standard"),
            new HighlightOption(HighlightMode.Off, null, "Keine Hervorhebung"),
            .. sets.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(s => new HighlightOption(HighlightMode.Set, s.Id, s.IsPersonal ? $"{s.Name} (persönlich)" : s.Name))];
        SelectedHighlight = HighlightOptions.FirstOrDefault(o => o.Mode == mode && o.Id == (mode == HighlightMode.Set ? setId : null)) ?? HighlightOptions[0];
        OnPropertyChanged(nameof(HighlightOptions));
        OnPropertyChanged(nameof(HasHighlightOptions));
    }

    /// <summary>Gewählte Hervorhebung in den Ordner übernehmen.</summary>
    public void ApplyHighlight(Folder folder)
    {
        folder.HighlightMode = SelectedHighlight?.Mode ?? HighlightMode.Default;
        folder.HighlightSetId = folder.HighlightMode == HighlightMode.Set ? SelectedHighlight?.Id : null;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewIcon))]
    public partial IconChoice? SelectedIcon { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewBrush))]
    public partial ColorChoice? SelectedColor { get; set; }

    // Es bleibt immer etwas gewählt (Strg+Klick könnte die Auswahl sonst aufheben).
    partial void OnSelectedIconChanged(IconChoice? value) { if (value is null && IconChoices is not null) SelectedIcon = IconChoices[0]; }
    partial void OnSelectedColorChanged(ColorChoice? value) { if (value is null && ColorChoices is not null) SelectedColor = ColorChoices[0]; }

    public Geometry PreviewIcon => SelectedIcon?.Geometry ?? Icons.FolderClosed;
    public IBrush PreviewBrush => (SelectedColor ?? IconCatalog.FolderDefault).Brush;

    public bool IsNew { get; }
    public override string Title => IsNew ? "Neuer Ordner" : "Ordner bearbeiten";
    public IReadOnlyList<FolderOption> Parents { get; }

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial FolderOption SelectedParent { get; set; }

    protected override Task<bool> ValidateAsync()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Error = "Bitte einen Namen eingeben."; return Task.FromResult(false); }
        return Task.FromResult(true);
    }
}

public sealed partial class EntryDialogViewModel : DialogViewModel
{
    public EntryDialogViewModel(Entry entry, bool isNew, IReadOnlyList<FolderOption> folders, FolderOption selectedFolder, EditorLibrary? library = null)
    {
        library ??= EditorLibrary.Empty;
        Entry = entry;
        SshKeyOptions = [new ChoiceOption(null, "Kein Schlüssel aus der Bibliothek"), .. library.SshKeys.OrderBy(k => k.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(k => new ChoiceOption(k.Id, $"{k.Name}  ·  {k.KeyType}"))];
        SshExtras = new SshExtrasEditorViewModel(entry, library.SshEntries, library.PickFile);
        var defaultSet = library.HighlightSets.FirstOrDefault(s => s.IsDefault);
        HighlightOptions = [new HighlightOption(HighlightMode.Default, null, defaultSet is null ? "Standard (keins festgelegt)" : $"Standard ({defaultSet.Name})"),
            new HighlightOption(HighlightMode.Off, null, "Keine Hervorhebung"),
            .. library.HighlightSets.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(s => new HighlightOption(HighlightMode.Set, s.Id, s.IsPersonal ? $"{s.Name} (persönlich)" : s.Name))];
        SelectedSshKey = SshKeyOptions.FirstOrDefault(o => o.Id == entry.SshKeyId) ?? SshKeyOptions[0];
        SelectedHighlight = HighlightOptions.FirstOrDefault(o => o.Mode == entry.HighlightMode && o.Id == entry.HighlightSetId) ?? HighlightOptions[0];
        UseAgent = entry.UseAgent;
        RdpExternal = entry.RdpExternal;
        RdpGateway = entry.RdpGateway ?? "";
        RdpGatewayUsername = entry.RdpGatewayUsername ?? "";
        RdpAudioIndex = (int)entry.RdpAudio is >= 0 and <= 2 ? (int)entry.RdpAudio : 0;
        RdpRedirectDrives = entry.RdpRedirectDrives;
        RdpRedirectPrinters = entry.RdpRedirectPrinters;
        RdpRedirectSmartCards = entry.RdpRedirectSmartCards;
        RdpMultiMonitor = entry.RdpMultiMonitor;
        RdpSystemKeys = entry.RdpSystemKeys;
        LoadEntryTypeOptions(entry);
        foreach (var pf in entry.PortForwards) PortForwards.Add(PortForwardRow.From(pf));
        HadOtp = entry.HasOtp;
        _otpTimer.Tick += (_, _) => OnPropertyChanged(nameof(OtpStatus));
        _ = Result.ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(_otpTimer.Stop), TaskScheduler.Default);
        IsNew = isNew;
        Folders = folders;
        SelectedFolder = selectedFolder;
        Type = entry.Type;
        Name = entry.Name;
        Host = entry.Host ?? "";
        PortText = entry.Port?.ToString(CultureInfo.InvariantCulture) ?? "";
        Username = entry.Username ?? "";
        Domain = entry.Domain ?? "";
        Url = entry.Url ?? "";
        Description = entry.Description ?? "";
        Notes = entry.Notes ?? "";
        UpdateSections();
        SelectedSection = Sections[0];
        IsFavorite = entry.IsFavorite;
        HadPassword = entry.HasPassword;
        _iconKey = entry.Icon;
        _colorKey = entry.Color;
        FaviconData = entry.IconImage;
        RebuildChoices();
    }

    // ---- Favicon (nur Web) ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FaviconBitmap), nameof(HasFavicon), nameof(PreviewImage), nameof(HasPreviewImage), nameof(ShowPreviewGlyph))]
    [NotifyCanExecuteChangedFor(nameof(RemoveFaviconCommand))]
    public partial byte[]? FaviconData { get; set; }

    public Avalonia.Media.Imaging.Bitmap? FaviconBitmap => FaviconImage.Get(FaviconData);
    public bool HasFavicon => FaviconBitmap is not null;

    /// <summary>Bild in Kopf und Vorschau: Favicon bei Web-Sitzungen, sonst Symbol.</summary>
    public IImage? PreviewImage => IsWeb && FaviconBitmap is { } favicon ? favicon
        : SelectedIcon?.Key is null ? VendorLogo.ForType(Type) : null;
    public bool HasPreviewImage => PreviewImage is not null;
    public bool ShowPreviewGlyph => !HasPreviewImage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FetchFaviconCommand), nameof(FetchFaviconIgnoringCertificateCommand))]
    public partial bool IsFetchingFavicon { get; set; }

    [ObservableProperty]
    public partial string? FaviconStatus { get; set; }

    /// <summary>Letzter Versuch scheiterte am Zertifikat → Knopf „Trotzdem abrufen“ anbieten.</summary>
    [ObservableProperty]
    public partial bool FaviconCertificateProblem { get; set; }

    private bool CanFetchFavicon() => !IsFetchingFavicon;

    [RelayCommand(CanExecute = nameof(CanFetchFavicon))]
    private Task FetchFavicon() => FetchFaviconCore(ignoreCertificate: false);

    /// <summary>Für interne Geräte mit selbst signiertem Zertifikat – nur nach ausdrücklichem Klick.</summary>
    [RelayCommand(CanExecute = nameof(CanFetchFavicon))]
    private Task FetchFaviconIgnoringCertificate() => FetchFaviconCore(ignoreCertificate: true);

    private async Task FetchFaviconCore(bool ignoreCertificate)
    {
        var uri = ITDesk.Protocols.Web.BrowserLauncher.Normalize(Url);
        if (uri is null) { FaviconStatus = "Bitte zuerst eine gültige URL (http/https) eingeben."; return; }

        IsFetchingFavicon = true;
        FaviconCertificateProblem = false;
        FaviconStatus = $"Lade Favicon von {uri.Host} …";
        try
        {
            var raw = await ITDesk.Protocols.Web.FaviconFetcher.FetchAsync(uri, ignoreCertificate);
            var png = await Task.Run(() => FaviconImage.Normalize(raw));
            if (png.Length > Entry.MaxIconImageBytes) throw new InvalidDataException("Das Bild ist zu groß.");
            FaviconData = png;
            FaviconStatus = "Favicon übernommen – wird als Symbol verwendet.";
        }
        catch (ITDesk.Protocols.Web.FaviconException ex)
        {
            FaviconCertificateProblem = ex.IsCertificateError;
            FaviconStatus = ex.Message;
        }
        catch (Exception ex)
        {
            FaviconStatus = $"Abrufen fehlgeschlagen: {ex.Message}";
        }
        finally
        {
            IsFetchingFavicon = false;
        }
    }

    [RelayCommand(CanExecute = nameof(HasFavicon))]
    private void RemoveFavicon()
    {
        FaviconData = null;
        FaviconStatus = "Favicon entfernt – es gilt wieder das gewählte Symbol.";
    }

    private string? _iconKey;
    private string? _colorKey;
    private bool _rebuilding;

    /// <summary>Nach dem Speichern direkt verbinden.</summary>
    public bool OpenAfterSave { get; private set; }

    [RelayCommand]
    private async Task SaveAndConnect()
    {
        OpenAfterSave = true;
        await ConfirmCommand.ExecuteAsync(null);
        if (!Result.IsCompleted) OpenAfterSave = false;
    }

    // ---- Darstellung ----

    [ObservableProperty]
    public partial IReadOnlyList<IconChoice> IconChoices { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<ColorChoice> ColorChoices { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewIcon), nameof(PreviewImage), nameof(HasPreviewImage), nameof(ShowPreviewGlyph))]
    public partial IconChoice? SelectedIcon { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewBrush), nameof(PreviewTint))]
    public partial ColorChoice? SelectedColor { get; set; }

    partial void OnSelectedIconChanged(IconChoice? value)
    {
        if (_rebuilding) return;
        if (value is null) { SelectedIcon = IconChoices.FirstOrDefault(); return; }
        _iconKey = value.Key;
    }

    partial void OnSelectedColorChanged(ColorChoice? value)
    {
        if (_rebuilding) return;
        if (value is null) { SelectedColor = ColorChoices.FirstOrDefault(); return; }
        _colorKey = value.Key;
    }

    /// <summary>Standardsymbol und -farbe hängen vom Typ ab – die eigene Auswahl bleibt beim Typwechsel erhalten.</summary>
    private void RebuildChoices()
    {
        _rebuilding = true;
        try
        {
            IconChoices = IconCatalog.ChoicesWithDefault(Icons.ForType(Type), $"{ConnectionTypeInfo.DisplayName(Type)} (Standard)");
            ColorChoices = IconCatalog.ColorsWithDefault(IconCatalog.EntryDefault);
            SelectedIcon = IconChoices.FirstOrDefault(c => c.Key == _iconKey) ?? IconChoices[0];
            SelectedColor = ColorChoices.FirstOrDefault(c => c.Key == _colorKey) ?? ColorChoices[0];
        }
        finally { _rebuilding = false; }
    }

    public Geometry PreviewIcon => SelectedIcon?.Geometry ?? Icons.ForType(Type);
    /// <summary>null = Textfarbe (Standard ohne eigene Farbe).</summary>
    public IBrush? PreviewBrush => SelectedColor is { IsDefault: false } c ? c.Brush : null;
    public IBrush PreviewTint => (SelectedColor ?? IconCatalog.EntryDefault).Tint;

    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    public string? HistoryText { get; init; }
    public bool HasHistory => !string.IsNullOrEmpty(HistoryText);

    /// <summary>Ordnerpfad als Brotkrume unter dem Namen.</summary>
    public string FolderPath => SelectedFolder?.Id is null ? "Oberste Ebene" : SelectedFolder.Path.Replace("\\", "  ›  ");

    /// <summary>So wird verbunden – live aus den Eingaben.</summary>
    public string TargetPreview
    {
        get
        {
            var host = Host.Trim();
            var user = Username.Trim();
            var port = PortText.Trim();
            switch (Type)
            {
                case ConnectionType.Web:
                    return Url.Trim().Length > 0 ? Url.Trim() : "https://…";
                case ConnectionType.Ssh:
                    var t = (user.Length > 0 ? user + "@" : "") + (host.Length > 0 ? host : "host");
                    var jump = SshExtras.JumpPreview is { Length: > 0 } jp ? $" -J {jp}" : "";
                    return (port.Length > 0 && port != "22" ? $"ssh {t} -p {port}" : $"ssh {t}") + jump;
                case ConnectionType.Vnc:
                    return $"vnc://{(host.Length > 0 ? host : "host")}{(port.Length > 0 && port != "5900" ? "::" + port : "")}";
                case ConnectionType.TeamViewer:
                case ConnectionType.AnyDesk:
                    var id = RemoteId.Normalize(Type, host);
                    return $"{TypeName}: {(id is null ? (host.Length > 0 ? host : "ID") : RemoteId.Display(id))}";
                case ConnectionType.Rdp:
                    var h = (host.Length > 0 ? host : "host") + (port.Length > 0 && port != "3389" ? ":" + port : "");
                    var u = user.Length == 0 ? "" : Domain.Trim().Length > 0 ? $"  ·  {Domain.Trim()}\\{user}" : $"  ·  {user}";
                    return $"rdp://{h}{u}";
                case ConnectionType.Document or ConnectionType.Certificate:
                    return TypeName;
                default:
                    // Alle übrigen Typen: „Typ: benutzer@host:port“.
                    var target = host.Length > 0 ? host : ConnectionTypeInfo.IsConnectionless(Type) ? "" : "host";
                    var who = user.Length > 0 && target.Length > 0 ? user + "@" : user;
                    var p = port.Length > 0 && target.Length > 0 ? ":" + port : "";
                    return $"{TypeName}: {who}{target}{p}".TrimEnd(' ', ':');
            }
        }
    }

    partial void OnTypeChanged(ConnectionType value)
    {
        if (IconChoices.Count > 0) RebuildChoices();
        if (Sections.Count > 0) UpdateSections();
        OnEntryTypeChanged();
    }

    public Entry Entry { get; }
    public bool IsNew { get; }
    public override Avalonia.Thickness ContentPadding => new(0);

    // ---- Abschnitte (linke Leiste) ----

    private static readonly EditorSection SectionGeneral = new("general", "Verbindung", Icons.Link);
    private static readonly EditorSection SectionSsh = new("ssh", "SSH", Icons.Ssh);
    private static readonly EditorSection SectionRdp = new("rdp", "RDP", Icons.Rdp);
    private static readonly EditorSection SectionLook = new("look", "Darstellung", Icons.Star);
    private static readonly EditorSection SectionNotes = new("notes", "Notizen", Icons.Notes);

    public System.Collections.ObjectModel.ObservableCollection<EditorSection> Sections { get; } = [];

    /// <summary>Der SSH-Abschnitt erscheint nur bei SSH-Sitzungen.</summary>
    private void UpdateSections()
    {
        EditorSection[] wanted = Type == ConnectionType.Ssh
            ? [SectionGeneral, SectionSsh, SectionOptions, SectionLook, SectionNotes]
            : Type == ConnectionType.Rdp ? [SectionGeneral, SectionRdp, SectionLook, SectionNotes]
            : Type is ConnectionType.Document or ConnectionType.Certificate ? [SectionGeneral, SectionLook, SectionNotes]
            : HasOptionsSection ? [SectionGeneral, SectionOptions, SectionLook, SectionNotes]
            : [SectionGeneral, SectionLook, SectionNotes];
        if (Sections.SequenceEqual(wanted)) return;
        var selected = SelectedSection;
        Sections.Clear();
        foreach (var s in wanted) Sections.Add(s);
        SelectedSection = selected is not null && wanted.Contains(selected) ? selected : SectionGeneral;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGeneral), nameof(ShowLogin), nameof(ShowSsh), nameof(ShowRdp), nameof(ShowLook), nameof(ShowNotes), nameof(ShowOptions))]
    public partial EditorSection? SelectedSection { get; set; }

    public bool ShowGeneral => SelectedSection?.Key is null or "general";
    /// <summary>Anmeldung steht unter der Verbindung auf derselben Seite (nicht bei Dokument und Zertifikat).</summary>
    public bool ShowLogin => ShowGeneral && Type is not (ConnectionType.Document or ConnectionType.Certificate);
    public bool ShowSsh => SelectedSection?.Key == "ssh";
    public bool ShowRdp => SelectedSection?.Key == "rdp";
    public bool ShowLook => SelectedSection?.Key == "look";
    public bool ShowNotes => SelectedSection?.Key == "notes";

    /// <summary>Bei Fehlern direkt zum betroffenen Abschnitt springen.</summary>
    private void GoTo(string key) => SelectedSection = Sections.First(s => s.Key == key);
    public override string Title => NewTitle ?? (IsNew ? $"Neue {ConnectionTypeInfo.DisplayName(Type)}-Sitzung" : $"{ConnectionTypeInfo.DisplayName(Type)}-Sitzung bearbeiten");
    public IReadOnlyList<FolderOption> Folders { get; }
    public bool HadPassword { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsWeb), nameof(IsNotWeb), nameof(IsRdp), nameof(IsSsh), nameof(PortPlaceholder), nameof(TargetPreview), nameof(TypeName),
        nameof(PreviewImage), nameof(HasPreviewImage), nameof(ShowPreviewGlyph), nameof(HostLabel), nameof(HostPlaceholder), nameof(ShowPort), nameof(ShowUsername), nameof(ShowLogin))]
    public partial ConnectionType Type { get; set; }

    public bool IsSsh => Type == ConnectionType.Ssh;
    public bool UsesRemoteId => ConnectionTypeInfo.UsesRemoteId(Type);
    public bool ShowPort => PluginHas(ITDesk.Protocols.Remote.Plugins.PluginFieldKind.Port) ?? ConnectionTypeInfo.HasPort(Type);
    /// <summary>TeamViewer/AnyDesk kennen keinen Benutzernamen, nur ein Passwort.</summary>
    public bool ShowUsername => PluginHas(ITDesk.Protocols.Remote.Plugins.PluginFieldKind.Username) ?? ConnectionTypeInfo.HasUsername(Type);
    public string HostLabel => Type switch
    {
        ConnectionType.TeamViewer => "TeamViewer-ID *",
        ConnectionType.AnyDesk => "AnyDesk-ID *",
        _ => HostLabelExtended ?? (ConnectionTypeInfo.RequiresHost(Type) ? "Host *" : "Host"),
    };
    public string HostPlaceholder => Type switch
    {
        ConnectionType.TeamViewer => "z. B. 123 456 789",
        ConnectionType.AnyDesk => "z. B. 123 456 789 oder name@ad",
        _ when HostPlaceholderExtended is { } placeholder => placeholder,
        _ => "z. B. 10.0.0.10 oder server.firma.local",
    };

    // ---- SSH ----

    public IReadOnlyList<ChoiceOption> SshKeyOptions { get; }
    /// <summary>Schlüsseldatei, Jump-Hosts und Terminal-Darstellung.</summary>
    public SshExtrasEditorViewModel SshExtras { get; }
    public IReadOnlyList<HighlightOption> HighlightOptions { get; }
    [ObservableProperty] public partial ChoiceOption SelectedSshKey { get; set; }
    [ObservableProperty] public partial HighlightOption SelectedHighlight { get; set; }
    [ObservableProperty] public partial bool UseAgent { get; set; }

    /// <summary>RDP extern (mstsc / FreeRDP) statt eingebettet öffnen.</summary>
    [ObservableProperty] public partial bool RdpExternal { get; set; }

    // ---- RDP: Gateway, Umleitungen, Tasten ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RdpExternalNote), nameof(HasRdpExternalNote), nameof(HasRdpGateway))]
    public partial string RdpGateway { get; set; } = "";

    public bool HasRdpGateway => !string.IsNullOrWhiteSpace(RdpGateway);

    [ObservableProperty] public partial string RdpGatewayUsername { get; set; } = "";

    public IReadOnlyList<string> RdpAudioOptions { get; } = ["Auf diesem Computer abspielen", "Auf dem Server abspielen", "Kein Ton"];
    [ObservableProperty] public partial int RdpAudioIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RdpExternalNote), nameof(HasRdpExternalNote))]
    public partial bool RdpRedirectDrives { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RdpExternalNote), nameof(HasRdpExternalNote))]
    public partial bool RdpRedirectPrinters { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RdpExternalNote), nameof(HasRdpExternalNote))]
    public partial bool RdpRedirectSmartCards { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RdpExternalNote), nameof(HasRdpExternalNote))]
    public partial bool RdpMultiMonitor { get; set; }

    [ObservableProperty] public partial bool RdpSystemKeys { get; set; }

    /// <summary>Hinweis, dass die Sitzung wegen dieser Einstellungen automatisch extern startet.</summary>
    public string? RdpExternalNote => ITDesk.Protocols.Rdp.RdpExternalPolicy.ExternalReason(new ITDesk.Protocols.Rdp.RdpExtras
    {
        Gateway = NullIfEmpty(RdpGateway),
        Drives = RdpRedirectDrives,
        Printers = RdpRedirectPrinters,
        SmartCards = RdpRedirectSmartCards,
        MultiMonitor = RdpMultiMonitor,
    }, OperatingSystem.IsWindows()) is { } reason
        ? $"Startet automatisch extern (mstsc / FreeRDP) wegen: {reason}."
        : null;

    public bool HasRdpExternalNote => RdpExternalNote is not null;
    public System.Collections.ObjectModel.ObservableCollection<PortForwardRow> PortForwards { get; } = [];

    [RelayCommand]
    private void AddPortForward() => PortForwards.Add(new PortForwardRow());

    [RelayCommand]
    private void RemovePortForward(PortForwardRow? row)
    {
        if (row is not null) PortForwards.Remove(row);
    }

    // ---- Einmalcode (TOTP) ----

    private readonly Avalonia.Threading.DispatcherTimer _otpTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    public bool HadOtp { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OtpStatus), nameof(OtpPlaceholder))]
    public partial string OtpInput { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OtpStatus))]
    public partial bool RemoveOtp { get; set; }

    public string OtpPlaceholder => HadOtp ? "Hinterlegt – leer lassen = unverändert" : "otpauth://totp/… oder Base32-Geheimnis";

    partial void OnOtpInputChanged(string value)
    {
        if (value.Trim().Length > 0) _otpTimer.Start(); else _otpTimer.Stop();
    }

    /// <summary>Live-Vorschau: aktueller Code oder Fehler.</summary>
    public string OtpStatus
    {
        get
        {
            if (RemoveOtp) return "Das OTP-Geheimnis wird beim Speichern entfernt.";
            if (OtpInput.Trim().Length == 0)
                return HadOtp ? "Einmalcodes werden erzeugt – kopieren über „Einmalcode kopieren“; SSH-Abfragen werden automatisch beantwortet." : "";
            var totp = Totp.TryParse(OtpInput, out var error);
            if (totp is null) return error ?? "Ungültig.";
            var now = DateTimeOffset.UtcNow;
            var label = totp.Issuer ?? totp.Account;
            return $"Aktueller Code: {totp.Compute(now)}  (noch {totp.SecondsRemaining(now)} s){(label is null ? "" : $"  ·  {label}")}";
        }
    }

    public PasswordChange OtpChange =>
        RemoveOtp ? PasswordChange.Clear
        : Totp.TryParse(OtpInput, out _) is { } t ? PasswordChange.Set(t.ToUri())
        : PasswordChange.Keep;


    public string TypeName => ConnectionTypeInfo.DisplayName(Type);

    public bool IsWeb => Type == ConnectionType.Web;
    public bool IsNotWeb => !IsWeb;
    public bool IsRdp => Type == ConnectionType.Rdp;
    public string PortPlaceholder => PluginPortDefault is { } pd ? $"Standard ({pd})"
        : ConnectionTypeInfo.DefaultPort(Type) is { } p ? $"Standard ({p})" : "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(FolderPath))] public partial FolderOption SelectedFolder { get; set; }
    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TargetPreview))] public partial string Host { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TargetPreview))] public partial string PortText { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TargetPreview))] public partial string Username { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TargetPreview))] public partial string Domain { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TargetPreview))] public partial string Url { get; set; }
    [ObservableProperty] public partial string Description { get; set; }
    [ObservableProperty] public partial string Notes { get; set; }

    [ObservableProperty]
    public partial string NewPassword { get; set; } = "";

    [ObservableProperty]
    public partial bool ShowPassword { get; set; }

    /// <summary>Lädt das gespeicherte Passwort (nur beim Bearbeiten), damit das Auge es anzeigen kann.</summary>
    public Func<Task<string?>>? LoadStoredPassword { get; init; }
    private string? _loadedPassword;

    /// <summary>Auge: Feld leer und Passwort gespeichert → gespeichertes Passwort laden und zeigen.</summary>
    partial void OnShowPasswordChanged(bool value)
    {
        if (value && NewPassword.Length == 0 && HadPassword && !RemovePassword && LoadStoredPassword is { } load) _ = RevealStoredAsync(load);
    }

    private async Task RevealStoredAsync(Func<Task<string?>> load)
    {
        try
        {
            if (await load() is { Length: > 0 } stored && NewPassword.Length == 0)
            {
                _loadedPassword = stored;
                NewPassword = stored;
            }
        }
        catch (Exception ex) { Error = $"Passwort konnte nicht geladen werden: {ex.Message}"; }
    }

    [ObservableProperty]
    public partial bool RemovePassword { get; set; }

    public string PasswordPlaceholder => HadPassword ? "Unverändert lassen" : "Kein Passwort";

    // ---- Passwort-Generator ----

    [ObservableProperty, NotifyPropertyChangedFor(nameof(GeneratorStrength))] public partial double GenLength { get; set; } = 20;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(GeneratorStrength))] public partial bool GenUpper { get; set; } = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(GeneratorStrength))] public partial bool GenLower { get; set; } = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(GeneratorStrength))] public partial bool GenDigits { get; set; } = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(GeneratorStrength))] public partial bool GenSymbols { get; set; } = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(GeneratorStrength))] public partial bool GenAvoidAmbiguous { get; set; } = true;
    [ObservableProperty] public partial string GeneratedPassword { get; set; } = "";

    private PasswordOptions GenOptions => new((int)GenLength, GenUpper, GenLower, GenDigits, GenSymbols, GenAvoidAmbiguous);

    public string GeneratorStrength
    {
        get
        {
            var bits = PasswordGenerator.EntropyBits(GenOptions);
            var label = bits >= 100 ? "sehr stark" : bits >= 75 ? "stark" : bits >= 55 ? "mittel" : "schwach";
            return bits == 0 ? "Keine Zeichengruppe gewählt" : $"{(int)GenLength} Zeichen · ca. {bits} Bit · {label}";
        }
    }

    partial void OnGenLengthChanged(double value) => Regenerate();
    partial void OnGenUpperChanged(bool value) => Regenerate();
    partial void OnGenLowerChanged(bool value) => Regenerate();
    partial void OnGenDigitsChanged(bool value) => Regenerate();
    partial void OnGenSymbolsChanged(bool value) => Regenerate();
    partial void OnGenAvoidAmbiguousChanged(bool value) => Regenerate();

    [RelayCommand]
    private void Regenerate()
    {
        var o = GenOptions;
        GeneratedPassword = o.Upper || o.Lower || o.Digits || o.Symbols ? PasswordGenerator.Generate(o) : "";
    }

    [RelayCommand]
    private void UseGeneratedPassword()
    {
        if (GeneratedPassword.Length == 0) return;
        NewPassword = GeneratedPassword;
        RemovePassword = false;
        ShowPassword = true;
    }

    public PasswordChange PasswordChange =>
        RemovePassword ? PasswordChange.Clear
        // Nur angezeigtes, unverändertes Passwort nicht neu speichern.
        : NewPassword.Length > 0 && NewPassword != _loadedPassword ? PasswordChange.Set(NewPassword)
        : PasswordChange.Keep;

    protected override Task<bool> ValidateAsync()
    {
        string? err = null;
        int? port = null;
        if (string.IsNullOrWhiteSpace(Name)) err = "Bitte einen Namen eingeben.";
        else if (IsWeb && string.IsNullOrWhiteSpace(Url)) err = "Bitte eine URL eingeben.";
        else if (ShowUrl && !IsWeb && Url.Trim().Length > 0 && !Uri.TryCreate(Url.Trim().Contains("://") ? Url.Trim() : "https://" + Url.Trim(), UriKind.Absolute, out _))
            err = "Die URL ist ungültig.";
        else if (UsesRemoteId && RemoteId.Normalize(Type, Host) is null)
            err = Type == ConnectionType.AnyDesk ? "Bitte eine gültige AnyDesk-ID eingeben (Ziffern oder Alias wie name@ad)."
                : Type == ConnectionType.RustDesk ? "Bitte eine gültige RustDesk-ID eingeben (Ziffern)." : "Bitte eine gültige TeamViewer-ID eingeben (9–10 Ziffern).";
        else if (RequiresHostHere && !UsesRemoteId && HostIsAddress && string.IsNullOrWhiteSpace(Host)) err = "Bitte Host oder IP-Adresse eingeben.";
        else if (ShowHost && !UsesRemoteId && HostIsAddress && Host.Trim().Length > 0 && !LaunchGuard.IsSafeHost(Host.Trim())) err = "Der Host enthält ungültige Zeichen.";
        else if (!RemoveOtp && OtpInput.Trim().Length > 0 && Totp.TryParse(OtpInput, out var otpError) is null) err = $"Einmalcode (OTP): {otpError}";
        else if (!LaunchGuard.IsSafeUser(NullIfEmpty(Username))) err = "Der Benutzername enthält ungültige Zeichen.";
        else if (ShowDomain && !LaunchGuard.IsSafeUser(NullIfEmpty(Domain))) err = "Die Domäne enthält ungültige Zeichen.";
        else if (IsRdp && NullIfEmpty(RdpGateway) is { } gw && !LaunchGuard.IsSafeHost(gw)) err = "RD-Gateway: Der Host enthält ungültige Zeichen.";
        else if (IsRdp && !LaunchGuard.IsSafeUser(NullIfEmpty(RdpGatewayUsername))) err = "RD-Gateway: Der Benutzername enthält ungültige Zeichen.";
        else if (PortText.Trim().Length > 0)
        {
            if (int.TryParse(PortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and <= 65535) port = p;
            else err = "Der Port muss eine Zahl zwischen 1 und 65535 sein.";
        }

        List<PortForward> forwards = [];
        if (err is null && IsSsh)
        {
            foreach (var row in PortForwards)
            {
                if (row.ToModel(out var pf, out var pfError)) forwards.Add(pf!);
                else { err = $"Port-Weiterleitung: {pfError}"; break; }
            }
            if (err is null && PortForwardSpec.ValidateAll(forwards) is { } dup) err = $"Port-Weiterleitung: {dup}";
            if (err is null && SshExtras.Validate() is { } sshErr) err = $"SSH: {sshErr}";
        }

        if (err is null && ValidateEntryTypeOptions((HadPassword && !RemovePassword) || NewPassword.Length > 0) is { } optionError)
        {
            Error = optionError;
            return Task.FromResult(false);
        }

        if (err is not null)
        {
            Error = err;
            GoTo(err.StartsWith("Port-Weiterleitung") || err.StartsWith("SSH:") ? "ssh" : err.StartsWith("RD-Gateway") ? "rdp" : "general");
            return Task.FromResult(false);
        }

        Entry.Type = Type;
        Entry.Name = Name.Trim();
        Entry.FolderId = SelectedFolder.Id;
        Entry.Host = !ShowHost ? null : UsesRemoteId ? RemoteId.Normalize(Type, Host) : NullIfEmpty(Host);
        Entry.Port = ShowPort ? port : null;
        Entry.Url = ShowUrl ? NullIfEmpty(Url) : null;
        Entry.Username = ShowUsername ? NullIfEmpty(Username) : null;
        Entry.SshKeyId = IsSsh ? SelectedSshKey?.Id : null;
        SshExtras.ApplyTo(Entry, IsSsh);
        Entry.UseAgent = IsSsh && UseAgent;
        Entry.PortForwards = IsSsh ? forwards : [];
        Entry.HighlightMode = IsSsh ? SelectedHighlight?.Mode ?? HighlightMode.Default : HighlightMode.Default;
        Entry.HighlightSetId = IsSsh && SelectedHighlight?.Mode == HighlightMode.Set ? SelectedHighlight.Id : null;
        Entry.Domain = ShowDomain ? NullIfEmpty(Domain) : null;
        Entry.RdpExternal = IsRdp && RdpExternal;
        Entry.RdpGateway = IsRdp ? NullIfEmpty(RdpGateway) : null;
        Entry.RdpGatewayUsername = IsRdp && Entry.RdpGateway is not null ? NullIfEmpty(RdpGatewayUsername) : null;
        Entry.RdpAudio = IsRdp ? (RdpAudioMode)Math.Clamp(RdpAudioIndex, 0, 2) : RdpAudioMode.Local;
        Entry.RdpRedirectDrives = IsRdp && RdpRedirectDrives;
        Entry.RdpRedirectPrinters = IsRdp && RdpRedirectPrinters;
        Entry.RdpRedirectSmartCards = IsRdp && RdpRedirectSmartCards;
        Entry.RdpMultiMonitor = IsRdp && RdpMultiMonitor;
        Entry.RdpSystemKeys = IsRdp && RdpSystemKeys;
        Entry.Description = NullIfEmpty(Description);
        Entry.Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes;
        Entry.IsFavorite = IsFavorite;
        Entry.Icon = SelectedIcon?.Key;
        Entry.IconImage = IsWeb ? FaviconData : null;
        Entry.Color = SelectedColor?.Key;
        ApplyEntryTypeOptions();
        return Task.FromResult(true);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public sealed record EditorSection(string Key, string Name, Geometry Icon);

/// <summary>Was der Sitzungseditor aus der Datenquelle zur Auswahl braucht.</summary>
public sealed record EditorLibrary(IReadOnlyList<SshKey> SshKeys, IReadOnlyList<Entry> SshEntries, IReadOnlyList<HighlightSet> HighlightSets)
{
    /// <summary>Dateiauswahl (Titel → Pfad), z. B. für die Schlüsseldatei; null = nicht verfügbar.</summary>
    public Func<string, Task<string?>>? PickFile { get; init; }

    public static readonly EditorLibrary Empty = new([], [], []);
}

public sealed record ChoiceOption(Guid? Id, string Display)
{
    public override string ToString() => Display;
}

public sealed record HighlightOption(HighlightMode Mode, Guid? Id, string Display)
{
    public override string ToString() => Display;
}

/// <summary>Bearbeitbare Zeile einer Port-Weiterleitung.</summary>
public sealed partial class PortForwardRow : ObservableObject
{
    public static readonly IReadOnlyList<string> KindNames = ["Lokal (-L)", "Remote (-R)", "SOCKS (-D)"];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsTarget))] public partial int KindIndex { get; set; }
    [ObservableProperty] public partial string BindAddress { get; set; } = "127.0.0.1";
    [ObservableProperty] public partial string ListenPort { get; set; } = "";
    [ObservableProperty] public partial string TargetHost { get; set; } = "";
    [ObservableProperty] public partial string TargetPort { get; set; } = "";

    public bool NeedsTarget => KindIndex != (int)PortForwardKind.Dynamic;

    public static PortForwardRow From(PortForward p) => new()
    {
        KindIndex = (int)p.Kind,
        BindAddress = p.BindAddress,
        ListenPort = p.ListenPort.ToString(CultureInfo.InvariantCulture),
        TargetHost = p.TargetHost ?? "",
        TargetPort = p.TargetPort?.ToString(CultureInfo.InvariantCulture) ?? "",
    };

    public bool ToModel(out PortForward? model, out string? error)
    {
        model = null;
        error = null;
        var kind = (PortForwardKind)Math.Clamp(KindIndex, 0, 2);
        if (!TryPort(ListenPort, out var listen)) { error = $"Ungültiger Port „{ListenPort}“."; return false; }
        var bind = string.IsNullOrWhiteSpace(BindAddress) ? "127.0.0.1" : BindAddress.Trim();
        if (!LaunchGuard.IsSafeHost(bind)) { error = $"Ungültige Adresse „{bind}“."; return false; }
        int? targetPort = null;
        string? targetHost = null;
        if (kind != PortForwardKind.Dynamic)
        {
            targetHost = TargetHost.Trim();
            if (!LaunchGuard.IsSafeHost(targetHost)) { error = "Bitte ein gültiges Ziel angeben."; return false; }
            if (!TryPort(TargetPort, out var tp)) { error = $"Ungültiger Zielport „{TargetPort}“."; return false; }
            targetPort = tp;
        }
        model = new PortForward { Kind = kind, BindAddress = bind, ListenPort = listen, TargetHost = targetHost, TargetPort = targetPort };
        return true;
    }

    private static bool TryPort(string text, out int port) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;
}

public enum WelcomeChoice { None, NewFile, OpenFile, ConnectServer, SetupServer }

/// <summary>Art der Datenquelle im Startassistenten.</summary>
public enum WelcomeSource { Local, PostgreSql, SqlServer }

/// <summary>
/// Einrichtungsassistent beim ersten Start und unter Datenquelle → Hinzufügen: Schritt 1 wählt die Art der
/// Datenquelle, Schritt 2 zeigt die passenden Wege (Datei anlegen/öffnen bzw. Server verbinden/einrichten) samt
/// unterstützten Versionen und Anleitung.
/// </summary>
public sealed partial class WelcomeDialogViewModel(bool firstStart = false) : DialogViewModel
{
    public const string PgGuideUrl = "https://github.com/Zenutrix/IT-Desk/blob/main/docs/SERVER-SETUP.md";
    public const string SqlGuideUrl = "https://github.com/Zenutrix/IT-Desk/blob/main/docs/SQLSERVER-SETUP.md";

    public override string Title => firstStart ? "Willkommen bei IT-Desk" : "Datenquelle hinzufügen";
    public string StartHint => firstStart
        ? "Wo sollen deine Verbindungen liegen? Die Auswahl wird gemerkt – beim nächsten Start öffnet IT-Desk sie direkt. Weitere Datenquellen kannst du jederzeit unter Datenquelle → Hinzufügen anlegen."
        : "Was möchtest du hinzufügen? Im nächsten Schritt wählst du, ob du etwas Neues anlegst oder Vorhandenes verbindest.";
    public WelcomeChoice Choice { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStart), nameof(IsLocal), nameof(IsServer), nameof(SourceTitle), nameof(SourceIcon), nameof(SourceLogo), nameof(SourceHasLogo),
        nameof(SourceText), nameof(Versions), nameof(GuideUrl), nameof(Kind))]
    public partial WelcomeSource? Source { get; set; }

    public bool IsStart => Source is null;
    public bool IsLocal => Source == WelcomeSource.Local;
    public bool IsServer => Source is WelcomeSource.PostgreSql or WelcomeSource.SqlServer;

    /// <summary>Gewählter Servertyp für die anschließenden Dialoge.</summary>
    public ITDesk.Data.Server.ServerKind Kind =>
        Source == WelcomeSource.SqlServer ? ITDesk.Data.Server.ServerKind.SqlServer : ITDesk.Data.Server.ServerKind.PostgreSql;

    public string SourceTitle => Source switch
    {
        WelcomeSource.Local => "Lokale Datei",
        WelcomeSource.PostgreSql => "Team-Server: PostgreSQL",
        WelcomeSource.SqlServer => "Team-Server: Microsoft SQL Server",
        _ => "",
    };

    public Avalonia.Media.Geometry SourceIcon => Source switch
    {
        WelcomeSource.PostgreSql or WelcomeSource.SqlServer => Controls.Icons.Database,
        _ => Controls.Icons.LocalVault,
    };

    /// <summary>Original-Logo des Datenbankservers bzw. IT-Desk-Logo bei lokaler Datei.</summary>
    public Avalonia.Media.IImage? SourceLogo => Source switch
    {
        WelcomeSource.Local => Controls.VendorLogo.ItDeskFile,
        WelcomeSource.PostgreSql => Controls.VendorLogo.For(ITDesk.Data.Server.ServerKind.PostgreSql),
        WelcomeSource.SqlServer => Controls.VendorLogo.For(ITDesk.Data.Server.ServerKind.SqlServer),
        _ => null,
    };

    public bool SourceHasLogo => SourceLogo is not null;

    public string SourceText => Source switch
    {
        WelcomeSource.Local => "Alles liegt in einer verschlüsselten .itdesk-Datei – für dich allein, z. B. im Dokumente-Ordner oder auf einem Netzlaufwerk. Kein Server nötig.",
        WelcomeSource.PostgreSql => "Gemeinsam im Team: Ende-zu-Ende verschlüsselt, eigene Anmeldung und Rechte pro Benutzer, lokale Kopie für unterwegs. Eine leere Datenbank richtet der Assistent in einem Schritt ein.",
        WelcomeSource.SqlServer => "Gemeinsam im Team auf einem vorhandenen SQL Server: Ende-zu-Ende verschlüsselt, Benutzer nur in der IT-Desk-Datenbank, Rechte pro Benutzer, lokale Kopie für unterwegs.",
        _ => "",
    };

    public string Versions => Source switch
    {
        WelcomeSource.PostgreSql => "Unterstützt: PostgreSQL 14, 15, 16, 17 und 18 (Linux, Windows, Docker, Cloud-Dienste wie Azure Database for PostgreSQL oder Amazon RDS).",
        WelcomeSource.SqlServer => "Unterstützt: SQL Server 2016 SP1, 2017, 2019, 2022 und 2025 – Express, Standard, Enterprise und Developer, unter Windows, Linux und in Docker.",
        _ => "",
    };

    public string GuideUrl => Source == WelcomeSource.SqlServer ? SqlGuideUrl : PgGuideUrl;

    [RelayCommand]
    private void Pick(WelcomeSource source) => Source = source;

    [RelayCommand]
    private void Back() => Source = null;

    [RelayCommand]
    private void Choose(WelcomeChoice choice)
    {
        Choice = choice;
        ConfirmCommand.Execute(null);
    }

    [RelayCommand]
    private void OpenGuide()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(GuideUrl) { UseShellExecute = true }); }
        catch (Exception ex) { Error = $"Browser konnte nicht geöffnet werden: {ex.Message}"; }
    }
}

public sealed class ConfirmDialogViewModel(string title, string message, string confirmText, bool danger, Avalonia.Media.Geometry? icon = null) : DialogViewModel
{
    public Avalonia.Media.Geometry Icon { get; } = icon ?? Controls.Icons.Delete;
    public override string Title { get; } = title;
    public string Message { get; } = message;
    public override string ConfirmText { get; } = confirmText;
    public override bool IsDanger { get; } = danger;
    /// <summary>Beschriftung des zweiten Knopfs (z. B. „Schließen“ bei reinen Hinweisen).</summary>
    public string CancelText { get; init; } = "Abbrechen";
}

/// <summary>WinBox fehlt: automatisch von MikroTik installieren, Datei auswählen oder (macOS) Download öffnen.</summary>
public sealed partial class WinBoxMissingDialogViewModel(string downloadUrl, Func<Task<string?>> pickFile) : DialogViewModel
{
    public override string Title => "WinBox nicht gefunden";
    public override string ConfirmText => CanInstall ? "Automatisch installieren" : "Herunterladen";
    public string DownloadUrl { get; } = downloadUrl;
    public bool CanInstall => ITDesk.Protocols.Remote.WinBoxInstaller.IsSupported;
    public string InstallHint => CanInstall
        ? $"„Automatisch installieren“ lädt WinBox direkt bei MikroTik herunter und legt es unter {ITDesk.Protocols.Remote.WinBoxInstaller.InstallDirectory} ab – ohne Administratorrechte."
        : "Unter macOS lädt „Herunterladen“ das WinBox-DMG im Browser; danach WinBox in „Programme“ ziehen.";

    /// <summary>Ergebnis: Pfad zur WinBox-Datei (installiert oder ausgewählt).</summary>
    public string? ProgramPath { get; private set; }

    [ObservableProperty] public partial string? Progress { get; set; }

    [RelayCommand]
    private async Task PickFile()
    {
        var path = await pickFile();
        if (string.IsNullOrEmpty(path)) return;
        if (!File.Exists(path)) { Error = "Die Datei gibt es nicht."; return; }
        ProgramPath = path;
        await ConfirmCommand.ExecuteAsync(null);
    }

    protected override async Task<bool> ValidateAsync()
    {
        if (ProgramPath is not null) return true;
        if (!CanInstall)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(DownloadUrl) { UseShellExecute = true });
            Error = "Nach der Installation erneut verbinden – IT-Desk findet WinBox dann unter „Programme“.";
            return false;
        }
        var progress = new Progress<string>(p => Progress = p);
        ProgramPath = await ITDesk.Protocols.Remote.WinBoxInstaller.InstallAsync(progress);
        return true;
    }
}

/// <summary>Unbekannter oder geänderter SSH-Host-Schlüssel.</summary>
public sealed class HostKeyDialogViewModel(HostKeyInfo key, bool changed, string? knownFingerprint) : DialogViewModel
{
    public bool IsChanged { get; } = changed;
    public bool IsUnknown => !IsChanged;
    public override string Title => IsChanged ? "Host-Schlüssel hat sich geändert!" : "Unbekannter Host";
    public override string ConfirmText => IsChanged ? "Neuen Schlüssel akzeptieren" : "Vertrauen und verbinden";
    public override bool IsDanger => IsChanged;
    public string HostText { get; } = key.Port == 22 ? key.Host : $"{key.Host}:{key.Port}";
    public string KeyType { get; } = key.KeyLength > 0 ? $"{key.KeyType} ({key.KeyLength} Bit)" : key.KeyType;
    public string Fingerprint { get; } = key.Fingerprint;
    public string? KnownFingerprint { get; } = knownFingerprint;
    public string FingerprintLabel => IsChanged ? "Neuer Fingerabdruck" : "Fingerabdruck";

    public string Message => IsChanged
        ? "Der Server hat einen anderen Schlüssel vorgelegt als bei der letzten Verbindung. Das kann eine Neuinstallation sein – oder ein Angriff (Man-in-the-Middle). Verbinde nur, wenn du die Änderung bestätigen kannst."
        : "Zu diesem Host gibt es noch keinen gespeicherten Schlüssel. Vergleiche den Fingerabdruck mit dem des Servers (ssh-keygen -lf /etc/ssh/ssh_host_*_key.pub), bevor du vertraust.";
}

/// <summary>Benutzername und/oder Passwort für eine Verbindung abfragen.</summary>
public sealed partial class CredentialsDialogViewModel : DialogViewModel
{
    public CredentialsDialogViewModel(string target, string? username, string? message, bool canSave)
    {
        Target = target;
        Username = username ?? "";
        Message = message;
        CanSave = canSave;
        AskUsername = string.IsNullOrEmpty(username);
    }

    public override string Title => "Anmelden";
    public override string ConfirmText => "Verbinden";
    public string Target { get; }
    public string? Message { get; }
    public bool HasMessage => !string.IsNullOrEmpty(Message);
    public bool CanSave { get; }
    public bool AskUsername { get; }
    public string PasswordPlaceholder => AskUsername && ForSsh ? "Leer lassen für Anmeldung per SSH-Schlüssel" : "";

    /// <summary>Anmeldung für SSH (Passwort darf leer bleiben); false z. B. für RDP.</summary>
    public bool ForSsh { get; init; } = true;

    [ObservableProperty] public partial string Username { get; set; }
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial bool SavePassword { get; set; }

    protected override Task<bool> ValidateAsync()
    {
        if (string.IsNullOrWhiteSpace(Username)) { Error = "Bitte Benutzername eingeben."; return Task.FromResult(false); }
        if (!LaunchGuard.IsSafeUser(Username.Trim())) { Error = "Der Benutzername enthält ungültige Zeichen."; return Task.FromResult(false); }
        Username = Username.Trim();
        return Task.FromResult(true);
    }
}

/// <summary>Rückfrage des Servers, z. B. Einmalcode bei Zwei-Faktor-Anmeldung.</summary>
public sealed partial class PromptDialogViewModel(string target, string instruction, string prompt, bool echo,
    string? title = null, string? confirmText = null) : DialogViewModel
{
    public override string Title => title ?? "Rückfrage des Servers";
    public override string ConfirmText => confirmText ?? "Senden";
    public string Target { get; } = target;
    public string Instruction { get; } = instruction;
    public bool HasInstruction => !string.IsNullOrWhiteSpace(Instruction);
    public string Prompt { get; } = string.IsNullOrWhiteSpace(prompt) ? "Antwort" : prompt.Trim();
    public bool Echo { get; } = echo;
    public char PasswordChar => Echo ? '\0' : '●';

    [ObservableProperty] public partial string Answer { get; set; } = "";
}

/// <summary>Update bereit oder gerade installiert: Version und Neuerungen aus dem signierten Release-Manifest.</summary>
public sealed class ReleaseNotesDialogViewModel(string title, string version, IReadOnlyList<string> notes, string intro,
    string confirmText, string? cancelText, bool critical = false) : DialogViewModel
{
    public override string Title { get; } = title;
    public string Version { get; } = version;
    public string Intro { get; } = intro;
    public IReadOnlyList<string> Notes { get; } = notes.Count > 0 ? notes : ["Fehlerbehebungen und kleine Verbesserungen."];
    public override string ConfirmText { get; } = confirmText;
    public string? CancelText { get; } = cancelText;
    public bool HasCancel => CancelText is not null;
    public bool IsCritical { get; } = critical;
}

