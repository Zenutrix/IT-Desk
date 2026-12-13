using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ITDesk.BackupService;

/// <summary>Zeitplan: feste Uhrzeiten in der Ortszeit des Servers.</summary>
public static class BackupSchedule
{
    public static bool TryParseTimes(string text, out List<string> times)
    {
        times = [];
        foreach (var part in (text ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var bits = part.Split(':');
            if (bits.Length != 2
                || !int.TryParse(bits[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h)
                || !int.TryParse(bits[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m)
                || h is < 0 or > 23 || m is < 0 or > 59 || bits[1].Length != 2)
                return false;
            var t = $"{h:00}:{m:00}";
            if (!times.Contains(t)) times.Add(t);
        }
        times.Sort(StringComparer.Ordinal);
        return times.Count > 0;
    }

    /// <summary>Nächster Lauf nach <paramref name="now"/> (streng danach), oder null ohne Uhrzeiten.</summary>
    public static DateTimeOffset? NextRun(IReadOnlyList<string> times, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (times is null || !TryParseTimes(string.Join(',', times), out var parsed)) return null;
        var local = TimeZoneInfo.ConvertTime(now, zone);
        DateTimeOffset? best = null;
        for (var day = 0; day <= 1 && best is null; day++)
        {
            foreach (var t in parsed)
            {
                var hm = TimeOnly.ParseExact(t, "HH:mm", CultureInfo.InvariantCulture);
                var wall = local.Date.AddDays(day).Add(hm.ToTimeSpan());
                // Bei der Zeitumstellung gibt es Uhrzeiten nicht (Frühjahr) oder doppelt (Herbst): dann die erste gültige.
                if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
                var at = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
                if (at > now && (best is null || at < best)) best = at;
            }
        }
        return best;
    }
}

/// <summary>Dateinamen und Aufbewahrung.</summary>
public static class BackupFiles
{
    /// <summary>itdesk-&lt;auftrag&gt;-&lt;id&gt;-JJJJMMTT-HHMMSS.&lt;endung&gt; – der Name zum Lesen, die ID zum Zuordnen.</summary>
    public static string Name(BackupJob job, string extension, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(job);
        return $"{Prefix(job.Name)}{IdPart(job.Id)}-{at.UtcDateTime:yyyyMMdd-HHmmss}{extension}";
    }

    /// <summary>Namensanfang aus dem Auftragsnamen (altes Schema; heute nur noch für den Hinweis auf verwechselbare Namen).</summary>
    public static string Prefix(string job) => $"itdesk-{Slug(job)}-";

    /// <summary>
    /// Was über <see cref="BackupJob.Keep"/> hinaus liegt (älteste zuerst). Gezählt werden nur Dateien, die dieser Auftrag
    /// angelegt hat: mit seiner ID im Namen, gleich unter welchem Auftragsnamen, und solche nach dem alten Schema mit seinem
    /// festgehaltenen <see cref="BackupJob.LegacyPrefix"/>. Fremde, halbfertige und Dateien anderer Aufträge bleiben.
    /// </summary>
    public static List<string> ToDelete(IEnumerable<string> names, BackupJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        const string stamp = @"(?<at>\d{8}-\d{6})\.(dump|bak)$";
        var byId = new Regex(@"^itdesk-[a-z0-9-]+-" + Regex.Escape(IdPart(job.Id)) + "-" + stamp, RegexOptions.CultureInvariant);
        var legacy = job.LegacyPrefix is { Length: > 0 } lp ? new Regex("^" + Regex.Escape(lp) + stamp, RegexOptions.CultureInvariant) : null;
        var mine = new List<(string Name, string At)>();
        foreach (var n in names)
        {
            var m = byId.Match(n);
            if (!m.Success && legacy is not null) m = legacy.Match(n);
            if (m.Success) mine.Add((n, m.Groups["at"].Value));
        }
        // Nach Zeit, nicht nach Name: nach dem Umbenennen beginnen die Namen anders.
        var sorted = mine.OrderBy(x => x.At, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).Select(x => x.Name).ToList();
        return sorted.Count > job.Keep ? sorted[..(sorted.Count - job.Keep)] : [];
    }

    /// <summary>ID als Teil des Dateinamens: nur Kleinbuchstaben und Ziffern (die ID vergibt der Dienst, siehe SettingsStore).</summary>
    private static string IdPart(string id)
    {
        var part = new string((id ?? "").ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
        return part.Length == 0 ? "ohne-id" : part;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in (name ?? "").Normalize(NormalizationForm.FormD).ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > 40) slug = slug[..40].TrimEnd('-');
        return slug.Length == 0 ? "job" : slug;
    }
}

/// <summary>
/// Schutz der Weboberfläche: nur über localhost (gegen DNS-Rebinding wird der Host-Kopf geprüft) und nur mit dem
/// Zugangsschlüssel aus der Datei <c>token</c> im Einstellungsordner, den nur root bzw. Administratoren lesen können.
/// So kann weder eine fremde Webseite noch ein anderer Benutzer auf diesem Rechner Aufträge ändern.
/// <para>
/// Bequemer Weg: <c>--open</c> erzeugt einen Anmeldelink, der fünf Minuten und nur einmal gilt. Er wird gegen ein
/// Sitzungs-Cookie (12 Stunden) getauscht. Link und Cookie sind mit dem Zugangsschlüssel signiert (HMAC-SHA256),
/// deshalb braucht der Befehl keine Verbindung zum laufenden Dienst.
/// </para>
/// </summary>
public sealed class AccessGuard(string token, Func<DateTimeOffset>? clock = null)
{
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);
    public const string SessionCookie = "itdesk_backup_session";

    private readonly byte[] _token = Encoding.UTF8.GetBytes(token);
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    // Eingelöste Links bis zu ihrem Ablauf, damit keiner zweimal gilt.
    private readonly ConcurrentDictionary<string, long> _redeemed = new();

    public bool IsAllowed(string? host, string? presentedToken) => IsLocalHost(host) && IsKey(presentedToken);

    private bool IsKey(string? key) =>
        !string.IsNullOrEmpty(key) && CryptographicOperations.FixedTimeEquals(_token, Encoding.UTF8.GetBytes(key));

    public string NewLoginCode() => Sign("login", LinkLifetime);

    /// <summary>Löst einen Anmeldelink ein: gibt den Wert des Sitzungs-Cookies zurück oder null.</summary>
    public string? RedeemLoginCode(string? code)
    {
        if (Verify("login", code) is not { } expires) return null;
        var now = _now().ToUnixTimeSeconds();
        foreach (var old in _redeemed.Where(p => p.Value < now)) _redeemed.TryRemove(old.Key, out _);
        return _redeemed.TryAdd(code!, expires) ? Sign("session", SessionLifetime) : null;
    }

    public string? LoginWithKey(string? key) => IsKey(key) ? Sign("session", SessionLifetime) : null;

    public bool IsValidSession(string? value) => Verify("session", value) is not null;

    /// <summary>
    /// Anfragen mit Cookie nur von der eigenen Seite. SameSite hilft hier nicht, denn eine Seite auf einem anderen Port
    /// von localhost gilt als dieselbe „Site“. Fehlt der Origin-Kopf, kommt die Anfrage nicht aus einem fremden Skript.
    /// </summary>
    public static bool IsSameOrigin(string? origin, string? host) =>
        string.IsNullOrEmpty(origin) || string.Equals(origin, "http://" + host, StringComparison.OrdinalIgnoreCase);

    // Aufbau: Ablauf (Unix-Sekunden).Zufall.HMAC – getrennt nach Zweck, damit ein Link keine Sitzung ist und umgekehrt.
    private string Sign(string purpose, TimeSpan lifetime)
    {
        var expires = (_now() + lifetime).ToUnixTimeSeconds();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        return $"{expires}.{nonce}.{Mac(purpose, expires, nonce)}";
    }

    private long? Verify(string purpose, string? value)
    {
        if (value?.Split('.') is not [var exp, var nonce, var mac] || !long.TryParse(exp, out var expires)) return null;
        var expected = Encoding.ASCII.GetBytes(Mac(purpose, expires, nonce));
        if (!CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(mac))) return null;
        return expires > _now().ToUnixTimeSeconds() ? expires : null;
    }

    private string Mac(string purpose, long expires, string nonce) =>
        Convert.ToHexString(HMACSHA256.HashData(_token, Encoding.UTF8.GetBytes($"{purpose}|{expires}|{nonce}"))).ToLowerInvariant();

    public static bool IsLocalHost(string? host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        var name = host.StartsWith('[') ? host[..(host.IndexOf(']', StringComparison.Ordinal) + 1)] : host.Split(':')[0];
        return name is "localhost" or "127.0.0.1" or "[::1]";
    }

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
}
