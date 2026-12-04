using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace ITDesk.Protocols.Ssh;

/// <summary>Eintrag eines entfernten Verzeichnisses.</summary>
public sealed record RemoteFile(string Name, string FullPath, bool IsDirectory, bool IsSymlink, long Size, DateTime Modified, string Permissions);

/// <summary>Pfade auf dem Server (immer „/“ als Trenner, unabhängig vom lokalen System).</summary>
public static class RemotePath
{
    public static string Combine(string dir, string name)
    {
        if (string.IsNullOrEmpty(dir)) return name;
        return dir.EndsWith('/') ? dir + name : dir + "/" + name;
    }

    public static string Parent(string path)
    {
        if (string.IsNullOrEmpty(path) || path == "/") return "/";
        var p = path.TrimEnd('/');
        var i = p.LastIndexOf('/');
        return i <= 0 ? "/" : p[..i];
    }

    /// <summary>Gültiger Datei-/Ordnername für den Server (kein Pfadtrenner, nicht „.“/„..“).</summary>
    public static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name is not "." and not ".." && !name.Contains('/') && !name.Contains('\0');

    /// <summary>Entfernter Dateiname → sicherer lokaler Dateiname (keine Pfadbestandteile, keine ungültigen Zeichen).</summary>
    public static string SafeLocalName(string remoteName)
    {
        var name = remoteName.Replace('\\', '/').Split('/')[^1];
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        return name is "" or "." or ".." ? "download" : name;
    }

    /// <summary>Rechte lesen: oktal („755“, „0644“) oder im ls-Format („rwxr-xr-x“, auch mit Typzeichen davor).</summary>
    public static bool TryParseMode(string? text, out short mode)
    {
        mode = 0;
        var s = (text ?? "").Trim();
        if (s.Length is 3 or 4 && s.All(c => c is >= '0' and <= '7'))
        {
            var v = Convert.ToInt32(s, 8);
            if (v > 0x1FF) return false; // Sonderbits (setuid usw.) bewusst nicht
            mode = (short)v;
            return true;
        }
        if (s.Length == 10) s = s[1..];
        if (s.Length != 9) return false;
        const string rwx = "rwxrwxrwx";
        var m = 0;
        for (var i = 0; i < 9; i++)
        {
            if (s[i] == rwx[i]) m |= 1 << (8 - i);
            else if (s[i] != '-') return false;
        }
        mode = (short)m;
        return true;
    }

    /// <summary>„rwxr-xr-x“ bzw. „drwxr-xr-x“ → „755“.</summary>
    public static string ToOctal(string permissions) =>
        TryParseMode(permissions, out var m) ? Convert.ToString(m, 8).PadLeft(3, '0') : "";

    /// <summary>Rechte im ls-Format, z. B. „drwxr-xr-x“.</summary>
    public static string FormatPermissions(bool dir, bool link, int mode)
    {
        Span<char> s = stackalloc char[10];
        s[0] = link ? 'l' : dir ? 'd' : '-';
        const string rwx = "rwxrwxrwx";
        for (var i = 0; i < 9; i++) s[i + 1] = (mode & (1 << (8 - i))) != 0 ? rwx[i] : '-';
        return new string(s);
    }
}

/// <summary>SFTP-Verbindung zum Durchsuchen sowie Hoch- und Herunterladen von Dateien. Alle Methoden laufen im Hintergrund.</summary>
public sealed class SftpSession : SshConnectionBase
{
    private SftpClient? _client;

    public bool IsConnected => _client?.IsConnected == true;

    /// <summary>Startverzeichnis nach der Anmeldung (Home des Benutzers).</summary>
    public string HomeDirectory { get; private set; } = "/";

    public async Task ConnectAsync(SshConnectOptions options, CancellationToken ct = default)
    {
        if (_client is not null) throw new InvalidOperationException("Die Sitzung wurde bereits gestartet.");
        // Weiterleitungen gehören zur Terminal-Sitzung, nicht zur Dateiübertragung.
        _client = await ConnectClientAsync(options with { Forwards = [] }, ci => new SftpClient(ci) { OperationTimeout = TimeSpan.FromSeconds(30) }, null, ct)
            .ConfigureAwait(false);
        HomeDirectory = string.IsNullOrEmpty(_client.WorkingDirectory) ? "/" : _client.WorkingDirectory;
    }

