using ITDesk.Core;
using ITDesk.Protocols.Ftp;
using ITDesk.Protocols.Ssh;

namespace ITDesk.Core.Tests;

public class FtpParserTests
{
    [Fact]
    public void Pasv_wird_gelesen()
    {
        var ep = FtpSession.ParsePasv("Entering Passive Mode (192,168,1,20,195,80).");
        Assert.NotNull(ep);
        Assert.Equal("192.168.1.20", ep!.Address.ToString());
        Assert.Equal(195 * 256 + 80, ep.Port);
        Assert.Null(FtpSession.ParsePasv("Entering Passive Mode (1,2,3)"));
        Assert.Null(FtpSession.ParsePasv("Entering Passive Mode (1,2,3,4,300,1)"));
    }

    [Fact]
    public void Epsv_wird_gelesen()
    {
        Assert.Equal(6446, FtpSession.ParseEpsv("Entering Extended Passive Mode (|||6446|)"));
        Assert.Equal(2121, FtpSession.ParseEpsv("Entering Extended Passive Mode (!!!2121!)"));
        Assert.Null(FtpSession.ParseEpsv("Entering Extended Passive Mode (|||0|)"));
        Assert.Null(FtpSession.ParseEpsv("kaputt"));
    }

    [Fact]
    public void Pwd_mit_Anfuehrungszeichen()
    {
        Assert.Equal("/home/demo", FtpSession.ParsePwd("\"/home/demo\" is the current directory"));
        Assert.Equal("/a\"b", FtpSession.ParsePwd("\"/a\"\"b\" ok"));
        Assert.Null(FtpSession.ParsePwd("kein Pfad"));
    }

    [Fact]
    public void Mlsd_Eintraege()
    {
        const string text = "type=cdir;modify=20240101000000; .\r\n" +
                            "type=pdir;modify=20240101000000; ..\r\n" +
                            "type=dir;modify=20240102030405;UNIX.mode=0755; backup\r\n" +
                            "type=file;size=1234;modify=20240102030405.123;UNIX.mode=0644; config file.txt\r\n" +
                            "type=OS.unix=slink:/etc;modify=20240102030405; link\r\n";
        var files = FtpSession.ParseMlsd(text, "/srv");
        Assert.Equal(3, files.Count);
        var dir = files.Single(f => f.Name == "backup");
        Assert.True(dir.IsDirectory);
        Assert.Equal("/srv/backup", dir.FullPath);
        Assert.Equal("drwxr-xr-x", dir.Permissions);
        var file = files.Single(f => f.Name == "config file.txt");
        Assert.False(file.IsDirectory);
        Assert.Equal(1234, file.Size);
        Assert.Equal(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc), file.Modified);
        Assert.True(files.Single(f => f.Name == "link").IsSymlink);
    }
}

