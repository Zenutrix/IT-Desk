using System.Text.Json;
using System.Text.Json.Serialization;

namespace ITDesk.Protocols.Ssh;

public enum HostKeyStatus { Trusted, Unknown, Changed }

/// <summary>Vom Server vorgelegter Host-Schlüssel. <see cref="Fingerprint"/> im OpenSSH-Format „SHA256:…“.</summary>
public sealed record HostKeyInfo(string Host, int Port, string KeyType, string Fingerprint, int KeyLength);

/// <summary>Bekannte SSH-Host-Schlüssel (Trust on first use), gespeichert als JSON.</summary>
public sealed class KnownHostsStore(string path)
{
    private readonly Lock _lock = new();
    private List<KnownHost>? _hosts;

    public string FilePath { get; } = path;

    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IT-Desk", "known_hosts.json");

    public HostKeyStatus Check(HostKeyInfo key)
    {
        lock (_lock)
        {
            var hosts = Load();
            var sameType = hosts.Where(h => Matches(h, key) && h.KeyType == key.KeyType).ToList();
            if (sameType.Any(h => h.Fingerprint == key.Fingerprint)) return HostKeyStatus.Trusted;
            return sameType.Count > 0 ? HostKeyStatus.Changed : HostKeyStatus.Unknown;
        }
    }

    /// <summary>Bisher gespeicherter Fingerabdruck desselben Schlüsseltyps (bei <see cref="HostKeyStatus.Changed"/>).</summary>
    public string? KnownFingerprint(HostKeyInfo key)
    {
        lock (_lock) return Load().FirstOrDefault(h => Matches(h, key) && h.KeyType == key.KeyType)?.Fingerprint;
    }

    /// <summary>Schlüssel als vertrauenswürdig speichern; ersetzt einen alten Schlüssel gleichen Typs.</summary>
    public void Trust(HostKeyInfo key)
    {
        lock (_lock)
        {
            var hosts = Load();
            hosts.RemoveAll(h => Matches(h, key) && h.KeyType == key.KeyType);
            hosts.Add(new KnownHost
            {
                Host = Normalize(key.Host), Port = key.Port, KeyType = key.KeyType,
                Fingerprint = key.Fingerprint, AddedAt = DateTimeOffset.UtcNow,
            });
            Save(hosts);
        }
    }

    private static bool Matches(KnownHost h, HostKeyInfo key) =>
        h.Port == key.Port && string.Equals(h.Host, Normalize(key.Host), StringComparison.Ordinal);

    private static string Normalize(string host) => host.Trim().TrimStart('[').TrimEnd(']').ToLowerInvariant();

    private List<KnownHost> Load()
    {
        if (_hosts is not null) return _hosts;
        try
        {
            _hosts = File.Exists(FilePath)
                ? JsonSerializer.Deserialize(File.ReadAllText(FilePath), KnownHostsJsonContext.Default.ListKnownHost) ?? []
                : [];
        }
        catch (JsonException)
        {
            // Beschädigte Datei nicht still überschreiben: sichern und neu beginnen.
            File.Copy(FilePath, FilePath + ".defekt", overwrite: true);
            _hosts = [];
        }
        return _hosts;
    }

    private void Save(List<KnownHost> hosts)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(hosts, KnownHostsJsonContext.Default.ListKnownHost));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

public sealed class KnownHost
{
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string KeyType { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<KnownHost>))]
internal sealed partial class KnownHostsJsonContext : JsonSerializerContext;
