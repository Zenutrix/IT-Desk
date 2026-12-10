using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace ITDesk.Crypto;

/// <summary>Änderung der Administratorliste.</summary>
public enum AdminAction
{
    Add,
    Remove,

    /// <summary>
    /// Ein Administrator wechselt von seinem klassischen (Ed25519) auf seinen hybriden Signaturschlüssel. Unterschrieben mit
    /// dem bisherigen Schlüssel; der Ed25519-Teil bleibt derselbe. Nur in diese Richtung möglich.
    /// </summary>
    Rekey,
}

/// <summary>Ein Eintrag des Administrator-Logs, wie er in der Datenbank liegt (Tabelle <c>itdesk.admin_log</c>).</summary>
/// <param name="Seq">Fortlaufende Nummer ab 1.</param>
/// <param name="Action">Administrator hinzufügen oder entfernen.</param>
/// <param name="Login">Betroffener Benutzer.</param>
/// <param name="SigningKey">Öffentlicher Signaturschlüssel des Administrators (bei <see cref="AdminAction.Add"/> und <see cref="AdminAction.Rekey"/>).</param>
/// <param name="PrevHash">Hash des vorherigen Eintrags (beim ersten 32 Nullbytes).</param>
/// <param name="Signer">Administrator, der den Eintrag unterschrieben hat.</param>
/// <param name="Signature">Signatur über den Eintrag im Format des Unterzeichner-Schlüssels (<see cref="HybridSignature"/>).</param>
public sealed record AdminLogEntry(int Seq, AdminAction Action, string Login, byte[]? SigningKey, byte[] PrevHash, string Signer, byte[] Signature);

/// <summary>Wer zu einem Stand des Logs Administrator ist (mit Signaturschlüssel).</summary>
public sealed class AdminRoster
{
    private readonly Dictionary<string, byte[]> _admins;

    internal AdminRoster(int seq, byte[] hash, Dictionary<string, byte[]> admins, bool postQuantum)
    {
        Seq = seq;
        Hash = hash;
        _admins = admins;
        PostQuantum = postQuantum;
    }

    /// <summary>
    /// Ab hier quantensicher: Irgendwann bis zu diesem Stand kam ein hybrider Schlüssel ins Log. Danach werden nur noch
    /// hybride Schlüssel aufgenommen (kein Zurück auf klassische).
    /// </summary>
    public bool PostQuantum { get; }

    /// <summary>Haben alle Administratoren in diesem Stand einen hybriden Schlüssel?</summary>
    public bool AllHybrid => _admins.Values.All(k => HybridSignature.IsHybridKey(k));

    /// <summary>Nummer des letzten Eintrags, der in diesen Stand eingeflossen ist.</summary>
    public int Seq { get; }

    /// <summary>Hash dieses Eintrags.</summary>
    public byte[] Hash { get; }

    public IReadOnlyCollection<string> Logins => _admins.Keys;

    public bool IsAdmin(string login) => _admins.ContainsKey(login.ToLowerInvariant());

    public byte[]? KeyOf(string login) => _admins.GetValueOrDefault(login.ToLowerInvariant());

    internal Dictionary<string, byte[]> Copy() => new(_admins, StringComparer.Ordinal);
}

/// <summary>Geprüftes Administrator-Log mit allen Zwischenständen.</summary>
public sealed class AdminHistory
{
    private readonly List<AdminRoster> _states; // Index = seq − 1

    internal AdminHistory(List<AdminRoster> states) => _states = states;

    public AdminRoster Current => _states[^1];

    /// <summary>Stand nach Eintrag <paramref name="seq"/>.</summary>
    public AdminRoster At(int seq) =>
        seq >= 1 && seq <= _states.Count ? _states[seq - 1] : throw new ArgumentOutOfRangeException(nameof(seq));

    /// <summary>Zu merkender Stand: Nummer und Hash des letzten Eintrags.</summary>
    public (int Seq, byte[] Hash) Head => (Current.Seq, Current.Hash);
}

