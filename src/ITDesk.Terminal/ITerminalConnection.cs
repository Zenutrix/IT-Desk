namespace ITDesk.Terminal;

/// <summary>Verbindet eine Terminal-Ansicht mit einer Sitzung (SSH, später z. B. Telnet oder lokale Shell).</summary>
public interface ITerminalConnection
{
    TerminalEmulator Terminal { get; }

    /// <summary>Tastatureingaben bzw. eingefügten Text an den Host senden.</summary>
    void SendInput(string text);

    /// <summary>Die Ansicht hat eine neue Größe in Zeichen.</summary>
    void ResizeTerminal(int columns, int rows);

    /// <summary>Der Inhalt hat sich geändert (kann von einem Hintergrund-Thread kommen).</summary>
    event Action? Updated;
}
