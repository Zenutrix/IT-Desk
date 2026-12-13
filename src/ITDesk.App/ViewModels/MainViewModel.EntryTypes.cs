using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;
using ITDesk.Protocols.Console;
using ITDesk.Protocols.Ftp;
using ITDesk.Protocols.Remote;
using ITDesk.Protocols.Ssh;

namespace ITDesk.App.ViewModels;

/// <summary>
/// Weitere Eintragstypen (siehe docs/SITZUNGSTYPEN.md): Telnet, Seriell, PowerShell, Zugangsdaten, Dokument, FTP,
/// Mosh, VM-Konsole, iDRAC/iLO, Datenbank, SMB, Fernwartung, X2Go/NoMachine/Citrix, Container, Cloud-Shell –
/// dazu „vorher VPN verbinden“ für alle Typen. Eigene Datei, damit MainViewModel.cs schlank bleibt.
/// </summary>
public partial class MainViewModel
{
    private IEnumerable<ConsoleTabViewModel> ConsoleTabs => AllTabs.OfType<ConsoleTabViewModel>();

    /// <summary>
    /// Vor dem Start: VPN verbinden (alle Typen), danach die neuen Typen starten.
    /// true = erledigt (gestartet oder mit Meldung abgebrochen); false = bisheriger Weg (RDP, SSH, Web, VNC, TeamViewer, AnyDesk).
    /// </summary>
    private async Task<bool> LaunchExtendedAsync(Entry entry, string? password, bool external)
    {
        if (entry.GetBool(EntryOptions.WolBefore) && !await WakeAsync(entry)) return true;
        if (!await ConnectVpnAsync(entry)) return true;

        var type = entry.Type;
        if (!ConnectionTypeInfo.IsKnown(type))
        {
            StatusText = "Dieser Eintragstyp stammt aus einer neueren IT-Desk-Version – bitte aktualisieren.";
            return true;
        }
        if (type == ConnectionType.Web && !external && UseEmbeddedWeb(entry))
        {
            OpenWebTab(entry, password, Commands.NormalizeWebUrl(entry.Url ?? entry.Host));
            return true;
        }
        if (type <= ConnectionTypeInfo.LegacyMax) return false;

        switch (type)
        {
            case ConnectionType.Credential:
                await CopyCredentialAsync(entry, password);
                return true;
            case ConnectionType.Document:
                OpenDocumentTab(entry);
                return true;
            case ConnectionType.Certificate:
                if (CertificateInfo.TryParse(entry.Notes) is { } cert) await CopyPlain(cert.Pem, "Zertifikat (PEM)");
                else StatusText = $"„{entry.Name}“ enthält kein lesbares Zertifikat.";
                return true;
            case ConnectionType.Telnet:
                OpenTelnetTab(entry, password);
                return true;
            case ConnectionType.Serial:
                OpenSerialTab(entry);
                return true;
            case ConnectionType.Ftp:
                OpenFtpTab(entry, password);
                return true;
            case ConnectionType.Plugin:
                RunCommand(entry, BuildPluginCommand(entry, password, out var pluginError), pluginError, password, external);
                return true;
            case ConnectionType.Container or ConnectionType.CloudShell or ConnectionType.Database:
                RunCommand(entry, Commands.For(entry, password, out var error), error, password, external);
                return true;
            case ConnectionType.Web or ConnectionType.VmConsole or ConnectionType.Ipmi
                when !external && UseEmbeddedWeb(entry) && !(type == ConnectionType.VmConsole && Commands.VmPlatformOf(entry) == "hyperv"):
                OpenWebTab(entry, password, Commands.WebUrl(entry));
                return true;
        }

        if (type == ConnectionType.WinBox)
        {
            if (WinBoxLauncher.Find() is null && !await LocateWinBoxAsync()) return true;
            if (!external && UseWinBoxTab(entry))
            {
                OpenWinBoxTab(entry, password);
                return true;
            }
        }

        IConnectionLauncher launcher = type switch
        {
            ConnectionType.PowerShell or ConnectionType.Mosh => new CommandLauncher(type),
            ConnectionType.VmConsole or ConnectionType.Ipmi => new WebConsoleLauncher(type),
            ConnectionType.Smb => new SmbLauncher(),
            ConnectionType.Splashtop => new SplashtopLauncher(),
            ConnectionType.RustDesk => new RustDeskLauncher(),
            ConnectionType.ChromeRemoteDesktop => new ChromeRemoteDesktopLauncher(),
            ConnectionType.X2Go => new X2GoLauncher(),
            ConnectionType.NoMachine => new NoMachineLauncher(),
            ConnectionType.Citrix => new CitrixLauncher(),
            ConnectionType.WinBox => new WinBoxLauncher(),
            _ => throw new NotSupportedException($"{ConnectionTypeInfo.DisplayName(type)} kann nicht gestartet werden."),
        };
        var result = await launcher.LaunchAsync(entry, password);
        if (result.CopyPasswordToClipboard && !string.IsNullOrEmpty(password)) await CopySensitiveAsync(password);
        StatusText = result.Message;
        return true;
    }