/// <summary>
/// Signiertes, nur anhängendes Log der Administratoren. Nur wer im Stand vor einem Eintrag Administrator ist, kann ihn
/// unterschreiben; den ersten Eintrag unterschreibt der einrichtende Administrator selbst. Rechner merken sich den zuletzt
/// geprüften Eintrag und akzeptieren danach nur Logs, die ihn unverändert enthalten. Wer bestätigter Administrator ist,
/// darf Benutzerschlüssel bestätigen und Glieder der Schlüsselkette anlegen (<see cref="UserKeyProof"/>, <see cref="KeyChain"/>).
/// </summary>
public static class AdminLog
{
    private static readonly byte[] Context = "itdesk-admins:v1"u8.ToArray();
    private static readonly byte[] NoHash = new byte[32];

    /// <summary>Erster Eintrag: der einrichtende Administrator nimmt sich selbst auf.</summary>
    public static AdminLogEntry CreateFirst(string login, UserPrivateKey key)
    {
        var pub = key.SigningPublicKey ?? throw new InvalidOperationException("Für dieses Konto gibt es noch keinen Signaturschlüssel.");
        login = login.ToLowerInvariant();
        return new AdminLogEntry(1, AdminAction.Add, login, pub, NoHash, login, key.Sign(Message(1, NoHash, AdminAction.Add, login, pub, login)));
    }

    /// <summary>Neuen Eintrag nach dem Stand <paramref name="current"/> anlegen. Wirft, wenn er gegen die Regeln verstößt.</summary>
    public static AdminLogEntry Append(AdminRoster current, AdminAction action, string login, byte[]? signingKey, string signerLogin, UserPrivateKey signer)
    {
        login = login.ToLowerInvariant();
        signerLogin = signerLogin.ToLowerInvariant();
        // Beim Wechsel auf den hybriden Schlüssel steht im Log noch der klassische, der Ed25519-Teil des neuen ist.
        var rekey = action == AdminAction.Rekey;
        if (current.KeyOf(signerLogin) is not { } signerKey || signer.SigningPublicKey is null
            || !CryptographicOperations.FixedTimeEquals(signerKey, rekey ? HybridSignature.Ed25519Part(signer.SigningPublicKey) : signer.SigningPublicKey))
            throw new InvalidOperationException("Nur ein bestätigter Administrator kann die Administratorliste ändern.");
        if (rekey && (signerLogin != login || signingKey is null || !CryptographicOperations.FixedTimeEquals(signingKey, signer.SigningPublicKey)))
            throw new InvalidOperationException("Den Wechsel auf den hybriden Schlüssel bestätigt jeder Administrator nur für sich selbst.");
        var pq = current.PostQuantum;
        if (RuleViolation(current.Copy(), ref pq, action, login, signingKey) is { } error) throw new InvalidOperationException(error);
        var seq = current.Seq + 1;
        var key = action == AdminAction.Remove ? null : signingKey;
        var message = Message(seq, current.Hash, action, login, key, signerLogin);
        return new AdminLogEntry(seq, action, login, key, current.Hash, signerLogin, rekey ? signer.SignClassic(message) : signer.Sign(message));
    }

    /// <summary>
    /// Prüft das ganze Log (lückenlos ab 1, Hashes, Signaturen, Regeln) und, falls angegeben, dass der gemerkte Eintrag
    /// unverändert darin vorkommt. Liefert <c>null</c>, wenn irgendetwas nicht stimmt.
    /// </summary>
    public static AdminHistory? Verify(IReadOnlyList<AdminLogEntry> entries, (int Seq, byte[] Hash)? pinned)
    {
        if (entries.Count == 0) return null;
        var states = new List<AdminRoster>(entries.Count);
        var admins = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var prev = NoHash;
        var pq = false;
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.Seq != i + 1 || !CryptographicOperations.FixedTimeEquals(e.PrevHash, prev)) return null;
            if (e.Login != e.Login.ToLowerInvariant() || e.Signer != e.Signer.ToLowerInvariant()) return null;
            if ((e.Action == AdminAction.Remove) != (e.SigningKey is null)) return null;

