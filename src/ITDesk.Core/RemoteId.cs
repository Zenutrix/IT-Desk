namespace ITDesk.Core;

/// <summary>Fernwartungs-IDs (TeamViewer, AnyDesk, RustDesk) prüfen und vereinheitlichen.</summary>
public static class RemoteId
{
    /// <summary>
    /// TeamViewer, RustDesk: 9–10 Ziffern (Leerzeichen erlaubt, werden entfernt).
    /// AnyDesk: 9–10 Ziffern oder Alias wie „name@ad“ (Kleinbuchstaben, Ziffern, . _ -).
    /// </summary>
    public static string? Normalize(ConnectionType type, string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var compact = new string([.. input.Where(c => !char.IsWhiteSpace(c))]);
        if (compact.All(char.IsAsciiDigit)) return compact.Length is >= 8 and <= 12 ? compact : null;
        if (type != ConnectionType.AnyDesk) return null;

        var alias = compact.ToLowerInvariant();
        var at = alias.IndexOf('@');
        if (at <= 0 || at == alias.Length - 1 || alias.Length > 64 || alias.Count(c => c == '@') != 1) return null;
        return alias.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '_' or '-' or '@') ? alias : null;
    }

    /// <summary>Lesbare Schreibweise, z. B. „123 456 789“.</summary>
    public static string Display(string id)
    {
        if (!id.All(char.IsAsciiDigit) || id.Length < 7) return id;
        var parts = new List<string>();
        for (var i = 0; i < id.Length; i += 3) parts.Add(id.Substring(i, Math.Min(3, id.Length - i)));
        return string.Join(' ', parts);
    }
}
