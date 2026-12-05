namespace ITDesk.Core;

/// <summary>
/// Persönlicher Befehlsbaustein: Text, der per Klick in ein SSH- oder Konsolen-Terminal geschickt wird.
/// Liegt unverschlüsselt in den lokalen Einstellungen – keine Passwörter.
/// </summary>
public sealed class CommandSnippet
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Name { get; set; } = "";
    public string Text { get; set; } = "";

    /// <summary>Nach dem Text Enter senden, damit der Befehl sofort ausgeführt wird.</summary>
    public bool AppendEnter { get; set; } = true;

    public CommandSnippet Clone() => (CommandSnippet)MemberwiseClone();

    /// <summary>
    /// Text für das Terminal: Jeder Zeilenumbruch (CRLF oder LF) wird zu einem Enter (CR).
    /// Abschließende Umbrüche entfallen, Enter kommt nur über <see cref="AppendEnter"/> dazu.
    /// </summary>
    public string ToTerminalInput()
    {
        var text = Text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');
        if (text.Length == 0) return "";
        text = text.Replace('\n', '\r');
        return AppendEnter ? text + "\r" : text;
    }
}
