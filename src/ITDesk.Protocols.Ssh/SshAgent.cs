using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Security;

namespace ITDesk.Protocols.Ssh;

/// <summary>
/// Client für den SSH-Agent: Windows-OpenSSH-Agent bzw. Pageant (Named Pipe), unter macOS/Linux über SSH_AUTH_SOCK.
/// Die privaten Schlüssel verlassen den Agent nie – er signiert nur.
/// </summary>
public static partial class SshAgent
{
    private const byte RequestIdentities = 11;
    private const byte IdentitiesAnswer = 12;
    private const byte SignRequest = 13;
    private const byte SignResponse = 14;
    private const uint FlagRsaSha256 = 2;
    private const uint FlagRsaSha512 = 4;
    private const int MaxMessage = 256 * 1024;

    public sealed record Identity(byte[] PublicKey, string Comment, string KeyType);

    /// <summary>Ist ein Agent erreichbar? (Kurzbeschreibung für die Oberfläche)</summary>
    public static string? Describe()
    {
        try
        {
            using var s = Connect();
            return s is null ? null : OperatingSystem.IsWindows() || ConnectOverride is not null ? (_lastSource ?? "SSH-Agent") : "SSH_AUTH_SOCK";
        }
        catch (Exception) { return null; }
    }

    private static string? _lastSource;

    /// <summary>Schlüssel im Agent; leer, wenn keiner läuft.</summary>
    public static IReadOnlyList<Identity> ListIdentities()
    {
        try
        {
            using var stream = Connect();
            if (stream is null) return [];
            return ParseIdentities(Request(stream, [RequestIdentities]));
        }
        catch (Exception) { return []; }
    }

    /// <summary>Antwort auf SSH_AGENTC_REQUEST_IDENTITIES lesen (draft-miller-ssh-agent, Abschnitt 4.4).</summary>
    internal static IReadOnlyList<Identity> ParseIdentities(byte[] reply)
    {
        if (reply.Length == 0 || reply[0] != IdentitiesAnswer) return [];
        var r = new Reader(reply.AsSpan(1).ToArray());
        var n = r.UInt32();
        var list = new List<Identity>();
        for (var i = 0; i < n && i < 100; i++)
        {
            var blob = r.Bytes();
            var comment = Encoding.UTF8.GetString(r.Bytes());
            list.Add(new Identity(blob, comment, KeyTypeOf(blob)));
        }
        return list;
    }

    /// <summary>SSH_AGENTC_SIGN_REQUEST zusammensetzen.</summary>
    internal static byte[] BuildSignRequest(byte[] publicKey, byte[] data, uint flags)
    {
        var w = new Writer();
        w.Byte(SignRequest);
        w.Bytes(publicKey);
        w.Bytes(data);
        w.UInt32(flags);
        return w.ToArray();
    }

    /// <summary>SSH_AGENT_SIGN_RESPONSE lesen: liefert „string format + string blob“ – genau das erwartet SSH.NET.</summary>
    internal static byte[] ParseSignResponse(byte[] reply)
    {
        if (reply.Length == 0 || reply[0] != SignResponse) throw new InvalidOperationException("Der SSH-Agent hat das Signieren abgelehnt.");
        return new Reader(reply.AsSpan(1).ToArray()).Bytes();
    }

    /// <summary>Agent-Schlüssel als Quelle für die Public-Key-Anmeldung von SSH.NET.</summary>
    public static IPrivateKeySource? CreateKeySource()
    {
        var ids = ListIdentities();
        if (ids.Count == 0) return null;
        var algorithms = new List<HostAlgorithm>();
        foreach (var id in ids)
        {
            if (id.KeyType == "ssh-rsa")
            {
                algorithms.Add(new AgentAlgorithm("rsa-sha2-512", id.PublicKey, FlagRsaSha512));
                algorithms.Add(new AgentAlgorithm("rsa-sha2-256", id.PublicKey, FlagRsaSha256));
            }
            algorithms.Add(new AgentAlgorithm(id.KeyType, id.PublicKey, 0));
        }
        return new AgentKeySource(algorithms);
    }

