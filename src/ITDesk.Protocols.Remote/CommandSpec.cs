using System.Diagnostics;
using ITDesk.Core;

namespace ITDesk.Protocols.Remote;

/// <summary>
/// Ein Programmaufruf ohne Shell: Programm, Argumente einzeln, optionale Umgebungsvariablen nur für den Kindprozess
/// (dort landen Passwörter, nie in der Befehlszeile).
/// </summary>
/// <param name="IsConsole">Kommandozeilenprogramm – kann im eingebetteten Terminal laufen.</param>
public sealed record CommandSpec(string Program, IReadOnlyList<string> Arguments, bool IsConsole, string Description)
{
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>Das Passwort wurde nicht übergeben – die App soll es in die Zwischenablage legen.</summary>
    public bool CopyPassword { get; init; }

    /// <summary>Befehlszeile zur Anzeige (ohne Umgebung, also ohne Passwort).</summary>
    public string Display => string.Join(' ', new[] { Path.GetFileNameWithoutExtension(Program) }.Concat(Arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
}

/// <summary>Programme in einem eigenen Konsolenfenster starten (wenn nicht eingebettet).</summary>
public static class ExternalTerminal
{
    /// <summary>
    /// Windows: Konsolenprogramm direkt starten – es bekommt ein eigenes Fenster und die Umgebungsvariablen.
    /// macOS/Linux: im Terminal; Umgebungsvariablen kommen dort nicht sicher an, das Passwort geht dann in die Zwischenablage.
    /// </summary>
    public static bool Start(CommandSpec spec, out bool environmentPassed)
    {
        environmentPassed = false;
        try
        {
            if (OperatingSystem.IsWindows() || !spec.IsConsole)
            {
                var psi = new ProcessStartInfo(spec.Program) { UseShellExecute = false, CreateNoWindow = false };
                foreach (var a in spec.Arguments) psi.ArgumentList.Add(a);
                if (spec.Environment is { } env)
                    foreach (var (k, v) in env) psi.Environment[k] = v;
                environmentPassed = spec.Environment is { Count: > 0 };
                return Process.Start(psi) is not null;
            }
            if (OperatingSystem.IsMacOS())
            {
                var cmd = string.Join(' ', new[] { spec.Program }.Concat(spec.Arguments).Select(ShellQuote));
                var script = cmd.Replace("\\", "\\\\").Replace("\"", "\\\"");
                return ProcessHelper.Start("osascript", ["-e", $"tell application \"Terminal\" to do script \"{script}\"", "-e", "tell application \"Terminal\" to activate"]) is not null;
            }
            foreach (var (term, prefix) in new[] { ("x-terminal-emulator", "-e"), ("gnome-terminal", "--"), ("konsole", "-e"), ("xterm", "-e") })
            {
                if (ProcessHelper.FindOnPath(term) is { } exe)
                    return ProcessHelper.Start(exe, [prefix, spec.Program, .. spec.Arguments]) is not null;
            }
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>POSIX-Shell-Quoting mit einfachen Anführungszeichen.</summary>
    public static string ShellQuote(string s) =>
        s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '@' or ':' or '=' or ',')
            ? s : "'" + s.Replace("'", "'\\''") + "'";
}

/// <summary>Zusätzliche Prüfungen für Werte, die als Argument an externe Programme gehen.</summary>
public static class ArgGuard
{
    /// <summary>Name/Bezeichner ohne Steuerzeichen und ohne führendes „-“ (sonst Option). Leerzeichen erlaubt, da Einzelargument.</summary>
    public static bool IsSafeName(string? s, int max = 256) =>
        !string.IsNullOrWhiteSpace(s) && s.Length <= max && s[0] != '-' && !s.Any(char.IsControl);

    /// <summary>Bezeichner wie Container-, Pod-, Kontext-, Profilname: Buchstaben, Ziffern, . _ - : / @</summary>
    public static bool IsSafeIdentifier(string? s, int max = 253) =>
        !string.IsNullOrWhiteSpace(s) && s.Length <= max && s[0] != '-'
        && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':' or '/' or '@');

    /// <summary>Shell-Pfad im Container, z. B. /bin/bash.</summary>
    public static bool IsSafeShell(string? s) =>
        s is { Length: > 0 and <= 100 } && s[0] == '/' && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-');
}
