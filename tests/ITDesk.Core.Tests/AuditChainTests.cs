using System.Text;
using ITDesk.Data.Server;

namespace ITDesk.Core.Tests;

public class AuditChainTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 9, 30, 0, TimeSpan.FromHours(1));

    private static List<AuditLink> Build(Encoding enc, int count)
    {
        var links = new List<AuditLink>();
        var prev = AuditChain.Genesis;
        for (var i = 1; i <= count; i++)
        {
            var r = new AuditRecord(i + 100, T0.AddTicks(i * 12_345_670), "anna", "entries", Guid.NewGuid().ToString(), "UPDATE", i % 2 == 0 ? i : null);
            prev = AuditChain.Next(prev, i, r, enc);
            links.Add(new AuditLink(r, i, prev));
        }
        return links;
    }

    [Fact]
    public void Canonical_Matches_Sql_Format()
    {
        var r = new AuditRecord(1, DateTimeOffset.FromUnixTimeMilliseconds(1_000).AddTicks(25), "jörg", "entries", "x y", "INSERT", 7);
        var text = Encoding.UTF8.GetString(AuditChain.Canonical(3, r, Encoding.UTF8));
        Assert.Equal("itdesk-audit-v1\n3\n1000002\n5:jörg\n7:entries\n3:x y\n6:INSERT\n7", text);

        var utf16 = Encoding.Unicode.GetString(AuditChain.Canonical(3, r with { Version = null }, Encoding.Unicode));
        Assert.Equal("itdesk-audit-v1\n3\n1000002\n8:jörg\n14:entries\n6:x y\n12:INSERT\n", utf16);
    }

    [Fact]
    public void Known_Hash_For_First_Row()
    {
        // Gegenprobe zum SQL: sha256(32 Nullbytes || UTF-8-Inhalt)
        var r = new AuditRecord(1, DateTimeOffset.UnixEpoch, "a", "b", "c", "d", null);
        var expected = System.Security.Cryptography.SHA256.HashData(
            [.. new byte[32], .. Encoding.UTF8.GetBytes("itdesk-audit-v1\n1\n0\n1:a\n1:b\n1:c\n1:d\n")]);
        Assert.Equal(expected, AuditChain.Next(AuditChain.Genesis, 1, r, Encoding.UTF8));
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    public void Intact_Chain_Verifies(string encoding)
    {
        var enc = Encoding.GetEncoding(encoding);
        var result = AuditChain.Verify(Build(enc, 5), enc);
        Assert.Equal(AuditChainStatus.Intact, result.Status);
        Assert.Equal(5, result.Checked);
        Assert.Equal(5, result.Latest!.Seq);
    }

    [Fact]
    public void Empty_Chain_Is_Intact() =>
        Assert.Equal(AuditChainStatus.Intact, AuditChain.Verify([], Encoding.UTF8).Status);

    [Fact]
    public void Changed_Row_Is_Detected()
    {
        var links = Build(Encoding.UTF8, 5);
        links[2] = links[2] with { Record = links[2].Record with { Login = "mallory" } };
        var result = AuditChain.Verify(links, Encoding.UTF8);
        Assert.Equal(AuditChainStatus.Broken, result.Status);
        Assert.Equal(3, result.FirstBadSeq);
    }

    [Fact]
    public void Deleted_Row_Is_Detected()
    {
        var links = Build(Encoding.UTF8, 5);
        links.RemoveAt(1);
        var result = AuditChain.Verify(links, Encoding.UTF8);
        Assert.Equal(AuditChainStatus.Broken, result.Status);
        Assert.Equal(2, result.FirstBadSeq);
    }

    [Fact]
    public void Pruned_Oldest_Rows_Are_Allowed_But_Reported()
    {
        var links = Build(Encoding.UTF8, 6);
        var anchor = AuditChain.Verify(links.Take(2), Encoding.UTF8).Latest!; // Anker bei Zeile 2
        var result = AuditChain.Verify(links.Skip(3), Encoding.UTF8, anchor);
        Assert.Equal(AuditChainStatus.Intact, result.Status);
        Assert.Contains("bis Nr. 3", result.Message);

        // Nach dem Abschneiden bleibt eine Änderung mittendrin erkennbar.
        var tampered = links.Skip(3).ToList();
        tampered[1] = tampered[1] with { Record = tampered[1].Record with { Item = "x" } };
        Assert.Equal(AuditChainStatus.Broken, AuditChain.Verify(tampered, Encoding.UTF8).Status);
    }

    [Fact]
    public void Pruned_Start_Must_Match_Anchor_At_Same_Row()
    {
        var links = Build(Encoding.UTF8, 4);
        var anchor = new AuditAnchor(3, new string('0', 64));
        Assert.Equal(AuditChainStatus.Broken, AuditChain.Verify(links.Skip(2), Encoding.UTF8, anchor).Status);
    }

    [Fact]
    public void Row_Without_Seq_Is_Detected()
    {
        var links = Build(Encoding.UTF8, 3);
        links.Add(new AuditLink(links[0].Record, 0, []));
        Assert.Equal(AuditChainStatus.Broken, AuditChain.Verify(links, Encoding.UTF8).Status);
    }

    [Fact]
    public void Recomputed_Chain_Is_Caught_By_Anchor()
    {
        var original = Build(Encoding.UTF8, 4);
        var anchor = AuditChain.Verify(original, Encoding.UTF8).Latest!;

        // Jemand ändert Zeile 2 und rechnet die ganze Kette neu: für sich stimmig, aber nicht mehr zum Anker.
        var prev = AuditChain.Genesis;
        var forged = new List<AuditLink>();
        foreach (var l in original)
        {
            var rec = l.Seq == 2 ? l.Record with { Operation = "INSERT" } : l.Record;
            prev = AuditChain.Next(prev, l.Seq, rec, Encoding.UTF8);
            forged.Add(new AuditLink(rec, l.Seq, prev));
        }
        Assert.Equal(AuditChainStatus.Intact, AuditChain.Verify(forged, Encoding.UTF8).Status);
        var result = AuditChain.Verify(forged, Encoding.UTF8, anchor);
        Assert.Equal(AuditChainStatus.Broken, result.Status);
        Assert.Equal(4, result.FirstBadSeq);
    }

    [Fact]
    public void Truncated_Chain_Is_Caught_By_Anchor()
    {
        var links = Build(Encoding.UTF8, 4);
        var anchor = AuditChain.Verify(links, Encoding.UTF8).Latest!;
        var result = AuditChain.Verify(links.Take(2), Encoding.UTF8, anchor);
        Assert.Equal(AuditChainStatus.Broken, result.Status);
    }

    [Fact]
    public void Growing_Chain_Keeps_Anchor_Valid()
    {
        var links = Build(Encoding.UTF8, 6);
        var anchor = AuditChain.Verify(links.Take(3), Encoding.UTF8).Latest!;
        Assert.Equal(AuditChainStatus.Intact, AuditChain.Verify(links, Encoding.UTF8, anchor).Status);
    }
}
