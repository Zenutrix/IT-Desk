using System.IO.Ports;
using ITDesk.Core;

namespace ITDesk.Protocols.Console;

/// <summary>Serielle Konsole (COM-Port bzw. USB-Seriell-Adapter) über System.IO.Ports.</summary>
public sealed class SerialConnection(string portName, SerialSettings settings) : IConsoleTransport
{
    private readonly Lock _sendLock = new();
    private SerialPort? _port;
    private CancellationTokenSource? _cts;
    private bool _lastWasCr;
    private bool _disposed;

    public string Description => $"{portName} · {settings.Summary}";

    public event Action<ReadOnlyMemory<byte>>? DataReceived;
    public event Action<string?>? Closed;
    public event Action<string, bool>? Info;

    /// <summary>Vorhandene Schnittstellen (sortiert, z. B. COM1, COM3).</summary>
    public static IReadOnlyList<string> AvailablePorts()
    {
        try
        {
            return [.. SerialPort.GetPortNames().Distinct().OrderBy(p => p.Length).ThenBy(p => p, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return [];
        }
    }

    public Task ConnectAsync(int columns, int rows, CancellationToken ct)
    {
        if (!SerialSettings.IsValidPortName(portName)) throw new ConsoleConnectException($"Ungültige Schnittstelle „{portName}“.");
        var port = new SerialPort(portName, settings.BaudRate, Map(settings.Parity), settings.DataBits, Map(settings.StopBits))
        {
            Handshake = settings.Flow switch
            {
                SerialFlowControl.XonXoff => Handshake.XOnXOff,
                SerialFlowControl.RtsCts => Handshake.RequestToSend,
                _ => Handshake.None,
            },
            DtrEnable = true,
            RtsEnable = settings.Flow != SerialFlowControl.RtsCts,
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = 2000,
        };
        try
        {
            port.Open();
        }
        catch (UnauthorizedAccessException ex)
        {
            port.Dispose();
            throw new ConsoleConnectException($"{portName} ist belegt (anderes Programm?) oder der Zugriff wurde verweigert.", ex);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
        {
            port.Dispose();
            throw new ConsoleConnectException($"{portName} kann nicht geöffnet werden: {ex.Message}", ex);
        }

        _port = port;
        Info?.Invoke($"{Description} geöffnet – Enter drücken, falls das Gerät nichts anzeigt.", false);
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => ReadLoopAsync(port, token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task ReadLoopAsync(SerialPort port, CancellationToken ct)
    {
        var buffer = new byte[4096];
        string? error = null;
        try
        {
            var stream = port.BaseStream;
            while (!ct.IsCancellationRequested)
            {
                var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n == 0) { await Task.Delay(20, ct).ConfigureAwait(false); continue; }
                DataReceived?.Invoke(buffer.AsSpan(0, n).ToArray());
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or UnauthorizedAccessException)
        {
            if (_disposed) return;
            error = $"Schnittstelle getrennt ({ex.Message})";
        }
        if (!_disposed) Closed?.Invoke(error);
    }

    public void Send(ReadOnlySpan<byte> data)
    {
        if (_port is not { IsOpen: true } port) return;
        var bytes = TranslateNewlines(data, settings.NewlineSequence, ref _lastWasCr);
        try
        {
            lock (_sendLock) port.BaseStream.Write(bytes);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or ObjectDisposedException)
        {
            Info?.Invoke($"Senden fehlgeschlagen: {ex.Message}", true);
            return;
        }
        if (settings.LocalEcho) DataReceived?.Invoke(bytes);
    }

    /// <summary>Enter („\r“ vom Terminal) in das eingestellte Zeilenende übersetzen.</summary>
    public static byte[] TranslateNewlines(ReadOnlySpan<byte> data, string newline, ref bool lastWasCr)
    {
        if (newline == "\r") { lastWasCr = false; return data.ToArray(); }
        var output = new List<byte>(data.Length + 4);
        foreach (var b in data)
        {
            if (b == '\n' && lastWasCr) { lastWasCr = false; continue; }
            lastWasCr = b == '\r';
            if (b == '\r') foreach (var c in newline) output.Add((byte)c);
            else output.Add(b);
        }
        return [.. output];
    }

    public void Resize(int columns, int rows) { /* seriell gibt es keine Fenstergröße */ }

    private static Parity Map(SerialParity p) => p switch
    {
        SerialParity.Odd => Parity.Odd,
        SerialParity.Even => Parity.Even,
        SerialParity.Mark => Parity.Mark,
        SerialParity.Space => Parity.Space,
        _ => Parity.None,
    };

    private static StopBits Map(SerialStopBits s) => s switch
    {
        SerialStopBits.Two => StopBits.Two,
        SerialStopBits.OnePointFive => StopBits.OnePointFive,
        _ => StopBits.One,
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        try { _port?.Close(); } catch (IOException) { /* Adapter bereits entfernt */ }
        _port?.Dispose();
        _cts?.Dispose();
    }
}
