using System.Buffers.Binary;
using System.Text;
using ITDesk.Protocols.Ssh;

namespace ITDesk.Core.Tests;

/// <summary>Agent-Protokoll (draft-miller-ssh-agent) gegen einen nachgebauten Agent im Speicher.</summary>
public class SshAgentTests : IDisposable
{
    private static readonly byte[] Ed25519Blob = Blob("ssh-ed25519", new byte[32]);
    private static readonly byte[] RsaBlob = Blob("ssh-rsa", [1, 0, 1], new byte[64]);

    public void Dispose()
    {
        SshAgent.ConnectOverride = null;
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Parses_identities_answer()
    {
        var reply = IdentitiesAnswer((Ed25519Blob, "admin@notebook"), (RsaBlob, "alt-rsa"));
        var ids = SshAgent.ParseIdentities(reply);

        Assert.Equal(2, ids.Count);
        Assert.Equal("ssh-ed25519", ids[0].KeyType);
        Assert.Equal("admin@notebook", ids[0].Comment);
        Assert.Equal(Ed25519Blob, ids[0].PublicKey);
        Assert.Equal("ssh-rsa", ids[1].KeyType);
    }

    [Fact]
    public void Failure_or_truncated_answers_are_handled()
    {
        Assert.Empty(SshAgent.ParseIdentities([5])); // SSH_AGENT_FAILURE
        Assert.Empty(SshAgent.ParseIdentities([]));
        var truncated = IdentitiesAnswer((Ed25519Blob, "x"))[..10];
        Assert.Throws<InvalidDataException>(() => SshAgent.ParseIdentities(truncated));
        Assert.Throws<InvalidOperationException>(() => SshAgent.ParseSignResponse([5]));
    }

    [Fact]
    public void Sign_request_has_wire_format()
    {
        var req = SshAgent.BuildSignRequest(Ed25519Blob, [9, 8, 7], 4);
        Assert.Equal(13, req[0]); // SSH_AGENTC_SIGN_REQUEST
        var pos = 1;
        Assert.Equal(Ed25519Blob, ReadString(req, ref pos));
        Assert.Equal(new byte[] { 9, 8, 7 }, ReadString(req, ref pos));
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32BigEndian(req.AsSpan(pos)));
        Assert.Equal(req.Length, pos + 4);
    }

    [Fact]
    public void Lists_keys_and_signs_through_agent()
    {
        var agent = new FakeAgent((Ed25519Blob, "admin@notebook"), (RsaBlob, "alt"));
        SshAgent.ConnectOverride = () => agent.NewConnection();

        Assert.NotNull(SshAgent.Describe());
        Assert.Equal(2, SshAgent.ListIdentities().Count);

        var source = SshAgent.CreateKeySource();
        Assert.NotNull(source);
        // RSA wird mit SHA-512, SHA-256 und klassisch angeboten, Ed25519 einmal.
        Assert.Equal(["ssh-ed25519", "rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"], source.HostKeyAlgorithms.Select(a => a.Name).ToArray());

        var rsa256 = source.HostKeyAlgorithms.Single(a => a.Name == "rsa-sha2-256");
        var signature = rsa256.Sign([1, 2, 3]);
        Assert.Equal(2u, agent.LastFlags); // SSH_AGENT_RSA_SHA2_256
        Assert.Equal(RsaBlob, agent.LastKey);
        Assert.Equal(new byte[] { 1, 2, 3 }, agent.LastData);
        var pos = 0;
        Assert.Equal("rsa-sha2-256", Encoding.ASCII.GetString(ReadString(signature, ref pos)));
    }

    [Fact]
    public void No_agent_means_no_key_source()
    {
        SshAgent.ConnectOverride = () => null;
        Assert.Null(SshAgent.Describe());
        Assert.Empty(SshAgent.ListIdentities());
        Assert.Null(SshAgent.CreateKeySource());
    }

