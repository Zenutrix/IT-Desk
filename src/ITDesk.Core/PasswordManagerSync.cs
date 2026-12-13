namespace ITDesk.Core;

/// <summary>
/// Ein Login im Passwortmanager (Bitwarden), wie IT-Desk ihn anlegt. <see cref="ItDeskId"/> und <see cref="SourceKey"/>
/// stehen dort als eigene Felder und verbinden das Login mit der Sitzung. Name, Benutzer, Passwort, Einmalcode, Notiz und die
/// erste Adresse führt IT-Desk; alles andere (Ordner, weitere Adressen, eigene Felder, Favorit) darf man dort frei ändern.
/// </summary>
/// <param name="Id">ID im Passwortmanager; null = noch nicht angelegt.</param>
/// <param name="Totp">Einmalcode-Geheimnis (otpauth-URI), wenn die Sitzung eins hat.</param>
/// <param name="Raw">Der ganze Eintrag, wie der Passwortmanager ihn geliefert hat (JSON). Ein Update ändert nur die
/// verwalteten Felder darin, damit dort Ergänztes erhalten bleibt.</param>
public sealed record VaultLogin(string? Id, string Name, string? Username, string? Password, string? Uri, string? Notes, string? Totp,
    string ItDeskId, string SourceKey, string? Raw = null)
{
    /// <summary>Gleicher Inhalt (ohne die ID im Passwortmanager)?</summary>
    public bool SameContent(VaultLogin other) =>
        Name == other.Name && Username == other.Username && Password == other.Password && Uri == other.Uri
        && Notes == other.Notes && Totp == other.Totp;
}

/// <summary>Was beim Abgleich zu tun ist.</summary>
/// <param name="Existing">Wie viele Logins dieser Datenquelle schon im Passwortmanager liegen.</param>
public sealed record SyncPlan(IReadOnlyList<VaultLogin> Create, IReadOnlyList<VaultLogin> Update, IReadOnlyList<string> Delete, int Existing = 0)
{
    public bool IsEmpty => Create.Count == 0 && Update.Count == 0 && Delete.Count == 0;

    /// <summary>
    /// Würde alle Logins dieser Datenquelle löschen (auch bei kleinem Bestand) oder ab 5 Logins mindestens die Hälfte. So
    /// sieht es aus, wenn die Datenquelle unvollständig geladen war; ein Abgleich im Hintergrund hält dann an, ein von Hand
    /// gestarteter fragt nach.
    /// </summary>
    public bool LooksLikeMassDelete => (Existing > 0 && Delete.Count >= Existing) || (Delete.Count >= 5 && Delete.Count * 2 >= Existing);
}

/// <summary>
/// Abgleich in eine Richtung: IT-Desk ist führend, der Passwortmanager bekommt eine Kopie der Zugangsdaten (z. B. damit die
/// Browser-Erweiterung Webseiten ausfüllt). Angefasst werden nur Logins, die IT-Desk für dieselbe Datenquelle angelegt hat.
/// </summary>
public static class PasswordManagerSync
{
    /// <summary>Kommt die Sitzung in den Passwortmanager? Nur mit Zugangsdaten; wahlweise nur Web-Sitzungen.</summary>
    public static bool InScope(Entry entry, bool webOnly)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Type is ConnectionType.Credential or ConnectionType.Document or ConnectionType.Certificate) return entry.HasPassword && !webOnly;
        if (webOnly && entry.Type != ConnectionType.Web) return false;
        return entry.HasPassword || !string.IsNullOrWhiteSpace(entry.Username);
    }

    /// <summary>Adresse für den Passwortmanager: bei Web die URL, sonst Protokoll und Host (z. B. <c>rdp://srv01</c>).</summary>
    public static string? UriFor(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!string.IsNullOrWhiteSpace(entry.Url)) return entry.Url.Trim();
        if (string.IsNullOrWhiteSpace(entry.Host)) return null;
        var scheme = entry.Type switch
        {
            ConnectionType.Rdp => "rdp",
            ConnectionType.Ssh => "ssh",
            ConnectionType.Vnc => "vnc",
            ConnectionType.Telnet => "telnet",
            ConnectionType.Ftp => "ftp",
            _ => null,
        };
        var host = entry.Host.Trim() + (entry.Port is { } p ? $":{p}" : "");
        return scheme is null ? host : $"{scheme}://{host}";
    }

    public static SyncPlan Plan(IEnumerable<VaultLogin> wanted, IEnumerable<VaultLogin> existing, string sourceKey)
    {
        var create = new List<VaultLogin>();
        var update = new List<VaultLogin>();
        var delete = new List<string>();

        var mine = new Dictionary<string, VaultLogin>(StringComparer.OrdinalIgnoreCase);
        var existingCount = 0;
        foreach (var e in existing.Where(e => e.SourceKey == sourceKey && e.Id is not null))
        {
            existingCount++;
            if (!mine.TryAdd(e.ItDeskId, e)) delete.Add(e.Id!); // doppelt angelegt (z. B. abgebrochener Abgleich)
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in wanted)
        {
            if (!seen.Add(w.ItDeskId)) continue;
            if (!mine.TryGetValue(w.ItDeskId, out var have)) create.Add(w);
            else if (!have.SameContent(w)) update.Add(w with { Id = have.Id, Raw = have.Raw });
        }
        delete.AddRange(mine.Values.Where(m => !seen.Contains(m.ItDeskId)).Select(m => m.Id!));
        return new SyncPlan(create, update, delete, existingCount);
    }
}
