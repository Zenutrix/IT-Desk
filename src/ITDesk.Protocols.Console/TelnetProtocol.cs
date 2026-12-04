using System.Buffers.Binary;
using System.Text;

namespace ITDesk.Protocols.Console;

/// <summary>
/// Telnet-Protokoll (RFC 854) ohne Netzwerk: trennt Nutzdaten von Befehlen, verhandelt Optionen und kodiert Eingaben.
/// Unterstützt ECHO (857), SUPPRESS-GO-AHEAD (858), TERMINAL-TYPE (1091) und Fenstergröße NAWS (1073).
/// Alles andere wird abgelehnt. Antworten nur bei Zustandswechsel (keine Verhandlungsschleifen, RFC 1143).
/// </summary>
public sealed class TelnetProtocol
{
    public const byte Iac = 255, Dont = 254, Do = 253, Wont = 252, Will = 251, Sb = 250, Ga = 249, Se = 240, Nop = 241;
    public const byte OptEcho = 1, OptSga = 3, OptTtype = 24, OptNaws = 31;
    private const byte TtypeIs = 0, TtypeSend = 1;

    private enum State { Data, Iac, Command, Sub, SubIac, Cr }

    private State _state;
    private byte _command;
    private readonly List<byte> _sub = [];
    private readonly bool[] _localOn = new bool[256];   // wir (WILL)
    private readonly bool[] _remoteOn = new bool[256];  // Gegenstelle (DO)
    private readonly bool[] _pendingLocal = new bool[256];  // von uns angeboten, Antwort steht aus
    private readonly bool[] _pendingRemote = new bool[256]; // von uns erbeten, Antwort steht aus
    private bool _lastSentCr;
    private int _columns = 80, _rows = 24;

    public string TerminalType { get; init; } = "XTERM-256COLOR";

    /// <summary>Gegenstelle übernimmt das Echo (sonst lokales Echo sinnvoll).</summary>
    public bool RemoteEcho => _remoteOn[OptEcho];

    public bool NawsEnabled => _localOn[OptNaws];

    /// <summary>Begrüßung: was wir gleich zu Beginn anbieten bzw. erbitten.</summary>
    public byte[] Start()
    {
        foreach (var o in new[] { OptNaws, OptTtype }) _localOn[o] = _pendingLocal[o] = true;
        foreach (var o in new[] { OptSga, OptEcho }) _remoteOn[o] = _pendingRemote[o] = true;
        return [Iac, Will, OptNaws, Iac, Will, OptTtype, Iac, Do, OptSga, Iac, Do, OptEcho];
    }

    /// <summary>Empfangene Bytes verarbeiten: Nutzdaten nach <paramref name="data"/>, Antworten nach <paramref name="reply"/>.</summary>
    public void Receive(ReadOnlySpan<byte> input, List<byte> data, List<byte> reply)
    {
        foreach (var b in input)
        {
            switch (_state)
            {
                case State.Data:
                    if (b == Iac) _state = State.Iac;
                    else if (b == '\r') { data.Add(b); _state = State.Cr; }
                    else data.Add(b);
                    break;
                case State.Cr:
                    // „CR NUL“ steht für ein reines CR (RFC 854) – das NUL entfällt.
                    _state = State.Data;
                    if (b == 0) break;
                    if (b == Iac) { _state = State.Iac; break; }
                    data.Add(b);
                    if (b == '\r') _state = State.Cr;
                    break;
                case State.Iac:
                    switch (b)
                    {
                        case Iac: data.Add(Iac); _state = State.Data; break;
                        case Do or Dont or Will or Wont: _command = b; _state = State.Command; break;
                        case Sb: _sub.Clear(); _state = State.Sub; break;
                        default: _state = State.Data; break; // GA, NOP, AYT … ignorieren
                    }
                    break;
                case State.Command:
                    Negotiate(_command, b, reply);
                    _state = State.Data;
                    break;
                case State.Sub:
                    if (b == Iac) _state = State.SubIac;
                    else if (_sub.Count < 512) _sub.Add(b);
                    break;
                case State.SubIac:
                    if (b == Se) { SubNegotiation(reply); _state = State.Data; }
                    else
                    {
                        // „IAC IAC“ = Datenbyte 255; alles andere ist fehlerhaft und wird als Daten übernommen.
                        if (_sub.Count < 512) _sub.Add(b);
                        _state = State.Sub;
                    }
                    break;
            }
        }
    }

