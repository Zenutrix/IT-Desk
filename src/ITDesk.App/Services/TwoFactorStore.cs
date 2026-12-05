using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ITDesk.Core;

namespace ITDesk.App.Services;

/// <summary>
/// Zwei-Faktor-Sperre beim Programmstart: Einstellungen unter %LOCALAPPDATA%\IT-Desk\twofactor.dat, mit DPAPI an das
/// Windows-Konto gebunden (wie <see cref="CredentialStore"/>). Schützt davor, dass jemand an diesem Rechner IT-Desk
/// öffnet und sich mit gemerkten Passwörtern verbindet. Nur Windows.
/// </summary>
public static class TwoFactorStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IT-Desk", "twofactor.dat");

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("IT-Desk two-factor");
    private static TwoFactorConfig? _cached;
    private static bool _loaded;

    public static bool IsSupported => CredentialStore.IsSupported;

    public static bool IsEnabled => Load() is not null;

    /// <summary>Bindung der gemerkten Passwörter (leer, wenn die Sperre aus ist).</summary>
    public static string? CredentialBinding => Load()?.CredentialKey;

    public static TwoFactorConfig? Load()
    {
        if (_loaded) return _cached;
        _loaded = true;
        if (!IsSupported || !File.Exists(FilePath)) return _cached = null;
        try
        {
            var plain = Dpapi.Unprotect(File.ReadAllBytes(FilePath), Entropy);
            try { _cached = JsonSerializer.Deserialize(plain, TwoFactorJsonContext.Default.TwoFactorConfig); }
            finally { Array.Clear(plain); }
        }
        catch (Exception)
        {
            // Beschädigt oder von einem anderen Konto: Sperre gilt als eingeschaltet, aber nicht erfüllbar → Wiederherstellung
            // ist dann nur durch Löschen der Datei möglich (gemerkte Passwörter sind damit ebenfalls verloren).
            _cached = new TwoFactorConfig();
        }
        return _cached;
    }

    /// <summary>Speichern (nach Einrichten oder erfolgreicher Anmeldung) bzw. mit null ausschalten.</summary>
    public static void Save(TwoFactorConfig? config)
    {
        if (!IsSupported) return;
        if (config is null)
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var plain = JsonSerializer.SerializeToUtf8Bytes(config, TwoFactorJsonContext.Default.TwoFactorConfig);
            try
            {
                var tmp = FilePath + ".tmp";
                File.WriteAllBytes(tmp, Dpapi.Protect(plain, Entropy));
                File.Move(tmp, FilePath, overwrite: true);
            }
            finally { Array.Clear(plain); }
        }
        _cached = config;
        _loaded = true;
    }

    /// <summary>Einschalten: Einstellungen speichern und gemerkte Passwörter an die Sperre binden.</summary>
    public static void Enable(TwoFactorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var old = CredentialBinding;
        Save(config);
        CredentialStore.Rebind(old, config.CredentialKey);
    }

    /// <summary>Ausschalten: gemerkte Passwörter wieder ohne Bindung speichern.</summary>
    public static void Disable()
    {
        var old = CredentialBinding;
        Save(null);
        CredentialStore.Rebind(old, null);
    }
}

[JsonSerializable(typeof(TwoFactorConfig))]
internal sealed partial class TwoFactorJsonContext : JsonSerializerContext;
