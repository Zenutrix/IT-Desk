using System.Text;
using ITDesk.Protocols.Console;
using static ITDesk.Protocols.Console.TelnetProtocol;

namespace ITDesk.Core.Tests;

public sealed class ConsoleProtocolTests
{
    private static (byte[] Data, byte[] Reply) Feed(TelnetProtocol p, params byte[] input)
    {
        var data = new List<byte>();
        var reply = new List<byte>();
        p.Receive(input, data, reply);
        return ([.. data], [.. reply]);
    }

    [Fact]
    public void Plain_data_passes_through_and_cr_nul_becomes_cr()
    {
        var p = new TelnetProtocol();
        var (data, reply) = Feed(p, [.. "ab\r\0c\r\n"u8]);
        Assert.Equal("ab\rc\r\n", Encoding.ASCII.GetString(data));
        Assert.Empty(reply);
    }

    [Fact]
    public void Escaped_iac_is_data_and_commands_are_removed()
    {
        var p = new TelnetProtocol();
        var (data, _) = Feed(p, (byte)'x', Iac, Iac, (byte)'y', Iac, Nop, Iac, Ga, (byte)'z');
        Assert.Equal(new byte[] { (byte)'x', 255, (byte)'y', (byte)'z' }, data);
    }

    [Fact]
    public void Commands_split_across_chunks_are_handled()
    {
        var p = new TelnetProtocol();
        Assert.Equal("a"u8.ToArray(), Feed(p, (byte)'a', Iac).Data);
        var (data, reply) = Feed(p, Will, 99, (byte)'b');
        Assert.Equal("b"u8.ToArray(), data);
        Assert.Equal(new byte[] { Iac, Dont, 99 }, reply);
    }

    [Fact]
    public void Unsupported_options_are_refused_once()
    {
        var p = new TelnetProtocol();
        Assert.Equal(new byte[] { Iac, Wont, 0 }, Feed(p, Iac, Do, 0).Reply); // BINARY
        Assert.Equal(new byte[] { Iac, Dont, 39 }, Feed(p, Iac, Will, 39).Reply);
    }

    [Fact]
    public void Acknowledgement_of_own_requests_is_not_answered()
    {
        var p = new TelnetProtocol();
        var start = p.Start();
        Assert.Contains(OptNaws, start);
        Assert.Empty(Feed(p, Iac, Will, OptEcho).Reply);
        Assert.Empty(Feed(p, Iac, Will, OptSga).Reply);
        Assert.Empty(Feed(p, Iac, Do, OptTtype).Reply);
        Assert.True(p.RemoteEcho);
        // Erneutes WILL ECHO (keine Zustandsänderung) → keine Antwort
        Assert.Empty(Feed(p, Iac, Will, OptEcho).Reply);
        // WONT ECHO → bestätigen
        Assert.Equal(new byte[] { Iac, Dont, OptEcho }, Feed(p, Iac, Wont, OptEcho).Reply);
        Assert.False(p.RemoteEcho);
    }

    [Fact]
    public void Naws_sends_window_size_with_escaped_255()
    {
        var p = new TelnetProtocol();
        p.Start();
        p.Resize(255, 40);
        var reply = Feed(p, Iac, Do, OptNaws).Reply;
        Assert.Equal(new byte[] { Iac, Sb, OptNaws, 0, 255, 255, 0, 40, Iac, Se }, reply);
        Assert.Equal(new byte[] { Iac, Sb, OptNaws, 0, 120, 0, 50, Iac, Se }, p.Resize(120, 50));
    }

    [Fact]
    public void Naws_is_silent_when_refused()
    {
        var p = new TelnetProtocol();
        p.Start();
        Feed(p, Iac, Dont, OptNaws);
        Assert.Empty(p.Resize(100, 30));
    }

    [Fact]
    public void Terminal_type_is_reported()
    {
        var p = new TelnetProtocol();
        p.Start();
        var reply = Feed(p, Iac, Sb, OptTtype, 1, Iac, Se).Reply;
        Assert.Equal([Iac, Sb, OptTtype, 0, .. "XTERM-256COLOR"u8, Iac, Se], reply);
    }

    [Fact]
    public void Input_encoding_doubles_iac_and_sends_crlf()
    {
        var p = new TelnetProtocol();
        Assert.Equal(new byte[] { (byte)'a', Iac, Iac, (byte)'\r', (byte)'\n' }, p.Encode([(byte)'a', 255, (byte)'\r']));
        // Folgendes LF (z. B. beim Einfügen von „\r\n“) wird nicht verdoppelt – auch über Aufrufgrenzen.
        Assert.Equal("x"u8.ToArray(), p.Encode("\nx"u8));
        Assert.Equal("a\r\nb"u8.ToArray(), p.Encode("a\r\nb"u8));
    }

    [Fact]
    public void Login_automator_answers_user_then_password_once()
    {
        var l = new LoginAutomator("admin", "geheim");
        Assert.Null(l.Observe("Welcome to Switch\r\n"u8));
        Assert.Equal("admin", l.Observe("\x1b[1mUsername:\x1b[0m "u8));
        Assert.Null(l.Observe("admin\r\n"u8));
        Assert.Equal("geheim", l.Observe("Password: "u8));
        Assert.True(l.IsDone);
        Assert.Null(l.Observe("\r\nPassword: "u8));
    }

    [Fact]
    public void Login_automator_without_password_only_sends_user()
    {
        var l = new LoginAutomator("admin", null);
        Assert.Equal("admin", l.Observe("router login: "u8));
        Assert.True(l.IsDone);
        Assert.Null(l.Observe("Password: "u8));
    }

    [Theory]
    [InlineData("\r", "a\rb", "a\rb")]
    [InlineData("\r\n", "a\rb", "a\r\nb")]
    [InlineData("\r\n", "a\r\nb", "a\r\nb")]
    [InlineData("\n", "a\rb", "a\nb")]
    public void Serial_newline_translation(string newline, string input, string expected)
    {
        var last = false;
        Assert.Equal(expected, Encoding.ASCII.GetString(SerialConnection.TranslateNewlines(Encoding.ASCII.GetBytes(input), newline, ref last)));
    }

    [Theory]
    [InlineData(new[] { "kubectl", "exec", "-it", "web-1", "--", "/bin/sh" }, "kubectl exec -it web-1 -- /bin/sh")]
    [InlineData(new[] { "C:\\Program Files\\x.exe", "a b" }, "\"C:\\Program Files\\x.exe\" \"a b\"")]
    [InlineData(new[] { "x", "" }, "x \"\"")]
    [InlineData(new[] { "x", "say \"hi\"" }, "x \"say \\\"hi\\\"\"")]
    [InlineData(new[] { "x", "c:\\dir\\ x\\" }, "x \"c:\\dir\\ x\\\\\"")]
    public void Windows_command_line_quoting(string[] args, string expected) =>
        Assert.Equal(expected, WindowsCommandLine.Build(args[0], args[1..]));
}
