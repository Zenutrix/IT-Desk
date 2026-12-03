using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace ITDesk.Protocols.Ssh;

public sealed record SshConnectOptions(string Host, int Port, string Username, string? Password);

/// <summary>Rückfrage des Servers (keyboard-interactive, z. B. Einmalcode).</summary>
public sealed record SshPrompt(string Host, string Instruction, string Prompt, bool Echo);

public enum SshErrorKind { Authentication, HostKeyRejected, Network, Canceled, Other }

public sealed class SshConnectException(SshErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public SshErrorKind Kind { get; } = kind;
}

/// <summary>
/// Interaktive SSH-Sitzung mit Pseudo-Terminal. Daten kommen auf einem Hintergrund-Thread über
/// <see cref="DataReceived"/>; <see cref="Send"/> und <see cref="Resize"/> sind threadsicher.
/// </summary>
public sealed class SshSession : IDisposable
{
    private readonly Lock _writeLock = new();
    private SshClient? _client;
    private ShellStream? _stream;
    private int _closed;
    private bool _hostKeyRejected;
    private bool _promptCanceled;

    /// <summary>Prüft den Host-Schlüssel; true = vertrauen. Wird auf einem Hintergrund-Thread aufgerufen.</summary>
    public Func<HostKeyInfo, Task<bool>>? VerifyHostKey { get; set; }

    /// <summary>Beantwortet Rückfragen des Servers; null = abgebrochen.</summary>
    public Func<SshPrompt, Task<string?>>? Prompt { get; set; }

    /// <summary>Unverschlüsselte Standardschlüssel aus ~/.ssh probieren (wie OpenSSH).</summary>
    public bool UseDefaultKeys { get; set; } = true;

    public bool IsConnected => _client?.IsConnected == true && Volatile.Read(ref _closed) == 0;

    /// <summary>Empfangene Bytes (Puffer wird wiederverwendet – sofort verarbeiten).</summary>
    public event Action<ReadOnlyMemory<byte>>? DataReceived;

    /// <summary>Die Verbindung wurde beendet; Argument ist ein Fehlertext oder null bei regulärem Ende.</summary>
    public event Action<string?>? Closed;

