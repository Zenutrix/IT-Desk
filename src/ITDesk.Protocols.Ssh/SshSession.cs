using System.Net.Sockets;
using ITDesk.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace ITDesk.Protocols.Ssh;

/// <summary>Privater Schlüssel aus der Bibliothek (Text + Passphrase).</summary>
public sealed record SshKeyMaterial(string PrivateKey, string? Passphrase);

public sealed record SshConnectOptions(string Host, int Port, string Username, string? Password)
{
    /// <summary>Schlüssel aus der Bibliothek der Datenquelle (werden zuerst probiert).</summary>
    public IReadOnlyList<SshKeyMaterial> Keys { get; init; } = [];

    /// <summary>Schlüssel aus dem laufenden SSH-Agent anbieten.</summary>
    public bool UseAgent { get; init; }

    /// <summary>Verbindung über diesen Jump-Host (ProxyJump) aufbauen.</summary>
    public SshConnectOptions? Jump { get; init; }

    public IReadOnlyList<PortForward> Forwards { get; init; } = [];
}

/// <summary>Rückfrage des Servers (keyboard-interactive, z. B. Einmalcode).</summary>
public sealed record SshPrompt(string Host, string Instruction, string Prompt, bool Echo);

public enum SshErrorKind { Authentication, HostKeyRejected, Network, Canceled, Other }

public sealed class SshConnectException(SshErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public SshErrorKind Kind { get; } = kind;
}

/// <summary>
/// Gemeinsamer Verbindungsaufbau für Terminal (<see cref="SshSession"/>) und Dateiübertragung (<see cref="SftpSession"/>):
/// Host-Schlüsselprüfung, Anmeldung (Bibliothek, Agent, Standardschlüssel, Passwort, Rückfragen), Jump-Host, Fehlertexte.
/// </summary>
public abstract class SshConnectionBase : IDisposable
{
    private SshClient? _jumpClient;
    private ForwardedPortLocal? _jumpTunnel;
    private string _stage = "";
    private bool _hostKeyRejected;
    private bool _promptCanceled;

    /// <summary>Prüft den Host-Schlüssel; true = vertrauen. Wird auf einem Hintergrund-Thread aufgerufen.</summary>
    public Func<HostKeyInfo, Task<bool>>? VerifyHostKey { get; set; }

    /// <summary>Beantwortet Rückfragen des Servers; null = abgebrochen.</summary>
    public Func<SshPrompt, Task<string?>>? Prompt { get; set; }

    /// <summary>Unverschlüsselte Standardschlüssel aus ~/.ssh probieren (wie OpenSSH).</summary>
    public bool UseDefaultKeys { get; set; } = true;

    /// <summary>Hinweise während des Aufbaus (Jump-Host, Weiterleitungen) – für die Statuszeile.</summary>
    public event Action<string, bool>? Info;

    protected void RaiseInfo(string text, bool warning) => Info?.Invoke(text, warning);

    /// <summary>Client (ggf. über Jump-Host) aufbauen und verbinden; <paramref name="afterConnect"/> läuft noch im Hintergrund-Thread.</summary>
    protected async Task<T> ConnectClientAsync<T>(SshConnectOptions options, Func<ConnectionInfo, T> create, Action<T>? afterConnect, CancellationToken ct)
        where T : BaseClient
    {
        ArgumentNullException.ThrowIfNull(options);
        var host = Unbracket(options.Host);
        T? client = null;

        try
        {
            // Über Jump-Host: erst den Jump-Host verbinden, dann einen lokalen Tunnel zum Ziel öffnen.
            string connectHost = host;
            int connectPort = options.Port;
            if (options.Jump is { } jump)
            {
                var jumpHost = Unbracket(jump.Host);
                _stage = $"Jump-Host {jumpHost}: ";
                var jc = new SshClient(BuildConnectionInfo(jumpHost, jump.Port, jump));
                jc.KeepAliveInterval = TimeSpan.FromSeconds(30);
                jc.HostKeyReceived += (_, e) => OnHostKey(jumpHost, jump.Port, e);
                _jumpClient = jc;
                using (ct.Register(jc.Dispose)) await Task.Run(jc.Connect, ct).ConfigureAwait(false);

                var tunnel = new ForwardedPortLocal("127.0.0.1", 0, host, (uint)options.Port);
                jc.AddForwardedPort(tunnel);
                tunnel.Start();
                _jumpTunnel = tunnel;
                connectHost = "127.0.0.1";
                connectPort = (int)tunnel.BoundPort;
                Info?.Invoke($"Über Jump-Host {jumpHost} verbunden.", false);
            }

            _stage = "";
            client = create(BuildConnectionInfo(connectHost, connectPort, options));
            client.KeepAliveInterval = TimeSpan.FromSeconds(30);
            // Host-Schlüssel immer gegen das eigentliche Ziel prüfen (nicht gegen den lokalen Tunnel).
            client.HostKeyReceived += (_, e) => OnHostKey(host, options.Port, e);

            var c = client;
            using var reg = ct.Register(c.Dispose);
            await Task.Run(() =>
            {
                c.Connect();
                afterConnect?.Invoke(c);
            }, ct).ConfigureAwait(false);
            return client;
        }
        catch (Exception ex)
        {
            client?.Dispose();
            DisposeJump();
            throw Translate(ex, ct);
        }
    }