            byte[]? signerKey;
            if (i == 0)
            {
                if (e.Action != AdminAction.Add || e.Signer != e.Login) return null;
                signerKey = e.SigningKey;
            }
            else signerKey = admins.GetValueOrDefault(e.Signer);
            if (signerKey is null || !HybridSignature.IsValidKey(signerKey)) return null;
            if (e.Action == AdminAction.Rekey && e.Signer != e.Login) return null;

            // Format der Signatur bestimmt der Schlüssel im Log: Wer hybrid ist, kann nur hybrid unterschreiben.
            var message = Message(e.Seq, e.PrevHash, e.Action, e.Login, e.SigningKey, e.Signer);
            if (!HybridSignature.Verify(signerKey, message, e.Signature)) return null;
            if (RuleViolation(admins, ref pq, e.Action, e.Login, e.SigningKey) is not null) return null;

            prev = SHA256.HashData([.. message, .. e.Signature]);
            states.Add(new AdminRoster(e.Seq, prev, new Dictionary<string, byte[]>(admins, StringComparer.Ordinal), pq));
        }

        if (pinned is { } p && (p.Seq < 1 || p.Seq > states.Count || !CryptographicOperations.FixedTimeEquals(states[p.Seq - 1].Hash, p.Hash)))
            return null;
        return new AdminHistory(states);
    }

    // Wendet die Änderung auf admins an; liefert eine Fehlermeldung, wenn sie unzulässig ist.
    // postQuantum: Stand „ab hier nur noch hybride Schlüssel“, wird bei einem hybriden Schlüssel gesetzt und nie zurückgenommen.
    private static string? RuleViolation(Dictionary<string, byte[]> admins, ref bool postQuantum, AdminAction action, string login, byte[]? signingKey)
    {
        switch (action)
        {
            case AdminAction.Add:
                if (signingKey is null || !HybridSignature.IsValidKey(signingKey)) return "Für einen neuen Administrator fehlt der Signaturschlüssel.";
                var hybrid = HybridSignature.IsHybridKey(signingKey);
                if (postQuantum && !hybrid)
                    return $"„{login}“ hat noch keinen quantensicheren Signaturschlüssel. Er entsteht bei der nächsten Anmeldung mit dieser IT-Desk-Version; " +
                        "lass dir danach den neuen Fingerabdruck nennen.";
                if (!admins.TryAdd(login, signingKey)) return $"„{login}“ ist schon bestätigter Administrator.";
                postQuantum |= hybrid;
                return null;
            case AdminAction.Rekey:
                if (!admins.TryGetValue(login, out var old)) return $"„{login}“ ist kein bestätigter Administrator.";
                if (HybridSignature.IsHybridKey(old)) return $"„{login}“ hat schon einen quantensicheren Signaturschlüssel.";
                if (signingKey is null || !HybridSignature.IsHybridKey(signingKey)
                    || !CryptographicOperations.FixedTimeEquals(HybridSignature.Ed25519Part(signingKey), old))
                    return "Der neue Signaturschlüssel passt nicht zum bisherigen.";
                admins[login] = signingKey;
                postQuantum = true;
                return null;
            case AdminAction.Remove:
                if (!admins.ContainsKey(login)) return $"„{login}“ ist kein bestätigter Administrator.";
                if (admins.Count == 1) return "Der letzte Administrator kann nicht entfernt werden.";
                admins.Remove(login);
                return null;
            default:
                return "Unbekannte Änderung.";
        }
    }

    private static byte[] Message(int seq, ReadOnlySpan<byte> prevHash, AdminAction action, string login, byte[]? signingKey, string signer)
    {
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(n, seq);
        return [.. Context, .. n, .. prevHash, (byte)action, .. Text(login), .. Text(signer), .. signingKey ?? []];
    }

    // Länge voran, damit sich Felder nicht verschieben lassen.
    internal static byte[] Text(string value) => Text(Encoding.UTF8.GetBytes(value));

    internal static byte[] Text(ReadOnlySpan<byte> bytes)
    {
        var result = new byte[4 + bytes.Length];
        BinaryPrimitives.WriteInt32BigEndian(result, bytes.Length);
        bytes.CopyTo(result.AsSpan(4));
        return result;
    }
}
