using System.Net.Sockets;
using System.Text;

namespace ITDesk.Protocols.Console;

/// <summary>Telnet-Verbindung (unverschlüsselt!) über TCP mit dem eigenen <see cref="TelnetProtocol"/>.</summary>
public sealed class TelnetConnection(string host, int port, string? username = null, string? password = null, bool autoLogin = false) : IConsoleTransport
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly TelnetProtocol _protocol = new();
    private readonly LoginAutomator? _login = autoLogin ? new LoginAutomator(username, password) : null;
    private readonly Lock _sendLock = new();
    private TcpClient? _client;
    private NetworkStream? _stream;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public string Description => $"telnet {host}{(port != 23 ? $":{port}" : "")}";

    public event Action<ReadOnlyMemory<byte>>? DataReceived;
    public event Action<string?>? Closed;
    public event Action<string, bool>? Info;

    public async Task ConnectAsync(int columns, int rows, CancellationToken ct)
    {
        _client = new TcpClient { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await _client.ConnectAsync(host.Trim('[', ']'), port, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ConsoleConnectException($"Zeitüberschreitung beim Verbinden mit {host}:{port}.");
        }
        catch (SocketException ex)
        {
            throw new ConsoleConnectException(ex.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => $"{host}:{port} lehnt die Verbindung ab (kein Telnet-Dienst?).",
                SocketError.HostNotFound or SocketError.NoData => $"Host „{host}“ nicht gefunden.",
                SocketError.TimedOut => $"Zeitüberschreitung beim Verbinden mit {host}:{port}.",
                _ => $"Verbindung zu {host}:{port} fehlgeschlagen: {ex.Message}",
            }, ex);
        }

        _stream = _client.GetStream();
        _protocol.Resize(columns, rows);
        Write(_protocol.Start());
        Info?.Invoke("Telnet ist unverschlüsselt – Eingaben und Passwörter sind im Netz mitlesbar.", true);
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => ReadLoopAsync(_cts.Token));
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var data = new List<byte>(buffer.Length);
        var reply = new List<byte>(64);
        string? error = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var n = await _stream!.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n == 0) break;
                data.Clear();
                reply.Clear();
                _protocol.Receive(buffer.AsSpan(0, n), data, reply);
                if (reply.Count > 0) Write([.. reply]);
                if (data.Count == 0) continue;
                var chunk = data.ToArray();
                DataReceived?.Invoke(chunk);
                if (_login?.Observe(chunk) is { } answer)
                    Write(_protocol.Encode(Encoding.UTF8.GetBytes(answer + "\r")));
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            if (_disposed) return;
            error = ex.InnerException?.Message ?? ex.Message;
        }
        if (!_disposed) Closed?.Invoke(error);
    }

    public void Send(ReadOnlySpan<byte> data) => Write(_protocol.Encode(data));

    public void Resize(int columns, int rows)
    {
        var msg = _protocol.Resize(columns, rows);
        if (msg.Length > 0) Write(msg);
    }

    private void Write(byte[] bytes)
    {
        if (bytes.Length == 0 || _stream is not { } s) return;
        try
        {
            lock (_sendLock) s.Write(bytes);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            // Lesen meldet den Abbruch.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        _stream?.Dispose();
        _client?.Dispose();
        _cts?.Dispose();
    }
}
