using ITDesk.Core;
using Xunit;

namespace ITDesk.Core.Tests;

public class CommandSnippetTests
{
    [Fact]
    public void Single_Line_With_Enter_Ends_With_CarriageReturn()
    {
        var s = new CommandSnippet { Name = "Speicher", Text = "df -h", AppendEnter = true };
        Assert.Equal("df -h\r", s.ToTerminalInput());
    }

    [Fact]
    public void Without_Enter_Text_Is_Sent_As_Is()
    {
        var s = new CommandSnippet { Text = "sudo systemctl restart ", AppendEnter = false };
        Assert.Equal("sudo systemctl restart ", s.ToTerminalInput());
    }

    [Fact]
    public void Windows_And_Unix_Line_Endings_Become_One_Enter_Each()
    {
        var s = new CommandSnippet { Text = "cd /var/log\r\nls -la\ntail -n 20 syslog", AppendEnter = true };
        Assert.Equal("cd /var/log\rls -la\rtail -n 20 syslog\r", s.ToTerminalInput());
    }

    [Fact]
    public void Trailing_Line_Break_Is_Not_Sent_Twice()
    {
        var s = new CommandSnippet { Text = "uptime\r\n", AppendEnter = true };
        Assert.Equal("uptime\r", s.ToTerminalInput());
        Assert.Equal("uptime", new CommandSnippet { Text = "uptime\n", AppendEnter = false }.ToTerminalInput());
    }

    [Fact]
    public void Empty_Text_Sends_Nothing()
    {
        Assert.Equal("", new CommandSnippet { Text = "", AppendEnter = true }.ToTerminalInput());
        Assert.Equal("", new CommandSnippet { Text = "\r\n", AppendEnter = true }.ToTerminalInput());
    }

    [Fact]
    public void Clone_Is_Independent()
    {
        var s = new CommandSnippet { Name = "A", Text = "x" };
        var c = s.Clone();
        c.Name = "B";
        Assert.Equal("A", s.Name);
        Assert.Equal(s.Id, c.Id);
    }
}
