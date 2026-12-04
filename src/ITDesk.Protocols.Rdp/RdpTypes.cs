using System.Buffers.Binary;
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

    /// <summary>Skalierung in Prozent (100–500), wird dem Server über Display Control mitgeteilt (HiDPI).</summary>
    public int ScaleFactor { get; init; } = 100;

    /// <summary>Ton, Laufwerke, Smartcard usw.</summary>
    public RdpExtras Extras { get; init; } = RdpExtras.Default;
}

/// <summary>TLS-Zertifikat des RDP-Servers. <see cref="Fingerprint"/> im Format „SHA256:…“ (Base64 ohne Füllzeichen).</summary>
public sealed record RdpCertificateInfo(string Host, int Port, string Subject, string Issuer, DateTime NotAfter, string Fingerprint, bool ChainValid, string? Problem);

/// <summary>Fehlerart; <see cref="NeedsExternal"/> = eingebettet nicht möglich, extern (mstsc / FreeRDP) verbinden.</summary>
public enum RdpErrorKind { Network, Authentication, CertificateRejected, Canceled, Other, NeedsExternal }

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
            ServerRedirectionException => new(RdpErrorKind.NeedsExternal, "Der Verbindungsbroker leitet so um, dass eingebettet nicht gefolgt werden kann.", ex),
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

    // ───────────── Anmeldeverfahren (Kerberos / NTLM) ─────────────

    /// <summary>
    /// Bevorzugtes CredSSP-Paket: bei Hostnamen Negotiate (Kerberos, wenn ein KDC zur Domäne gefunden wird, sonst NTLM),
    /// bei IP-Adressen gleich NTLM (Kerberos braucht den Servernamen für TERMSRV/host).
    /// </summary>
    public static CredsspPackage PreferredPackage(string host) =>
        System.Net.IPAddress.TryParse(Unbracket(host), out _) ? CredsspPackage.Ntlm : CredsspPackage.Negotiate;

    /// <summary>Fehlertext aus einer Ausnahme (bei nativen Fehlern der Text der Bibliothek).</summary>
    public static string Detail(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        if (ex is AggregateException { InnerException: { } inner }) return Detail(inner);
        if (ex is IronRdpException ire)
        {
            try { return ire.Inner.ToDisplay(); }
            catch (Exception) { return ex.Message; }
        }
        return ex.Message;
    }

    /// <summary>Text deutet auf falsche, gesperrte oder abgelaufene Zugangsdaten hin (dann nicht mit anderem Verfahren erneut versuchen).</summary>
    public static bool IsCredentialFailure(string detail) =>
        Has(detail, "PREAUTH") || Has(detail, "C000006D") || Has(detail, "LOGON_FAILURE") || Has(detail, "CLIENT_REVOKED")
        || Has(detail, "KEY_EXPIRED") || Has(detail, "C0000071") || Has(detail, "C0000234") || Has(detail, "C0000072")
        || Has(detail, "PASSWORD_EXPIRED") || Has(detail, "ACCOUNT_LOCKED") || Has(detail, "ACCOUNT_DISABLED");

    /// <summary>
    /// Nach einem Fehler mit Negotiate erneut mit reinem NTLM versuchen? Ja, wenn Kerberos selbst scheiterte
    /// (KDC nicht erreichbar, unbekannter Dienstprinzipal, Server lehnt Ticket ab) – nicht bei falschen Zugangsdaten.
    /// </summary>
    /// <param name="kdcFailed">Die KDC-Anfrage ist fehlgeschlagen.</param>
    /// <param name="kdcContacted">Es wurde mindestens ein KDC kontaktiert (Kerberos war im Spiel).</param>
    public static bool ShouldRetryWithNtlm(string detail, bool kdcFailed, bool kdcContacted)
    {
        if (kdcFailed) return true;
        if (IsCredentialFailure(detail)) return false;
        if (Has(detail, "Kerberos") || Has(detail, "KDC") || Has(detail, "KRB")) return true;
        return kdcContacted;
    }

    /// <summary>Der Server lehnt NTLM ab (NTLM per Richtlinie gesperrt, „Protected Users“) – dann geht nur Kerberos bzw. extern.</summary>
    public static bool IsNtlmRejected(string detail) =>
        Has(detail, "C0000418") || Has(detail, "NTLM_BLOCKED") || Has(detail, "80090302")
        || Has(detail, "C000006E") || Has(detail, "ACCOUNT_RESTRICTION");

    private static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);

    // ───────────── Verbindungsbroker ─────────────

    /// <summary>
    /// Ziel einer Server-Umleitung wählen: FQDN (passt zu Kerberos und Zertifikat), wenn auflösbar, sonst Netzwerkadresse,
    /// sonst NetBIOS-Name. Null, wenn kein verwendbares Ziel dabei ist (z. B. nur ein Routing-Token – das kann IronRDP nicht mitsenden).
    /// </summary>
    public static string? PickRedirectTarget(string? fqdn, string? netAddress, string? netbios, Func<string, bool>? resolvable = null)
    {
        var f = CleanTarget(fqdn);
        var a = CleanTarget(netAddress);
        var n = CleanTarget(netbios);
        if (f is not null && (a is null || resolvable is null || resolvable(f))) return f;
        return a ?? f ?? n;
    }

    private static string? CleanTarget(string? s)
    {
        var t = s?.Replace("\0", "", StringComparison.Ordinal).Trim();
        return string.IsNullOrEmpty(t) || !ITDesk.Core.LaunchGuard.IsSafeHost(t) ? null : t;
    }

    // ───────────── Eingaben ─────────────

    /// <summary>Fast-Path-Tastaturflags (MS-RDPBCGR 2.2.8.1.2.2.1).</summary>
    public const byte KbdRelease = 0x01, KbdExtended = 0x02, KbdExtended1 = 0x04;

    /// <summary>
    /// Fast-Path-Eingabe-PDU mit Scancode-Ereignissen selbst kodieren (für Fälle, die IronRDP nicht kann, z. B. das Präfix E1).
    /// Ohne RDP-Standardverschlüsselung (TLS), 1–15 Ereignisse.
    /// </summary>
    public static byte[] EncodeFastPathKeys(IReadOnlyList<(byte Code, byte Flags)> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count is 0 or > 15) throw new ArgumentOutOfRangeException(nameof(events));
        var length = 2 + events.Count * 2; // höchstens 32 – passt immer in ein Längenbyte
        var pdu = new byte[length];
        var i = 0;
        pdu[i++] = (byte)(events.Count << 2); // Aktion FASTPATH (0), Anzahl Ereignisse, keine Verschlüsselung
        pdu[i++] = (byte)length;
        foreach (var (code, flags) in events)
        {
            pdu[i++] = (byte)(flags & 0x1F); // Ereigniscode 0 = Scancode
            pdu[i++] = code;
        }
        return pdu;
    }

    /// <summary>Pause-Taste: E1 1D 45 (Strg mit Präfix E1, dann NumLock) – drücken und loslassen in einem Paket.</summary>
    public static byte[] EncodePause() => EncodeFastPathKeys(
    [
        (0x1D, KbdExtended1),
        (0x45, 0),
        (0x1D, KbdExtended1 | KbdRelease),
        (0x45, KbdRelease),
    ]);

    // ───────────── Display Control (MS-RDPEDISP) ─────────────

    public const string DisplayControlChannel = "Microsoft::Windows::RDS::DisplayControl";
    public const uint DisplayControlCapsType = 0x05, DisplayControlLayoutType = 0x02;

    /// <summary>Skalierung (Prozent) auf den gültigen Bereich 100–500 bringen.</summary>
    public static int NormalizeScale(int percent) => Math.Clamp(percent, 100, 500);

    /// <summary>Skalierung aus dem Faktor der Oberfläche (1,0 = 100 %).</summary>
    public static int ScalePercent(double renderScaling) =>
        double.IsFinite(renderScaling) ? NormalizeScale((int)Math.Round(renderScaling * 100)) : 100;

    /// <summary>DeviceScaleFactor: nur 100, 140 oder 180 erlaubt – passend zur Desktop-Skalierung.</summary>
    public static uint DeviceScaleFactor(int desktopScale) => desktopScale switch
    {
        < 130 => 100,
        < 170 => 140,
        _ => 180,
    };

    /// <summary>DISPLAYCONTROL_MONITOR_LAYOUT_PDU mit einem (primären) Monitor.</summary>
    public static byte[] EncodeMonitorLayout(int width, int height, int scalePercent)
    {
        var (w, h) = NormalizeSize(width, height);
        var scale = NormalizeScale(scalePercent);
        var pdu = new byte[8 + 8 + 40];
        var span = pdu.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, DisplayControlLayoutType);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], (uint)pdu.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], 40);  // MonitorLayoutSize
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], 1);  // NumMonitors
        var m = span[16..];
        BinaryPrimitives.WriteUInt32LittleEndian(m, 1);           // Flags: primärer Monitor
        BinaryPrimitives.WriteInt32LittleEndian(m[4..], 0);       // Left
        BinaryPrimitives.WriteInt32LittleEndian(m[8..], 0);       // Top
        BinaryPrimitives.WriteUInt32LittleEndian(m[12..], (uint)w);
        BinaryPrimitives.WriteUInt32LittleEndian(m[16..], (uint)h);
        // PhysicalWidth/-Height (mm) = 0 → vom Server ignoriert; Orientation = 0 (Querformat)
        BinaryPrimitives.WriteUInt32LittleEndian(m[32..], (uint)scale);
        BinaryPrimitives.WriteUInt32LittleEndian(m[36..], DeviceScaleFactor(scale));
        return pdu;
    }

    /// <summary>DISPLAYCONTROL_CAPS_PDU erkennen; liefert die höchste Monitorzahl bzw. null bei anderen PDUs.</summary>
    public static uint? ParseDisplayControlCaps(ReadOnlySpan<byte> pdu)
    {
        if (pdu.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(pdu) != DisplayControlCapsType) return null;
        return pdu.Length >= 12 ? BinaryPrimitives.ReadUInt32LittleEndian(pdu[8..]) : 1;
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
