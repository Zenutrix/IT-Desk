using Avalonia;
using Avalonia.Media;
using ITDesk.Core;
using ITDesk.Data.Server;
using ITDesk.Protocols.Remote;

namespace ITDesk.App.Controls;

/// <summary>Original-Logos der Hersteller (aus <c>VendorLogos.axaml</c>).</summary>
public static class VendorLogo
{
    public static IImage? For(ServerKind? kind) =>
        kind is null ? null : Get(kind == ServerKind.SqlServer ? "SqlServerLogo" : "PostgreSqlLogo");

    /// <summary>Logo zu einer gespeicherten Adresse: Datenbank-Logo bei Servern, IT-Desk-Logo bei .itdesk-Dateien.</summary>
    public static IImage? ForLocation(string? location) =>
        string.IsNullOrEmpty(location) ? null : ServerProfile.TryParse(location, out var p) ? For(p.Kind) : ItDeskFile;

    private static Avalonia.Media.Imaging.Bitmap? s_fileDark, s_fileLight;

    /// <summary>IT-Desk-App-Icon für lokale .itdesk-Dateien (dunkle bzw. helle Variante passend zum Design).</summary>
    public static IImage? ItDeskFile
    {
        get
        {
            var dark = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
            try
            {
                return dark ? s_fileDark ??= LoadBranding("IT-Desk-App-dunkel-64.png") : s_fileLight ??= LoadBranding("IT-Desk-App-hell-64.png");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { return null; }
        }
    }

    private static Avalonia.Media.Imaging.Bitmap LoadBranding(string name) =>
        new(Avalonia.Platform.AssetLoader.Open(new Uri($"avares://ITDesk/Assets/branding/{name}")));

    /// <summary>Herstellerlogo einer Sitzung (nach Typ und ggf. Plattform); null, wenn es keins gibt.</summary>
    public static IImage? ForEntry(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var key = KeyFor(entry.Type, entry.Type switch
        {
            // Gleiche Standardwerte wie beim Starten (Commands.*Of).
            ConnectionType.VmConsole => Commands.VmPlatformOf(entry),
            ConnectionType.Database => Commands.DbEngineOf(entry),
            ConnectionType.Container => entry.Get(EntryOptions.ContainerRuntime) ?? "docker",
            _ => null,
        });
        return key is null ? null : Get(key);
    }

    /// <summary>Logo eines Typs ohne Plattform-Auswahl (z. B. „Neuer Eintrag“); VM-Konsole, Datenbank und Container bleiben neutral.</summary>
    public static IImage? ForType(ConnectionType type) => KeyFor(type, null) is { } key ? Get(key) : null;

    /// <summary>Ressourcenschlüssel des Logos; <paramref name="variant"/> ist die Plattform bzw. Engine aus den Optionen.</summary>
    public static string? KeyFor(ConnectionType type, string? variant) => type switch
    {
        ConnectionType.TeamViewer => "TeamViewerLogo",
        ConnectionType.AnyDesk => "AnyDeskLogo",
        ConnectionType.RustDesk => "RustDeskLogo",
        ConnectionType.Citrix => "CitrixLogo",
        ConnectionType.WinBox => "MikroTikLogo",
        ConnectionType.VmConsole => variant?.ToLowerInvariant() switch
        {
            "proxmox" => "ProxmoxLogo",
            "esxi" => "VMwareLogo",
            _ => null,
        },
        ConnectionType.Database => variant?.ToLowerInvariant() switch
        {
            "postgresql" => "PostgreSqlLogo",
            "sqlserver" => "SqlServerLogo",
            "mysql" => "MySqlLogo",
            _ => null,
        },
        ConnectionType.Container => variant?.ToLowerInvariant() switch
        {
            "kubectl" => "KubernetesLogo",
            "docker" => "DockerLogo",
            _ => null,
        },
        _ => null,
    };

    private static IImage? Get(string key) =>
        Application.Current is { } app && app.TryGetResource(key, null, out var value) ? value as IImage : null;
}
