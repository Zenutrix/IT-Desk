using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Services;
using ITDesk.Core;
using ITDesk.Core.Updates;
using ITDesk.Data.Server;
using ITDesk.Data.Sqlite;
using ITDesk.Protocols.Rdp;
using ITDesk.Protocols.Remote;
using ITDesk.Protocols.Ssh;
using ITDesk.Protocols.Web;

namespace ITDesk.App.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private static readonly TimeSpan ClipboardLifetime = TimeSpan.FromSeconds(30);
    private static readonly StringComparer NameComparer = StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("de-DE"), true);

    private readonly AppSettings _settings = AppSettings.Load();
    private PluginRegistry? _pluginRegistry;
    /// <summary>Installierte Manifest-Plugins (beim ersten Zugriff geladen).</summary>
    private PluginRegistry Plugins => _pluginRegistry ??= new PluginRegistry(_settings);
    private readonly Dictionary<ConnectionType, IConnectionLauncher> _launchers = new IConnectionLauncher[]
        { new ExternalRdpLauncher(), new ExternalSshLauncher(), new BrowserLauncher(), new VncLauncher(), new TeamViewerLauncher(), new AnyDeskLauncher() }
        .ToDictionary(l => l.Type);

    private IDataSource? _source;
    private readonly Dictionary<Guid, Folder> _folders = [];
    private readonly Dictionary<Guid, Entry> _entries = [];
    private List<SshKey> _sshKeys = [];
    private List<HighlightSet> _highlightSets = [];
    private readonly HashSet<Guid> _expanded = [];
    private CancellationTokenSource? _clipboardClear;
    private readonly SemaphoreSlim _dialogGate = new(1, 1);

    public MainViewModel()
    {
        Overview = new OverviewTabViewModel(this);
        Tabs.Add(Overview);
        SelectedTab = Overview;
        Tabs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(StatOpenSessions));
        // Externes SSH-Terminal: Jump-Hosts, die auf andere Sitzungen verweisen, auflösen.
        ((ExternalSshLauncher)_launchers[ConnectionType.Ssh]).Lookup = id => _entries.GetValueOrDefault(id);
        RefreshSources();
        ApplyTheme(_settings.Theme);
        ITDesk.Protocols.Remote.WinBoxLauncher.ProgramPath = _settings.WinBoxPath;
    }

    /// <summary>Bekannte SSH-Host-Schlüssel (pro Benutzer und Rechner).</summary>
    public KnownHostsStore KnownHosts { get; } = new(KnownHostsStore.DefaultPath);

    public OverviewTabViewModel Overview { get; }
    public ObservableCollection<TabViewModel> Tabs { get; } = [];

    [ObservableProperty]
    public partial TabViewModel? SelectedTab { get; set; }

    // ---- Geteilte Ansicht: links der gewählte Tab, rechts ein angehefteter ----

    /// <summary>Inhalt der linken (bzw. einzigen) Seite.</summary>
    [ObservableProperty]
    public partial TabViewModel? LeftTab { get; set; }

    /// <summary>Rechts angehefteter Tab; null = ungeteilt.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSplit))]
    public partial TabViewModel? SplitTab { get; set; }

    public bool IsSplit => SplitTab is not null;

    partial void OnSelectedTabChanged(TabViewModel? value) => UpdateSplit();

    partial void OnSplitTabChanged(TabViewModel? oldValue, TabViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSplitRight = false;
        if (newValue is not null) newValue.IsSplitRight = true;
    }

    private void UpdateSplit()
    {
        var (left, right) = SplitPanes.Resolve(Tabs, SelectedTab, LeftTab, SplitTab);
        SplitTab = right;
        LeftTab = left;
    }

    /// <summary>Tab rechts daneben anzeigen (Tab-Kontextmenü).</summary>
    public void SplitRight(TabViewModel tab)
    {
        var (left, right) = SplitPanes.SplitRight(Tabs, LeftTab, tab);
        if (right is null)
        {
            StatusText = "Zum Teilen brauchst du mindestens zwei offene Tabs.";
            return;
        }
        SplitTab = right;
        LeftTab = left;
        if (SelectedTab != left) SelectedTab = left;
    }

    /// <summary>Teilung aufheben: der rechte Tab bleibt offen, angezeigt wird wieder nur der gewählte.</summary>
    public void Unsplit()
    {
        SplitTab = null;
        UpdateSplit();
    }

    private IEnumerable<SshTabViewModel> SessionTabs => AllTabs.OfType<SshTabViewModel>();

    // ---- Abgedockte Sitzungen: eigene Fenster, z. B. auf einem zweiten Bildschirm ----

    /// <summary>Sitzungen in eigenen Fenstern. Sie stehen nicht in <see cref="Tabs"/>, damit sie nie doppelt angezeigt werden.</summary>
    public ObservableCollection<TabViewModel> DetachedTabs { get; } = [];

    /// <summary>Alle offenen Tabs, eingedockt und abgedockt.</summary>
    public IEnumerable<TabViewModel> AllTabs => Tabs.Concat(DetachedTabs);

    /// <summary>Tab in ein eigenes Fenster holen; <paramref name="screenPosition"/> = wohin (beim Herausziehen), sonst neben das Hauptfenster.</summary>
    public void DetachTab(TabViewModel tab, Avalonia.PixelPoint? screenPosition = null)
    {
        if (!tab.CanDetach || Host is null) return;
        var index = Tabs.IndexOf(tab);
        if (index < 0) return;
        Tabs.RemoveAt(index);
        if (SelectedTab is null || SelectedTab == tab) SelectedTab = Tabs[Math.Min(index, Tabs.Count - 1)];
        UpdateSplit();
        DetachedTabs.Add(tab);
        tab.IsDetached = true;
        Host.ShowDetachedTab(tab, screenPosition);
        StatusText = $"„{tab.Title}“ läuft jetzt in einem eigenen Fenster.";
    }

    /// <summary>Abgedockten Tab zurück ins Hauptfenster holen.</summary>
    public void DockTab(TabViewModel tab)
    {
        if (!DetachedTabs.Remove(tab)) return;
        tab.IsDetached = false;
        Host?.CloseDetachedTab(tab);
        Tabs.Add(tab);
        SelectedTab = tab;
    }

    private void SetToolbar(string mode)
    {
        _settings.Toolbar = mode == "Compact" ? "Compact" : "Standard";
        _settings.Save();
        OnPropertyChanged(nameof(IsCompactToolbar));
        OnPropertyChanged(nameof(IsStandardToolbar));
    }

    /// <summary>Schmale Befehlsleiste in einer Zeile; Standard ist die Leiste mit großen Symbolen und Gruppen.</summary>
    public bool IsCompactToolbar => _settings.Toolbar == "Compact";
    public bool IsStandardToolbar => !IsCompactToolbar;

    [RelayCommand]
    private void ToggleToolbar() => SetToolbar(IsCompactToolbar ? "Standard" : "Compact");

    [RelayCommand]
    private void SetTheme(string theme)
    {
        _settings.Theme = theme;
        _settings.Save();
        ApplyTheme(theme);
    }

    private static void ApplyTheme(string theme)
    {
        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = theme switch
            {
                "Light" => Avalonia.Styling.ThemeVariant.Light,
                "Dark" => Avalonia.Styling.ThemeVariant.Dark,
                _ => Avalonia.Styling.ThemeVariant.Default,
            };
    }

    public IUiHost? Host { get; set; }

    public ObservableCollection<NodeViewModel> Nodes { get; } = [];
    /// <summary>Eingerichtete Datenquellen (Umschalter im Kopf der Navigation und Startseite).</summary>
    public ObservableCollection<RecentFileViewModel> DataSources { get; } = [];
    public string AppVersion => $"IT-Desk {UpdateService.Current}";

    // ---- Programm-Updates ------------------------------------------------------------------

    private readonly UpdateService _updates = new();
    private bool _updateBusy;

    /// <summary>Hinweis in der Statusleiste, z. B. „Update 0.2.0 bereit“.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateNotice))]
    public partial string? UpdateNotice { get; set; }

    public bool HasUpdateNotice => UpdateNotice is not null;

    [ObservableProperty]
    public partial bool InstallUpdateOnExit { get; set; }

    public bool HasStagedUpdate => _updates.Staged is not null;
    public bool IsBetaChannel => _updates.EffectiveChannel(_settings.Updates) == "beta";
    public bool CanChangeChannel => _updates.Policy.Channel is null && !_updates.Policy.UpdatesDisabled;

    partial void OnInstallUpdateOnExitChanged(bool value) => _updates.InstallOnExit = value;

    [RelayCommand]
    private Task CheckForUpdates() => CheckForUpdatesAsync(silent: false);

    /// <summary>Suchen, im Hintergrund herunterladen und prüfen; installiert wird beim Beenden.</summary>
    private async Task CheckForUpdatesAsync(bool silent)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        try
        {
            if (!silent) StatusText = "Suche nach Updates …";
            var release = await _updates.CheckAsync(_settings.Updates);
            _settings.Save();
            if (release is null)
            {
                if (!silent) StatusText = $"IT-Desk {UpdateService.Current} ist aktuell.";
                return;
            }
            if (release.Asset is null)
            {
                UpdateNotice = $"Version {release.Version} verfügbar";
                if (!silent) StatusText = $"Version {release.Version} ist verfügbar, aber noch nicht für diese Plattform.";
                return;
            }

            UpdateNotice = $"Lade Update {release.Version} …";
            var progress = new Progress<double>(p => UpdateNotice = $"Lade Update {release.Version} … {p:0} %");
            var staged = await _updates.DownloadAsync(release, progress, CancellationToken.None);
            OnPropertyChanged(nameof(HasStagedUpdate));
            InstallUpdateOnExit = staged.InstallsOnExit;
            UpdateNotice = InstallUpdateOnExit
                ? $"Update {staged.Version} bereit – wird beim Beenden installiert"
                : $"Update {staged.Version} heruntergeladen";
            StatusText = release.IsCritical
                ? $"Wichtiges Sicherheitsupdate {staged.Version} bereit – bitte IT-Desk bald neu starten."
                : $"Update {staged.Version} geprüft und bereit.";
            // Neuerungen für „Neu in Version …“ nach der Installation merken.
            var version = staged.Version.ToString();
            _settings.Updates.WhatsNewVersion = version;
            _settings.Updates.WhatsNewNotes = [.. staged.Notes];
            // Hinweis mit Neuerungen einmal pro Version – bei der Suche von Hand immer.
            if (!silent || release.IsCritical || _settings.Updates.NotifiedVersion != version)
            {
                _settings.Updates.NotifiedVersion = version;
                _settings.Save();
                await ShowUpdateReadyAsync(staged, release.IsCritical);
            }
            else _settings.Save();
        }
        catch (Exception ex)
        {
            if (UpdateNotice?.StartsWith("Lade", StringComparison.Ordinal) == true) UpdateNotice = null;
            if (!silent) StatusText = ex is UpdateException ? ex.Message : $"Update-Prüfung fehlgeschlagen: {ex.Message}";
        }
        finally
        {
            _updateBusy = false;
        }
    }

    private async Task ShowUpdateReadyAsync(StagedUpdate staged, bool critical)
    {
        var dlg = staged.InstallsOnExit
            ? new ReleaseNotesDialogViewModel("Update bereit", $"IT-Desk {staged.Version} (du hast {UpdateService.Current})", staged.Notes,
                "Das Update ist heruntergeladen und geprüft. Installiert wird erst, wenn du IT-Desk beendest – laufende Sitzungen bleiben unberührt.",
                "Beim Beenden installieren", "Noch nicht", critical)
            : new ReleaseNotesDialogViewModel("Update bereit", $"IT-Desk {staged.Version} (du hast {UpdateService.Current})", staged.Notes,
                "Das Paket ist heruntergeladen und geprüft. Beim Beenden zeigt IT-Desk die Datei, damit du sie installieren kannst.",
                "Verstanden", null, critical);
        var ok = await ShowDialogAsync(dlg);
        if (staged.InstallsOnExit) InstallUpdateOnExit = ok;
        UpdateNotice = InstallUpdateOnExit
            ? $"Update {staged.Version} bereit – wird beim Beenden installiert"
            : $"Update {staged.Version} heruntergeladen";
    }

    /// <summary>Erster Start nach einem Update: einmal zeigen, was neu ist.</summary>
    private async Task ShowWhatsNewAsync()
    {
        var u = _settings.Updates;
        if (u.WhatsNewVersion is not { } v || v != UpdateService.Current.ToString()) return;
        var notes = u.WhatsNewNotes ?? [];
        u.WhatsNewVersion = null;
        u.WhatsNewNotes = null;
        _settings.Save();
        await ShowDialogAsync(new ReleaseNotesDialogViewModel("IT-Desk wurde aktualisiert", $"Version {v}", notes,
            "Das Update ist installiert. Das hat sich geändert:", "Los geht's", null));
    }

    /// <summary>Automatische Prüfung beim Start (höchstens einmal in 20 Stunden).</summary>
    private void StartBackgroundUpdateCheck()
    {
        UpdateService.CleanUp();
        if (!UpdateService.IsConfigured || _updates.Policy.UpdatesDisabled || !_settings.Updates.AutoCheck) return;
        if (_settings.Updates.LastCheck is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromHours(20)) return;
        _ = CheckForUpdatesAsync(silent: true);
    }

    /// <summary>Beim Beenden: geprüftes Update installieren (falls gewünscht).</summary>
    public void OnExit()
    {
        _probeTimer?.Stop();
        CleanAttachmentTemp(); // entschlüsselte Kopien geöffneter Anhänge
        _updates.ApplyOnExit();
    }

    /// <summary>Datei oder Team-Datenbank verlangt eine neuere Programmversion: Update direkt anbieten.</summary>
    private async Task OfferUpdateAsync(ClientTooOldException tooOld)
    {
        UpdateNotice ??= tooOld.RequiredVersion is { } v ? $"IT-Desk {v} erforderlich" : "Neuere IT-Desk-Version erforderlich";
        if (!UpdateService.IsConfigured || _updates.Policy.UpdatesDisabled)
        {
            StatusText = _updates.Policy.UpdatesDisabled
                ? tooOld.Message.Replace(" (Hilfe → Nach Updates suchen)", "", StringComparison.Ordinal) + " Updates verteilt deine IT."
                : tooOld.Message;
            return;
        }
        if (_updates.Staged is { } staged)
        {
            InstallUpdateOnExit = staged.InstallsOnExit;
            StatusText = $"{tooOld.Message} Update {staged.Version} ist bereits geladen – bitte IT-Desk neu starten.";
            return;
        }
        var text = tooOld.Message + Environment.NewLine + Environment.NewLine + "Jetzt nach Updates suchen? Ein gefundenes Update wird im Hintergrund geladen, geprüft und beim Beenden installiert.";
        if (await ShowDialogAsync(new ConfirmDialogViewModel("Update erforderlich", text, "Nach Updates suchen", danger: false)))
            await CheckForUpdatesAsync(silent: false);
        else
            StatusText = tooOld.Message;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClosed), nameof(WindowTitle))]
    [NotifyCanExecuteChangedFor(nameof(LockCommand), nameof(NewFolderCommand), nameof(NewEntryCommand), nameof(NewItemCommand), nameof(ImportRdmCommand))]
    public partial bool IsOpen { get; set; }

    public bool IsClosed => !IsOpen;
    public bool HasDataSources => DataSources.Count > 0;
    public bool IsTreeEmpty => _folders.Count == 0 && _entries.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    public partial string DataSourceName { get; set; } = "";

    [ObservableProperty]
    public partial string DataSourceLocation { get; set; } = "";

    public string WindowTitle => IsOpen ? $"{DataSourceName} – IT-Desk" : "IT-Desk";

    // ---- Verbindungszustand der Datenquelle ----------------------------------------------

    private static readonly Avalonia.Media.IBrush LocalBrush = Controls.Palette.Info;
    private static readonly Avalonia.Media.IBrush OnlineBrush = Controls.Palette.Success;
    private static readonly Avalonia.Media.IBrush OfflineBrush = Controls.Palette.Warning;
    private static readonly Avalonia.Media.IBrush ConnectingBrush = Controls.Palette.Pending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceStateText), nameof(SourceStateBrush), nameof(SourceStateToolTip), nameof(SourceKindText), nameof(SourceStateIcon))]
    public partial DataSourceState SourceState { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceStateText), nameof(SourceStateToolTip))]
    public partial int PendingChanges { get; set; }

    /// <summary>Team-Datenbank verlangt eine neuere Version: lokale Kopie ist nur lesbar geöffnet.</summary>
    public bool IsOutdatedCopy => _source is ServerDataSource { OutdatedClient: not null };

    public string SourceStateText => IsOutdatedCopy ? "Nur lesen · Update nötig" : SourceState switch
    {
        DataSourceState.Online => PendingChanges > 0 ? $"Online · synchronisiere {PendingChanges}" : "Online",
        DataSourceState.Offline when IsWorkingOffline => PendingChanges > 0 ? $"Offline (gewählt) · {PendingChanges} vorgemerkt" : "Offline (gewählt)",
        DataSourceState.Offline => PendingChanges > 0 ? $"Offline · {PendingChanges} ausstehend" : "Offline",
        DataSourceState.Connecting => "Verbinde …",
        _ => "Lokal",
    };

    public string SourceKindText => SourceState switch
    {
        DataSourceState.Local => "Lokale Datei · verschlüsselt",
        DataSourceState.Online => "Datenbank · verbunden",
        DataSourceState.Offline => "Datenbank · getrennt",
        _ => "Datenbank",
    };

    public Avalonia.Media.IBrush SourceStateBrush => SourceState switch
    {
        DataSourceState.Online => OnlineBrush,
        DataSourceState.Offline => OfflineBrush,
        DataSourceState.Connecting => ConnectingBrush,
        _ => LocalBrush,
    };

    public Avalonia.Media.Geometry SourceStateIcon => SourceState == DataSourceState.Local ? Controls.Icons.File : Controls.Icons.Database;

    public string SourceStateToolTip => SourceStateDescription + (IsServerSource
        ? IsWorkingOffline ? "\n\nKlicken: wieder online gehen." : "\n\nKlicken: bewusst offline arbeiten."
        : "");

    private string SourceStateDescription => IsOutdatedCopy
        ? "Die Datenbank verlangt eine neuere IT-Desk-Version. Bis zum Update ist die lokale Kopie nur lesbar: Du kannst Sitzungen öffnen, aber nichts ändern."
        : SourceState switch
    {
        DataSourceState.Online => "Mit der Datenbank verbunden – Änderungen werden sofort gespeichert.",
        DataSourceState.Offline when IsWorkingOffline =>
            "Du arbeitest bewusst offline mit der lokalen Kopie. Änderungen werden übertragen, sobald du „Wieder online“ wählst.",
        DataSourceState.Offline => PendingChanges > 0
            ? $"Datenbank nicht erreichbar. {PendingChanges} Änderung(en) werden synchronisiert, sobald die Verbindung wieder steht."
            : "Datenbank nicht erreichbar – es wird mit der lokalen Kopie gearbeitet und automatisch neu verbunden. Änderungen werden danach übertragen.",
        DataSourceState.Connecting => "Verbindung zur Datenbank wird aufgebaut …",
        _ => "Lokale Datei – keine Datenbankverbindung nötig. Alle Inhalte liegen verschlüsselt auf diesem Gerät.",
    };

    private void OnSourceStateChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateSourceState);

    private void UpdateSourceState()
    {
        if (_source is null) return;
        SourceState = _source.State;
        PendingChanges = _source.PendingChanges;
        if (_source is ServerDataSource pg) DataSourceLocation = ServerLocationText(pg);
        OnPropertyChanged(nameof(IsOutdatedCopy));
        OnPropertyChanged(nameof(SourceStateText));
        OnPropertyChanged(nameof(SourceStateToolTip));
        OnPropertyChanged(nameof(IsWorkingOffline));
        OnPropertyChanged(nameof(WorkOfflineText));
        NotifyBackup();
        NotifyServerProperties();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedEntry), nameof(SelectedFolder), nameof(HasSelection), nameof(NothingSelected))]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(DeleteCommand), nameof(ConnectCommand), nameof(CopyHostCommand),
        nameof(CopyUsernameCommand), nameof(CopyPasswordCommand), nameof(CopyOtpCommand), nameof(ToggleOtpCommand), nameof(CopyDomainCommand), nameof(TogglePasswordCommand), nameof(ToggleFavoriteCommand),
        nameof(ConnectExternalCommand), nameof(CopyNameCommand), nameof(CopyUrlCommand), nameof(CopyCredentialsCommand), nameof(AddAttachmentCommand))]
    public partial NodeViewModel? SelectedNode { get; set; }

    public EntryNodeViewModel? SelectedEntry => SelectedNode as EntryNodeViewModel;
    public FolderNodeViewModel? SelectedFolder => SelectedNode as FolderNodeViewModel;
    public bool HasSelection => SelectedNode is not null;
    public bool NothingSelected => SelectedNode is null;

    partial void OnSelectedNodeChanged(NodeViewModel? value)
    {
        RevealedPassword = null;
        HideOtp();
        CredentialsStep = 0;
        NotifyTeamCommands();
        NotifyTreeActionProperties();
        _ = LoadAttachmentsAsync();
    }

    [ObservableProperty]
    public partial string FilterText { get; set; } = "";

    // Suche erst nach einer kurzen Tipp-Pause: jeder Neuaufbau erzeugt die sichtbaren Baumzeilen neu.
    private Avalonia.Threading.DispatcherTimer? _filterTimer;
    private static readonly TimeSpan FilterDelay = TimeSpan.FromMilliseconds(250);

    partial void OnFilterTextChanged(string value)
    {
        if (value.Length == 0) { RebuildTree(); return; } // Leeren wirkt sofort
        _filterTimer ??= new Avalonia.Threading.DispatcherTimer(FilterDelay, Avalonia.Threading.DispatcherPriority.Input, (_, _) => RebuildTree());
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordDisplay), nameof(IsPasswordRevealed))]
    public partial string? RevealedPassword { get; set; }

    public bool IsPasswordRevealed => RevealedPassword is not null;
    public string PasswordDisplay => RevealedPassword ?? "••••••••••";

    // ── Einmalcode (TOTP) in der Übersicht: verborgen wie das Passwort, aufgedeckt mit laufendem Countdown ──
    private Totp? _revealedTotp;
    private Avalonia.Threading.DispatcherTimer? _otpTimer;

    public bool IsOtpRevealed => _revealedTotp is not null;

    public string OtpDisplay
    {
        get
        {
            if (_revealedTotp is not { } totp) return "••• •••";
            var now = DateTimeOffset.UtcNow;
            var code = totp.Compute(now);
            if (code.Length == 6) code = $"{code[..3]} {code[3..]}";
            return $"{code}   (noch {totp.SecondsRemaining(now)} s)";
        }
    }

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task ToggleOtp()
    {
        if (_revealedTotp is not null) { HideOtp(); return; }
        if (_source is null || SelectedEntry is not { Entry.HasOtp: true } node) return;
        var totp = Totp.TryParse(await _source.GetOtpAsync(node.Id), out _);
        if (totp is null) { StatusText = "Das OTP-Geheimnis ist ungültig."; return; }
        if (SelectedEntry?.Id != node.Id) return; // inzwischen anderer Eintrag gewählt
        _revealedTotp = totp;
        _otpTimer ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), Avalonia.Threading.DispatcherPriority.Background,
            (_, _) => OnPropertyChanged(nameof(OtpDisplay)));
        _otpTimer.Start();
        OnPropertyChanged(nameof(OtpDisplay));
        OnPropertyChanged(nameof(IsOtpRevealed));
    }

    private void HideOtp()
    {
        if (_revealedTotp is null) return;
        _revealedTotp = null;
        _otpTimer?.Stop();
        OnPropertyChanged(nameof(OtpDisplay));
        OnPropertyChanged(nameof(IsOtpRevealed));
    }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Bereit";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EntryCountText))]
    public partial int EntryCount { get; set; }

    public string EntryCountText => EntryCount == 1 ? "1 Eintrag" : $"{EntryCount} Einträge";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDialog))]
    public partial DialogViewModel? Dialog { get; set; }

    public bool HasDialog => Dialog is not null;

    // ---- Start / Datei -------------------------------------------------------------------

    /// <summary>
    /// Beim Start: Datei aus der Befehlszeile (z. B. Doppelklick auf .itdesk), sonst die zuletzt verwendete Datenquelle.
    /// Beim allerersten Start fragt ein Assistent, womit gearbeitet wird.
    /// </summary>
    /// <param name="splash">Startfenster, das die Schritte anzeigt; null ohne Startfenster.</param>
    public async Task InitializeAsync(string[] args, SplashViewModel? splash = null)
    {
        _startup = splash;
        try
        {
            splash?.Report(StartupStep.Settings);
            if (!await UnlockTwoFactorAsync()) return;
            StartBackgroundUpdateCheck();
            StartSourceProbing();
            var file = args.FirstOrDefault(a => a.EndsWith(ItDeskFile.Extension, StringComparison.OrdinalIgnoreCase) && File.Exists(a));
            if (file is not null)
            {
                ReportConnecting(file);
                await OpenPathAsync(Path.GetFullPath(file), TakeDevPassword());
                return;
            }

            if (_settings.IsFirstRun)
            {
                await RunWelcomeAsync(firstStart: true);
                return;
            }

            if ((_settings.RecentFiles.FirstOrDefault(IsAvailable) ?? _settings.DataSources.FirstOrDefault(IsAvailable)) is { } last)
            {
                ReportConnecting(last);
                await OpenPathAsync(last, TakeDevPassword());
            }
        }
        finally
        {
            _startup = null;
            splash?.Report(StartupStep.Done);
        }
        await ShowWhatsNewAsync();
    }

    private SplashViewModel? _startup;

    /// <summary>Wird ausgelöst, bevor ein Dialog erscheint – das Startfenster muss dann dem Hauptfenster weichen.</summary>
    public event Action? InteractionRequired;

    private void ReportConnecting(string location)
    {
        if (_startup is null) return;
        _startup.SourceName = new RecentFileViewModel(location).Name;
        _startup.Report(StartupStep.Connecting);
    }

    /// <summary>Einrichtungsassistent: lokale Datei, PostgreSQL oder SQL Server.</summary>
    [RelayCommand]
    private Task RunWelcome() => RunWelcomeAsync(firstStart: false);

    private async Task RunWelcomeAsync(bool firstStart)
    {
        var dlg = new WelcomeDialogViewModel(firstStart);
        if (!await ShowDialogAsync(dlg)) return;
        // Kein verschachtelter Dialog: erst schließen, dann den gewählten Schritt öffnen.
        switch (dlg.Choice)
        {
            case WelcomeChoice.NewFile: await NewFile(); break;
            case WelcomeChoice.OpenFile: await OpenFile(); break;
            case WelcomeChoice.ConnectServer: await ConnectServerAsync(null, kind: dlg.Kind); break;
            case WelcomeChoice.SetupServer: await SetupServerAsync(null, dlg.Kind); break;
        }
    }


    /// <summary>Zu einer eingerichteten Datenquelle wechseln.</summary>
    [RelayCommand]
    private async Task SwitchSource(string location)
    {
        if (_source is not null && string.Equals(_source.Location, location, StringComparison.OrdinalIgnoreCase)) return;
        if (!await ConfirmCloseSessionsAsync("Datenquelle wechseln")) return;
        _sessionsConfirmed = true;
        try { await OpenPathAsync(location); }
        finally { _sessionsConfirmed = false; }
    }

    private bool _sessionsConfirmed;

    /// <summary>Datenquelle → Verwalten …: Liste ordnen, öffnen, entfernen, Passwörter vergessen, hinzufügen.</summary>
    [RelayCommand]
    private async Task ManageSources()
    {
        var dlg = new DataSourcesDialogViewModel(_settings, _source?.Location);
        await ShowDialogAsync(dlg);
        RefreshSources();
        // Kein verschachtelter Dialog: der gewählte Schritt läuft erst nach dem Schließen.
        switch (dlg.Action)
        {
            case DataSourcesAction.Open when dlg.ActionPath is { } path: await SwitchSource(path); break;
            case DataSourcesAction.Edit when dlg.ActionPath is { } edit: await EditSourceAsync(edit); break;
            case DataSourcesAction.Add: await RunWelcome(); break;
        }
    }

    /// <summary>
    /// Datenquelle bearbeiten: bei Servern Adresse, Datenbank, Benutzer und TLS, bei Dateien der Speicherort.
    /// Danach geht es zurück in „Datenquellen verwalten“; die geöffnete Server-Quelle wird neu verbunden.
    /// </summary>
    private async Task EditSourceAsync(string location)
    {
        var isCurrent = string.Equals(_source?.Location, location, StringComparison.OrdinalIgnoreCase);
        string? updated;
        var sameAccount = true;
        if (ServerProfile.TryParse(location, out var profile))
        {
            var dlg = new ServerEditDialogViewModel(profile);
            updated = await ShowDialogAsync(dlg) && dlg.Changed is { } result ? result.ToLocation() : null;
            sameAccount = dlg.Changed is { } r && r.Username == profile.Username;
        }
        else
        {
            updated = isCurrent || Host is null ? null : await Host.PickOpenFileAsync();
        }
        if (updated is null || string.Equals(updated, location, StringComparison.Ordinal))
        {
            await ManageSources();
            return;
        }

        // Gemerktes Passwort gehört zum Konto: bei gleichem Benutzer (bzw. gleicher Datei) mitnehmen.
        var remembered = CredentialStore.Get(location);
        CredentialStore.Forget(location);
        if (remembered is not null && sameAccount) CredentialStore.Set(updated, remembered);
        _settings.ReplaceSource(location, updated);
        RefreshSources();

        if (isCurrent && ServerProfile.TryParse(updated, out var changed))
        {
            StatusText = $"Verbindung geändert – verbinde mit {changed.DisplayName} …";
            await ConnectServerAsync(changed, kind: changed.Kind);
        }
        else
        {
            await ManageSources();
        }
    }

    /// <summary>Datenquelle aus der Liste nehmen (Datei bzw. Datenbank bleiben erhalten, gemerktes Passwort wird gelöscht).</summary>
    [RelayCommand]
    private void RemoveSource(string location)
    {
        if (_source is not null && string.Equals(_source.Location, location, StringComparison.OrdinalIgnoreCase)) return;
        var name = new RecentFileViewModel(location).Name;
        _settings.RemoveSource(location);
        CredentialStore.Forget(location);
        RefreshSources();
        StatusText = $"„{name}“ aus der Liste entfernt. Die Datei bzw. Datenbank selbst bleibt erhalten.";
    }

    /// <summary>Für die geöffnete Datenquelle ist ein Passwort auf diesem Gerät gemerkt.</summary>
    public bool HasRememberedPassword => _source is not null && CredentialStore.Has(_source.Location);

    [RelayCommand]
    private void ForgetPassword()
    {
        if (_source is null) return;
        CredentialStore.Forget(_source.Location);
        OnPropertyChanged(nameof(HasRememberedPassword));
        StatusText = "Gemerktes Passwort gelöscht – beim nächsten Start wird wieder gefragt.";
    }

    [RelayCommand]
    private async Task NewFile()
    {
        if (Host is null) return;
        var path = await Host.PickSaveFileAsync("Verbindungen" + ItDeskFile.Extension);
        if (path is null) return;
        if (!path.EndsWith(ItDeskFile.Extension, StringComparison.OrdinalIgnoreCase)) path += ItDeskFile.Extension;
        if (File.Exists(path))
        {
            StatusText = "Die Datei existiert bereits – bitte über „Öffnen“ laden.";
            return;
        }

        var dlg = PasswordDialogViewModel.ForCreate(path);
        if (!await ShowDialogAsync(dlg)) return;

        try
        {
            StatusText = "Datei wird angelegt …";
            var file = await ItDeskFile.CreateAsync(path, dlg.Password);
            await AttachAsync(file);
            StatusText = $"Neue Datei {file.DisplayName} angelegt.";
        }
        catch (Exception ex)
        {
            StatusText = $"Anlegen fehlgeschlagen: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task OpenFile()
    {
        if (Host is null) return;
        var path = await Host.PickOpenFileAsync();
        if (path is not null) await OpenPathAsync(path);
    }

    /// <summary>
    /// Nur Debug-Builds: Master-Passwort aus ITDESK_DEV_PASSWORD (setzt start-dev.cmd für die Demo-Datei).
    /// Die Variable wird sofort gelöscht, damit sie nicht an gestartete Programme (mstsc, ssh …) vererbt wird.
    /// Release-Builds ignorieren sie vollständig.
    /// </summary>
    private static string? TakeDevPassword()
    {
#if DEBUG
        var pw = Environment.GetEnvironmentVariable("ITDESK_DEV_PASSWORD");
        Environment.SetEnvironmentVariable("ITDESK_DEV_PASSWORD", null);
        return string.IsNullOrEmpty(pw) ? null : pw;
#else
        return null;
#endif
    }

    /// <param name="useRemembered">false nach „Sperren“: dann immer nach dem Passwort fragen.</param>
    private async Task OpenPathAsync(string path, string? devPassword = null, bool useRemembered = true)
    {
        if (ServerProfile.TryParse(path, out var server))
        {
            await ConnectServerAsync(server, useRemembered);
            return;
        }
        if (!File.Exists(path))
        {
            StatusText = $"Datei nicht gefunden: {path}";
            _settings.RecentFiles.Remove(path);
            _settings.Save();
            RefreshSources();
            return;
        }

        if (useRemembered && CredentialStore.Get(path) is { } remembered)
        {
            try
            {
                var file = await ItDeskFile.OpenAsync(path, remembered);
                await AttachAsync(file);
                StatusText = $"{file.DisplayName} geöffnet (Passwort auf diesem Gerät gemerkt).";
                return;
            }
            catch (WrongPasswordException) { CredentialStore.Forget(path); /* Passwort geändert → normal fragen */ }
            catch (ClientTooOldException ex) { await OfferUpdateAsync(ex); return; }
            catch (Exception ex) { StatusText = ex.Message; }
        }

        if (devPassword is not null)
        {
            try
            {
                var file = await ItDeskFile.OpenAsync(path, devPassword);
                await AttachAsync(file);
                StatusText = $"{file.DisplayName} geöffnet (Entwicklermodus: automatisch entsperrt).";
                return;
            }
            catch (Exception) { /* falsches Passwort o. Ä. → normale Abfrage */ }
        }

        ItDeskFile? opened = null;
        ClientTooOldException? tooOld = null;
        PasswordDialogViewModel? dlg = null;
        dlg = PasswordDialogViewModel.ForUnlock(path, async pw =>
        {
            try
            {
                opened = await ItDeskFile.OpenAsync(path, pw);
                return null;
            }
            catch (WrongPasswordException) { return "Falsches Master-Passwort."; }
            catch (ClientTooOldException ex) { tooOld = ex; return ex.Message; }
            catch (Exception ex) { return ex.Message; }
        });

        dlg.RememberPassword = CredentialStore.Has(path);
        if (!await ShowDialogAsync(dlg) || opened is null)
        {
            if (tooOld is not null) await OfferUpdateAsync(tooOld);
            return;
        }
        if (dlg.RememberPassword && dlg.CanRemember) CredentialStore.Set(path, dlg.Password);
        else CredentialStore.Forget(path);
        dlg.Password = "";
        await AttachAsync(opened);
        StatusText = $"{opened.DisplayName} geöffnet.";
    }

    private async Task AttachAsync(IDataSource source)
    {
        _startup?.Report(StartupStep.Loading);
        await CloseSourceAsync();
        _source = source;
        _folders.Clear();
        _entries.Clear();
        foreach (var f in await source.GetFoldersAsync()) _folders[f.Id] = f;
        foreach (var e in await source.GetEntriesAsync()) _entries[e.Id] = e;
        _entriesFrom = source;
        await ReloadLibraryAsync();

        DataSourceName = source.DisplayName;
        DataSourceLocation = source is ServerDataSource pg ? ServerLocationText(pg) : source.Location;
        source.StateChanged += OnSourceStateChanged;
        source.RemoteChanged += OnRemoteChanged;
        if (source is ServerDataSource pgSource)
        {
            pgSource.Notice += OnServerNotice;
            pgSource.BackupAlerts += OnBackupAlerts;
            pgSource.BackupServiceAlert += OnBackupServiceAlert;
        }
        UpdateSourceState();
        FilterText = "";
        IsOpen = true;
        _restrictedFolders = [];
        RebuildTree();
        _ = RefreshRestrictedFoldersAsync();

        // Die erste verwendete Datenquelle wird automatisch Standard (später unter Datenquelle → Verwalten änderbar).
        _settings.AddSource(source.Location);
        _settings.AddRecent(source.Location);
        RefreshSources();
    }

    private bool CanUseSource() => IsOpen;

    /// <summary>SSH-Schlüssel und Hervorhebungsregeln aus der Datenquelle (plus persönliche Regelsets) neu laden.</summary>
    public async Task ReloadLibraryAsync()
    {
        if (_source is null) return;
        try
        {
            _sshKeys = [.. await _source.GetSshKeysAsync()];
            _highlightSets = [.. await _source.GetHighlightSetsAsync(), .. _settings.PersonalHighlightSets];
        }
        catch (Exception ex)
        {
            StatusText = $"Bibliothek konnte nicht geladen werden: {ex.Message}";
        }
    }

    public IReadOnlyList<SshKey> SshKeys => _sshKeys;
    public IReadOnlyList<HighlightSet> HighlightSets => _highlightSets;
    public IDataSource? Source => _source;
    public AppSettings Settings => _settings;

    public int CountEntriesUsingKey(Guid keyId) => _entries.Values.Count(e => e.SshKeyId == keyId);

    /// <summary>Ordnerbindung für SSH-Schlüssel gibt es nur bei Server-Datenquellen (dort setzt der Server die Berechtigungen durch).</summary>
    public bool SupportsKeyFolders => _source is ServerDataSource;

    /// <summary>Auswahl für die Ordnerbindung eines SSH-Schlüssels; der erste Eintrag steht für „ohne Bindung“.</summary>
    public List<FolderOption> KeyFolderOptions()
    {
        var list = BuildFolderOptions();
        list[0] = new FolderOption(null, "Alle Benutzer der Datenquelle", 0);
        return list;
    }

    [RelayCommand(CanExecute = nameof(CanUseSource))]
    private async Task ManageSshKeys()
    {
        await ShowDialogAsync(new SshKeysDialogViewModel(this));
    }

    /// <summary>Regelset speichern (persönlich: lokal, sonst Datenquelle) und offene Terminals aktualisieren.</summary>
    public async Task PersistHighlightSetAsync(HighlightSet set)
    {
        if (set.IsPersonal)
        {
            var list = _settings.PersonalHighlightSets;
            if (set.IsDefault) foreach (var s in list) s.IsDefault = false;
            list.RemoveAll(s => s.Id == set.Id);
            set.UpdatedAt = DateTimeOffset.UtcNow;
            list.Add(set);
            _settings.Save();
        }
        else if (_source is not null)
        {
            await _source.SaveHighlightSetAsync(set);
        }
        await ReloadLibraryAsync();
        ApplyTerminalSettingsToTabs();
    }

    /// <summary>Markierten Terminal-Text als Regel übernehmen (Rechtsklick → „Markierten Text hervorheben …“).</summary>
    public async Task QuickHighlightAsync(string text, Guid? entryId)
    {
        var entry = entryId is { } id && _entries.TryGetValue(id, out var e) ? e : null;
        // Vorschlag: das Set, das diese Sitzung gerade nutzt.
        var current = entry?.HighlightMode == HighlightMode.Set ? entry.HighlightSetId
            : (_highlightSets.FirstOrDefault(s => s.IsDefault && s.IsPersonal) ?? _highlightSets.FirstOrDefault(s => s.IsDefault))?.Id;
        var dlg = new QuickHighlightDialogViewModel(text, _highlightSets, current);
        if (!await ShowDialogAsync(dlg)) return;

        HighlightSet set;
        if (dlg.Target.SetId is { } setId && _highlightSets.FirstOrDefault(s => s.Id == setId) is { } existing)
        {
            set = existing.Clone();
        }
        else
        {
            set = _settings.PersonalHighlightSets.FirstOrDefault(s => s.Name == QuickHighlightDialogViewModel.NewSetName)?.Clone()
                ?? new HighlightSet { Name = QuickHighlightDialogViewModel.NewSetName, IsPersonal = true };
            // Ohne Standard-Set würde die Regel nirgends greifen.
            if (!_highlightSets.Any(s => s.IsDefault)) set.IsDefault = true;
        }
        // Eigene Wörter haben Vorrang vor allgemeinen Mustern.
        set.Rules.Insert(0, dlg.ToRule());
        try
        {
            await PersistHighlightSetAsync(set);
            var saved = _highlightSets.FirstOrDefault(s => s.Id == set.Id)?.Rules;
            var appliesHere = entry is null || ReferenceEquals(HighlightRulesFor(entry), saved);
            StatusText = !_settings.Terminal.HighlightEnabled
                ? $"„{text}“ zu „{set.Name}“ hinzugefügt. Hinweis: Hervorhebung ist ausgeschaltet (Einstellungen → Terminal)."
                : appliesHere
                    ? $"„{text}“ wird jetzt hervorgehoben (Regelset „{set.Name}“)."
                    : $"„{text}“ zu „{set.Name}“ hinzugefügt. Diese Sitzung nutzt ein anderes Regelset (Sitzung bearbeiten → SSH).";
        }
        catch (Exception ex)
        {
            StatusText = $"Speichern fehlgeschlagen: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ManageHighlighting()
    {
        await ShowDialogAsync(new HighlightDialogViewModel(this));
    }

    /// <summary>Persönliche Befehlsbausteine (Schaltfläche „Bausteine“ in SSH- und Konsolen-Tabs).</summary>
    public System.Collections.ObjectModel.ObservableCollection<CommandSnippet> CommandSnippets => _commandSnippets ??= [.. _settings.CommandSnippets];
    private System.Collections.ObjectModel.ObservableCollection<CommandSnippet>? _commandSnippets;

    [RelayCommand]
    private async Task ManageSnippets()
    {
        var dlg = new SnippetsDialogViewModel(CommandSnippets.Select(s => s.Clone()));
        if (!await ShowDialogAsync(dlg)) return;
        var snippets = dlg.ToSnippets();
        _settings.CommandSnippets = snippets;
        _settings.Save();
        CommandSnippets.Clear();
        foreach (var s in snippets) CommandSnippets.Add(s);
        StatusText = "Befehlsbausteine gespeichert.";
    }

    /// <summary>Einstellungsfenster (Werkzeuge → Einstellungen, Strg+,); optional direkt in einem Bereich.</summary>
    [RelayCommand]
    private async Task OpenSettings(string? section)
    {
        var preview = _highlightSets.FirstOrDefault(s => s.IsDefault)?.Rules;
        var dlg = new SettingsDialogViewModel(new TerminalSettingsDialogViewModel(_settings.Terminal, preview) { IsEmbedded = true },
            _settings.Theme, IsCompactToolbar, section)
        {
            TwoFactorSupported = TwoFactorSupported,
            TwoFactorEnabled = TwoFactorStore.IsEnabled,
            SecurityKeysSupported = WebAuthn.IsAvailable,
            SecurityKeyCount = TwoFactorStore.Load()?.SecurityKeys.Count ?? 0,
            IsServerSource = IsServerSource,
            HasRememberedPassword = HasRememberedPassword,
            VersionText = AppVersion,
            CanChangeChannel = CanChangeChannel,
            HasStagedUpdate = HasStagedUpdate,
            BetaChannel = IsBetaChannel,
            InstallOnExit = InstallUpdateOnExit,
        };
        dlg.LoadBitwarden(_settings.Bitwarden);
        if (!await ShowDialogAsync(dlg)) return;

        // Übernehmen
        if (dlg.Theme != _settings.Theme) SetTheme(dlg.Theme);
        if (dlg.CompactToolbar != IsCompactToolbar) SetToolbar(dlg.CompactToolbar ? "Compact" : "Standard");
        _settings.Terminal = dlg.Terminal.ToSettings();
        if (CanChangeChannel && dlg.BetaChannel != IsBetaChannel) _settings.Updates.Channel = dlg.BetaChannel ? "beta" : "stable";
        _settings.Save();
        ApplyTerminalSettingsToTabs();
        OnPropertyChanged(nameof(IsBetaChannel));
        if (HasStagedUpdate) InstallUpdateOnExit = dlg.InstallOnExit;
        dlg.SaveBitwarden(_settings.Bitwarden);
        _settings.Save();
        if (!_settings.Bitwarden.Enabled)
        {
            CancelBitwardenSync(); // laufenden Abgleich abbrechen
            _bitwarden = null;     // Sitzungsschlüssel sofort verwerfen
        }
        StatusText = "Einstellungen gespeichert.";

        // Danach gewünschten Dialog öffnen (es ist immer nur einer offen)
        switch (dlg.FollowUp)
        {
            case SettingsFollowUp.CheckForUpdates: await CheckForUpdatesAsync(silent: false); break;
            case SettingsFollowUp.EditHighlighting: await ManageHighlighting(); break;
            case SettingsFollowUp.TwoFactor: await ToggleTwoFactor(); break;
            case SettingsFollowUp.SecurityKeys: await ManageSecurityKeys(); break;
            case SettingsFollowUp.ChangeServerPassword: await ChangeServerPassword(); break;
            case SettingsFollowUp.ForgetPassword: ForgetPassword(); break;
            case SettingsFollowUp.SyncBitwarden: await SyncBitwarden(); break;
        }
    }

    private EditorLibrary BuildLibrary() =>
        new(_sshKeys, [.. _entries.Values.Where(e => e.Type == ConnectionType.Ssh)], _highlightSets)
        {
            PickFile = Host is { } host ? host.PickAnyFileAsync : null,
        };

    [RelayCommand(CanExecute = nameof(CanUseSource))]
    private async Task Lock()
    {
        if (!await ConfirmCloseSessionsAsync("Sperren")) return;
        _bitwarden = null; // Bitwarden-Sitzungsschlüssel verwerfen: nach dem Entsperren fragt der Abgleich wieder
        var path = _source?.Location;
        await CloseSourceAsync();
        StatusText = "Gesperrt.";
        if (path is not null) await OpenPathAsync(path, useRemembered: false);
    }

    [RelayCommand]
    private async Task CloseFile()
    {
        if (!await ConfirmCloseSessionsAsync("Schließen")) return;
        await CloseSourceAsync();
        StatusText = "Datenquelle geschlossen.";
    }

    private async Task CloseSourceAsync()
    {
        CancelBitwardenSync();
        CloseAllSessions();
        if (_source is not null)
        {
            _source.StateChanged -= OnSourceStateChanged;
            _source.RemoteChanged -= OnRemoteChanged;
            if (_source is ServerDataSource pgSource)
            {
                pgSource.Notice -= OnServerNotice;
                pgSource.BackupAlerts -= OnBackupAlerts;
                pgSource.BackupServiceAlert -= OnBackupServiceAlert;
            }
            await _source.DisposeAsync();
        }
        _source = null;
        _folders.Clear();
        _entries.Clear();
        _expanded.Clear();
        Nodes.Clear();
        SelectedNode = null;
        RevealedPassword = null;
        IsOpen = false;
        _restrictedFolders = [];
        EntryCount = 0;
        DataSourceName = "";
        DataSourceLocation = "";
        RefreshSources();
        NotifyServerProperties();
    }

    private void RefreshSources()
    {
        DataSources.Clear();
        var current = _source?.Location;
        foreach (var p in _settings.DataSources.Where(IsAvailable))
            DataSources.Add(new RecentFileViewModel(p, string.Equals(p, current, StringComparison.OrdinalIgnoreCase)));
        UpdateCurrentSourceDot();
        OnPropertyChanged(nameof(HasDataSources));
        OnPropertyChanged(nameof(HasRememberedPassword));
        _ = ProbeSourcesAsync();
    }

    // ---- Zustandspunkt der Datenbank-Datenquellen ----

    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private Avalonia.Threading.DispatcherTimer? _probeTimer;
    private bool _probing;

    /// <summary>Logo der aktiven Datenquelle (PostgreSQL, SQL Server); null bei lokalen Dateien.</summary>
    public Avalonia.Media.IImage? SourceLogo => Controls.VendorLogo.ForLocation(_source?.Location);
    public bool HasSourceLogo => SourceLogo is not null;
    public bool HasNoSourceLogo => !HasSourceLogo;

    partial void OnDataSourceLocationChanged(string value)
    {
        OnPropertyChanged(nameof(SourceLogo));
        OnPropertyChanged(nameof(HasSourceLogo));
        OnPropertyChanged(nameof(HasNoSourceLogo));
    }

    partial void OnSourceStateChanged(DataSourceState value)
    {
        UpdateCurrentSourceDot();
        OnPropertyChanged(nameof(DashboardSubtitle));
    }

    partial void OnDataSourceNameChanged(string value) => OnPropertyChanged(nameof(DashboardTitle));

    /// <summary>Die aktive Quelle zeigt ihren echten Verbindungszustand statt einer Port-Prüfung.</summary>
    private void UpdateCurrentSourceDot()
    {
        foreach (var row in DataSources.Where(r => r.IsCurrent))
            row.Reachability = SourceState switch
            {
                DataSourceState.Online => ServerReachabilityState.Reachable,
                DataSourceState.Offline => ServerReachabilityState.Unreachable,
                _ => ServerReachabilityState.Unknown,
            };
    }

    private void StartSourceProbing()
    {
        if (_probeTimer is not null) return;
        _probeTimer = new Avalonia.Threading.DispatcherTimer { Interval = ProbeInterval };
        _probeTimer.Tick += (_, _) => _ = ProbeSourcesAsync();
        _probeTimer.Start();
    }

    /// <summary>Prüft alle nicht aktiven Datenbanken (nur TCP, ohne Anmeldung). Läuft auf dem UI-Thread an, Prüfungen parallel.</summary>
    public async Task ProbeSourcesAsync()
    {
        if (_probing) return;
        var rows = DataSources.Where(r => r.Server is not null && !r.IsCurrent).ToList();
        if (rows.Count == 0) return;
        _probing = true;
        try
        {
            var results = await Task.WhenAll(rows.Select(r =>
                ITDesk.Data.Server.ServerReachability.ProbeAsync(r.Server!.Host, r.Server.Port, ProbeTimeout)));
            for (var i = 0; i < rows.Count; i++)
            {
                // Liste kann inzwischen neu aufgebaut sein: Ergebnis der aktuellen Zeile mit derselben Adresse zuordnen.
                var row = DataSources.FirstOrDefault(r => !r.IsCurrent && string.Equals(r.Path, rows[i].Path, StringComparison.OrdinalIgnoreCase));
                if (row is not null) row.Reachability = results[i] ? ServerReachabilityState.Reachable : ServerReachabilityState.Unreachable;
            }
        }
        finally { _probing = false; }
    }


    // ---- Server-Datenquellen (PostgreSQL, SQL Server) -----------------------------------------------

    /// <summary>Datei oder gespeicherte Server-Adresse.</summary>
    private static bool IsAvailable(string location) => ServerProfile.IsServerLocation(location) || File.Exists(location);

    private static string ServerLocationText(ServerDataSource pg) =>
        $"{pg.Login} · {pg.Profile.Host}:{pg.Profile.Port} · {pg.Role.Display()}";

    public bool IsServerSource => _source is ServerDataSource;
    public bool IsServerAdmin => _source is ServerDataSource { IsAdmin: true };

    private void NotifyServerProperties()
    {
        OnPropertyChanged(nameof(IsServerSource));
        OnPropertyChanged(nameof(IsServerAdmin));
        NotifyRibbon();
        ManageServerUsersCommand.NotifyCanExecuteChanged();
        NotifyTeamCommands();
        ChangeServerPasswordCommand.NotifyCanExecuteChanged();
        SyncServerCommand.NotifyCanExecuteChanged();
        ToggleWorkOfflineCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private Task ConnectServer() => ConnectServerAsync(LastServer());

    [RelayCommand]
    private Task SetupServer() => SetupServerAsync(LastServer());

    /// <summary>Geöffneter bzw. zuletzt verwendeter Server als Vorbelegung (inkl. TLS-Einstellung).</summary>
    private ServerProfile? LastServer()
    {
        if (_source is ServerDataSource pg) return pg.Profile;
        foreach (var location in _settings.RecentFiles)
            if (ServerProfile.TryParse(location, out var profile)) return profile;
        return null;
    }

    /// <summary>Anmeldung an einer Team-Datenbank; bietet bei leerer Datenbank die Einrichtung an.</summary>
    private async Task ConnectServerAsync(ServerProfile? preset, bool useRemembered = true, ServerKind kind = ServerKind.PostgreSql)
    {
        string? rememberedError = null;
        var keyChanged = false;
        var legacyLogin = false;
        IReadOnlyList<string>? trustUsers = null;
        if (preset is not null && useRemembered && CredentialStore.Get(preset.ToLocation()) is { } remembered)
        {
            StatusText = $"Verbinde mit {preset.DisplayName} …";
            try
            {
                var auto = await ServerDataSource.OpenAsync(preset, remembered);
                await AttachServerAsync(auto);
                return;
            }
            catch (WrongPasswordException) { CredentialStore.Forget(preset.ToLocation()); rememberedError = "Das gemerkte Passwort passt nicht mehr – bitte neu eingeben."; }
            catch (ClientTooOldException ex) { await OfferUpdateAsync(ex); return; }
            catch (SchemaOutdatedException) { await SetupServerAsync(preset, preset.Kind, upgradeLogin: remembered); return; }
            catch (TeamKeyChangedException ex) { rememberedError = ex.Message; keyChanged = true; }
            catch (LegacyLoginException ex) { rememberedError = ex.Message; legacyLogin = true; }
            catch (StartTrustRequiredException ex) { rememberedError = ex.Message + " Gib dazu dein Passwort ein."; trustUsers = ex.Logins; }
            catch (Exception ex) { rememberedError = ex.Message; }
        }

        var dlg = new ServerConnectDialogViewModel(preset, kind) { Error = rememberedError, KeyChanged = keyChanged, LegacyLogin = legacyLogin, TrustUsers = trustUsers };
        if (await ShowDialogAsync(dlg) && dlg.Opened is { } opened)
        {
            await AttachServerAsync(opened);
            return;
        }
        if (dlg.UpdateRequired is { } tooOld)
        {
            await OfferUpdateAsync(tooOld);
            return;
        }
        if (dlg.UpgradeRequired is not null && dlg.Draft(dlg.Username.Trim().ToLowerInvariant()) is { } outdated)
        {
            await SetupServerAsync(outdated, dlg.Kind, upgradeLogin: dlg.LoginAfterUpgrade, rememberLogin: dlg.RememberPassword && dlg.CanRemember);
            return;
        }
        // Kein verschachtelter Dialog: erst schließen, dann den Assistenten öffnen.
        if (dlg.SetupRequested) await SetupServerAsync(dlg.Draft(dlg.Username.Trim().ToLowerInvariant()), dlg.Kind);
    }

    /// <param name="upgradeLogin">
    /// Gesetzt, wenn die Anmeldung an einer veralteten Datenbank scheiterte: Der Assistent startet direkt beim Aktualisieren und
    /// meldet danach mit diesem Passwort an <paramref name="preset"/> an.
    /// </param>
    private async Task SetupServerAsync(ServerProfile? preset, ServerKind kind = ServerKind.PostgreSql, string? upgradeLogin = null, bool rememberLogin = false)
    {
        var upgrade = upgradeLogin is not null && preset is not null;
        var dlg = new ServerSetupDialogViewModel(preset, name => Host?.PickDownloadTargetAsync(name) ?? Task.FromResult<string?>(null), kind, upgrade);
        if (!await ShowDialogAsync(dlg))
        {
            if (upgrade) StatusText = "Die Datenbank wurde nicht aktualisiert. Ohne Aktualisierung kann diese Version nicht damit arbeiten.";
            return;
        }
        if (dlg.UpgradedOnly)
        {
            if (upgrade)
            {
                StatusText = $"Datenbank aktualisiert. Anmeldung als {preset!.Username} …";
                try
                {
                    var opened = await ServerDataSource.OpenAsync(preset, upgradeLogin!);
                    if (rememberLogin) CredentialStore.Set(opened.Location, upgradeLogin!);
                    await AttachServerAsync(opened);
                    return;
                }
                catch (Exception ex) when (ex is DataSourceException or InvalidDataSourceException)
                {
                    StatusText = $"Datenbank aktualisiert, Anmeldung fehlgeschlagen: {ex.Message}";
                }
                await ConnectServerAsync(preset, useRemembered: false, kind: preset.Kind);
                return;
            }
            StatusText = "Datenbank ist auf dem aktuellen Stand. Jetzt mit dem eigenen Konto anmelden.";
            await ConnectServerAsync(preset is null ? null : dlg.Draft(preset.Username), kind: dlg.Kind);
            return;
        }
        if (dlg.AdminProfile is not { } admin) return;

        // Direkt als neuer Administrator anmelden – dabei entsteht der Team-Schlüssel.
        StatusText = "Server eingerichtet. Anmeldung als Administrator, Team-Schlüssel wird erzeugt …";
        try
        {
            // Gerade selbst neu eingerichtet: Ein gemerkter Schlüssel einer früheren Datenbank gleichen Namens gilt nicht mehr.
            ServerDataSource.ForgetTeamKey(admin);
            var opened = await ServerDataSource.OpenAsync(admin, dlg.AdminPassword);
            if (dlg.RememberPassword && dlg.CanRemember) CredentialStore.Set(opened.Location, dlg.AdminPassword);
            dlg.AdminPassword = dlg.AdminPasswordRepeat = "";
            await AttachServerAsync(opened);
            StatusText = "Server eingerichtet und verbunden. Weitere Benutzer unter Team → Benutzer & Rechte.";
        }
        catch (Exception ex)
        {
            StatusText = $"Server eingerichtet, Anmeldung fehlgeschlagen: {ex.Message}";
            await ConnectServerAsync(admin);
        }
    }

    private async Task AttachServerAsync(ServerDataSource source)
    {
        try
        {
            if (!_sessionsConfirmed && !await ConfirmCloseSessionsAsync("Datenquelle wechseln"))
            {
                await source.DisposeAsync();
                return;
            }
            await AttachAsync(source);
            StatusText = source.State == DataSourceState.Offline
                ? $"{source.Profile.Host} nicht erreichbar – lokale Kopie von {source.DisplayName} geöffnet. Änderungen werden übertragen, sobald der Server wieder da ist."
                : $"Verbunden mit {source.DisplayName} als {source.Login} ({source.Role.Display()}).";
            if (source.TakeNotices() is { Count: > 0 } notices) StatusText = notices[^1];
            if (source.OutdatedClient is { } tooOld)
            {
                await OfferUpdateAsync(tooOld);
                StatusText = $"{tooOld.Message} Bis dahin ist die lokale Kopie von {source.DisplayName} nur lesbar geöffnet.";
            }
        }
        catch (Exception ex)
        {
            await source.DisposeAsync();
            StatusText = $"Laden fehlgeschlagen: {ex.Message}";
            return;
        }
        if (source.MustChangePassword && source.State == DataSourceState.Online)
        {
            if (await ShowDialogAsync(new ChangePasswordDialogViewModel(source, forced: true)))
                StatusText = "Eigenes Passwort gespeichert.";
            else
                StatusText = "Bitte das Startpasswort bald ändern (Einstellungen → Sicherheit → Passwort ändern …).";
        }
    }

    private bool CanManageServerUsers() => IsServerAdmin;

    [RelayCommand(CanExecute = nameof(CanManageServerUsers))]
    private async Task ManageServerUsers()
    {
        if (_source is not ServerDataSource pg) return;
        await ShowDialogAsync(new ServerUsersDialogViewModel(pg, async pw => { if (pw is not null) await CopySensitiveAsync(pw); },
            text => CopyPlain(text, "Einladung")));
        UpdateSourceState();
    }

    private bool CanChangeServerPassword() => IsServerSource;

    [RelayCommand(CanExecute = nameof(CanChangeServerPassword))]
    private async Task ChangeServerPassword()
    {
        if (_source is not ServerDataSource pg) return;
        if (await ShowDialogAsync(new ChangePasswordDialogViewModel(pg, forced: false))) StatusText = "Passwort geändert.";
    }

    private bool CanSyncServer() => IsServerSource && !IsWorkingOffline;

    /// <summary>Der Benutzer arbeitet bewusst offline (Team-Datenquelle).</summary>
    public bool IsWorkingOffline => _source is ServerDataSource { IsWorkingOffline: true };

    public string WorkOfflineText => IsWorkingOffline ? "Wieder online" : "Offline arbeiten";

    /// <summary>Bewusst offline arbeiten (z. B. unterwegs) bzw. wieder verbinden und Vorgemerktes übertragen.</summary>
    [RelayCommand(CanExecute = nameof(IsServerSource))]
    private async Task ToggleWorkOffline()
    {
        if (_source is not ServerDataSource pg) return;
        var offline = !pg.IsWorkingOffline;
        await pg.SetWorkOfflineAsync(offline);
        StatusText = offline
            ? "Du arbeitest offline. Änderungen bleiben auf diesem Gerät vorgemerkt, bis du wieder online gehst."
            : "Wieder online – vorgemerkte Änderungen werden übertragen.";
        UpdateSourceState();
    }

    /// <summary>Sofort mit dem Server abgleichen (sonst automatisch bei Änderungen und nach dem Wiederverbinden).</summary>
    [RelayCommand(CanExecute = nameof(CanSyncServer))]
    private async Task SyncServer()
    {
        if (_source is not ServerDataSource pg) return;
        StatusText = "Gleiche mit dem Server ab …";
        try
        {
            await pg.SyncNowAsync();
            await ReloadFromSourceAsync();
            await RefreshRestrictedFoldersAsync();
            StatusText = $"Abgeglichen ({DateTime.Now:HH:mm:ss}).";
        }
        catch (Exception ex)
        {
            StatusText = $"Abgleich nicht möglich: {ex.Message}";
        }
    }

    private void OnRemoteChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(async () => await ReloadFromSourceAsync(remote: true));

    private void OnServerNotice(string message) => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = message);

    /// <summary>Ordner, Sitzungen und Bibliothek neu laden (Änderungen anderer Benutzer oder nach einem Konflikt).</summary>
    public async Task ReloadFromSourceAsync(bool remote = false)
    {
        if (_source is not { } source) return;
        try
        {
            var folders = await source.GetFoldersAsync();
            var entries = await source.GetEntriesAsync();
            if (!ReferenceEquals(source, _source)) return; // inzwischen gewechselt
            _folders.Clear();
            _entries.Clear();
            foreach (var f in folders) _folders[f.Id] = f;
            foreach (var e in entries) _entries[e.Id] = e;
            _entriesFrom = source;
            await ReloadLibraryAsync();
            RebuildTree();
            ApplyTerminalSettingsToTabs();
            if (remote) StatusText = $"Stand vom Server übernommen ({DateTime.Now:HH:mm:ss}).";
        }
        catch (Exception ex)
        {
            StatusText = $"Neu laden fehlgeschlagen: {ex.Message}";
        }
    }

    // ---- Baum -------------------------------------------------------------------------

    private void RebuildTree()
    {
        _filterTimer?.Stop();
        QueueBitwardenSync();
        // Die Knoten werden neu erzeugt: alte Mehrfachmarkierung verwerfen, der Baum meldet die neue.
        _treeSelection = [];
        RefreshDashboard();
        var selectedId = SelectedNode?.Id;
        var filter = FilterText.Trim();
        var filtering = filter.Length > 0;

        var foldersByParent = _folders.Values.ToLookup(f => f.ParentId is { } p && _folders.ContainsKey(p) ? p : (Guid?)null);
        var entriesByFolder = _entries.Values.ToLookup(e => e.FolderId is { } f && _folders.ContainsKey(f) ? f : (Guid?)null);

        NodeViewModel? toSelect = null;

        void AddChildren(Guid? parentId, FolderNodeViewModel? parentNode, ICollection<NodeViewModel> target, bool parentMatched)
        {
            foreach (var folder in TreeMoves.Ordered(foldersByParent[parentId], NameComparer))
            {
                var node = new FolderNodeViewModel(folder, parentNode) { ExpandedChanged = OnExpandedChanged, IsRestricted = _restrictedFolders.Contains(folder.Id) };
                var matched = parentMatched || (filtering && EntryNodeViewModel.Contains(folder.Name, filter));
                AddChildren(folder.Id, node, node.Children, matched);
                CountTotals(node);
                if (filtering && !matched && node.Children.Count == 0) continue;
                // In der Suche klappt erst die Budget-Planung unten auf
                if (!filtering) node.IsExpanded = _expanded.Contains(folder.Id);
                target.Add(node);
                if (node.Id == selectedId) toSelect = node;
            }

            foreach (var entry in TreeMoves.Ordered(entriesByFolder[parentId], NameComparer))
            {
                var node = new EntryNodeViewModel(entry, parentNode);
                if (filtering && !parentMatched && !node.Matches(filter)) continue;
                target.Add(node);
                if (node.Id == selectedId) toSelect = node;
            }
        }

        var roots = new List<NodeViewModel>();
        AddChildren(null, null, roots, false);
        if (filtering)
        {
            // Nur so viele Treffer aufklappen, wie der Baum ohne Hängen darstellen kann
            foreach (var folder in TreeSearch.FoldersToExpand(roots.OfType<FolderNodeViewModel>(), roots.Count,
                         f => f.Children.Count, f => f.Children.OfType<FolderNodeViewModel>()))
                folder.IsExpanded = true;
        }

        Nodes.Clear();
        foreach (var node in roots) Nodes.Add(node);
        EntryCount = _entries.Count;
        OnPropertyChanged(nameof(IsTreeEmpty));
        SelectedNode = toSelect;
    }

    private static void CountTotals(FolderNodeViewModel node)
    {
        node.TotalEntries = node.Children.OfType<EntryNodeViewModel>().Count() + node.Children.OfType<FolderNodeViewModel>().Sum(f => f.TotalEntries);
        node.TotalFolders = node.Children.OfType<FolderNodeViewModel>().Sum(f => 1 + f.TotalFolders);
    }

    private void OnExpandedChanged(Guid id, bool expanded)
    {
        if (FilterText.Length > 0) return; // Suchergebnisse verändern den gespeicherten Zustand nicht
        if (expanded) _expanded.Add(id); else _expanded.Remove(id);
    }

    private void ExpandPathTo(Guid? folderId)
    {
        while (folderId is { } id && _folders.TryGetValue(id, out var f))
        {
            _expanded.Add(id);
            folderId = f.ParentId;
        }
    }

    private void SelectById(Guid id)
    {
        static NodeViewModel? Find(IEnumerable<NodeViewModel> nodes, Guid id)
        {
            foreach (var n in nodes)
            {
                if (n.Id == id) return n;
                if (Find(n.Children, id) is { } hit) return hit;
            }
            return null;
        }
        SelectedNode = Find(Nodes, id);
    }

    /// <summary>Ordnerliste für Auswahlfelder; <paramref name="exclude"/> samt Unterordnern wird ausgelassen.</summary>
    private List<FolderOption> BuildFolderOptions(Guid? exclude = null)
    {
        var result = new List<FolderOption> { FolderOption.Root };
        var byParent = _folders.Values.ToLookup(f => f.ParentId is { } p && _folders.ContainsKey(p) ? p : (Guid?)null);

        void Walk(Guid? parent, string prefix, int depth)
        {
            foreach (var f in TreeMoves.Ordered(byParent[parent], NameComparer))
            {
                if (f.Id == exclude) continue;
                var path = prefix.Length == 0 ? f.Name : $"{prefix}\\{f.Name}";
                result.Add(new FolderOption(f.Id, path, depth + 1));
                Walk(f.Id, path, depth + 1);
            }
        }
        Walk(null, "", 0);
        return result;
    }

    /// <summary>Ordner, in den neue Elemente kommen: ausgewählter Ordner oder Ordner der ausgewählten Sitzung.</summary>
    private Guid? CurrentFolderId => SelectedNode switch
    {
        FolderNodeViewModel f => f.Id,
        EntryNodeViewModel e => e.Entry.FolderId,
        _ => null,
    };

    // ---- Bearbeiten ---------------------------------------------------------------------

    /// <summary>Auswahl „Neuer Eintrag“: Art wählen, danach öffnet der passende Editor.</summary>
    [RelayCommand(CanExecute = nameof(CanUseSource))]
    private async Task NewItem()
    {
        if (_source is null) return;
        var path = CurrentFolderId is { } id ? BuildFolderOptions().FirstOrDefault(o => o.Id == id)?.Path : null;
        var dlg = new NewItemDialogViewModel(path, Plugins.Enabled.Select(p => p.Manifest!));
        if (!await ShowDialogAsync(dlg) || dlg.SelectedItem is not { } kind) return;
        if (kind.IsFolder) await NewFolder();
        else if (kind.PluginId is { } pluginId) await NewEntryCore(ConnectionType.Plugin, Plugins.Find(pluginId)?.Manifest);
        else if (kind.Type is { } type) await NewEntry(type);
    }

    [RelayCommand(CanExecute = nameof(CanUseSource))]
    private async Task NewFolder()
    {
        if (_source is null) return;
        var options = BuildFolderOptions();
        var dlg = new FolderDialogViewModel(true, "", options, options.First(o => o.Id == CurrentFolderId));
        dlg.SetHighlight(_highlightSets, HighlightMode.Default, null);
        if (!await ShowDialogAsync(dlg)) return;

        var folder = new Folder { Name = dlg.Name.Trim(), ParentId = dlg.SelectedParent.Id, Icon = dlg.SelectedIcon?.Key, Color = dlg.SelectedColor?.Key };
        dlg.ApplyHighlight(folder);
        await SaveAndRefresh(async () => await _source.SaveFolderAsync(folder), () => _folders[folder.Id] = folder, folder.ParentId, folder.Id);
        StatusText = $"Ordner „{folder.Name}“ angelegt.";
    }

    /// <summary>
    /// Datenquelle → Importieren → RDM: Exportdatei lesen, Vorschau mit Problemen zeigen und erst nach Bestätigung in einen neuen
    /// Ordner übernehmen. Nichts wird überschrieben oder zusammengeführt.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUseSource))]
    private async Task ImportRdm()
    {
        if (_source is null || Host is null) return;
        var host = Host;
        // Schritt 1: Dateien wählen – die .rdm (Pflicht) und die CSV (nur für Passwörter).
        var start = new RdmImportStartDialogViewModel(
            () => host.PickImportFileAsync("RDM-Export (.rdm) auswählen", "RDM-Export (.rdm, .xml)", ["*.rdm", "*.xml"]),
            () => host.PickImportFileAsync("CSV-Export aus RDM auswählen", "RDM-CSV-Export (.csv)", ["*.csv"]));
        if (!await ShowDialogAsync(start) || start.RdmPath is not { } path) return;
        var csvPath = start.CsvPath;

        ITDesk.Core.Import.RdmImportResult result;
        StatusText = "RDM-Export wird gelesen …";
        try { result = await Task.Run(() => ITDesk.Core.Import.RdmImport.ReadFile(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"Die Datei lässt sich nicht lesen: {ex.Message}";
            return;
        }
        var dlg = new RdmImportDialogViewModel(Path.GetFileName(path), result, _entries.Values, host.SetClipboardTextAsync,
            () => host.PickImportFileAsync("CSV-Export aus RDM auswählen", "RDM-CSV-Export (.csv)", ["*.csv"]));
        StatusText = "";
        // CSV im offenen Dialog laden, damit die Ladeanzeige zu sehen ist.
        if (csvPath is not null) _ = dlg.LoadCsvFromAsync(csvPath);
        // Übernommen wird im offenen Dialog (mit Fortschritt), damit bei tausenden Einträgen sichtbar ist, dass es läuft.
        dlg.Commit = progress => CommitRdmImportAsync(dlg, result, progress);
        await ShowDialogAsync(dlg);
    }

    /// <summary>Wie viele Ordner bzw. Einträge zusammen geschrieben werden, bevor die Oberfläche wieder zeichnen darf.</summary>
    private const int ImportChunk = 200;

    /// <summary>
    /// RDM-Import schreiben: in Paketen (bei der lokalen Datei je eine Transaktion statt eines Plattenzugriffs pro Eintrag),
    /// zwischen den Paketen bekommt die Oberfläche Zeit – so meldet Windows nicht „Keine Rückmeldung“.
    /// </summary>
    private async Task CommitRdmImportAsync(RdmImportDialogViewModel dlg, ITDesk.Core.Import.RdmImportResult result, IProgress<(int Done, int Total)> progress)
    {
        if (_source is not { } source) return;
        var root = new Folder { Name = dlg.TargetFolderName.Trim() };
        var created = 0;
        var failed = new List<string>();
        var folderPaths = dlg.KeepFolderStructure ? result.FolderPaths : [];
        var selected = dlg.Rows.Where(r => r.Include && r.Item.Entry is not null).ToList();
        var total = 1 + folderPaths.Count + selected.Count;
        var done = 0;
        try
        {
            // Ordnerstruktur aus RDM unter dem Importordner nachbauen (Eltern stehen vor Kindern) – nur, wenn gewünscht.
            var folderIds = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase) { [""] = root.Id };
            var folders = new List<Folder> { root };
            foreach (var folderPath in folderPaths)
            {
                var cut = folderPath.LastIndexOf('\\');
                var parent = cut < 0 ? "" : folderPath[..cut];
                var folder = new Folder { Name = folderPath[(cut + 1)..], ParentId = folderIds[parent] };
                folders.Add(folder);
                folderIds[folderPath] = folder.Id;
            }
            foreach (var chunk in folders.Chunk(ImportChunk))
            {
                using (var batch = (source as IBatchWrites)?.BeginBatch())
                await using (var deferral = (source as IDeferredSync)?.DeferSync())
                {
                    foreach (var folder in chunk) await source.SaveFolderAsync(folder);
                    batch?.Commit();
                    if (deferral is not null) await deferral.CompleteAsync();
                }
                foreach (var folder in chunk) _folders[folder.Id] = folder;
                done += chunk.Length;
                await ReportAndYield(progress, done, total);
            }

            foreach (var chunk in selected.Chunk(ImportChunk))
            {
                var saved = new List<Entry>();
                using (var batch = (source as IBatchWrites)?.BeginBatch())
                await using (var deferral = (source as IDeferredSync)?.DeferSync())
                {
                    foreach (var row in chunk)
                    {
                        var entry = row.Item.Entry!;
                        entry.FolderId = folderIds.GetValueOrDefault(row.Item.FolderPath, root.Id);
                        try
                        {
                            await source.SaveEntryAsync(entry, row.Item.Password is { } pw ? PasswordChange.Set(pw) : PasswordChange.Keep);
                            saved.Add(entry);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            failed.Add($"{row.Name}: {ex.Message}");
                        }
                    }
                    batch?.Commit();
                    if (deferral is not null) await deferral.CompleteAsync();
                }
                foreach (var entry in saved) _entries[entry.Id] = entry;
                created += saved.Count;
                done += chunk.Length;
                await ReportAndYield(progress, done, total);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failed.Add(ex.Message);
        }
        if (_folders.ContainsKey(root.Id))
        {
            ExpandPathTo(root.Id);
            RebuildTree();
            SelectById(root.Id);
        }
        StatusText = failed.Count == 0
            ? $"RDM-Import: {created} Einträge in „{root.Name}“ übernommen."
            : $"RDM-Import: {created} übernommen, {failed.Count} fehlgeschlagen – {failed[0]}";

        static async Task ReportAndYield(IProgress<(int, int)> progress, int done, int total)
        {
            progress.Report((done, total));
            // Niedrige Priorität: Zeichnen und Eingaben kommen vorher dran.
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseSource))]
    private Task NewEntry(ConnectionType type) => NewEntryCore(type, null);

    private async Task NewEntryCore(ConnectionType type, ITDesk.Protocols.Remote.Plugins.PluginManifest? plugin)
    {
        if (_source is null) return;
        if (type == ConnectionType.Plugin && plugin is null) { StatusText = "Das Plugin ist nicht (mehr) aktiviert."; return; }
        var entry = new Entry { Type = type, FolderId = CurrentFolderId };
        var options = BuildFolderOptions();
        var dlg = new EntryDialogViewModel(entry, true, options, options.First(o => o.Id == entry.FolderId), BuildLibrary());
        if (plugin is not null) dlg.AttachPlugin(plugin);
        if (!await ShowDialogAsync(dlg)) return;

        await SaveAndRefresh(async () => await _source.SaveEntryAsync(entry, dlg.PasswordChange, dlg.OtpChange), () => _entries[entry.Id] = entry, entry.FolderId, entry.Id);
        StatusText = $"Sitzung „{entry.Name}“ angelegt.";
        if (dlg.OpenAfterSave && _entries.ContainsKey(entry.Id)) await LaunchAsync(entry);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task Edit()
    {
        if (_source is null) return;
        switch (SelectedNode)
        {
            case EntryNodeViewModel e:
            {
                if (!ConnectionTypeInfo.IsKnown(e.Entry.Type))
                {
                    StatusText = "Dieser Eintragstyp stammt aus einer neueren IT-Desk-Version und kann hier nicht bearbeitet werden.";
                    return;
                }
                var copy = e.Entry.Clone();
                var options = BuildFolderOptions();
                var dlg = new EntryDialogViewModel(copy, false, options, options.FirstOrDefault(o => o.Id == copy.FolderId) ?? FolderOption.Root, BuildLibrary())
                {
                    HistoryText = e.HistoryText,
                    LoadStoredPassword = copy.HasPassword && _source is { } src ? () => src.GetPasswordAsync(copy.Id) : null,
                };
                if (copy.Type == ConnectionType.Plugin && Plugins.FindAny(copy.Get(ITDesk.Protocols.Remote.Plugins.PluginDefinition.IdOption)) is { Manifest: { } pm })
                    dlg.AttachPlugin(pm);
                if (!await ShowDialogAsync(dlg)) return;
                await SaveAndRefresh(async () => await _source.SaveEntryAsync(copy, dlg.PasswordChange, dlg.OtpChange), () => _entries[copy.Id] = copy, copy.FolderId, copy.Id);
                ApplyTerminalSettingsToTabs();
                StatusText = $"Sitzung „{copy.Name}“ gespeichert.";
                if (dlg.OpenAfterSave && _entries.TryGetValue(copy.Id, out var saved)) await LaunchAsync(saved);
                break;
            }
            case FolderNodeViewModel f:
            {
                var copy = f.Folder.Clone();
                var options = BuildFolderOptions(exclude: copy.Id);
                var dlg = new FolderDialogViewModel(false, copy.Name, options, options.FirstOrDefault(o => o.Id == copy.ParentId) ?? FolderOption.Root, copy.Icon, copy.Color);
                dlg.SetHighlight(_highlightSets, copy.HighlightMode, copy.HighlightSetId);
                if (!await ShowDialogAsync(dlg)) return;
                dlg.ApplyHighlight(copy);
                copy.Name = dlg.Name.Trim();
                copy.ParentId = dlg.SelectedParent.Id;
                copy.Icon = dlg.SelectedIcon?.Key;
                copy.Color = dlg.SelectedColor?.Key;
                await SaveAndRefresh(async () => await _source.SaveFolderAsync(copy), () => _folders[copy.Id] = copy, copy.ParentId, copy.Id);
                ApplyTerminalSettingsToTabs();
                StatusText = $"Ordner „{copy.Name}“ gespeichert.";
                break;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task Delete()
    {
        if (_source is null || SelectedNode is null) return;
        if (IsMultiSelection)
        {
            await DeleteSelectionAsync();
            return;
        }
        var node = SelectedNode;
        var message = node is FolderNodeViewModel f && (f.TotalEntries + f.TotalFolders) > 0
            ? $"Den Ordner „{f.Name}“ mit {f.Summary} wirklich löschen?"
            : $"„{node.Name}“ wirklich löschen?";
        if (!await ShowDialogAsync(new ConfirmDialogViewModel("Löschen", message, "Löschen", danger: true))) return;

        try
        {
            await DeleteNodeCoreAsync(node.Id);
            SelectedNode = null;
            RebuildTree();
            StatusText = $"„{node.Name}“ gelöscht.";
        }
        catch (Exception ex)
        {
            StatusText = $"Löschen fehlgeschlagen: {ex.Message}";
        }
    }

    /// <summary>Mehrere markierte Knoten mit einer einzigen Rückfrage löschen.</summary>
    private async Task DeleteSelectionAsync()
    {
        if (_source is null) return;
        var ids = TopLevelSelectionIds();
        if (ids.Count == 0) return;
        var folderCount = ids.Count(_folders.ContainsKey);
        var message = $"{ids.Count} Elemente wirklich löschen?"
            + (folderCount > 0 ? $" Darunter {(folderCount == 1 ? "1 Ordner" : $"{folderCount} Ordner")} mit allem, was darin liegt." : "");
        if (!await ShowDialogAsync(new ConfirmDialogViewModel("Löschen", message, $"{ids.Count} löschen", danger: true))) return;

        var deleted = 0;
        try
        {
            foreach (var id in ids)
            {
                await DeleteNodeCoreAsync(id);
                deleted++;
            }
            StatusText = $"{deleted} Elemente gelöscht.";
        }
        catch (Exception ex)
        {
            StatusText = $"Löschen fehlgeschlagen nach {deleted} von {ids.Count}: {ex.Message}";
        }
        SelectedNode = null;
        RebuildTree();
    }

    /// <summary>Löscht einen Eintrag bzw. Ordner in der Datenquelle und entfernt ihn (samt Unterbaum) aus dem lokalen Stand.</summary>
    private async Task DeleteNodeCoreAsync(Guid id)
    {
        if (_source is null) return;
        if (_folders.ContainsKey(id))
        {
            await _source.DeleteFolderAsync(id);
            // Unterbaum lokal entfernen
            var ids = new HashSet<Guid> { id };
            bool added;
            do
            {
                added = false;
                foreach (var sub in _folders.Values.Where(x => x.ParentId is { } p && ids.Contains(p) && !ids.Contains(x.Id)).ToList())
                    added |= ids.Add(sub.Id);
            } while (added);
            foreach (var fid in ids) _folders.Remove(fid);
            foreach (var e in _entries.Values.Where(e => e.FolderId is { } f && ids.Contains(f)).ToList()) _entries.Remove(e.Id);
        }
        else if (_entries.ContainsKey(id))
        {
            await _source.DeleteEntryAsync(id);
            _entries.Remove(id);
        }
    }

    private bool HasEntry() => SelectedNode is EntryNodeViewModel;

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task ToggleFavorite()
    {
        if (_source is null || SelectedEntry is not { } node) return;
        var copy = node.Entry.Clone();
        copy.IsFavorite = !copy.IsFavorite;
        await SaveAndRefresh(async () => await _source.SaveEntryAsync(copy, PasswordChange.Keep), () => _entries[copy.Id] = copy, copy.FolderId, copy.Id);
    }

    private async Task SaveAndRefresh(Func<Task> save, Action apply, Guid? parentToExpand, Guid select)
    {
        try
        {
            await save();
            apply();
            RefreshDocumentTabs();
            ExpandPathTo(parentToExpand);
            RebuildTree();
            SelectById(select);
        }
        catch (ConflictException ex)
        {
            StatusText = ex.Message;
            await ReloadFromSourceAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Speichern fehlgeschlagen: {ex.Message}";
        }
    }

    // ---- Verbinden & Zwischenablage ------------------------------------------------------

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task Connect()
    {
        if (SelectedEntry is { } node) await LaunchAsync(node.Entry);
    }

    private bool IsSshEntry() => SelectedNode is EntryNodeViewModel { Entry.Type: ConnectionType.Ssh };

    private bool IsEmbeddableEntry() => SelectedNode is EntryNodeViewModel { Entry.Type: ConnectionType.Ssh or ConnectionType.Rdp }
        || (SelectedNode is EntryNodeViewModel n && HasExternalAlternative(n.Entry));

    /// <summary>SSH im System-Terminal bzw. RDP mit mstsc/FreeRDP statt im eingebetteten Tab öffnen.</summary>
    [RelayCommand(CanExecute = nameof(IsEmbeddableEntry))]
    private async Task ConnectExternal()
    {
        if (SelectedEntry is { } node) await LaunchAsync(node.Entry, external: true);
    }

    /// <summary>Sitzung (z. B. aus einem eingebetteten Tab heraus) extern starten.</summary>
    public async Task ConnectExternalAsync(Guid? entryId)
    {
        if (entryId is { } id && _entries.TryGetValue(id, out var entry)) await LaunchAsync(entry, external: true);
        else StatusText = "Die Sitzung existiert nicht mehr.";
    }

    /// <param name="passwordOverride">Mit <paramref name="hasOverride"/>: dieses Passwort statt des gespeicherten (einmalig, „mit anderen Zugangsdaten“).</param>
    private async Task LaunchAsync(Entry entry, bool external = false, string? passwordOverride = null, bool hasOverride = false)
    {
        // Pro Eintrag festgelegt: Terminal-Sitzungen im eigenen Fenster statt im Tab.
        external |= EntryOptions.SupportsLaunchExternal(entry.Type) && entry.GetBool(EntryOptions.LaunchExternal);
        // Agent-Weiterleitung kann nur OpenSSH (SSH.NET hat dafür keine Schnittstelle).
        external |= entry.Type == ConnectionType.Ssh && entry.GetBool(EntryOptions.SshAgentForwarding);
        // Team-Server: „wer war wann verbunden“ ins Protokoll (im Hintergrund, verhindert nie das Verbinden).
        if (_source is ServerDataSource logTo && _entries.ContainsKey(entry.Id)) _ = logTo.LogConnectionAsync(entry.Id);
        try
        {
            var password = hasOverride ? passwordOverride
                : entry.HasPassword && _source is not null ? await _source.GetPasswordAsync(entry.Id) : null;
            if (await LaunchExtendedAsync(entry, password, external)) return;
            if (entry.Type == ConnectionType.Ssh && !external)
            {
                await OpenSshTabAsync(entry, password);
                return;
            }
            // Was IronRDP nicht kann (Gateway, Drucker, Multi-Monitor …), startet automatisch extern.
            var rdpExternalReason = entry.Type == ConnectionType.Rdp ? ITDesk.Protocols.Rdp.RdpExternalPolicy.ExternalReason(entry) : null;
            if (entry.Type == ConnectionType.Rdp && !external && !entry.RdpExternal && rdpExternalReason is null)
            {
                OpenRdpTab(entry, password);
                return;
            }
            var result = await _launchers[entry.Type].LaunchAsync(entry, password);
            if (result.CopyPasswordToClipboard && password is not null) await CopySensitiveAsync(password);
            StatusText = rdpExternalReason is not null && !external && !entry.RdpExternal && result.Success
                ? $"{result.Message} (extern wegen {rdpExternalReason})"
                : result.Message;
        }
        catch (Exception ex)
        {
            StatusText = $"Verbindung fehlgeschlagen: {ex.Message}";
        }
    }

    private async Task OpenSshTabAsync(Entry entry, string? password)
    {
        var entryId = _entries.ContainsKey(entry.Id) ? entry.Id : (Guid?)null;
        if (await BuildFullSshOptionsAsync(entry, password) is not { } options) return;

        var tab = new SshTabViewModel(this, entryId, entry.Name, options)
        {
            OtpCode = entry.HasOtp ? async () => (await GetOtpCodeAsync(entry.Id))?.Code : null,
        };
        tab.ApplyTerminalSettings(TerminalSettingsFor(entry), HighlightRulesFor(entry));
        Tabs.Add(tab);
        SelectedTab = tab;
        StatusText = $"SSH-Sitzung „{entry.Name}“ geöffnet.";
        _ = tab.StartAsync();
    }

    private void OpenRdpTab(Entry entry, string? password)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host)) { StatusText = "Ungültiger oder fehlender Host."; return; }
        if (!LaunchGuard.IsValidPort(entry.Port)) { StatusText = "Ungültiger Port."; return; }
        var entryId = _entries.ContainsKey(entry.Id) ? entry.Id : (Guid?)null;
        var tab = new RdpTabViewModel(this, entryId, entry.Name, entry.Host!, entry.Port ?? 3389, entry.Username, entry.Domain, password)
        {
            Extras = ITDesk.Protocols.Rdp.RdpExtras.From(entry),
        };
        Tabs.Add(tab);
        SelectedTab = tab;
        StatusText = $"RDP-Sitzung „{entry.Name}“ geöffnet.";
        _ = tab.StartAsync();
    }

    /// <summary>SFTP-Dateibrowser für die gewählte SSH-Sitzung öffnen.</summary>
    [RelayCommand(CanExecute = nameof(IsSshEntry))]
    private async Task OpenSftp()
    {
        if (SelectedEntry is not { } node) return;
        var entry = node.Entry;
        try
        {
            var password = entry.HasPassword && _source is not null ? await _source.GetPasswordAsync(entry.Id) : null;
            if (await BuildFullSshOptionsAsync(entry, password) is not { } options) return;
            OpenSftpTab(entry.Id, entry.Name, options, entry.HasOtp);
        }
        catch (Exception ex)
        {
            StatusText = $"Verbindung fehlgeschlagen: {ex.Message}";
        }
    }

    /// <summary>SFTP-Tab mit den Anmeldedaten eines (laufenden) SSH-Tabs öffnen.</summary>
    public void OpenSftpTab(Guid? entryId, string name, SshConnectOptions options, bool hasOtp)
    {
        var tab = new SftpTabViewModel(this, entryId is { } id && _entries.ContainsKey(id) ? id : null, name, options)
        {
            OtpCode = hasOtp && entryId is { } oid ? async () => (await GetOtpCodeAsync(oid))?.Code : null,
        };
        Tabs.Add(tab);
        SelectedTab = tab;
        StatusText = $"Dateibrowser für „{name}“ geöffnet.";
        _ = tab.StartAsync();
    }

    public bool EntryHasOtp(Guid? entryId) => entryId is { } id && _entries.TryGetValue(id, out var e) && e.HasOtp;

    /// <summary>Geänderte Terminal-Einstellungen bzw. Regeln auf alle offenen SSH-Tabs anwenden.</summary>
    public void ApplyTerminalSettingsToTabs()
    {
        foreach (var tab in SessionTabs)
        {
            var entry = tab.EntryId is { } id && _entries.TryGetValue(id, out var e) ? e : null;
            tab.ApplyTerminalSettings(TerminalSettingsFor(entry), entry is null ? tab.HighlightRules : HighlightRulesFor(entry));
        }
        ApplyTerminalSettingsToConsoleTabs();
    }

    public void CloseTab(TabViewModel tab)
    {
        if (!tab.CanClose) return;
        if (DetachedTabs.Remove(tab))
        {
            tab.IsDetached = false;
            Host?.CloseDetachedTab(tab);
            tab.Dispose();
            return;
        }
        var index = Tabs.IndexOf(tab);
        if (index < 0) return;
        tab.Dispose();
        Tabs.RemoveAt(index);
        if (SelectedTab is null || SelectedTab == tab) SelectedTab = Tabs[Math.Min(index, Tabs.Count - 1)];
        UpdateSplit();
    }

    [RelayCommand]
    private void NextTab() => SwitchTab(+1);

    [RelayCommand]
    private void PreviousTab() => SwitchTab(-1);

    private void SwitchTab(int delta)
    {
        if (Tabs.Count < 2) return;
        var index = SelectedTab is null ? 0 : Tabs.IndexOf(SelectedTab);
        SelectedTab = Tabs[(index + delta + Tabs.Count) % Tabs.Count];
    }

    /// <summary>Alle eingebetteten Sitzungen trennen und schließen.</summary>
    public void CloseAllSessions()
    {
        foreach (var tab in Tabs.Where(t => t.CanClose).ToList())
        {
            tab.Dispose();
            Tabs.Remove(tab);
        }
        foreach (var tab in DetachedTabs.ToList()) CloseTab(tab);
        SelectedTab = Overview;
        UpdateSplit();
    }

    private async Task<bool> ConfirmCloseSessionsAsync(string action)
    {
        var active = SessionTabs.Count(t => t.State is SessionState.Connected or SessionState.Connecting)
            + AllTabs.OfType<RdpTabViewModel>().Count(t => t.State is SessionState.Connected or SessionState.Connecting)
            + ActiveExtendedSessions();
        if (active == 0) return true;
        var text = active == 1 ? "Eine Sitzung ist noch verbunden und wird getrennt." : $"{active} Sitzungen sind noch verbunden und werden getrennt.";
        return await ShowDialogAsync(new ConfirmDialogViewModel(action, text, $"{action} und trennen", danger: true, Controls.Icons.Ssh));
    }

    /// <summary>Im Anmeldedialog eingegebenes Passwort in der Sitzung speichern.</summary>
    public async Task SaveSessionPasswordAsync(Guid entryId, string password)
    {
        if (_source is null || !_entries.TryGetValue(entryId, out var entry)) return;
        var copy = entry.Clone();
        await SaveAndRefresh(async () => await _source.SaveEntryAsync(copy, PasswordChange.Set(password)), () => _entries[copy.Id] = copy, copy.FolderId, SelectedNode?.Id ?? copy.Id);
        StatusText = $"Passwort für „{copy.Name}“ gespeichert.";
    }

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private Task CopyHost() => CopyPlain(SelectedEntry?.Entry.Host ?? SelectedEntry?.Entry.Target, "Host");

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private Task CopyName() => CopyPlain(SelectedEntry?.Entry.Name, "Name");

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private Task CopyUrl() => CopyPlain(SelectedEntry?.Entry.Url, "URL");

    /// <summary>0 = als Nächstes Benutzername, 1 = als Nächstes Passwort.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CredentialsButtonText))]
    public partial int CredentialsStep { get; set; }

    public string CredentialsButtonText => CredentialsStep == 1 ? "Jetzt Passwort kopieren" : "Benutzername und Passwort kopieren";

    private CancellationTokenSource? _credentialsReset;

    /// <summary>
    /// Zweistufig: erster Klick kopiert den Benutzernamen, zweiter Klick (innerhalb von 60 s) das Passwort –
    /// so lassen sich Anmeldemasken ohne Zwischenschritte füllen.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task CopyCredentials()
    {
        if (SelectedEntry is not { } node) return;
        _credentialsReset?.Cancel();
        if (CredentialsStep == 0 && !string.IsNullOrEmpty(node.Entry.Username))
        {
            await CopyPlain(node.Entry.Username, "Benutzername");
            CredentialsStep = 1;
            StatusText = "Benutzername kopiert – nach dem Einfügen erneut klicken für das Passwort.";
            var cts = _credentialsReset = new CancellationTokenSource();
            try { await Task.Delay(TimeSpan.FromSeconds(60), cts.Token); CredentialsStep = 0; }
            catch (OperationCanceledException) { }
            return;
        }
        CredentialsStep = 0;
        await CopyPassword();
    }

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private Task CopyUsername() => CopyPlain(SelectedEntry?.Entry.Username, "Benutzername");

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private Task CopyDomain() => CopyPlain(SelectedEntry?.Entry.Domain, "Domäne");

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task CopyPassword()
    {
        if (_source is null || SelectedEntry is not { HasPassword: true } node) { StatusText = "Kein Passwort hinterlegt."; return; }
        var pw = await _source.GetPasswordAsync(node.Id);
        if (pw is null) return;
        await CopySensitiveAsync(pw);
        StatusText = $"Passwort kopiert – wird in {ClipboardLifetime.TotalSeconds:0} s aus der Zwischenablage gelöscht.";
    }

    /// <summary>Aktuellen Einmalcode (TOTP) kopieren; wird wie ein Passwort nach kurzer Zeit wieder gelöscht.</summary>
    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task CopyOtp()
    {
        if (_source is null || SelectedEntry is not { Entry.HasOtp: true } node) { StatusText = "Kein Einmalcode (OTP) hinterlegt."; return; }
        if (await GetOtpCodeAsync(node.Id) is not { } code) { StatusText = "Das OTP-Geheimnis ist ungültig."; return; }
        await CopySensitiveAsync(code.Code);
        StatusText = $"Einmalcode kopiert – gültig noch {code.Seconds} s.";
    }

    /// <summary>Aktueller Einmalcode einer Sitzung oder null.</summary>
    public async Task<(string Code, int Seconds)?> GetOtpCodeAsync(Guid entryId)
    {
        if (_source is null) return null;
        var totp = Totp.TryParse(await _source.GetOtpAsync(entryId), out _);
        if (totp is null) return null;
        var now = DateTimeOffset.UtcNow;
        // Kurz vor Ablauf lieber auf den nächsten Code warten, damit er beim Einfügen noch gilt.
        if (totp.SecondsRemaining(now) < 3) now = now.AddSeconds(totp.SecondsRemaining(now));
        return (totp.Compute(now), totp.SecondsRemaining(now));
    }

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task TogglePassword()
    {
        if (RevealedPassword is not null) { RevealedPassword = null; return; }
        if (_source is null || SelectedEntry is not { HasPassword: true } node) return;
        RevealedPassword = await _source.GetPasswordAsync(node.Id);
    }

    [RelayCommand]
    private void OpenUrl()
    {
        if (BrowserLauncher.Normalize(SelectedEntry?.Url) is { } uri)
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    [RelayCommand]
    private void FocusSearch() => Host?.FocusSearch();

    [RelayCommand]
    private void ClearFilter() => FilterText = "";

    private async Task CopyPlain(string? value, string what)
    {
        if (Host is null || string.IsNullOrEmpty(value)) { StatusText = $"{what}: nichts zu kopieren."; return; }
        await Host.SetClipboardTextAsync(value);
        StatusText = $"{what} kopiert.";
    }

    /// <summary>Kopiert ein Geheimnis und löscht es nach 30 s wieder, falls es noch in der Zwischenablage liegt.</summary>
    private async Task CopySensitiveAsync(string secret)
    {
        if (Host is null) return;
        await Host.SetClipboardTextAsync(secret);
        _clipboardClear?.Cancel();
        _clipboardClear = new CancellationTokenSource();
        _ = ClearClipboardLaterAsync(Host, secret, _clipboardClear.Token);
    }

    private static async Task ClearClipboardLaterAsync(IUiHost host, string secret, CancellationToken ct)
    {
        try
        {
            await Task.Delay(ClipboardLifetime, ct);
            if (await host.GetClipboardTextAsync() == secret) await host.SetClipboardTextAsync(null);
        }
        catch (OperationCanceledException) { /* neuer Kopiervorgang */ }
        catch (Exception) { /* Zwischenablage nicht verfügbar */ }
    }

    // ---- Dialoge --------------------------------------------------------------------------

    /// <summary>Zeigt einen Dialog; gleichzeitige Anfragen (z. B. mehrerer Sitzungen) werden nacheinander angezeigt.</summary>
    public async Task<bool> ShowDialogAsync(DialogViewModel dialog)
    {
        await _dialogGate.WaitAsync();
        if (_startup is { } splash) await splash.MinimumShown;
        InteractionRequired?.Invoke();
        Dialog = dialog;
        try { return await dialog.Result; }
        finally
        {
            Dialog = null;
            _dialogGate.Release();
        }
    }

    public void CancelDialog() => Dialog?.CancelCommand.Execute(null);
}