public class ShellListingTests
{
    [Fact]
    public void Ls_mit_Unixzeit()
    {
        const string output = "total 12\n" +
                              "drwxr-xr-x 2 0 0 4096 1704164645 .\n" +
                              "drwxr-xr-x 3 0 0 4096 1704164645 ..\n" +
                              "-rw-r--r-- 1 1000 1000 42 1704164645 notes with space.txt\n" +
                              "lrwxrwxrwx 1 0 0 7 1704164645 cur -> current/\n" +
                              "drwx------ 2 1000 1000 4096 1704164645 private\n";
        var files = ShellFileSession.ParseLs(output, "/home/demo", epochTimes: true);
        Assert.Equal(3, files.Count);
        var txt = files.Single(f => f.Name == "notes with space.txt");
        Assert.Equal(42, txt.Size);
        Assert.Equal("/home/demo/notes with space.txt", txt.FullPath);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1704164645).UtcDateTime, txt.Modified);
        var link = files.Single(f => f.Name == "cur");
        Assert.True(link.IsSymlink);
        Assert.True(link.IsDirectory);
        Assert.True(files.Single(f => f.Name == "private").IsDirectory);
    }

    [Fact]
    public void Ls_klassisches_Datum()
    {
        const string output = "-rw-r--r--    1 0        0              10 Jan  5  2021 alt.log\n" +
                              "drwxr-xr-x    2 0        0            4096 Mar  1 12:30 neu\n";
        var files = ShellFileSession.ParseLs(output, "/", epochTimes: false);
        Assert.Equal(2, files.Count);
        Assert.Equal(new DateTime(2021, 1, 5, 0, 0, 0, DateTimeKind.Utc), files[0].Modified);
        Assert.Equal("/alt.log", files[0].FullPath);
        Assert.Equal(3, files[1].Modified.Month);
        Assert.Equal(12, files[1].Modified.Hour);
    }

    [Fact]
    public void Shell_Quoting()
    {
        Assert.Equal("'a b'", ShellFileSession.Quote("a b"));
        Assert.Equal("'it'\\''s'", ShellFileSession.Quote("it's"));
    }

    [Fact]
    public void Fehlendes_Sftp_wird_erkannt()
    {
        Assert.True(ShellFileSession.IsMissingSftp(new SshConnectException(SshErrorKind.Other, "Subsystem 'sftp' could not be executed.")));
        Assert.False(ShellFileSession.IsMissingSftp(new SshConnectException(SshErrorKind.Authentication, "Anmeldung fehlgeschlagen")));
    }
}

public class MarkdownTests
{
    [Fact]
    public void Bloecke()
    {
        var blocks = Markdown.Parse("# Titel\n\nText eins\nweiter\n\n- [ ] offen\n- [x] fertig\n1. erstens\n\n> Zitat\n\n```\ncode\n```\n---\n| A | B |\n|---|---|\n| 1 | 2 |\n");
        Assert.IsType<MdHeading>(blocks[0]);
        Assert.Equal(1, ((MdHeading)blocks[0]).Level);
        var para = Assert.IsType<MdParagraph>(blocks[1]);
        Assert.Equal("Text eins weiter", para.Inlines.Single().Text);
        var open = Assert.IsType<MdListItem>(blocks[2]);
        Assert.False(open.Checked);
        Assert.True(((MdListItem)blocks[3]).Checked);
        Assert.Equal("1", ((MdListItem)blocks[4]).Number);
        Assert.IsType<MdQuote>(blocks[5]);
        Assert.Equal("code", Assert.IsType<MdCode>(blocks[6]).Text);
        Assert.IsType<MdRule>(blocks[7]);
        var table = Assert.IsType<MdTable>(blocks[8]);
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal("2", table.Rows[1][1].Single().Text);
    }

    [Fact]
    public void Hervorhebungen_und_Links()
    {
        var inl = Markdown.ParseInline("a **fett** *kursiv* `x*y` ~~weg~~ [Link](https://example.com) \\*kein\\*");
        Assert.Contains(inl, i => i.Text == "fett" && i.Style == MdStyle.Bold);
        Assert.Contains(inl, i => i.Text == "kursiv" && i.Style == MdStyle.Italic);
        Assert.Contains(inl, i => i.Text == "x*y" && i.Style == MdStyle.Code);
        Assert.Contains(inl, i => i.Text == "weg" && i.Style == MdStyle.Strike);
        Assert.Contains(inl, i => i.Text == "Link" && i.Style == MdStyle.Link && i.Url == "https://example.com");
        Assert.EndsWith("*kein*", inl[^1].Text);
    }

    [Fact]
    public void Nur_sichere_Links()
    {
        Assert.True(Markdown.IsSafeLink("https://example.com"));
        Assert.True(Markdown.IsSafeLink("mailto:demo@example.com"));
        Assert.False(Markdown.IsSafeLink("javascript:alert(1)"));
        Assert.False(Markdown.IsSafeLink("file:///C:/Windows"));
        Assert.Empty(Markdown.Parse(null));
    }
}
