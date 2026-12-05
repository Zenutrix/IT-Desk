using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ITDesk.Data.Server;

/// <summary>Ein Kettenglied: Protokollzeile mit laufender Nummer und gespeichertem Hash.</summary>
public sealed record AuditLink(AuditRecord Record, long Seq, byte[] Hash);

/// <summary>Bekannter Stand der Kette (lokal gemerkt): Zeile <see cref="Seq"/> hatte diesen Hash.</summary>
public sealed record AuditAnchor(long Seq, string HashHex);

public enum AuditChainStatus { Intact, Broken }

/// <summary>Ergebnis der Prüfung.</summary>
/// <param name="FirstBadSeq">Erste Zeile, ab der die Kette nicht mehr stimmt (null = alles in Ordnung).</param>
/// <param name="Latest">Letztes geprüftes Glied – als neuer Anker merken.</param>
public sealed record AuditVerification(AuditChainStatus Status, long Checked, long? FirstBadSeq, string Message, AuditAnchor? Latest);

/// <summary>
/// Hash-Kette des Änderungsprotokolls. Die Datenbank berechnet sie beim Einfügen (Trigger), IT-Desk rechnet nach.
/// Der Inhalt muss Byte für Byte dem SQL in PgSchema (Migration 4) bzw. SqlSchema (Migration 3) entsprechen.
/// </summary>
public static class AuditChain
{
    public const string Version = "itdesk-audit-v1";

    public static byte[] Genesis => new byte[32];

    /// <summary>Kanonischer Inhalt einer Zeile; Längen in Byte der jeweiligen Kodierung (PostgreSQL UTF-8, SQL Server UTF-16).</summary>
    public static byte[] Canonical(long seq, AuditRecord r, Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(encoding);
        var micros = (r.At.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
        string Field(string value) => encoding.GetByteCount(value).ToString(CultureInfo.InvariantCulture) + ":" + value;
        var text = string.Join('\n',
            Version,
            seq.ToString(CultureInfo.InvariantCulture),
            micros.ToString(CultureInfo.InvariantCulture),
            Field(r.Login), Field(r.Table), Field(r.Item), Field(r.Operation),
            r.Version?.ToString(CultureInfo.InvariantCulture) ?? "");
        return encoding.GetBytes(text);
    }

    public static byte[] Next(byte[] previous, long seq, AuditRecord r, Encoding encoding) =>
        SHA256.HashData([.. previous, .. Canonical(seq, r, encoding)]);

    /// <summary>
    /// Prüft die Kette (Glieder aufsteigend nach seq). Erkennt geänderte, gelöschte und eingeschobene Zeilen.
    /// Die ältesten Zeilen dürfen entfernt worden sein (Aufbewahrungsfrist): Dann beginnt die Prüfung bei der ersten
    /// vorhandenen Zeile – deren eigener Inhalt lässt sich nicht prüfen, alles danach schon.
    /// Mit <paramref name="anchor"/> zusätzlich: Wurde die Kette nach einer früheren Prüfung komplett neu berechnet?
    /// </summary>
    public static AuditVerification Verify(IEnumerable<AuditLink> links, Encoding encoding, AuditAnchor? anchor = null)
    {
        ArgumentNullException.ThrowIfNull(links);
        var previous = Genesis;
        long expected = 1, count = 0, prunedBefore = 0;
        AuditLink? last = null;
        var anchorSeen = false;
        foreach (var link in links)
        {
            if (count == 0 && link.Seq > 1 && link.Hash.Length == 32)
            {
                // Ältere Zeilen wurden entfernt: ab hier weiterprüfen.
                prunedBefore = link.Seq;
                if (anchor is not null && anchor.Seq <= link.Seq) anchorSeen = anchor.Seq < link.Seq
                    || string.Equals(Convert.ToHexString(link.Hash), anchor.HashHex, StringComparison.OrdinalIgnoreCase);
                if (anchor is not null && anchor.Seq == link.Seq && !anchorSeen)
                    return Broken(link.Seq, 0, "Das Protokoll wurde seit der letzten Prüfung neu berechnet – frühere Einträge sind verändert.");
                previous = link.Hash;
                last = link;
                expected = link.Seq + 1;
                count++;
                continue;
            }
            if (link.Seq != expected)
                return Broken(link.Seq < expected ? link.Seq : expected, count,
                    $"Zeile {expected.ToString(CultureInfo.InvariantCulture)} fehlt oder wurde verschoben.");
            var hash = Next(previous, link.Seq, link.Record, encoding);
            if (!CryptographicOperations.FixedTimeEquals(hash, link.Hash))
                return Broken(link.Seq, count, $"Zeile {link.Seq.ToString(CultureInfo.InvariantCulture)} wurde nachträglich verändert.");
            if (anchor is not null && link.Seq == anchor.Seq)
            {
                anchorSeen = true;
                if (!string.Equals(Convert.ToHexString(link.Hash), anchor.HashHex, StringComparison.OrdinalIgnoreCase))
                    return Broken(link.Seq, count, "Das Protokoll wurde seit der letzten Prüfung neu berechnet – frühere Einträge sind verändert.");
            }
            previous = hash;
            last = link;
            expected++;
            count++;
        }
        if (anchor is not null && !anchorSeen)
            return Broken(anchor.Seq, count, "Einträge, die bei der letzten Prüfung vorhanden waren, fehlen jetzt.");
        var latest = last is null ? null : new AuditAnchor(last.Seq, Convert.ToHexString(last.Hash));
        var pruned = prunedBefore > 1 ? $" Ältere Einträge bis Nr. {(prunedBefore - 1).ToString(CultureInfo.InvariantCulture)} wurden entfernt." : "";
        return new AuditVerification(AuditChainStatus.Intact, count, null,
            (count == 0 ? "Das Protokoll ist leer." : $"Protokoll unverändert ({count.ToString(CultureInfo.InvariantCulture)} Einträge geprüft).") + pruned, latest);
    }

    private static AuditVerification Broken(long seq, long count, string message) =>
        new(AuditChainStatus.Broken, count, seq, message, null);
}
