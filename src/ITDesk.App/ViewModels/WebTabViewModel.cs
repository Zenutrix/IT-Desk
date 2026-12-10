using System.ComponentModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;
using ITDesk.Core;
using ITDesk.Protocols.Web;

namespace ITDesk.App.ViewModels;

/// <summary>
/// Eingebettete Webseite (WebView2, nur Windows): Weboberflächen, VM-Konsolen, iDRAC/iLO.
/// Anmeldedaten werden nur auf dem Ursprung der Sitzungsadresse eingetragen (Formular, ohne Absenden) bzw. für
/// HTTP-Basic-Authentifizierung desselben Hosts verwendet.
/// </summary>
public sealed partial class WebTabViewModel : TabViewModel
{
    /// <summary>WebView2 hängt am Hauptfenster; im eigenen Fenster würde die Seite neu geladen (Anmeldungen weg).</summary>
    public override bool CanDetach => false;

    private readonly Uri _start;
    private readonly ConnectionType _type;
    private readonly string? _username;
    private string? _password;
    private bool _autoFilled;
    private bool _disposed;

    public WebTabViewModel(MainViewModel main, Guid? entryId, string name, ConnectionType type, Uri start, string? username, string? password) : base(main)
    {
        EntryId = entryId;
        _type = type;
        _start = start;
        _username = username;
        _password = password;
        Title = name;
        ToolTip = start.AbsoluteUri;
        Address = start.AbsoluteUri;
        main.PropertyChanged += OnMainChanged;
    }

    /// <summary>Ordnerpfad der Browserdaten (Cookies, Cache) – getrennt vom Standardbrowser.</summary>
    public static string UserDataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IT-Desk", "WebView2");

    /// <summary>Eingebetteter Browser möglich (Windows mit WebView2-Laufzeit).</summary>
    public static bool IsSupported => OperatingSystem.IsWindows() && WebView2Browser.RuntimeVersion() is not null;

    public Guid? EntryId { get; }
    public Uri StartUri => _start;
    public override Geometry Icon => Icons.ForType(_type);
    public override bool HasState => true;