    private void Negotiate(byte command, byte option, List<byte> reply)
    {
        // Antwort auf eine eigene Anfrage: nur Zustand übernehmen, nicht erneut antworten.
        if (command is Do or Dont && _pendingLocal[option])
        {
            _pendingLocal[option] = false;
            _localOn[option] = command == Do;
            if (command == Do && option == OptNaws) reply.AddRange(NawsMessage());
            return;
        }
        if (command is Will or Wont && _pendingRemote[option])
        {
            _pendingRemote[option] = false;
            _remoteOn[option] = command == Will;
            return;
        }

        switch (command)
        {
            case Do:
                var supportLocal = option is OptNaws or OptTtype or OptSga;
                if (supportLocal)
                {
                    if (!_localOn[option]) { _localOn[option] = true; reply.AddRange([Iac, Will, option]); }
                    if (option == OptNaws) reply.AddRange(NawsMessage());
                }
                else if (!_localOn[option]) reply.AddRange([Iac, Wont, option]);
                break;
            case Dont:
                if (_localOn[option]) { _localOn[option] = false; reply.AddRange([Iac, Wont, option]); }
                break;
            case Will:
                var supportRemote = option is OptEcho or OptSga;
                if (supportRemote) { if (!_remoteOn[option]) { _remoteOn[option] = true; reply.AddRange([Iac, Do, option]); } }
                else reply.AddRange([Iac, Dont, option]);
                break;
            case Wont:
                if (_remoteOn[option]) { _remoteOn[option] = false; reply.AddRange([Iac, Dont, option]); }
                break;
        }
    }

    private void SubNegotiation(List<byte> reply)
    {
        if (_sub.Count >= 2 && _sub[0] == OptTtype && _sub[1] == TtypeSend && _localOn[OptTtype])
        {
            reply.AddRange([Iac, Sb, OptTtype, TtypeIs]);
            reply.AddRange(Encoding.ASCII.GetBytes(TerminalType));
            reply.AddRange([Iac, Se]);
        }
    }

    /// <summary>Neue Fenstergröße; liefert die NAWS-Meldung (leer, wenn NAWS nicht vereinbart ist).</summary>
    public byte[] Resize(int columns, int rows)
    {
        _columns = Math.Clamp(columns, 1, ushort.MaxValue);
        _rows = Math.Clamp(rows, 1, ushort.MaxValue);
        return _localOn[OptNaws] ? NawsMessage() : [];
    }

    private byte[] NawsMessage()
    {
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(size, (ushort)_columns);
        BinaryPrimitives.WriteUInt16BigEndian(size[2..], (ushort)_rows);
        var msg = new List<byte>(16) { Iac, Sb, OptNaws };
        foreach (var b in size)
        {
            msg.Add(b);
            if (b == Iac) msg.Add(Iac);
        }
        msg.AddRange([Iac, Se]);
        return [.. msg];
    }

    /// <summary>
    /// Eingaben kodieren: 0xFF verdoppeln, Enter („\r“) als Telnet-Zeilenende „\r\n“ senden
    /// (ein bereits folgendes „\n“ wird nicht verdoppelt).
    /// </summary>
    public byte[] Encode(ReadOnlySpan<byte> input)
    {
        var output = new List<byte>(input.Length + 4);
        foreach (var b in input)
        {
            if (b == '\n' && _lastSentCr) { _lastSentCr = false; continue; }
            _lastSentCr = false;
            if (b == Iac) { output.Add(Iac); output.Add(Iac); }
            else if (b == '\r') { output.Add((byte)'\r'); output.Add((byte)'\n'); _lastSentCr = true; }
            else output.Add(b);
        }
        return [.. output];
    }
}
