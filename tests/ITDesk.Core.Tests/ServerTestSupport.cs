using ITDesk.Data.PostgreSql;
using ITDesk.Data.Server;
using ITDesk.Data.SqlServer;

namespace ITDesk.Core.Tests;

/// <summary>Testdatenbank auf einem echten Server; jeder Test bekommt eine eigene, danach gelöschte Datenbank.</summary>
public interface ITestServer : IAsyncDisposable
{
    string Host { get; }
    int Port { get; }
    string SuperPassword { get; }
    int ClientSchema { get; }
    IServerProvider Provider { get; }

    /// <summary>Profil mit dem Einrichtungskonto (postgres bzw. sa).</summary>
    ServerProfile Setup { get; }

    /// <summary>Eindeutiger Login-Name für diesen Test.</summary>
    string Login(string name);

    /// <summary>Leere Datenbank ohne IT-Desk-Schema anlegen.</summary>
    Task CreateEmptyDatabaseAsync();

    /// <summary>Zählt Ordner direkt per SQL als Client mit dem angegebenen Schema-Stand (Versionssperre).</summary>
    Task<long> CountFoldersAsync(string login, string password, int clientSchema);

    /// <summary>SQL mit dem Einrichtungskonto in der Testdatenbank ausführen (z. B. um eine Manipulation zu simulieren).</summary>
    Task ExecAsSuperAsync(string sql);

    /// <summary>Verbindung mit dem Einrichtungskonto zur Testdatenbank (wie der Backup-Dienst sie nutzt).</summary>
    Task<System.Data.Common.DbConnection> OpenSuperAsync();

    /// <summary>Datenbank nur bis zu einem älteren Schema-Stand einrichten (alte Installation nachstellen).</summary>
    Task SetUpSchemaAsync(int upToVersion);
}

public static class ServerTestEnvironment
{
    // Lokale Kopien (Offline-Cache) der Tests nicht im Benutzerprofil ablegen.
    public static readonly string CacheDir = Path.Combine(Path.GetTempPath(), $"itdesk-test-cache-{Environment.ProcessId}");

    private static int _initialized;

    public static void Init()
    {
        if (Interlocked.Exchange(ref _initialized, 1) == 1) return;
        Environment.SetEnvironmentVariable("ITDESK_CACHE_DIR", CacheDir);
        Environment.SetEnvironmentVariable("ITDESK_CERT_DIR", Path.Combine(CacheDir, "certs"));
        ServerProviders.Register(PgProvider.Instance);
        ServerProviders.Register(SqlProvider.Instance);
    }

    public static ServerProfile As(this ITestServer server, string login) => server.Setup with { Username = login };

    public static string ReadEnv(string folder, string key)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ITDesk.slnx"))) dir = dir.Parent;
        var env = Path.Combine(dir?.FullName ?? ".", "tools", folder, ".env");
        foreach (var line in File.ReadAllLines(env))
            if (line.StartsWith(key + "=", StringComparison.Ordinal)) return line[(key.Length + 1)..].Trim();
        throw new InvalidOperationException($"{key} fehlt in tools/{folder}/.env");
    }

    /// <summary>
    /// Nur die lokalen Kopien dieses Tests löschen. Server-Tests verschiedener Klassen laufen parallel; das ganze
    /// Verzeichnis zu löschen, nähme einem laufenden Test seine Kopie weg.
    /// </summary>
    public static void CleanCache(ITestServer server, IEnumerable<string> logins)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var login in logins.Distinct(StringComparer.Ordinal))
        {
            var path = LocalCache.PathFor(server.As(login));
            if (Path.GetDirectoryName(path) is not { } dir || !Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, Path.GetFileName(path) + "*"))
            {
                try { File.Delete(file); }
                catch (IOException) { /* noch geöffnet: Rest räumt das Temp-Verzeichnis */ }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}

/// <summary>TCP-Weiterleitung zum Testserver, die sich ab- und wieder einschalten lässt (simuliert einen Serverausfall).</summary>
public sealed class TcpProxy : IAsyncDisposable
{
    private readonly List<System.Net.Sockets.TcpClient> _open = [];
    private readonly string _host;
    private readonly int _upstreamPort;
    private System.Net.Sockets.TcpListener? _listener;

    private TcpProxy(string host, int port)
    {
        _host = host;
        _upstreamPort = port;
    }

    public int Port { get; private set; }

    public static TcpProxy Start(string host, int port)
    {
        var proxy = new TcpProxy(host, port);
        proxy.Resume();
        return proxy;
    }

    public void Resume()
    {
        _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, Port);
        _listener.Start();
        Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
        var listener = _listener;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch (Exception) { return; }
                var upstream = new System.Net.Sockets.TcpClient();
                try { await upstream.ConnectAsync(_host, _upstreamPort); }
                catch (Exception) { client.Dispose(); continue; }
                lock (_open) _open.AddRange([client, upstream]);
                _ = PumpAsync(client, upstream);
                _ = PumpAsync(upstream, client);
            }
        });
    }

    /// <summary>Server „weg“: keine neuen Verbindungen, bestehende werden getrennt.</summary>
    public void Stop()
    {
        _listener?.Stop();
        _listener = null;
        lock (_open)
        {
            foreach (var c in _open) c.Dispose();
            _open.Clear();
        }
    }

    private static async Task PumpAsync(System.Net.Sockets.TcpClient from, System.Net.Sockets.TcpClient to)
    {
        try { await from.GetStream().CopyToAsync(to.GetStream()); }
        catch (Exception) { /* getrennt */ }
        from.Dispose();
        to.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }
}
