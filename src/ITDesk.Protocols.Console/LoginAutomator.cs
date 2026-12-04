using System.Text;

namespace ITDesk.Protocols.Console;

/// <summary>
/// Erkennt Anmeldeaufforderungen im Ausgabestrom („login:“, „Username:“, „Password:“) und liefert einmalig
/// Benutzername bzw. Passwort. Gedacht für Telnet-Geräte (Switches, Konsolenserver), die keine andere Anmeldung kennen.
/// </summary>
public sealed class LoginAutomator(string? username, string? password)
{
    private static readonly string[] UserPrompts = ["login:", "username:", "user name:", "user:", "benutzername:", "benutzer:"];
    private static readonly string[] PasswordPrompts = ["password:", "passwort:", "kennwort:", "passcode:"];

    private readonly StringBuilder _tail = new();
    private bool _userSent = string.IsNullOrEmpty(username);
    private bool _passwordSent = string.IsNullOrEmpty(password);
    private bool _inEscape;

    public bool IsDone => _userSent && _passwordSent;

    /// <summary>Ausgabe beobachten; liefert die zu sendende Antwort (ohne Zeilenende) oder null.</summary>
    public string? Observe(ReadOnlySpan<byte> output)
    {
        if (IsDone) return null;
        foreach (var b in output)
        {
            // Escape-Sequenzen (Farben, Cursor) ignorieren.
            if (_inEscape) { if (b is >= 0x40 and <= 0x7E and not (byte)'[') _inEscape = false; continue; }
            if (b == 0x1B) { _inEscape = true; continue; }
            if (b is (byte)'\r' or (byte)'\n') { _tail.Clear(); continue; }
            if (b < 0x20) continue;
            _tail.Append((char)b);
            if (_tail.Length > 80) _tail.Remove(0, _tail.Length - 80);
        }

        var line = _tail.ToString().TrimEnd().ToLowerInvariant();
        if (line.Length == 0) return null;
        if (!_passwordSent && PasswordPrompts.Any(line.EndsWith))
        {
            _passwordSent = true;
            _userSent = true; // nach der Passwortabfrage keinen Benutzernamen mehr senden
            _tail.Clear();
            return password;
        }
        if (!_userSent && UserPrompts.Any(line.EndsWith))
        {
            _userSent = true;
            _tail.Clear();
            return username;
        }
        return null;
    }
}
