namespace ITDesk.Protocols.Ssh;

/// <summary>
/// Gemeinsame Schnittstelle des Dateibrowsers: SFTP, Rückfall über die Shell (Server ohne SFTP-Subsystem) und FTP/FTPS.
/// Pfade immer mit „/“ (siehe <see cref="RemotePath"/>).
/// </summary>
public interface IRemoteFileSystem : IDisposable
{
    /// <summary>Kurzname für Titel und Status, z. B. „SFTP“, „SCP“, „FTPS“.</summary>
    string Protocol { get; }
    bool IsConnected { get; }
    string HomeDirectory { get; }
    Task<IReadOnlyList<RemoteFile>> ListAsync(string path, CancellationToken ct = default);
    Task<string> ResolveAsync(string path, CancellationToken ct = default);
    Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct);
    Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct);
    Task CreateDirectoryAsync(string path, CancellationToken ct = default);
    Task RenameAsync(string from, string to, CancellationToken ct = default);
    Task DeleteAsync(RemoteFile file, CancellationToken ct = default);

    /// <summary>Rechte setzen (chmod), z. B. 0644. Nur SFTP; die anderen Protokolle melden „nicht unterstützt“.</summary>
    Task ChangePermissionsAsync(string path, short mode, CancellationToken ct = default) =>
        Task.FromException(new NotSupportedException($"Rechte ändern ist über {Protocol} nicht möglich, nur über SFTP."));
}

/// <summary>Ordner-Übertragungen für alle Dateibrowser-Protokolle, aufgebaut auf den Grundoperationen.</summary>
public static class RemoteFileSystemExtensions
{
    /// <summary>Lokalen Ordner samt Inhalt hochladen (Verknüpfungen/Links werden übersprungen). Fortschritt in Bytes über alles.</summary>
    public static async Task UploadDirectoryAsync(this IRemoteFileSystem fs, string localDir, string remoteDir, IProgress<long>? progress, CancellationToken ct)
    {
        long done = 0;
        await UploadDirCore(new DirectoryInfo(localDir), remoteDir).ConfigureAwait(false);

        async Task UploadDirCore(DirectoryInfo dir, string remote)
        {
            if (!await DirectoryExistsAsync(fs, remote, ct).ConfigureAwait(false)) await fs.CreateDirectoryAsync(remote, ct).ConfigureAwait(false);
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
                    await fs.UploadAsync(item.FullName, target, new Progress<long>(n => progress?.Report(start + n)), ct).ConfigureAwait(false);
                    done = start + ((FileInfo)item).Length;
                    progress?.Report(done);
                }
            }
        }
    }

    /// <summary>Entfernten Ordner samt Inhalt in einen lokalen Ordner laden (Links werden nicht verfolgt). Liefert die Zahl der Dateien.</summary>
    public static async Task<int> DownloadDirectoryAsync(this IRemoteFileSystem fs, string remoteDir, string localDir, IProgress<long>? progress, CancellationToken ct)
    {
        long done = 0;
        var count = 0;
        await DownloadDirCore(remoteDir, localDir, 0).ConfigureAwait(false);
        return count;

        async Task DownloadDirCore(string remote, string local, int depth)
        {
            if (depth > 64) throw new IOException("Verzeichnisstruktur zu tief.");
            Directory.CreateDirectory(local);
            foreach (var f in await fs.ListAsync(remote, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (f.IsSymlink || !RemotePath.IsValidName(f.Name)) continue;
                var target = Path.Combine(local, RemotePath.SafeLocalName(f.Name));
                if (f.IsDirectory) await DownloadDirCore(f.FullPath, target, depth + 1).ConfigureAwait(false);
                else
                {
                    var start = done;
                    await fs.DownloadAsync(f.FullPath, target, new Progress<long>(n => progress?.Report(start + n)), ct).ConfigureAwait(false);
                    done = start + f.Size;
                    count++;
                    progress?.Report(done);
                }
            }
        }
    }

    /// <summary>Gesamtgröße eines entfernten Ordners (ohne Links).</summary>
    public static Task<long> RemoteSizeAsync(this IRemoteFileSystem fs, string remoteDir, CancellationToken ct = default) =>
        SizeCore(fs, remoteDir, 0, ct);

    private static async Task<long> SizeCore(IRemoteFileSystem fs, string remoteDir, int depth, CancellationToken ct)
    {
        // Gleiche Tiefengrenze wie beim Herunterladen, damit ein Server keine Endlosrekursion auslöst.
        if (depth > 64) throw new IOException("Verzeichnisstruktur zu tief.");
        long total = 0;
        foreach (var f in await fs.ListAsync(remoteDir, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (f.IsSymlink || !RemotePath.IsValidName(f.Name)) continue;
            total += f.IsDirectory ? await SizeCore(fs, f.FullPath, depth + 1, ct).ConfigureAwait(false) : f.Size;
        }
        return total;
    }

    private static async Task<bool> DirectoryExistsAsync(IRemoteFileSystem fs, string path, CancellationToken ct)
    {
        try { await fs.ListAsync(path, ct).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }
}
