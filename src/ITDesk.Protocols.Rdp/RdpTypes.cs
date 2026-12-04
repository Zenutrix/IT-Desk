using System.Net.Sockets;
using System.Security.Authentication;
using Devolutions.IronRdp;

namespace ITDesk.Protocols.Rdp;

/// <summary>Ziel und Anmeldedaten einer eingebetteten RDP-Sitzung.</summary>
public sealed record RdpConnectOptions(string Host, int Port, string? Username, string? Domain, string? Password)
{
    /// <summary>Gewünschte Desktopgröße in Pixeln (wird auf gültige Werte gebracht).</summary>
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 800;
}

/// <summary>TLS-Zertifikat des RDP-Servers. <see cref="Fingerprint"/> im Format „SHA256:…“ (Base64 ohne Füllzeichen).</summary>
public sealed record RdpCertificateInfo(string Host, int Port, string Subject, string Issuer, DateTime NotAfter, string Fingerprint, bool ChainValid, string? Problem);

public enum RdpErrorKind { Network, Authentication, CertificateRejected, Canceled, Other }

public sealed class RdpConnectException(RdpErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public RdpErrorKind Kind { get; } = kind;
}

/// <summary>Taste als Set-1-Scancode; <see cref="Extended"/> entspricht dem Präfix 0xE0.</summary>
public readonly record struct RdpScancode(byte Code, bool Extended = false)
{
    public override string ToString() => Extended ? $"E0 {Code:X2}" : $"{Code:X2}";
}

public enum RdpMouseButton { Left, Middle, Right, X1, X2 }

/// <summary>Zeigerform vom Server: Bild (RGBA, vormultipliziert) oder Standard/versteckt.</summary>
public sealed record RdpPointer(RdpPointerKind Kind, int Width = 0, int Height = 0, int HotspotX = 0, int HotspotY = 0, byte[]? Rgba = null);

public enum RdpPointerKind { Default, Hidden, Bitmap }

/// <summary>Geänderter Bildbereich (inklusive Grenzen wie bei IronRDP: Right/Bottom gehören dazu).</summary>
public readonly record struct RdpRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left + 1;
    public int Height => Bottom - Top + 1;

    public RdpRect Union(RdpRect o) => new(Math.Min(Left, o.Left), Math.Min(Top, o.Top), Math.Max(Right, o.Right), Math.Max(Bottom, o.Bottom));

    /// <summary>Auf die Bildgröße beschneiden; null, wenn nichts übrig bleibt.</summary>
    public RdpRect? Clip(int width, int height)
    {
        var r = new RdpRect(Math.Max(0, Left), Math.Max(0, Top), Math.Min(width - 1, Right), Math.Min(height - 1, Bottom));
        return r.Right < r.Left || r.Bottom < r.Top ? null : r;
    }
}

/// <summary>Reine Hilfsfunktionen rund um RDP (ohne Server testbar).</summary>
public static class RdpHelpers
{
    public const int MinSize = 200;
    public const int MaxSize = 8192;

    private const string WrongCredentials = "Anmeldung fehlgeschlagen – Benutzername, Domäne oder Passwort falsch.";

    /// <summary>
    /// Desktopgröße für den Server: 200–8192 Pixel, Breite gerade (Vorgabe von Display Control, MS-RDPEDISP).
    /// </summary>
    public static (int Width, int Height) NormalizeSize(int width, int height)
    {
        var w = Math.Clamp(width, MinSize, MaxSize) & ~1;
        var h = Math.Clamp(height, MinSize, MaxSize);
        return (w, h);
    }

    /// <summary>
    /// Benutzer und Domäne trennen: „DOMÄNE\benutzer“ wird aufgeteilt; „benutzer@domäne“ (UPN) bleibt als Benutzername stehen.
    /// Eine ausdrücklich angegebene Domäne hat Vorrang.
    /// </summary>
    public static (string User, string? Domain) SplitUser(string? username, string? domain)
    {
        var user = (username ?? "").Trim();
        var dom = string.IsNullOrWhiteSpace(domain) ? null : domain.Trim();
        var slash = user.IndexOf('\\');
        if (slash > 0)
        {
            dom ??= user[..slash];
            user = user[(slash + 1)..];
        }
        return (user, dom);
    }

    /// <summary>Mausrad: Avalonia liefert 1,0 pro Raste, RDP erwartet 120 Einheiten pro Raste (begrenzt auf 9 Bit mit Vorzeichen).</summary>
    public static short WheelUnits(double delta) => (short)Math.Clamp(Math.Round(delta * 120), -255, 255);

    /// <summary>Host ohne eckige Klammern (IPv6-Schreibweise in Einträgen).</summary>
    public static string Unbracket(string host) => host.Trim().TrimStart('[').TrimEnd(']');

