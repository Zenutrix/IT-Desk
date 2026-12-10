using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
namespace ITDesk.Crypto;

/// <summary>Ein Glied der Schlüsselkette, wie es in der Datenbank liegt (Tabelle <c>itdesk.key_chain</c>).</summary>
/// <param name="Generation">Generation des Team-Schlüssels.</param>
/// <param name="Commitment">SHA-256-Bindung an den Team-Schlüssel (verrät ihn nicht).</param>
/// <param name="AdminSeq">Stand des <see cref="AdminLog"/>, in dem der Unterzeichner Administrator war.</param>
/// <param name="Signer">Administrator, der das Glied unterschrieben hat.</param>
/// <param name="Signature">Signatur des Unterzeichners (Format seines Schlüssels, <see cref="HybridSignature"/>).</param>
/// <param name="Flags">Mit unterschriebene Merkmale, z. B. <see cref="KeyChain.PostQuantumRequired"/> (0: Format v2 ohne Merkmale).</param>
public sealed record KeyChainLink(int Generation, byte[] Commitment, int AdminSeq, string Signer, byte[] Signature, int Flags = 0)
{
    /// <summary>Ab dieser Generation ist der Team-Schlüssel nur noch hybrid verpackt.</summary>
    public bool PostQuantum => (Flags & KeyChain.PostQuantumRequired) != 0;
}

/// <summary>
/// Schlüsselkette gegen untergeschobene Team-Schlüssel. Wer die Datenbank betreibt, kann für jeden Benutzer einen eigenen
/// Team-Schlüssel verpacken (dafür reicht dessen öffentlicher Schlüssel). Damit das auffällt, unterschreibt ein
/// Administrator jede Generation mit seinem persönlichen Schlüssel – den Team-Schlüssel zu kennen, reicht dafür nicht.
/// Rechner merken sich das zuletzt geprüfte Glied und den Stand des Administrator-Logs und akzeptieren einen neuen
/// Team-Schlüssel nur über eine lückenlose Kette, deren neue Glieder mindestens auf diesem Stand stehen: So kann sich ein
/// entfernter Administrator nicht auf die Zeit davor zurückdatieren, sobald ein Rechner die Entfernung gesehen hat.
/// <para>
/// Downgrade-Schutz: Hat ein Glied das Merkmal <see cref="PostQuantumRequired"/>, müssen alle folgenden es auch haben. Das
/// Merkmal ist mit unterschrieben (Format v3); wer es entfernt, macht die Signatur ungültig.
/// </para>
/// </summary>
public static class KeyChain
{
    /// <summary>Merkmal: Diese und alle folgenden Generationen sind für alle Benutzer nur hybrid (X25519 + ML-KEM-768) verpackt.</summary>
    public const int PostQuantumRequired = 1;

    private static readonly byte[] LinkContext = "itdesk-keychain:v2"u8.ToArray();
    private static readonly byte[] LinkContextV3 = "itdesk-keychain:v3"u8.ToArray();
    private const string CommitContext = "itdesk-keycommit:v1";

    /// <summary>Glied für <paramref name="team"/>, unterschrieben von einem Administrator im Stand <paramref name="roster"/>.</summary>
    public static KeyChainLink Create(int generation, Vault team, AdminRoster roster, string signerLogin, UserPrivateKey signer, int flags = 0)
    {
        signerLogin = signerLogin.ToLowerInvariant();
        if (roster.KeyOf(signerLogin) is not { } key || signer.SigningPublicKey is null
            || !CryptographicOperations.FixedTimeEquals(key, signer.SigningPublicKey))
            throw new InvalidOperationException("Nur ein bestätigter Administrator kann den Team-Schlüssel bestätigen.");
        var commitment = Commit(team);
        return new KeyChainLink(generation, commitment, roster.Seq, signerLogin, signer.Sign(Message(generation, commitment, roster.Seq, flags)), flags);
    }

    /// <summary>Passt das Glied zum Team-Schlüssel?</summary>
    public static bool Matches(KeyChainLink link, Vault team) => CryptographicOperations.FixedTimeEquals(link.Commitment, Commit(team));

    /// <summary>Hash eines Glieds (wird als vertrautes Glied gemerkt).</summary>
    public static byte[] Hash(KeyChainLink link) =>
        SHA256.HashData([.. Message(link.Generation, link.Commitment, link.AdminSeq, link.Flags), .. AdminLog.Text(link.Signer), .. link.Signature]);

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
            if (head.PostQuantum && !next.PostQuantum) return null; // kein Zurück auf klassisch verpackte Schlüssel
            floor = next.AdminSeq;
            head = next;
        }
        return Matches(head, current) ? head : null;
    }

    private static bool Signed(KeyChainLink link, AdminHistory admins, int minAdminSeq)
    {
        if (link.AdminSeq < Math.Max(1, minAdminSeq) || link.AdminSeq > admins.Current.Seq) return false;
        if (admins.At(link.AdminSeq).KeyOf(link.Signer) is not { } key) return false;
        return HybridSignature.Verify(key, Message(link.Generation, link.Commitment, link.AdminSeq, link.Flags), link.Signature);
    }

    private static byte[] Commit(Vault team)
    {
        var raw = team.ExportKey();
        try { return SHA256.HashData([.. Encoding.UTF8.GetBytes(CommitContext), .. raw]); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    private static byte[] Message(int generation, ReadOnlySpan<byte> commitment, int adminSeq, int flags)
    {
        Span<byte> g = stackalloc byte[12];
        BinaryPrimitives.WriteInt32BigEndian(g, generation);
        BinaryPrimitives.WriteInt32BigEndian(g[4..], adminSeq);
        BinaryPrimitives.WriteInt32BigEndian(g[8..], flags);
        // Ohne Merkmale bleibt das bisherige Format (bestehende Glieder bleiben gültig).
        return flags == 0 ? [.. LinkContext, .. g[..4], .. commitment, .. g[4..8]] : [.. LinkContextV3, .. g[..4], .. commitment, .. g[4..]];
    }
}
