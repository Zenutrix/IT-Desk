using System.Globalization;
using System.Text;
using ITDesk.Core;

namespace ITDesk.Protocols.Rdp;

/// <summary>Zusätzliche RDP-Einstellungen einer Sitzung (Gateway, Umleitungen, Tasten).</summary>
public sealed record RdpExtras
{
    public static readonly RdpExtras Default = new();

    /// <summary>RD-Gateway („host“ oder „host:port“); null = direkt verbinden.</summary>
    public string? Gateway { get; init; }

    /// <summary>Eigener Gateway-Benutzer; null = Anmeldedaten der Sitzung.</summary>
    public string? GatewayUsername { get; init; }

    public RdpAudioMode Audio { get; init; } = RdpAudioMode.Local;
    public bool Drives { get; init; }
    public bool Printers { get; init; }
    public bool SmartCards { get; init; }
    public bool MultiMonitor { get; init; }

    /// <summary>Windows-Taste, Alt+Tab usw. per Tastatur-Hook an den Server (nur eingebettet unter Windows).</summary>
    public bool SystemKeys { get; init; }

    public bool HasGateway => !string.IsNullOrWhiteSpace(Gateway);

    /// <summary>Weicht von den Standardwerten ab, die mstsc ohne .rdp-Datei verwendet würde (dann wird eine .rdp-Datei erzeugt).</summary>
    public bool NeedsRdpFile => HasGateway || Audio != RdpAudioMode.Local || Drives || Printers || SmartCards || MultiMonitor;

    public static RdpExtras From(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new RdpExtras
        {
            Gateway = string.IsNullOrWhiteSpace(entry.RdpGateway) ? null : entry.RdpGateway.Trim(),
            GatewayUsername = string.IsNullOrWhiteSpace(entry.RdpGatewayUsername) ? null : entry.RdpGatewayUsername.Trim(),
            Audio = entry.RdpAudio,
            Drives = entry.RdpRedirectDrives,
            Printers = entry.RdpRedirectPrinters,
            SmartCards = entry.RdpRedirectSmartCards,
            MultiMonitor = entry.RdpMultiMonitor,
            SystemKeys = entry.RdpSystemKeys,
        };
    }
}

/// <summary>
/// Entscheidet, ob eine RDP-Sitzung eingebettet (IronRDP) laufen kann oder automatisch extern (mstsc / FreeRDP) starten muss.
/// </summary>
public static class RdpExternalPolicy
{
    /// <summary>Grund für den externen Start (für die Statusleiste) oder null, wenn eingebettet möglich ist.</summary>
    public static string? ExternalReason(RdpExtras extras, bool isWindows)
    {
        ArgumentNullException.ThrowIfNull(extras);
        var reasons = new List<string>();
        if (extras.HasGateway) reasons.Add("RD-Gateway");
        if (extras.Printers) reasons.Add("Druckerumleitung");
        if (extras.MultiMonitor) reasons.Add("mehrere Monitore");
        if (extras.Drives && !isWindows) reasons.Add("Laufwerksumleitung");
        if (extras.SmartCards && !isWindows) reasons.Add("Smartcard");
        return reasons.Count == 0 ? null : string.Join(", ", reasons);
    }

    public static string? ExternalReason(Entry entry) => ExternalReason(RdpExtras.From(entry), OperatingSystem.IsWindows());
}

