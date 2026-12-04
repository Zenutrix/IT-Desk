namespace ITDesk.Protocols.Console;

/// <summary>
/// Byte-Strom für den Terminal-Tab (Telnet, seriell, lokales Programm). Darstellung, Hervorhebung und Kopieren übernimmt das Terminal.
/// Ereignisse können von einem Hintergrund-Thread kommen.
/// </summary>
public interface IConsoleTransport : IDisposable
{
    /// <summary>Kurzbeschreibung des Ziels für Statuszeile und Tooltip, z. B. „telnet 10.0.0.1:23“ oder „COM3 · 9600 8N1“.</summary>
    string Description { get; }

    /// <summary>Daten vom Gerät/Programm.</summary>
    event Action<ReadOnlyMemory<byte>>? DataReceived;

    /// <summary>Verbindung beendet: null = regulär, sonst Fehlermeldung.</summary>
    event Action<string?>? Closed;

    /// <summary>Hinweis für die Statuszeile im Terminal (grau bzw. gelb bei <c>warn</c>).</summary>
    event Action<string, bool>? Info;

    Task ConnectAsync(int columns, int rows, CancellationToken ct);

    /// <summary>Tastatureingabe senden (UTF-8; Enter kommt als „\r“).</summary>
    void Send(ReadOnlySpan<byte> data);

    void Resize(int columns, int rows);
}

/// <summary>Verbindungsfehler mit verständlicher Meldung.</summary>
public sealed class ConsoleConnectException(string message, Exception? inner = null) : Exception(message, inner);
