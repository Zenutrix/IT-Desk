using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ITDesk.App.Services;

/// <summary>
/// Gemerkte Master- bzw. Server-Passwörter, damit eine Datenquelle beim Start ohne Eingabe öffnet (nur auf Wunsch).
/// Windows: geschützt mit DPAPI an das Windows-Konto gebunden – andere Benutzer und andere Rechner können es nicht lesen,
/// Programme unter demselben Konto aber schon. Andere Systeme: noch nicht unterstützt (Schlüsselbund folgt).
/// Gespeichert unter %LOCALAPPDATA%\IT-Desk\credentials.json (nur verschlüsselte Werte).
/// </summary>
public static class CredentialStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IT-Desk", "credentials.json");

    private static readonly Lock Gate = new();

    public static bool IsSupported => OperatingSystem.IsWindows();

    public static bool Has(string location)
    {
        lock (Gate) return IsSupported && Load().ContainsKey(Key(location));
    }

    public static string? Get(string location)
    {
        if (!IsSupported) return null;
        string? stored;
        lock (Gate) stored = Load().GetValueOrDefault(Key(location));
        if (stored is null) return null;
        try
        {
            var plain = Dpapi.Unprotect(Convert.FromBase64String(stored), Entropy(location));
            try { return Encoding.UTF8.GetString(plain); }
            finally { Array.Clear(plain); }
        }
        catch (Exception)
        {
            Forget(location); // z. B. anderes Windows-Konto oder beschädigt
            return null;
        }
    }

    public static void Set(string location, string password)
    {
        if (!IsSupported) return;
        var plain = Encoding.UTF8.GetBytes(password);
        try
        {
            var blob = Convert.ToBase64String(Dpapi.Protect(plain, Entropy(location)));
            lock (Gate)
            {
                var all = Load();
                all[Key(location)] = blob;
                Save(all);
            }
        }
        finally
        {
            Array.Clear(plain);
        }
    }

    public static void Forget(string location)
    {
        lock (Gate)
        {
            var all = Load();
            if (all.Remove(Key(location))) Save(all);
        }
    }

    private static string Key(string location) => location.Trim().ToLowerInvariant();

    // Bindet den Wert an die Datenquelle: Ein kopierter Eintrag passt nicht zu einer anderen.
    // Bei eingeschalteter Zwei-Faktor-Sperre zusätzlich an deren Zufallswert gebunden: Wer die Sperre durch Löschen
    // ihrer Datei umgeht, kann auch die gemerkten Passwörter nicht mehr lesen.
    private static byte[] Entropy(string location, string? bind = null) =>
        Encoding.UTF8.GetBytes("IT-Desk credential:" + Key(location) + ((bind ?? TwoFactorStore.CredentialBinding) is { Length: > 0 } b ? "|2fa:" + b : ""));

    /// <summary>Alle gemerkten Passwörter von einer Bindung auf eine andere umschlüsseln (2FA ein-/ausschalten). Nicht lesbare werden verworfen.</summary>
    public static void Rebind(string? oldBinding, string? newBinding)
    {
        if (!IsSupported) return;
        lock (Gate)
        {
            var all = Load();
            var result = new Dictionary<string, string>();
            foreach (var (key, stored) in all)
            {
                try
                {
                    var plain = Dpapi.Unprotect(Convert.FromBase64String(stored), Entropy(key, oldBinding ?? ""));
                    try { result[key] = Convert.ToBase64String(Dpapi.Protect(plain, Entropy(key, newBinding ?? ""))); }
                    finally { Array.Clear(plain); }
                }
                catch (Exception) { /* nicht lesbar → verwerfen */ }
            }
            Save(result);
        }
    }

    private static Dictionary<string, string> Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), CredentialJsonContext.Default.DictionaryStringString) ?? [];
        }
        catch (Exception) { /* defekt → neu anfangen */ }
        return [];
    }

    private static void Save(Dictionary<string, string> all)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(all, CredentialJsonContext.Default.DictionaryStringString));
        }
        catch (Exception) { /* nicht kritisch: dann eben Passwort eingeben */ }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class CredentialJsonContext : JsonSerializerContext;
