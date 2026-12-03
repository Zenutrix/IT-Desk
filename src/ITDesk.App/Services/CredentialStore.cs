using System.Runtime.InteropServices;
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
    private static byte[] Entropy(string location) => Encoding.UTF8.GetBytes("IT-Desk credential:" + Key(location));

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

    /// <summary>Windows Data Protection API (CryptProtectData), Bereich: aktueller Benutzer.</summary>
    private static class Dpapi
    {
        private const int UiForbidden = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }

        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CryptProtectData(ref DataBlob input, IntPtr description, ref DataBlob entropy, IntPtr reserved,
            IntPtr prompt, int flags, out DataBlob output);

        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy, IntPtr reserved,
            IntPtr prompt, int flags, out DataBlob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr mem);

        public static byte[] Protect(byte[] data, byte[] entropy) => Run(data, entropy, protect: true);

        public static byte[] Unprotect(byte[] data, byte[] entropy) => Run(data, entropy, protect: false);

        private static byte[] Run(byte[] data, byte[] entropy, bool protect)
        {
            var dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
            var entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
            try
            {
                var input = new DataBlob { Size = data.Length, Data = dataHandle.AddrOfPinnedObject() };
                var extra = new DataBlob { Size = entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
                var ok = protect
                    ? CryptProtectData(ref input, IntPtr.Zero, ref extra, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, ref extra, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
                if (!ok) throw new InvalidOperationException($"DPAPI-Fehler {Marshal.GetLastPInvokeError()}");
                try
                {
                    var result = new byte[output.Size];
                    Marshal.Copy(output.Data, result, 0, output.Size);
                    return result;
                }
                finally
                {
                    LocalFree(output.Data);
                }
            }
            finally
            {
                dataHandle.Free();
                entropyHandle.Free();
            }
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class CredentialJsonContext : JsonSerializerContext;