    /// <summary>Werkzeuge → Plugins: prüfen, aktivieren, deaktivieren.</summary>
    [RelayCommand]
    private async Task ManagePlugins()
    {
        Plugins.Reload();
        await ShowDialogAsync(new PluginsDialogViewModel(Plugins));
    }

    /// <summary>Aufruf einer Plugin-Sitzung – nur mit aktiviertem, unverändertem Plugin.</summary>
    private CommandSpec? BuildPluginCommand(Entry entry, string? password, out string? error)
    {
        var id = entry.Get(ITDesk.Protocols.Remote.Plugins.PluginDefinition.IdOption);
        if (Plugins.Find(id) is not { } plugin)
        {
            var any = Plugins.FindAny(id);
            error = any is null ? $"Das Plugin „{id}“ ist nicht installiert (Werkzeuge → Plugins)."
                : Plugins.IsChanged(any) ? $"Das Plugin „{any.Manifest!.Name}“ wurde geändert – prüfe und aktiviere es erneut (Werkzeuge → Plugins)."
                : $"Das Plugin „{any.Manifest!.Name}“ ist nicht aktiviert (Werkzeuge → Plugins).";
            return null;
        }
        return plugin.BuildCommand(entry, password, ITDesk.Protocols.Remote.Plugins.PluginDefinition.CurrentPlatform, out error);
    }

    /// <summary>WinBox fehlt: Datei auswählen (Pfad wird gemerkt) oder bei MikroTik herunterladen.</summary>
    private async Task<bool> LocateWinBoxAsync()
    {
        var dlg = new WinBoxMissingDialogViewModel(WinBoxLauncher.DownloadUrl,
            () => Host?.PickAnyFileAsync("WinBox auswählen") ?? Task.FromResult<string?>(null));
        if (!await ShowDialogAsync(dlg) || dlg.ProgramPath is not { } path)
        {
            StatusText = "WinBox wurde nicht gefunden.";
            return false;
        }
        WinBoxLauncher.ProgramPath = path;
        _settings.WinBoxPath = path;
        _settings.Save();
        return true;
    }

    /// <summary>WinBox im Tab (Windows), außer die Sitzung soll als eigenes Fenster öffnen.</summary>
    private static bool UseWinBoxTab(Entry entry) => OperatingSystem.IsWindows() && !entry.GetBool(EntryOptions.WinBoxExternal);