    public override IBrush StateBrush => State switch
    {
        SessionState.Connecting => Controls.Palette.Pending,
        SessionState.Connected => Controls.Palette.Success,
        SessionState.Failed => Controls.Palette.Error,
        _ => Controls.Palette.Neutral,
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateBrush), nameof(IsFailed), nameof(IsLoading))]
    public partial SessionState State { get; set; } = SessionState.Connecting;

    public bool IsFailed => State == SessionState.Failed;
    public bool IsLoading => State == SessionState.Connecting;

    [ObservableProperty] public partial WebView2Browser? Browser { get; set; }
    [ObservableProperty] public partial string Address { get; set; } = "";
    [ObservableProperty] public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BackCommand))]
    public partial bool CanGoBack { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ForwardCommand))]
    public partial bool CanGoForward { get; set; }

    public bool HasCredentials => !string.IsNullOrEmpty(_username) || !string.IsNullOrEmpty(_password);

    /// <summary>Native Fenster liegen immer über der Oberfläche – während eines Dialogs den Browser ausblenden.</summary>
    public bool ShowBrowser => !Main.HasDialog && Browser is not null;

    partial void OnBrowserChanged(WebView2Browser? value) => OnPropertyChanged(nameof(ShowBrowser));

    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.HasDialog)) OnPropertyChanged(nameof(ShowBrowser));
    }

    // ───────────────────────────── Start ─────────────────────────────

    public async Task StartAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            Fail("Eingebettete Webseiten gibt es derzeit nur unter Windows.");
            return;
        }
        if (WebView2Browser.RuntimeVersion() is null)
        {
            Fail("Die Microsoft-Edge-WebView2-Laufzeit ist nicht installiert.");
            return;
        }
        try
        {
            var browser = await WebView2Browser.CreateAsync(UserDataFolder);
            if (_disposed) { browser.Dispose(); return; }
            browser.SourceChanged += s => { Address = s; UpdateHistory(); };
            browser.TitleChanged += t => { ToolTip = string.IsNullOrEmpty(t) ? Address : $"{t}\n{Address}"; };
            browser.NavigationStarting += () => { State = SessionState.Connecting; StatusText = ""; };
            browser.HistoryChanged += UpdateHistory;
            browser.NavigationCompleted += OnNavigationCompleted;
            browser.BasicAuthentication = OnBasicAuthentication;
            browser.CertificateError = OnCertificateErrorAsync;
            Browser = browser;
            browser.Navigate(_start.AbsoluteUri);
        }
        catch (Exception ex)
        {
            Fail($"Der eingebettete Browser konnte nicht gestartet werden: {ex.Message}");
        }
    }

    private void Fail(string message)
    {
        State = SessionState.Failed;
        StatusText = message;
    }

    private void UpdateHistory()
    {
        if (Browser is not { } b || !OperatingSystem.IsWindows()) return;
        CanGoBack = b.CanGoBack;
        CanGoForward = b.CanGoForward;
    }

    private async void OnNavigationCompleted(bool success, int status)
    {
        UpdateHistory();
        if (!success)
        {
            State = SessionState.Failed;
            StatusText = status switch
            {
                1 or 2 or 3 or 4 or 5 or 6 => "Zertifikat der Seite ist ungültig.",
                7 or 8 => "Zeitüberschreitung – Seite nicht erreichbar.",
                9 or 10 => "Verbindung zurückgesetzt bzw. abgebrochen.",
                12 => "Server nicht erreichbar.",
                13 => "Host nicht gefunden.",
                _ => "Die Seite konnte nicht geladen werden.",
            };
            return;
        }
        State = SessionState.Connected;
        // Einmal pro Tab automatisch eintragen (nur leere Felder) – danach über den Knopf „Anmeldedaten einfügen“.
        if (!_autoFilled && HasCredentials && SameOrigin(Address))
        {
            if (await FillAsync(overwrite: false) is { Length: > 0 }) _autoFilled = true;
        }
    }

    private bool SameOrigin(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var u) && Uri.Compare(u, _start, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private (string User, string Password)? OnBasicAuthentication(string uri) =>
        _username is { Length: > 0 } u && _password is { Length: > 0 } p && Uri.TryCreate(uri, UriKind.Absolute, out var target)
        && string.Equals(target.Host, _start.Host, StringComparison.OrdinalIgnoreCase) ? (u, p) : null;

    private async Task<bool> OnCertificateErrorAsync(WebCertificateError error)
    {
        var host = Uri.TryCreate(error.Uri, UriKind.Absolute, out var u) ? u.Host : error.Uri;
        var text = $"Das Zertifikat von {host} ist nicht vertrauenswürdig (z. B. selbst signiert).\n\n" +
                   $"Ausgestellt für: {(error.Subject.Length > 0 ? error.Subject : "–")}\nAussteller: {(error.Issuer.Length > 0 ? error.Issuer : "–")}\n\n" +
                   "Nur fortfahren, wenn du das Gerät kennst (z. B. eigene Firewall oder iDRAC). Die Ausnahme gilt bis zum Schließen von IT-Desk.";
        return await Main.ShowDialogAsync(new ConfirmDialogViewModel("Zertifikat nicht vertrauenswürdig", text, "Trotzdem öffnen", danger: true, Icons.Shield));
    }

    private async Task<string?> FillAsync(bool overwrite)
    {
        if (Browser is not { } b || !OperatingSystem.IsWindows()) return null;
        var origin = _start.GetLeftPart(UriPartial.Authority);
        var result = await b.ExecuteScriptAsync(WebView2Browser.FillCredentialsScript(origin, _username, _password, overwrite));
        return result?.Trim('"');
    }

    // ───────────────────────────── Befehle ─────────────────────────────

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void Back() { if (OperatingSystem.IsWindows()) Browser?.GoBack(); }

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private void Forward() { if (OperatingSystem.IsWindows()) Browser?.GoForward(); }

    [RelayCommand]
    private void Reload()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (Browser is null) { _ = StartAsync(); return; }
        Browser.Reload();
    }

    [RelayCommand]
    private void Home() { if (OperatingSystem.IsWindows()) Browser?.Navigate(_start.AbsoluteUri); }

    [RelayCommand]
    private void GoToAddress()
    {
        if (!OperatingSystem.IsWindows() || Browser is null) return;
        var uri = ITDesk.Protocols.Remote.Commands.NormalizeWebUrl(Address);
        if (uri is null) { StatusText = "Nur http- und https-Adressen."; return; }
        Browser.Navigate(uri.AbsoluteUri);
    }

    /// <summary>Benutzername und Passwort in das Anmeldeformular eintragen (nur auf der Adresse der Sitzung).</summary>
    [RelayCommand]
    private async Task FillCredentials()
    {
        if (!SameOrigin(Address))
        {
            StatusText = $"Anmeldedaten werden nur auf {_start.Host} eingetragen.";
            return;
        }
        var result = await FillAsync(overwrite: true);
        StatusText = result switch
        {
            null or "" => "Kein Anmeldeformular gefunden.",
            "origin" => $"Anmeldedaten werden nur auf {_start.Host} eingetragen.",
            "u" => "Benutzername eingetragen.",
            "p" => "Passwort eingetragen.",
            _ => "Anmeldedaten eingetragen.",
        };
    }

    /// <summary>Aktuelle Seite im Standardbrowser öffnen.</summary>
    [RelayCommand]
    private void OpenExternal()
    {
        var uri = ITDesk.Protocols.Remote.Commands.NormalizeWebUrl(Address) ?? _start;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            Main.StatusText = $"{uri.Host} im Standardbrowser geöffnet.";
        }
        catch (Exception ex)
        {
            StatusText = $"Browser konnte nicht geöffnet werden: {ex.Message}";
        }
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Main.PropertyChanged -= OnMainChanged;
        var browser = Browser;
        Browser = null;
        if (OperatingSystem.IsWindows()) browser?.Dispose();
        _password = null;
        base.Dispose();
    }
}