    private sealed class AgentKeySource(IReadOnlyCollection<HostAlgorithm> algorithms) : IPrivateKeySource
    {
        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; } = algorithms;
    }

    /// <summary>Signiert über den Agent (wird von SSH.NET während der Anmeldung aufgerufen).</summary>
    private sealed class AgentAlgorithm(string name, byte[] publicKey, uint flags) : HostAlgorithm(name)
    {
        public override byte[] Data => publicKey;

        public override byte[] Sign(byte[] data)
        {
            using var stream = Connect() ?? throw new InvalidOperationException("SSH-Agent nicht erreichbar.");
            return ParseSignResponse(Request(stream, BuildSignRequest(publicKey, data, flags)));
        }

        public override bool VerifySignature(byte[] data, byte[] signature) => false;
    }

    // ---- Transport ----

    /// <summary>Nur für Tests: eigener Transport statt Named Pipe bzw. Socket.</summary>
    internal static Func<Stream?>? ConnectOverride { get; set; }

    private static Stream? Connect()
    {
        if (ConnectOverride is { } over) return over();
        if (OperatingSystem.IsWindows())
        {
            foreach (var (pipe, label) in WindowsPipes())
            {
                try
                {
                    var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
                    client.Connect(300);
                    _lastSource = label;
                    return client;
                }
                catch (Exception) { /* nächste Quelle */ }
            }
            return null;
        }

        var sock = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        if (string.IsNullOrEmpty(sock) || !File.Exists(sock)) return null;
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(sock));
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static IEnumerable<(string Pipe, string Label)> WindowsPipes()
    {
        // Eigener Agent über SSH_AUTH_SOCK (z. B. „\\.\pipe\1password-agent“) hat Vorrang.
        if (PipeFromEnvironment(Environment.GetEnvironmentVariable("SSH_AUTH_SOCK")) is { } custom) yield return (custom, "SSH_AUTH_SOCK");
        if (PageantPipeName() is { } pageant) yield return (pageant, "Pageant");
        yield return ("openssh-ssh-agent", "OpenSSH-Agent");
    }

    /// <summary>Pipe-Name aus „\\.\pipe\name“ bzw. „//./pipe/name“; null, wenn es keine Named Pipe ist.</summary>
    internal static string? PipeFromEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim().Replace('/', '\\');
        const string prefix = @"\\.\pipe\";
        if (!v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var name = v[prefix.Length..];
        return name.Length is > 0 and < 256 && !name.Contains('\\') ? name : null;
    }

    /// <summary>Eine Anfrage an den Agent (Längenpräfix + Nachricht) – für Tests sichtbar.</summary>
    internal static byte[] RequestFor(Stream stream, byte[] message) => Request(stream, message);

    private static byte[] Request(Stream stream, byte[] message)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)message.Length);
        stream.Write(len);
        stream.Write(message);
        stream.Flush();

        ReadExactly(stream, len);
        var n = BinaryPrimitives.ReadUInt32BigEndian(len);
        if (n > MaxMessage) throw new InvalidDataException("Antwort des SSH-Agents zu groß.");
        var reply = new byte[n];
        ReadExactly(stream, reply);
        return reply;
    }

    private static void ReadExactly(Stream s, Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = s.Read(buffer[read..]);
            if (n <= 0) throw new EndOfStreamException("SSH-Agent hat die Verbindung geschlossen.");
            read += n;
        }
    }

    internal static string KeyTypeOf(byte[] blob)
    {
        try { return Encoding.ASCII.GetString(new Reader(blob).Bytes()); }
        catch (Exception) { return "unbekannt"; }
    }

    // ---- Pageant: Pipe-Name wie in PuTTY (windows/agent-client.c: agent_named_pipe_name) ----

    private static string? PageantPipeName()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            const int block = 16; // CRYPTPROTECTMEMORY_BLOCK_SIZE
            var name = "Pageant"u8;
            var len = (name.Length + 1 + block - 1) / block * block;
            var buf = new byte[len];
            name.CopyTo(buf);
            if (!ProtectCrossProcess(buf)) return null;

            var h = new byte[4 + len];
            BinaryPrimitives.WriteUInt32BigEndian(h, (uint)len);
            buf.CopyTo(h, 4);
            var digest = SHA256.HashData(h);
            return $"pageant.{Environment.UserName}.{Convert.ToHexStringLower(digest)}";
        }
        catch (Exception) { return null; }
    }

    private static bool ProtectCrossProcess(byte[] data) =>
        CryptProtectMemory(data, (uint)data.Length, 1 /* CRYPTPROTECTMEMORY_CROSS_PROCESS */);

    // Klassisches DllImport (ohne unsicheren Code); int statt bool vermeidet Marshalling.
    [DllImport("crypt32.dll", EntryPoint = "CryptProtectMemory", SetLastError = true)]
    private static extern int CryptProtectMemoryNative([In, Out] byte[] pData, uint cbData, uint dwFlags);

    private static bool CryptProtectMemory(byte[] data, uint length, uint flags) => CryptProtectMemoryNative(data, length, flags) != 0;

    // ---- SSH-Wire-Format ----

    internal sealed class Reader(byte[] data)
    {
        private int _pos;

        public uint UInt32()
        {
            if (_pos + 4 > data.Length) throw new InvalidDataException("Unerwartetes Ende.");
            var v = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(_pos));
            _pos += 4;
            return v;
        }

        public byte[] Bytes()
        {
            var n = (int)UInt32();
            if (n < 0 || _pos + n > data.Length) throw new InvalidDataException("Unerwartetes Ende.");
            var v = data.AsSpan(_pos, n).ToArray();
            _pos += n;
            return v;
        }
    }

    internal sealed class Writer
    {
        private readonly MemoryStream _ms = new();
        public void Byte(byte b) => _ms.WriteByte(b);
        public void UInt32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); _ms.Write(b); }
        public void Bytes(ReadOnlySpan<byte> v) { UInt32((uint)v.Length); _ms.Write(v); }
        public void String(string s) => Bytes(Encoding.UTF8.GetBytes(s));
        public byte[] ToArray() => _ms.ToArray();
    }
}