    private void OpenWinBoxTab(Entry entry, string? password)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host) || !LaunchGuard.IsSafeUser(entry.Username) || !LaunchGuard.IsValidPort(entry.Port))
        {
            StatusText = "Ungültige Adresse, Benutzer oder Port.";
            return;
        }
        var entryId = _entries.ContainsKey(entry.Id) ? entry.Id : (Guid?)null;
        var snapshot = entry.Clone();
        var tab = new AppWindowTabViewModel(this, entryId, entry.Name, entry.Type, () => WinBoxLauncher.StartProcess(snapshot, password));
        Tabs.Add(tab);
        SelectedTab = tab;
        StatusText = $"WinBox zu {entry.Host} wird im Tab geöffnet.";
        _ = tab.StartAsync();
    }

    /// <summary>Eingebettete Weboberfläche (WebView2), außer die Sitzung soll im Standardbrowser öffnen.</summary>
    private static bool UseEmbeddedWeb(Entry entry) => !entry.GetBool(EntryOptions.WebExternal) && WebTabViewModel.IsSupported;

    /// <summary>Hat der Typ neben dem eingebetteten Tab einen externen Weg (Kontextmenü „Extern öffnen“)?</summary>
    private static bool HasExternalAlternative(Entry entry) => entry.Type switch
    {
        ConnectionType.Web or ConnectionType.Ipmi => WebTabViewModel.IsSupported,
        ConnectionType.VmConsole => WebTabViewModel.IsSupported && Commands.VmPlatformOf(entry) != "hyperv",
        ConnectionType.Container or ConnectionType.CloudShell => ConPty.IsSupported,
        ConnectionType.WinBox => UseWinBoxTab(entry),
        ConnectionType.Database => ConPty.IsSupported && Commands.DbClientOf(entry) is "sqlcmd" or "psql" or "mysql",
        _ => false,
    };

    private async Task<bool> ConnectVpnAsync(Entry entry)
    {
        var spec = VpnConnector.For(entry, out var error);
        if (error is not null) { StatusText = error; return false; }
        if (spec is null) return true;
        StatusText = $"{spec.Description} wird verbunden …";
        var result = await VpnConnector.ConnectAsync(spec);
        StatusText = result.Message;
        return result.Success;
    }

    // ───────────────────────────── Zugangsdaten, Dokument ─────────────────────────────

    private async Task CopyCredentialAsync(Entry entry, string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            if (entry.Username is { Length: > 0 } user) await CopyPlain(user, "Benutzername");
            else StatusText = $"„{entry.Name}“ enthält kein Passwort.";
            return;
        }
        await CopySensitiveAsync(password);
        StatusText = $"Passwort von „{entry.Name}“ in der Zwischenablage (wird nach {ClipboardLifetime.TotalSeconds:0} s geleert).";
    }

    private void OpenDocumentTab(Entry entry)
    {
        if (Tabs.OfType<DocumentTabViewModel>().FirstOrDefault(t => t.EntryId == entry.Id) is { } open)
        {
            SelectedTab = open;
            return;
        }
        var tab = new DocumentTabViewModel(this, entry);
        Tabs.Add(tab);
        SelectedTab = tab;
    }

    /// <summary>Text eines Dokuments speichern (landet verschlüsselt in den Notizen des Eintrags).</summary>
    public async Task<bool> SaveDocumentTextAsync(Guid entryId, string text)
    {
        if (_source is null || !_entries.TryGetValue(entryId, out var entry))
        {
            StatusText = "Das Dokument existiert nicht mehr.";
            return false;
        }
        var copy = entry.Clone();
        copy.Notes = text.Length == 0 ? null : text;
        var saved = false;
        await SaveAndRefresh(async () =>
        {
            await _source.SaveEntryAsync(copy, PasswordChange.Keep);
            saved = true;
        }, () => _entries[copy.Id] = copy, copy.FolderId, SelectedNode?.Id ?? copy.Id);
        if (saved) StatusText = $"„{copy.Name}“ gespeichert.";
        return saved;
    }

    /// <summary>Offene Dokument-Tabs nach dem Bearbeiten im Editor aktualisieren.</summary>
    private void RefreshDocumentTabs()
    {
        foreach (var tab in AllTabs.OfType<DocumentTabViewModel>())
            if (_entries.TryGetValue(tab.EntryId, out var e)) tab.Refresh(e);
    }

    // ───────────────────────────── Terminal-Typen ─────────────────────────────

    private void OpenConsoleTab(Entry entry, string target, Func<IConsoleTransport> factory)
    {
        var entryId = _entries.ContainsKey(entry.Id) ? entry.Id : (Guid?)null;
        var tab = new ConsoleTabViewModel(this, entryId, entry.Name, entry.Type, target, factory);
        tab.ApplyTerminalSettings(_settings.Terminal, HighlightRulesFor(entry));
        Tabs.Add(tab);
        SelectedTab = tab;
        StatusText = $"{ConnectionTypeInfo.DisplayName(entry.Type)}-Sitzung „{entry.Name}“ geöffnet.";
        _ = tab.StartAsync();
    }

    private void OpenTelnetTab(Entry entry, string? password)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host)) { StatusText = "Ungültiger oder fehlender Host."; return; }
        if (!LaunchGuard.IsValidPort(entry.Port)) { StatusText = "Ungültiger Port."; return; }
        var host = entry.Host!.Trim();
        var port = entry.Port ?? 23;
        var autoLogin = entry.GetBool(EntryOptions.TelnetAutoLogin);
        OpenConsoleTab(entry, $"telnet {host}{(port != 23 ? $":{port}" : "")}",
            () => new TelnetConnection(host, port, entry.Username, autoLogin ? password : null, autoLogin));
    }

    private void OpenSerialTab(Entry entry)
    {
        var port = entry.Host?.Trim();
        if (!SerialSettings.IsValidPortName(port)) { StatusText = "Ungültige oder fehlende Schnittstelle (z. B. COM3 bzw. /dev/ttyUSB0)."; return; }
        var settings = SerialSettings.From(entry);
        OpenConsoleTab(entry, $"{port} · {settings.Summary}", () => new SerialConnection(port!, settings));
    }

    /// <summary>Kommandozeilen-Typ: eingebettet in der Pseudokonsole (Windows 10 1809+), sonst im eigenen Fenster.</summary>
    private void RunCommand(Entry entry, CommandSpec? spec, string? error, string? password, bool external)
    {
        if (spec is null) { StatusText = error ?? "Ungültige Sitzung."; return; }
        if (spec.IsConsole && !external && ConPty.IsSupported)
        {
            if (ProgramLocator.Resolve(spec, out var missing) is not { } resolved) { StatusText = missing!; return; }
            OpenConsoleTab(entry, spec.Display, PseudoConsoleFactory(resolved));
            return;
        }
        var result = CommandLauncher.Start(spec, password);
        StatusText = result.Message;
        if (result.CopyPasswordToClipboard && !string.IsNullOrEmpty(password)) _ = CopySensitiveAsync(password);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static Func<IConsoleTransport> PseudoConsoleFactory(CommandSpec spec) =>
        () => new PseudoConsoleProcess(spec.Program, spec.Arguments, spec.Description) { Environment = spec.Environment };

    private bool IsIpmiEntry() => SelectedNode is EntryNodeViewModel { Entry.Type: ConnectionType.Ipmi };

    /// <summary>iDRAC/iLO/IPMI: serielle Konsole über LAN (ipmitool sol activate) im Terminal.</summary>
    [RelayCommand(CanExecute = nameof(IsIpmiEntry))]
    private async Task OpenIpmiSol()
    {
        if (SelectedEntry is not { Entry: var entry }) return;
        try
        {
            if (!await ConnectVpnAsync(entry)) return;
            var password = entry.HasPassword && _source is not null ? await _source.GetPasswordAsync(entry.Id) : null;
            RunCommand(entry, Commands.IpmiSol(entry, password, out var error), error, password, external: false);
        }
        catch (Exception ex)
        {
            StatusText = $"Verbindung fehlgeschlagen: {ex.Message}";
        }
    }

    private void ApplyTerminalSettingsToConsoleTabs()
    {
        foreach (var tab in ConsoleTabs)
        {
            var entry = tab.EntryId is { } id && _entries.TryGetValue(id, out var e) ? e : null;
            tab.ApplyTerminalSettings(_settings.Terminal, entry is null ? tab.HighlightRules : HighlightRulesFor(entry));
        }
    }

    private int ActiveExtendedSessions() =>
        ConsoleTabs.Count(t => t.State is SessionState.Connected or SessionState.Connecting)
        + AllTabs.OfType<SftpTabViewModel>().Count(t => t.State is SessionState.Connected or SessionState.Connecting);

    // ───────────────────────────── Web, FTP ─────────────────────────────

    private void OpenWebTab(Entry entry, string? password, Uri? start)
    {
        if (start is null) { StatusText = "Ungültige oder fehlende Adresse (nur http/https)."; return; }
        var entryId = _entries.ContainsKey(entry.Id) ? entry.Id : (Guid?)null;
        var tab = new WebTabViewModel(this, entryId, entry.Name, entry.Type, start, entry.Username, password);
        Tabs.Add(tab);
        SelectedTab = tab;
        StatusText = $"„{entry.Name}“ geöffnet.";
        _ = tab.StartAsync();
    }

    private void OpenFtpTab(Entry entry, string? password)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host)) { StatusText = "Ungültiger oder fehlender Host."; return; }
        if (!LaunchGuard.IsValidPort(entry.Port)) { StatusText = "Ungültiger Port."; return; }
        var security = entry.Get(EntryOptions.FtpSecurity)?.ToLowerInvariant() switch
        {
            "plain" => FtpSecurity.Plain,
            "implicit" => FtpSecurity.Implicit,
            _ => FtpSecurity.Explicit,
        };
        var defaultPort = security == FtpSecurity.Implicit ? 990 : 21;
        var host = entry.Host!.Trim();
        var port = entry.Port ?? defaultPort;
        var entryId = _entries.ContainsKey(entry.Id) ? entry.Id : (Guid?)null;
        var options = new SshConnectOptions(host, port, entry.Username ?? "", password);
        var tab = new SftpTabViewModel(this, entryId, entry.Name, options)
        {
            ProtocolName = security == FtpSecurity.Plain ? "FTP" : "FTPS",
            DefaultPort = defaultPort,
            IsAuthenticationError = ex => ex is FtpException { IsAuthentication: true },
            Connector = async (user, pw) =>
            {
                var session = new FtpSession(host, port, security) { VerifyCertificate = ConfirmFtpCertificateAsync };
                try
                {
                    await session.ConnectAsync(user, pw);
                    return session;
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            },
        };
        Tabs.Add(tab);
        SelectedTab = tab;
        StatusText = security == FtpSecurity.Plain
            ? $"Dateibrowser für „{entry.Name}“ geöffnet – Achtung: FTP überträgt Passwort und Dateien unverschlüsselt."
            : $"Dateibrowser für „{entry.Name}“ geöffnet.";
        _ = tab.StartAsync();
    }

    private Task<bool> ConfirmFtpCertificateAsync(FtpCertificate cert) =>
        Dispatcher.UIThread.InvokeAsync(() => ShowDialogAsync(new ConfirmDialogViewModel(
            "Zertifikat nicht vertrauenswürdig",
            $"Das TLS-Zertifikat von {cert.Host} ist nicht vertrauenswürdig ({cert.Errors}).\n\n" +
            $"Ausgestellt für: {cert.Subject}\nAussteller: {cert.Issuer}\nSHA-256: {cert.Thumbprint}\n\n" +
            "Nur fortfahren, wenn du den Fingerabdruck geprüft hast (z. B. selbst signiertes Zertifikat im eigenen Netz).",
            "Trotzdem verbinden", danger: true, Controls.Icons.Ftp)));
}
