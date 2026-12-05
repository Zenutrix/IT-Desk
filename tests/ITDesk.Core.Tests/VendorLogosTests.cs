using System.Text.RegularExpressions;

namespace ITDesk.Core.Tests;

/// <summary>Die Herstellerlogos werden erst zur Laufzeit geparst – Fehler in den Pfaddaten hier abfangen.</summary>
public partial class VendorLogosTests
{
    private static string Xaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir.FullName, "src", "ITDesk.App", "Controls", "VendorLogos.axaml"));
    }

    [GeneratedRegex("Geometry=\"(?:F1 )?([^\"]+)\"")]
    private static partial Regex GeometryAttr();

    [GeneratedRegex(@"[A-Za-z]|[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")]
    private static partial Regex Token();

    private static readonly Dictionary<char, int> Args = new()
    {
        ['M'] = 2, ['L'] = 2, ['H'] = 1, ['V'] = 1, ['C'] = 6, ['S'] = 4, ['Q'] = 4, ['T'] = 2, ['A'] = 7, ['Z'] = 0,
    };

    [Fact]
    public void All_Path_Data_Is_Well_Formed()
    {
        var geometries = GeometryAttr().Matches(Xaml()).Select(m => m.Groups[1].Value).ToList();
        Assert.True(geometries.Count > 20);
        foreach (var d in geometries)
        {
            // Nur Zeichen, die der Avalonia-Pfadparser kennt, und je Befehl eine passende Anzahl Zahlen.
            Assert.Matches(@"^[MmLlHhVvCcSsQqTtAaZz0-9eE.,+\- ]+$", d);
            char? cmd = null;
            var count = 0;
            void Check()
            {
                if (cmd is not { } c) return;
                var n = Args[char.ToUpperInvariant(c)];
                Assert.True(n == 0 ? count == 0 : count > 0 && count % n == 0, $"Befehl {c} mit {count} Zahlen in: {d[..Math.Min(60, d.Length)]}");
            }
            foreach (Match t in Token().Matches(d))
            {
                if (char.IsLetter(t.Value[0]) && t.Value.Length == 1 && t.Value is not ("e" or "E")) { Check(); cmd = t.Value[0]; count = 0; }
                else count++;
            }
            Check();
        }
    }

    [Theory]
    [InlineData("TeamViewerLogo")]
    [InlineData("AnyDeskLogo")]
    [InlineData("RustDeskLogo")]
    [InlineData("CitrixLogo")]
    [InlineData("MikroTikLogo")]
    [InlineData("ProxmoxLogo")]
    [InlineData("VMwareLogo")]
    [InlineData("MySqlLogo")]
    [InlineData("DockerLogo")]
    [InlineData("KubernetesLogo")]
    [InlineData("PostgreSqlLogo")]
    [InlineData("SqlServerLogo")]
    public void Logo_Resource_Exists(string key) => Assert.Contains($"x:Key=\"{key}\"", Xaml());
}