    [Fact]
    public void Rejects_oversized_replies()
    {
        var huge = new MemoryStream();
        var len = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, 10 * 1024 * 1024);
        huge.Write(len);
        var duplex = new ScriptedStream(huge.ToArray());
        Assert.Throws<InvalidDataException>(() => SshAgent.RequestFor(duplex, [11]));
    }

    [Theory]
    [InlineData(@"\\.\pipe\openssh-ssh-agent", "openssh-ssh-agent")]
    [InlineData("//./pipe/1password-agent", "1password-agent")]
    [InlineData("/tmp/ssh-XXXX/agent.123", null)]
    [InlineData(@"\\.\pipe\", null)]
    [InlineData(@"\\.\pipe\a\b", null)]
    [InlineData("", null)]
    public void Reads_pipe_from_ssh_auth_sock(string value, string? expected) =>
        Assert.Equal(expected, SshAgent.PipeFromEnvironment(value));

    // ---- Hilfen ----

    private static byte[] Blob(string type, params byte[][] parts)
    {
        var ms = new MemoryStream();
        WriteString(ms, Encoding.ASCII.GetBytes(type));
        foreach (var p in parts) WriteString(ms, p);
        return ms.ToArray();
    }

    private static byte[] IdentitiesAnswer(params (byte[] Blob, string Comment)[] keys)
    {
        var ms = new MemoryStream();
        ms.WriteByte(12);
        WriteUInt(ms, (uint)keys.Length);
        foreach (var (blob, comment) in keys)
        {
            WriteString(ms, blob);
            WriteString(ms, Encoding.UTF8.GetBytes(comment));
        }
        return ms.ToArray();
    }

    private static void WriteUInt(Stream s, uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteString(Stream s, byte[] v)
    {
        WriteUInt(s, (uint)v.Length);
        s.Write(v);
    }

    private static byte[] ReadString(byte[] data, ref int pos)
    {
        var n = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
        var v = data.AsSpan(pos + 4, n).ToArray();
        pos += 4 + n;
        return v;
    }

    /// <summary>Agent im Speicher: beantwortet REQUEST_IDENTITIES und SIGN_REQUEST.</summary>
    private sealed class FakeAgent(params (byte[] Blob, string Comment)[] keys)
    {

        public byte[]? LastKey { get; private set; }
        public byte[]? LastData { get; private set; }
        public uint LastFlags { get; private set; }

        public Stream NewConnection() => new AgentStream(this);

        private byte[] Handle(byte[] msg)
        {
            if (msg[0] == 11) return IdentitiesAnswer(keys);
            if (msg[0] == 13)
            {
                var pos = 1;
                LastKey = ReadString(msg, ref pos);
                LastData = ReadString(msg, ref pos);
                LastFlags = BinaryPrimitives.ReadUInt32BigEndian(msg.AsSpan(pos));
                var sig = new MemoryStream();
                WriteString(sig, Encoding.ASCII.GetBytes(LastFlags == 2 ? "rsa-sha2-256" : "ssh-ed25519"));
                WriteString(sig, new byte[64]);
                var reply = new MemoryStream();
                reply.WriteByte(14);
                WriteString(reply, sig.ToArray());
                return reply.ToArray();
            }
            return [5];
        }

        private sealed class AgentStream(FakeAgent agent) : Stream
        {
            private readonly MemoryStream _in = new();
            private MemoryStream _out = new();

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                _in.Write(buffer);
                var data = _in.ToArray();
                if (data.Length < 4) return;
                var n = BinaryPrimitives.ReadUInt32BigEndian(data);
                if (data.Length < 4 + n) return;
                var reply = agent.Handle(data[4..(4 + (int)n)]);
                _in.SetLength(0);
                var o = new MemoryStream();
                WriteUInt(o, (uint)reply.Length);
                o.Write(reply);
                o.Position = 0;
                _out = o;
            }

            public override int Read(byte[] buffer, int offset, int count) => _out.Read(buffer, offset, count);
            public override int Read(Span<byte> buffer) => _out.Read(buffer);
            public override void Flush() { }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }

    /// <summary>Liefert beim Lesen feste Bytes, verwirft Geschriebenes.</summary>
    private sealed class ScriptedStream(byte[] reply) : Stream
    {
        private readonly MemoryStream _out = new(reply);
        public override int Read(byte[] buffer, int offset, int count) => _out.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) { }
        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