    public abstract void Dispose();

    protected void DisposeJump()
    {
        try { _jumpTunnel?.Stop(); } catch (Exception) { /* beim Schließen egal */ }
        _jumpTunnel?.Dispose();
        try { _jumpClient?.Disconnect(); } catch (Exception) { /* beim Schließen egal */ }
        _jumpClient?.Dispose();
        _jumpTunnel = null;
        _jumpClient = null;
    }

    protected static string Unbracket(string host) => host.Trim().TrimStart('[').TrimEnd(']');

    private ConnectionInfo BuildConnectionInfo(string host, int port, SshConnectOptions o)
    {
        var methods = new List<AuthenticationMethod>();

        var keySources = new List<IPrivateKeySource>();
        foreach (var k in o.Keys)
        {
            try { keySources.Add(SshKeyTools.Load(k.PrivateKey, k.Passphrase)); }
            catch (Exception ex) { Info?.Invoke($"Schlüssel aus der Bibliothek nicht lesbar: {ex.Message}", true); }
        }
        if (o.UseAgent)
        {
            if (SshAgent.CreateKeySource() is { } agent) keySources.Add(agent);
            else Info?.Invoke("Kein SSH-Agent mit Schlüsseln gefunden.", true);
        }
        if (UseDefaultKeys) keySources.AddRange(LoadDefaultKeys());
        if (keySources.Count > 0) methods.Add(new PrivateKeyAuthenticationMethod(o.Username, [.. keySources]));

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

        return new ConnectionInfo(host, port, o.Username, [.. methods])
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
        var result = TranslateCore(ex, ct);
        return _stage.Length == 0 ? result : new SshConnectException(result.Kind, _stage + result.Message, ex);
    }

    private SshConnectException TranslateCore(Exception ex, CancellationToken ct)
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
}

/// <summary>
/// Interaktive SSH-Sitzung mit Pseudo-Terminal. Daten kommen auf einem Hintergrund-Thread über
/// <see cref="DataReceived"/>; <see cref="Send"/> und <see cref="Resize"/> sind threadsicher.
/// </summary>
public sealed class SshSession : SshConnectionBase
{
    private readonly Lock _writeLock = new();
    private SshClient? _client;
    private ShellStream? _stream;
    private int _closed;
    private bool _started;

    public bool IsConnected => _client?.IsConnected == true && Volatile.Read(ref _closed) == 0;

    /// <summary>Empfangene Bytes (Puffer wird wiederverwendet – sofort verarbeiten).</summary>
    public event Action<ReadOnlyMemory<byte>>? DataReceived;

    /// <summary>Die Verbindung wurde beendet; Argument ist ein Fehlertext oder null bei regulärem Ende.</summary>
    public event Action<string?>? Closed;

    public async Task ConnectAsync(SshConnectOptions options, int columns, int rows, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (_started) throw new InvalidOperationException("Die Sitzung wurde bereits gestartet.");
        _started = true;

        var client = await ConnectClientAsync(options, ci => new SshClient(ci),
            c => _stream = c.CreateShellStream("xterm-256color", (uint)columns, (uint)rows, 0, 0, 64 * 1024), ct).ConfigureAwait(false);
        _client = client;

        StartForwards(client, options.Forwards);

        var reader = new Thread(ReadLoop) { IsBackground = true, Name = $"SSH {Unbracket(options.Host)}" };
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

    public override void Dispose()
    {
        Interlocked.Exchange(ref _closed, 1);
        try { _stream?.Dispose(); } catch (Exception) { /* beim Schließen egal */ }
        try { _client?.Disconnect(); } catch (Exception) { /* beim Schließen egal */ }
        _client?.Dispose();
        _stream = null;
        _client = null;
        DisposeJump();
    }

    /// <summary>Port-Weiterleitungen starten; Fehler einzelner Weiterleitungen beenden die Sitzung nicht.</summary>
    private void StartForwards(SshClient client, IReadOnlyList<PortForward> forwards)
    {
        foreach (var f in forwards)
        {
            try
            {
                ForwardedPort port = f.Kind switch
                {
                    PortForwardKind.Dynamic => new ForwardedPortDynamic(f.BindAddress, (uint)f.ListenPort),
                    PortForwardKind.Remote => new ForwardedPortRemote(f.BindAddress, (uint)f.ListenPort, f.TargetHost!, (uint)f.TargetPort!.Value),
                    _ => new ForwardedPortLocal(f.BindAddress, (uint)f.ListenPort, f.TargetHost!, (uint)f.TargetPort!.Value),
                };
                port.Exception += (_, e) => RaiseInfo($"Weiterleitung {f}: {e.Exception.Message}", true);
                client.AddForwardedPort(port);
                port.Start();
                RaiseInfo($"Weiterleitung aktiv: {f}", false);
            }
            catch (Exception ex)
            {
                RaiseInfo($"Weiterleitung {f} fehlgeschlagen: {ex.Message}", true);
            }
        }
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
