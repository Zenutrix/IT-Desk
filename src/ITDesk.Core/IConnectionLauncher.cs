namespace ITDesk.Core;

/// <summary>Startet eine Sitzung (vorerst über externe Programme; eingebettete Tabs folgen).</summary>
public interface IConnectionLauncher
{
    ConnectionType Type { get; }
    Task<LaunchResult> LaunchAsync(Entry entry, string? password, CancellationToken ct = default);
}

/// <param name="Success">Ob der Start geklappt hat.</param>
/// <param name="Message">Hinweis für die Statusleiste.</param>
/// <param name="CopyPasswordToClipboard">Das Zielprogramm kann kein Passwort übernehmen; die App soll es in die Zwischenablage legen.</param>
public sealed record LaunchResult(bool Success, string Message, bool CopyPasswordToClipboard = false)
{
    public static LaunchResult Fail(string message) => new(false, message);
}

/// <summary>Prüft Eingaben, bevor sie an externe Programme gehen (Schutz vor Command-Injection).</summary>
public static class LaunchGuard
{
    // Ein führendes '-' würde von ssh/xfreerdp als Option interpretiert (Argument-Injection).
    public static bool IsSafeHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) && host.Length <= 253 && host[0] != '-' &&
        host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '[' or ']');

    public static bool IsSafeUser(string? user) =>
        user is null || (user.Length is > 0 and <= 256 && user[0] != '-' &&
        user.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '@' or '\\' or '$'));

    public static bool IsValidPort(int? port) => port is null or (> 0 and <= 65535);
}