    /// <summary>Ausnahme aus Verbindungsaufbau oder laufender Sitzung in einen deutschen Fehlertext übersetzen.</summary>
    /// <param name="duringAuth">Fehler trat während der Anmeldung (CredSSP/NLA) auf – ein Abbruch heißt dann meist „falsches Passwort“.</param>
    public static RdpConnectException Describe(Exception ex, bool duringAuth = false)
    {
        if (ex is RdpConnectException rce) return rce;
        if (ex is AggregateException { InnerException: { } inner }) return Describe(inner, duringAuth);
        return ex switch
        {
            OperationCanceledException or ObjectDisposedException => new(RdpErrorKind.Canceled, "Verbindungsaufbau abgebrochen.", ex),
            TimeoutException => new(RdpErrorKind.Network, "Zeitüberschreitung beim Verbinden.", ex),
            SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted } when duringAuth =>
                new(RdpErrorKind.Authentication, WrongCredentials, ex),
            SocketException se => new(RdpErrorKind.Network, se.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "Host nicht gefunden.",
                SocketError.ConnectionRefused => "Verbindung abgelehnt – ist Remotedesktop auf dem Server aktiviert und der Port richtig?",
                SocketError.TimedOut => "Zeitüberschreitung beim Verbinden – Server nicht erreichbar oder Port gesperrt.",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable => "Netzwerk bzw. Host nicht erreichbar.",
                SocketError.ConnectionReset or SocketError.ConnectionAborted => "Die Verbindung wurde vom Server zurückgesetzt.",
                _ => $"Netzwerkfehler: {se.Message}",
            }, ex),
            AuthenticationException => new(RdpErrorKind.Network, "TLS-Verbindung zum Server fehlgeschlagen (Verschlüsselung nicht ausgehandelt).", ex),
            IOException { InnerException: SocketException se } => Describe(se, duringAuth),
            IOException when duringAuth => new(RdpErrorKind.Authentication, WrongCredentials, ex),
            IOException => new(RdpErrorKind.Network, "Die Verbindung zum Server wurde unterbrochen.", ex),
            ServerRedirectionException => new(RdpErrorKind.Other, "Der Server leitet auf einen anderen Host um (Verbindungsbroker). Das wird eingebettet noch nicht unterstützt – bitte extern verbinden.", ex),
            IronRdpLibException lib => lib.ErrorType switch
            {
                IronRdpLibExceptionType.CannotResolveDns => new(RdpErrorKind.Network, "Host nicht gefunden.", ex),
                IronRdpLibExceptionType.EndOfFile when duringAuth => new(RdpErrorKind.Authentication, WrongCredentials, ex),
                IronRdpLibExceptionType.EndOfFile => new(RdpErrorKind.Network, "Der Server hat die Verbindung geschlossen.", ex),
                IronRdpLibExceptionType.KdcRequestFailed => new(RdpErrorKind.Authentication, "Kerberos-Anmeldung fehlgeschlagen (KDC nicht erreichbar).", ex),
                _ => new(RdpErrorKind.Network, "Verbindung fehlgeschlagen.", ex),
            },
            IronRdpException ire => DescribeNative(ire, duringAuth),
            _ => new(RdpErrorKind.Other, $"Verbindung fehlgeschlagen: {ex.Message}", ex),
        };
    }

    private static RdpConnectException DescribeNative(IronRdpException ex, bool duringAuth)
    {
        string detail;
        IronRdpErrorKind kind;
        try
        {
            detail = ex.Inner.ToDisplay();
            kind = ex.Inner.Kind;
        }
        catch
        {
            detail = ex.Message;
            kind = IronRdpErrorKind.Generic;
        }
        return DescribeNative(kind, detail, duringAuth, ex);
    }

    /// <summary>Fehler der nativen Bibliothek (Art + Text) übersetzen.</summary>
    public static RdpConnectException DescribeNative(IronRdpErrorKind kind, string detail, bool duringAuth, Exception? inner = null)
    {
        // NTSTATUS-Codes, die Windows bei NLA zurückmeldet (spezifische zuerst)
        if (detail.Contains("C0000071", StringComparison.OrdinalIgnoreCase) || detail.Contains("PASSWORD_EXPIRED", StringComparison.OrdinalIgnoreCase))
            return new(RdpErrorKind.Other, "Das Passwort ist abgelaufen – bitte zuerst ändern (z. B. per mstsc).", inner);
        if (detail.Contains("C0000234", StringComparison.OrdinalIgnoreCase) || detail.Contains("ACCOUNT_LOCKED", StringComparison.OrdinalIgnoreCase))
            return new(RdpErrorKind.Other, "Das Benutzerkonto ist gesperrt.", inner);
        if (detail.Contains("C0000072", StringComparison.OrdinalIgnoreCase) || detail.Contains("ACCOUNT_DISABLED", StringComparison.OrdinalIgnoreCase))
            return new(RdpErrorKind.Other, "Das Benutzerkonto ist deaktiviert.", inner);
        if (detail.Contains("C000006D", StringComparison.OrdinalIgnoreCase) || detail.Contains("LOGON_FAILURE", StringComparison.OrdinalIgnoreCase)
            || (kind == IronRdpErrorKind.CredsspError && duringAuth))
            return new(RdpErrorKind.Authentication, WrongCredentials, inner);
        return kind switch
        {
            IronRdpErrorKind.AccessDenied => new(RdpErrorKind.Authentication, "Zugriff verweigert.", inner),
            IronRdpErrorKind.CredsspError => new(RdpErrorKind.Authentication, $"Anmeldung (NLA) fehlgeschlagen: {detail}", inner),
            IronRdpErrorKind.Io => new(RdpErrorKind.Network, $"Netzwerkfehler: {detail}", inner),
            _ => new(RdpErrorKind.Other, $"RDP-Fehler: {detail}", inner),
        };
    }
}
