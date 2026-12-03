using System.Diagnostics;

namespace ITDesk.Core;

/// <summary>Startet externe Programme ohne Shell (Argumente einzeln, keine Command-Injection über Strings).</summary>
public static class ProcessHelper
{
    public static Process? Start(string fileName, IEnumerable<string> args, bool redirectStdin = false)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = redirectStdin,
            CreateNoWindow = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi);
    }

    /// <summary>Sucht ein Programm im PATH (unter Windows inkl. .exe).</summary>
    public static string? FindOnPath(string name)
    {
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", "" } : new[] { "" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                try
                {
                    var p = Path.Combine(dir.Trim('"'), name + ext);
                    if (File.Exists(p)) return p;
                }
                catch (ArgumentException) { /* ungültiger PATH-Eintrag */ }
            }
        }
        return null;
    }
}
