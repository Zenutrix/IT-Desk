using System.Security.Cryptography;

namespace ITDesk.Core;

public sealed record PasswordOptions(
    int Length = 20,
    bool Upper = true,
    bool Lower = true,
    bool Digits = true,
    bool Symbols = true,
    bool AvoidAmbiguous = true)
{
    public const int MinLength = 6;
    public const int MaxLength = 128;
}

/// <summary>Kryptografisch sichere Passwörter; jede gewählte Zeichengruppe kommt mindestens einmal vor.</summary>
public static class PasswordGenerator
{
    private const string Upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string Lower = "abcdefghijklmnopqrstuvwxyz";
    private const string Digits = "0123456789";
    // Bewusst ohne Leerzeichen, Anführungszeichen und Backslash – die machen in Shells und Konfigdateien Ärger.
    private const string Symbols = "!#$%&()*+,-./:;<=>?@[]^_{|}~";
    private const string Ambiguous = "Il1O0o|";

    public static IReadOnlyList<string> Groups(PasswordOptions o)
    {
        var groups = new List<string>();
        if (o.Upper) groups.Add(Upper);
        if (o.Lower) groups.Add(Lower);
        if (o.Digits) groups.Add(Digits);
        if (o.Symbols) groups.Add(Symbols);
        if (o.AvoidAmbiguous) groups = groups.ConvertAll(g => new string([.. g.Where(c => !Ambiguous.Contains(c))]));
        return groups;
    }

    public static string Generate(PasswordOptions o)
    {
        var groups = Groups(o);
        if (groups.Count == 0) throw new ArgumentException("Mindestens eine Zeichengruppe auswählen.");
        var length = Math.Clamp(o.Length, Math.Max(PasswordOptions.MinLength, groups.Count), PasswordOptions.MaxLength);
        var all = string.Concat(groups);

        var chars = new char[length];
        // Je ein Zeichen aus jeder Gruppe, der Rest aus allen – danach mischen.
        for (var i = 0; i < groups.Count; i++) chars[i] = groups[i][RandomNumberGenerator.GetInt32(groups[i].Length)];
        for (var i = groups.Count; i < length; i++) chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        RandomNumberGenerator.Shuffle(chars.AsSpan());
        var result = new string(chars);
        Array.Clear(chars);
        return result;
    }

    /// <summary>Ungefähre Stärke in Bit (Länge × log2 des Zeichenvorrats).</summary>
    public static int EntropyBits(PasswordOptions o)
    {
        var pool = Groups(o).Sum(g => g.Length);
        return pool == 0 ? 0 : (int)Math.Floor(Math.Clamp(o.Length, PasswordOptions.MinLength, PasswordOptions.MaxLength) * Math.Log2(pool));
    }
}
