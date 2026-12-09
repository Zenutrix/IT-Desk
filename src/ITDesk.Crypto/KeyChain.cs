using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using NSec.Cryptography;

namespace ITDesk.Crypto;

/// <summary>Ein Glied der Schlüsselkette, wie es in der Datenbank liegt (Tabelle <c>itdesk.key_chain</c>).</summary>
/// <param name="Generation">Generation des Team-Schlüssels.</param>
/// <param name="Commitment">SHA-256-Bindung an den Team-Schlüssel (verrät ihn nicht).</param>
/// <param name="AdminSeq">Stand des <see cref="AdminLog"/>, in dem der Unterzeichner Administrator war.</param>
/// <param name="Signer">Administrator, der das Glied unterschrieben hat.</param>
/// <param name="Signature">Ed25519-Signatur des Unterzeichners.</param>
public sealed record KeyChainLink(int Generation, byte[] Commitment, int AdminSeq, string Signer, byte[] Signature);

/// <summary>
/// Schlüsselkette gegen untergeschobene Team-Schlüssel. Wer die Datenbank betreibt, kann für jeden Benutzer einen eigenen
/// Team-Schlüssel verpacken (dafür reicht dessen öffentlicher Schlüssel). Damit das auffällt, unterschreibt ein
/// Administrator jede Generation mit seinem persönlichen Schlüssel – den Team-Schlüssel zu kennen, reicht dafür nicht.
/// Rechner merken sich das zuletzt geprüfte Glied und den Stand des Administrator-Logs und akzeptieren einen neuen
/// Team-Schlüssel nur über eine lückenlose Kette, deren neue Glieder mindestens auf diesem Stand stehen: So kann sich ein
/// entfernter Administrator nicht auf die Zeit davor zurückdatieren, sobald ein Rechner die Entfernung gesehen hat.
/// </summary>
public static class KeyChain
{
    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;
    private static readonly byte[] LinkContext = "itdesk-keychain:v2"u8.ToArray();
    private const string CommitContext = "itdesk-keycommit:v1";

    /// <summary>Glied für <paramref name="team"/>, unterschrieben von einem Administrator im Stand <paramref name="roster"/>.</summary>
    public static KeyChainLink Create(int generation, Vault team, AdminRoster roster, string signerLogin, UserPrivateKey signer)
    {
        signerLogin = signerLogin.ToLowerInvariant();
        if (roster.KeyOf(signerLogin) is not { } key || signer.SigningPublicKey is null
            || !CryptographicOperations.FixedTimeEquals(key, signer.SigningPublicKey))
            throw new InvalidOperationException("Nur ein bestätigter Administrator kann den Team-Schlüssel bestätigen.");
        var commitment = Commit(team);
        return new KeyChainLink(generation, commitment, roster.Seq, signerLogin, signer.Sign(Message(generation, commitment, roster.Seq)));
    }

    /// <summary>Passt das Glied zum Team-Schlüssel?</summary>
    public static bool Matches(KeyChainLink link, Vault team) => CryptographicOperations.FixedTimeEquals(link.Commitment, Commit(team));

    /// <summary>Hash eines Glieds (wird als vertrautes Glied gemerkt).</summary>
    public static byte[] Hash(KeyChainLink link) =>
        SHA256.HashData([.. Message(link.Generation, link.Commitment, link.AdminSeq), .. AdminLog.Text(link.Signer), .. link.Signature]);

    /// <summary>
    /// Prüft die Kette vom vertrauten Glied <paramref name="trusted"/> bis zum Team-Schlüssel <paramref name="current"/> der
    /// Generation <paramref name="currentGeneration"/>. Ohne vertrautes Glied (erste Anmeldung) wird nur das aktuelle geprüft.
    /// Jedes neue Glied muss von einem Administrator im Stand <see cref="KeyChainLink.AdminSeq"/> unterschrieben sein, dieser
    /// Stand darf nicht fallen und nicht unter <paramref name="minAdminSeq"/> liegen (zuletzt gemerkter Log-Stand).
    /// Liefert das letzte Glied oder <c>null</c>.
    /// </summary>
    public static KeyChainLink? Verify(IReadOnlyCollection<KeyChainLink> links, AdminHistory admins, (int Generation, byte[] Hash)? trusted,
        int minAdminSeq, int currentGeneration, Vault current)
    {
        var byGeneration = new Dictionary<int, KeyChainLink>();
        foreach (var l in links) byGeneration[l.Generation] = l;

        KeyChainLink head;
        int from;
        if (trusted is { } t)
        {
            if (currentGeneration < t.Generation) return null;
            if (!byGeneration.TryGetValue(t.Generation, out head!) || !CryptographicOperations.FixedTimeEquals(Hash(head), t.Hash)) return null;
            from = t.Generation + 1;
            minAdminSeq = Math.Max(minAdminSeq, head.AdminSeq);
        }
        else
        {
            if (!byGeneration.TryGetValue(currentGeneration, out head!) || !Signed(head, admins, minAdminSeq)) return null;
            from = currentGeneration + 1;
        }

        var floor = minAdminSeq;
        for (var g = from; g <= currentGeneration; g++)
        {
            if (!byGeneration.TryGetValue(g, out var next) || !Signed(next, admins, floor)) return null;
            floor = next.AdminSeq;
            head = next;
        }
        return Matches(head, current) ? head : null;
    }

    private static bool Signed(KeyChainLink link, AdminHistory admins, int minAdminSeq)
    {
        if (link.AdminSeq < Math.Max(1, minAdminSeq) || link.AdminSeq > admins.Current.Seq) return false;
        if (admins.At(link.AdminSeq).KeyOf(link.Signer) is not { } key) return false;
        return PublicKey.TryImport(Ed25519, key, KeyBlobFormat.RawPublicKey, out var pub) && pub is not null
            && Ed25519.Verify(pub, Message(link.Generation, link.Commitment, link.AdminSeq), link.Signature);
    }

    private static byte[] Commit(Vault team)
    {
        var raw = team.ExportKey();
        try { return SHA256.HashData([.. Encoding.UTF8.GetBytes(CommitContext), .. raw]); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    private static byte[] Message(int generation, ReadOnlySpan<byte> commitment, int adminSeq)
    {
        Span<byte> g = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(g, generation);
        BinaryPrimitives.WriteInt32BigEndian(g[4..], adminSeq);
        return [.. LinkContext, .. g[..4], .. commitment, .. g[4..]];
    }
}