/// <summary>Erzeugt den Inhalt einer .rdp-Datei für mstsc (ohne Passwort – das geht über den Anmeldeinformationsspeicher).</summary>
public static class RdpFile
{
    /// <param name="target">„host“ oder „host:port“.</param>
    /// <param name="user">Benutzer (ggf. „DOMÄNE\benutzer“) oder null.</param>
    public static string Build(string target, string? user, RdpExtras extras)
    {
        ArgumentNullException.ThrowIfNull(extras);
        var sb = new StringBuilder();
        void S(string key, string value) => sb.Append(key).Append(":s:").Append(value).Append("\r\n");
        void I(string key, int value) => sb.Append(key).Append(":i:").Append(value.ToString(CultureInfo.InvariantCulture)).Append("\r\n");

        S("full address", target);
        if (!string.IsNullOrEmpty(user)) S("username", user);
        I("prompt for credentials", 0);
        I("audiomode", extras.Audio switch { RdpAudioMode.Remote => 1, RdpAudioMode.Off => 2, _ => 0 });
        S("drivestoredirect", extras.Drives ? "*" : "");
        I("redirectprinters", extras.Printers ? 1 : 0);
        I("redirectsmartcards", extras.SmartCards ? 1 : 0);
        I("redirectclipboard", 1);
        I("use multimon", extras.MultiMonitor ? 1 : 0);
        if (extras.HasGateway)
        {
            S("gatewayhostname", extras.Gateway!);
            I("gatewayusagemethod", 1);          // immer über das Gateway
            I("gatewayprofileusagemethod", 1);   // Einstellungen aus dieser Datei verwenden
            I("gatewaycredentialssource", 0);    // Passwort abfragen (NTLM)
            I("gatewaybrokeringtype", 0);
            // Ohne eigenen Gateway-Benutzer: einmal anmelden, für Gateway und Server dieselben Daten.
            I("promptcredentialonce", extras.GatewayUsername is null ? 1 : 0);
        }
        return sb.ToString();
    }
}

/// <summary>Befehlszeile für FreeRDP (xfreerdp / sdl-freerdp). Passwörter gehen nie in die Befehlszeile.</summary>
public static class FreeRdpArguments
{
    /// <param name="major">Hauptversion von FreeRDP (2 oder 3) – die Gateway-Schalter unterscheiden sich.</param>
    /// <param name="passwordFromStdin">Das Passwort wird über stdin übergeben (<c>/from-stdin</c>).</param>
    public static List<string> Build(string target, string? user, string? domain, bool passwordFromStdin, RdpExtras extras, int major = 3)
    {
        ArgumentNullException.ThrowIfNull(extras);
        var args = new List<string> { $"/v:{target}", "/dynamic-resolution", "/cert:tofu" };
        if (!string.IsNullOrEmpty(user)) args.Add($"/u:{user}");
        if (!string.IsNullOrEmpty(domain)) args.Add($"/d:{domain}");
        if (passwordFromStdin) args.Add("/from-stdin");

        if (extras.HasGateway)
        {
            var (gwUser, gwDomain) = extras.GatewayUsername is { } gu ? RdpHelpers.SplitUser(gu, null) : ("", null);
            if (major >= 3)
            {
                // Ohne u:/d: verwendet FreeRDP für das Gateway dieselben Anmeldedaten wie für den Server.
                var gw = $"/gateway:g:{extras.Gateway}";
                if (gwUser.Length > 0) gw += $",u:{gwUser}";
                if (gwDomain is not null) gw += $",d:{gwDomain}";
                args.Add(gw);
            }
            else
            {
                args.Add($"/g:{extras.Gateway}");
                if (gwUser.Length > 0) args.Add($"/gu:{gwUser}");
                if (gwDomain is not null) args.Add($"/gd:{gwDomain}");
            }
        }

        switch (extras.Audio)
        {
            case RdpAudioMode.Local: args.Add("/sound"); break;
            case RdpAudioMode.Remote: args.Add("/audio-mode:1"); break;
            case RdpAudioMode.Off: args.Add("/audio-mode:2"); break;
        }
        if (extras.Drives) args.Add("/drives");
        if (extras.Printers) args.Add("/printer");
        if (extras.SmartCards) args.Add("/smartcard");
        if (extras.MultiMonitor) args.Add("/multimon");
        return args;
    }

    /// <summary>Hauptversion aus der Ausgabe von <c>--version</c> („This is FreeRDP version 3.5.1 …“); null, wenn nicht erkennbar.</summary>
    public static int? ParseMajorVersion(string? versionOutput)
    {
        if (string.IsNullOrEmpty(versionOutput)) return null;
        var i = versionOutput.IndexOf("version ", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        i += "version ".Length;
        var end = i;
        while (end < versionOutput.Length && char.IsAsciiDigit(versionOutput[end])) end++;
        return end > i && int.TryParse(versionOutput.AsSpan(i, end - i), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