    public async Task ConnectAsync(SshConnectOptions options, int columns, int rows, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (_client is not null) throw new InvalidOperationException("Die Sitzung wurde bereits gestartet.");

        var host = options.Host.Trim().TrimStart('[').TrimEnd(']');
        var client = new SshClient(BuildConnectionInfo(host, options));
        client.KeepAliveInterval = TimeSpan.FromSeconds(30);
        client.HostKeyReceived += (_, e) => OnHostKey(host, options.Port, e);
        _client = client;

        try
        {
            using var reg = ct.Register(client.Dispose);
            await Task.Run(() =>
            {
                client.Connect();
                _stream = client.CreateShellStream("xterm-256color", (uint)columns, (uint)rows, 0, 0, 64 * 1024);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            client.Dispose();
            _client = null;
            throw Translate(ex, ct);
        }

        var reader = new Thread(ReadLoop) { IsBackground = true, Name = $"SSH {host}" };
        reader.Start();
    }

    public void Send(ReadOnlySpan<byte> data)
    {
        var stream = _stream;
        if (stream is null || data.IsEmpty || Volatile.Read(ref _closed) != 0) return;
        try
        {
            lock (_writeLock)
            {
                stream.Write(data);
                stream.Flush();
            }
        }
        catch (Exception ex) when (ex is SshException or ObjectDisposedException or IOException or SocketException)
        {
            OnClosed($"Senden fehlgeschlagen: {ex.Message}");
        }
    }

    public void Resize(int columns, int rows)
    {
        var stream = _stream;
        if (stream is null || Volatile.Read(ref _closed) != 0) return;
        try
        {
            lock (_writeLock) stream.ChangeWindowSize((uint)columns, (uint)rows, 0, 0);
        }
        catch (Exception ex) when (ex is SshException or ObjectDisposedException or InvalidOperationException)
        {
            // Fenstergröße ist nicht kritisch.
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _closed, 1);
        try { _stream?.Dispose(); } catch (Exception) { /* beim Schließen egal */ }
        try { _client?.Disconnect(); } catch (Exception) { /* beim Schließen egal */ }
        _client?.Dispose();
        _stream = null;
        _client = null;
    }

    private ConnectionInfo BuildConnectionInfo(string host, SshConnectOptions o)
    {
        var methods = new List<AuthenticationMethod>();

        if (UseDefaultKeys)
        {
            var keys = LoadDefaultKeys();
            if (keys.Length > 0) methods.Add(new PrivateKeyAuthenticationMethod(o.Username, keys));
        }

        if (!string.IsNullOrEmpty(o.Password)) methods.Add(new PasswordAuthenticationMethod(o.Username, o.Password));

        var ki = new KeyboardInteractiveAuthenticationMethod(o.Username);
        var passwordUsed = false;
        ki.AuthenticationPrompt += (_, e) =>
        {
            foreach (var p in e.Prompts)
            {
                if (_promptCanceled) { p.Response = ""; continue; }
                if (!p.IsEchoed && !passwordUsed && !string.IsNullOrEmpty(o.Password) && LooksLikePasswordPrompt(p.Request))
                {
                    p.Response = o.Password;
                    passwordUsed = true;
                    continue;
                }
                var answer = Prompt?.Invoke(new SshPrompt(host, e.Instruction ?? "", p.Request ?? "", p.IsEchoed)).GetAwaiter().GetResult();
                if (answer is null) _promptCanceled = true;
                p.Response = answer ?? "";
            }
        };
        methods.Add(ki);

        return new ConnectionInfo(host, o.Port, o.Username, [.. methods])
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
    }

    private static bool LooksLikePasswordPrompt(string? prompt) =>
        prompt is not null && (prompt.Contains("pass", StringComparison.OrdinalIgnoreCase) || prompt.Contains("kennwort", StringComparison.OrdinalIgnoreCase));

    private static IPrivateKeySource[] LoadDefaultKeys()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var result = new List<IPrivateKeySource>();
        foreach (var name in (string[])["id_ed25519", "id_ecdsa", "id_rsa"])
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) continue;
            try { result.Add(new PrivateKeyFile(path)); }
            catch (Exception) { /* passwortgeschützt oder unbekanntes Format – überspringen */ }
        }
        return [.. result];
    }

    private void OnHostKey(string host, int port, HostKeyEventArgs e)
    {
        var info = new HostKeyInfo(host, port, e.HostKeyName, "SHA256:" + e.FingerPrintSHA256, e.KeyLength);
        var trusted = false;
        try
        {
            trusted = VerifyHostKey?.Invoke(info).GetAwaiter().GetResult() ?? false;
        }
        catch (Exception)
        {
            trusted = false;
        }
        _hostKeyRejected = !trusted;
        e.CanTrust = trusted;
    }

    private Exception Translate(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || ex is OperationCanceledException)
            return new SshConnectException(SshErrorKind.Canceled, "Verbindungsaufbau abgebrochen.", ex);
        if (_hostKeyRejected)
            return new SshConnectException(SshErrorKind.HostKeyRejected, "Der Host-Schlüssel wurde nicht bestätigt – Verbindung abgebrochen.", ex);
        if (_promptCanceled)
            return new SshConnectException(SshErrorKind.Canceled, "Anmeldung abgebrochen.", ex);
        return ex switch
        {
            SshAuthenticationException => new SshConnectException(SshErrorKind.Authentication, "Anmeldung fehlgeschlagen – Benutzername oder Passwort falsch.", ex),
            SocketException se => new SshConnectException(SshErrorKind.Network, se.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData => "Host nicht gefunden.",
                SocketError.ConnectionRefused => "Verbindung abgelehnt – läuft auf dem Port ein SSH-Server?",
                SocketError.TimedOut => "Zeitüberschreitung beim Verbinden.",
                _ => $"Netzwerkfehler: {se.Message}",
            }, ex),
            SshOperationTimeoutException => new SshConnectException(SshErrorKind.Network, "Zeitüberschreitung beim Verbinden.", ex),
            SshConnectionException => new SshConnectException(SshErrorKind.Network, $"Verbindung fehlgeschlagen: {ex.Message}", ex),
            ObjectDisposedException => new SshConnectException(SshErrorKind.Canceled, "Verbindungsaufbau abgebrochen.", ex),
            _ => new SshConnectException(SshErrorKind.Other, ex.Message, ex),
        };
    }

    private void ReadLoop()
    {
        var buffer = new byte[32 * 1024];
        string? error = null;
        try
        {
            while (_stream is { } stream)
            {
                var n = stream.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                DataReceived?.Invoke(buffer.AsMemory(0, n));
            }
        }
        catch (Exception ex) when (ex is SshException or ObjectDisposedException or IOException or SocketException or InvalidOperationException)
        {
            if (Volatile.Read(ref _closed) == 0) error = ex.Message;
        }
        OnClosed(error);
    }

    private void OnClosed(string? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Closed?.Invoke(error);
    }
}
