using ITDesk.App.Services;
using ITDesk.Core;
using ITDesk.Protocols.Ssh;

namespace ITDesk.App.ViewModels;

/// <summary>SSH-Verbindungsdaten: Jump-Host-Ketten, Schlüsseldateien, Terminal-Darstellung und Hervorhebung pro Sitzung/Ordner.</summary>
public partial class MainViewModel
{
    /// <summary>Passphrasen für Schlüsseldateien – nur im Speicher und nur bis zum Programmende.</summary>
    private readonly Dictionary<string, string> _keyFilePassphrases = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Optionen inkl. Jump-Host-Kette; null, wenn ein Jump-Host fehlt oder die Anmeldung abgebrochen wurde.</summary>
    private async Task<SshConnectOptions?> BuildFullSshOptionsAsync(Entry entry, string? password)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host)) { StatusText = "Ungültiger oder fehlender Host."; return null; }
        if (await BuildSshOptionsAsync(entry, password) is not { } options) return null;

        var hops = JumpChain.Resolve(entry, id => _entries.GetValueOrDefault(id), out var error);
        if (hops is null)
        {
            StatusText = error ?? "Die Jump-Hosts der Sitzung sind ungültig.";
            return null;
        }

        // Kette von außen nach innen verschachteln: Ziel.Jump = letzter Hop, dessen Jump = vorletzter …
        SshConnectOptions? previous = null;
        foreach (var hop in hops)
        {
            SshConnectOptions hopOptions;
            if (hop.Entry is { } e)
            {
                var pw = e.HasPassword && _source is not null ? await _source.GetPasswordAsync(e.Id) : null;
                if (await BuildSshOptionsAsync(e, pw) is not { } o) return null;
                hopOptions = o with { Forwards = [] };
            }
            else
            {
                // Direkt eingegebener Hop: Benutzer, Schlüssel und Agent der Sitzung übernehmen; Passwort wird bei Bedarf abgefragt.
                hopOptions = new SshConnectOptions(hop.Host, hop.Port, hop.Username ?? entry.Username ?? "", null)
                {
                    Keys = options.Keys,
                    UseAgent = options.UseAgent,
                    AllowLegacyAlgorithms = options.AllowLegacyAlgorithms,
                };
            }
            previous = hopOptions with { Jump = previous };
        }
        return options with { Jump = previous };
    }

    /// <summary>Verbindungsdaten einer SSH-Sitzung inkl. Schlüssel aus der Bibliothek und Schlüsseldatei; null = abgebrochen.</summary>
    private async Task<SshConnectOptions?> BuildSshOptionsAsync(Entry entry, string? password)
    {
        var keys = new List<SshKeyMaterial>();
        if (entry.SshKeyId is { } keyId && _source is not null)
        {
            if (await _source.GetSshKeySecretAsync(keyId) is { } secret) keys.Add(new SshKeyMaterial(secret.PrivateKey, secret.Passphrase));
            else StatusText = $"Der SSH-Schlüssel der Sitzung „{entry.Name}“ wurde gelöscht.";
        }
        if (entry.SshExtras?.KeyFilePath is { Length: > 0 } path)
        {
            if (await LoadKeyFileAsync(path) is not { } fileKey) return null;
            keys.Add(fileKey);
        }
        return new SshConnectOptions(entry.Host!, entry.Port ?? 22, entry.Username ?? "", password)
        {
            Keys = keys,
            UseAgent = entry.UseAgent,
            Forwards = entry.PortForwards,
            AllowLegacyAlgorithms = entry.SshExtras?.AllowLegacyAlgorithms ?? false,
        };
    }

    /// <summary>Schlüsseldatei lesen, bei Bedarf Passphrase abfragen (bis zu drei Versuche). Null = abgebrochen bzw. Fehler.</summary>
    private async Task<SshKeyMaterial?> LoadKeyFileAsync(string path)
    {
        string text;
        try { text = SshKeyTools.ReadKeyFile(path); }
        catch (SshKeyException ex) { StatusText = ex.Message; return null; }

        var label = $"Schlüsseldatei {Path.GetFileName(path)}";
        if (!SshKeyTools.IsEncrypted(text)) return new SshKeyMaterial(text, null) { Label = label };

        string? hint = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (!_keyFilePassphrases.TryGetValue(path, out var passphrase) || hint is not null)
            {
                var dlg = new PromptDialogViewModel(path, hint ?? "Der private Schlüssel ist mit einer Passphrase geschützt.", "Passphrase", echo: false,
                    title: "Passphrase für SSH-Schlüssel", confirmText: "Entsperren");
                if (!await ShowDialogAsync(dlg)) { StatusText = "Verbindung abgebrochen (keine Passphrase)."; return null; }
                passphrase = dlg.Answer;
            }
            try
            {
                SshKeyTools.Inspect(text, passphrase);
                _keyFilePassphrases[path] = passphrase;
                return new SshKeyMaterial(text, passphrase) { Label = label };
            }
            catch (SshKeyException ex)
            {
                _keyFilePassphrases.Remove(path);
                hint = ex.Message;
            }
        }
        StatusText = $"{label}: {hint}";
        return null;
    }

    /// <summary>Terminal-Darstellung einer Sitzung: globale Einstellung plus Abweichung der Sitzung.</summary>
    private TerminalSettings TerminalSettingsFor(Entry? entry) => _settings.Terminal.WithOverride(entry?.TerminalOverride);

    /// <summary>
    /// Hervorhebungsregeln einer Sitzung: eigenes Regelset; bei „Standard“ das Regelset des nächsten Ordners
    /// (aufwärts), sonst das Standard-Set (persönliches vor gemeinsamem).
    /// </summary>
    private IReadOnlyList<HighlightRule>? HighlightRulesFor(Entry entry)
    {
        var (mode, setId) = (entry.HighlightMode, entry.HighlightSetId);
        if (mode == HighlightMode.Default)
        {
            var visited = new HashSet<Guid>();
            for (var fid = entry.FolderId; fid is { } id && visited.Add(id) && _folders.TryGetValue(id, out var folder); fid = folder.ParentId)
            {
                if (folder.HighlightMode == HighlightMode.Default) continue;
                (mode, setId) = (folder.HighlightMode, folder.HighlightSetId);
                break;
            }
        }
        return mode switch
        {
            HighlightMode.Off => null,
            HighlightMode.Set => _highlightSets.FirstOrDefault(s => s.Id == setId)?.Rules,
            _ => (_highlightSets.FirstOrDefault(s => s.IsDefault && s.IsPersonal) ?? _highlightSets.FirstOrDefault(s => s.IsDefault))?.Rules,
        };
    }
}