    private SftpClient Client => _client is { IsConnected: true } c ? c : throw new SshConnectionException("Die SFTP-Verbindung ist getrennt.");

    public async Task<IReadOnlyList<RemoteFile>> ListAsync(string path, CancellationToken ct = default)
    {
        var items = new List<RemoteFile>();
        await foreach (var f in Client.ListDirectoryAsync(path, ct).ConfigureAwait(false))
        {
            if (f.Name is "." or "..") continue;
            var isDir = f.IsDirectory;
            if (f.IsSymbolicLink)
            {
                // Verlinkte Verzeichnisse wie Ordner behandeln.
                try { isDir = (await Client.GetAttributesAsync(f.FullName, ct).ConfigureAwait(false)).IsDirectory; }
                catch (SshException) { /* defekter Link */ }
            }
            items.Add(new RemoteFile(f.Name, f.FullName, isDir, f.IsSymbolicLink, isDir ? 0 : f.Length, f.LastWriteTime,
                RemotePath.FormatPermissions(isDir, f.IsSymbolicLink, Mode(f.Attributes))));
        }
        return [.. items.OrderByDescending(i => i.IsDirectory).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static int Mode(SftpFileAttributes a) =>
        (a.OwnerCanRead ? 256 : 0) | (a.OwnerCanWrite ? 128 : 0) | (a.OwnerCanExecute ? 64 : 0) |
        (a.GroupCanRead ? 32 : 0) | (a.GroupCanWrite ? 16 : 0) | (a.GroupCanExecute ? 8 : 0) |
        (a.OthersCanRead ? 4 : 0) | (a.OthersCanWrite ? 2 : 0) | (a.OthersCanExecute ? 1 : 0);

    /// <summary>Absoluten Pfad auflösen (z. B. „~“, relative Eingaben, „..“).</summary>
    public Task<string> ResolveAsync(string path, CancellationToken ct = default) => Task.Run(() =>
    {
        var p = string.IsNullOrWhiteSpace(path) || path.Trim() == "~" ? HomeDirectory : path.Trim();
        if (p.StartsWith("~/", StringComparison.Ordinal)) p = RemotePath.Combine(HomeDirectory, p[2..]);
        var attrs = Client.GetAttributes(p);
        if (!attrs.IsDirectory) throw new SftpPathNotFoundException("Kein Verzeichnis: " + p);
        Client.ChangeDirectory(p);
        return Client.WorkingDirectory;
    }, ct);

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct)
    {
        var tmp = localPath + ".itdesk-part";
        try
        {
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            await using (var rs = await Client.OpenAsync(remotePath, FileMode.Open, FileAccess.Read, ct).ConfigureAwait(false))
                await CopyAsync(rs, fs, progress, ct).ConfigureAwait(false);
            File.Move(tmp, localPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { /* Reste egal */ }
            throw;
        }
    }

    public async Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
    {
        await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        await using var rs = await Client.OpenAsync(remotePath, FileMode.Create, FileAccess.Write, ct).ConfigureAwait(false);
        await CopyAsync(fs, rs, progress, ct).ConfigureAwait(false);
    }

    private static async Task CopyAsync(Stream from, Stream to, IProgress<long>? progress, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        int n;
        while ((n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            total += n;
            progress?.Report(total);
        }
        await to.FlushAsync(ct).ConfigureAwait(false);
    }

    public Task CreateDirectoryAsync(string path, CancellationToken ct = default) => Client.CreateDirectoryAsync(path, ct);

    /// <summary>Rechte setzen (chmod), z. B. 0644.</summary>
    public Task ChangePermissionsAsync(string path, short mode, CancellationToken ct = default) =>
        Task.Run(() => Client.ChangePermissions(path, mode), ct);

    /// <summary>Lokalen Ordner samt Inhalt hochladen (Verknüpfungen/Links werden übersprungen). Fortschritt in Bytes über alles.</summary>
    public async Task UploadDirectoryAsync(string localDir, string remoteDir, IProgress<long>? progress, CancellationToken ct)
    {
        long done = 0;
        await UploadDirCore(new DirectoryInfo(localDir), remoteDir).ConfigureAwait(false);

        async Task UploadDirCore(DirectoryInfo dir, string remote)
        {
            if (!await Client.ExistsAsync(remote, ct).ConfigureAwait(false)) await Client.CreateDirectoryAsync(remote, ct).ConfigureAwait(false);
            foreach (var item in dir.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (item.LinkTarget is not null || (item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (!RemotePath.IsValidName(item.Name)) continue;
                var target = RemotePath.Combine(remote, item.Name);
                if (item is DirectoryInfo sub) await UploadDirCore(sub, target).ConfigureAwait(false);
                else
                {
                    var start = done;
                    await UploadAsync(item.FullName, target, new Progress<long>(n => progress?.Report(start + n)), ct).ConfigureAwait(false);
                    done = start + ((FileInfo)item).Length;
                    progress?.Report(done);
                }
            }
        }
    }

    /// <summary>Gesamtgröße eines lokalen Ordners (für den Fortschritt).</summary>
    public static long LocalSize(string dir)
    {
        long total = 0;
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            total += f.Length;
        return total;
    }

    /// <summary>Entfernten Ordner samt Inhalt in einen lokalen Ordner laden (Links werden nicht verfolgt). Liefert die Zahl der Dateien.</summary>
    public async Task<int> DownloadDirectoryAsync(string remoteDir, string localDir, IProgress<long>? progress, CancellationToken ct)
    {
        long done = 0;
        var count = 0;
        await DownloadDirCore(remoteDir, localDir, 0).ConfigureAwait(false);
        return count;

        async Task DownloadDirCore(string remote, string local, int depth)
        {
            if (depth > 64) throw new IOException("Verzeichnisstruktur zu tief.");
            Directory.CreateDirectory(local);
            foreach (var f in await ListAsync(remote, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (f.IsSymlink) continue;
                var target = Path.Combine(local, RemotePath.SafeLocalName(f.Name));
                if (f.IsDirectory) await DownloadDirCore(f.FullPath, target, depth + 1).ConfigureAwait(false);
                else
                {
                    var start = done;
                    await DownloadAsync(f.FullPath, target, new Progress<long>(n => progress?.Report(start + n)), ct).ConfigureAwait(false);
                    done = start + f.Size;
                    count++;
                    progress?.Report(done);
                }
            }
        }
    }

    /// <summary>Gesamtgröße eines entfernten Ordners (ohne Links).</summary>
    public async Task<long> RemoteSizeAsync(string remoteDir, CancellationToken ct = default)
    {
        long total = 0;
        foreach (var f in await ListAsync(remoteDir, ct).ConfigureAwait(false))
        {
            if (f.IsSymlink) continue;
            total += f.IsDirectory ? await RemoteSizeAsync(f.FullPath, ct).ConfigureAwait(false) : f.Size;
        }
        return total;
    }

    public Task RenameAsync(string from, string to, CancellationToken ct = default) => Client.RenameFileAsync(from, to, ct);

    /// <summary>Datei oder Ordner löschen; Ordner samt Inhalt (Links werden nicht verfolgt).</summary>
    public async Task DeleteAsync(RemoteFile file, CancellationToken ct = default)
    {
        if (file.IsDirectory && !file.IsSymlink)
        {
            foreach (var child in await ListAsync(file.FullPath, ct).ConfigureAwait(false))
                await DeleteAsync(child, ct).ConfigureAwait(false);
            await Client.DeleteDirectoryAsync(file.FullPath, ct).ConfigureAwait(false);
        }
        else
        {
            await Client.DeleteFileAsync(file.FullPath, ct).ConfigureAwait(false);
        }
    }

    public override void Dispose()
    {
        try { _client?.Disconnect(); } catch (Exception) { /* beim Schließen egal */ }
        _client?.Dispose();
        _client = null;
        DisposeJump();
    }
}
