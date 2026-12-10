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
    /// <summary>
    /// Herunterladen über eine Teildatei (<see cref="PartialTransfer"/>). Bricht es ab, bleibt die Teildatei liegen;
    /// mit <paramref name="resume"/> setzt der nächste Versuch dort fort.
    /// </summary>
    Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct, bool resume = false);

    /// <summary>Hochladen; mit <paramref name="resume"/> wird an eine kleinere entfernte Datei angehängt (Fortsetzen).</summary>
    Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct, bool resume = false);

    /// <summary>Größe einer entfernten Datei in Bytes, null wenn sie nicht existiert oder nicht ermittelbar ist.</summary>
    Task<long?> GetSizeAsync(string path, CancellationToken ct = default);
    Task CreateDirectoryAsync(string path, CancellationToken ct = default);
    Task RenameAsync(string from, string to, CancellationToken ct = default);
    Task DeleteAsync(RemoteFile file, CancellationToken ct = default);

    /// <summary>Rechte setzen (chmod), z. B. 0644: SFTP direkt, SCP-Rückfall über <c>chmod</c>, FTP über <c>SITE CHMOD</c>.</summary>
    Task ChangePermissionsAsync(string path, short mode, CancellationToken ct = default);
}

/// <summary>
/// Teildateien für fortsetzbare Downloads: Es wird in „Ziel.itdesk-part“ geschrieben und erst am Ende umbenannt.
/// So entsteht nie eine halbe Zieldatei, und ein abgebrochener Download kann dort weitermachen.
/// </summary>
public static class PartialTransfer
{
    public const string Suffix = ".itdesk-part";

    public static string PartPath(string localPath) => localPath + Suffix;

    /// <summary>Ab hier fortsetzen: Länge der Teildatei, wenn sie nicht größer als die Quelle ist; sonst neu beginnen.</summary>
    public static long DownloadOffset(string localPath, long? remoteSize)
    {
        if (remoteSize is not { } size) return 0;
        var part = new FileInfo(PartPath(localPath));
        return part.Exists && part.Length <= size ? part.Length : 0;
    }

    /// <summary>Hochladen fortsetzen: entfernte Länge, wenn sie nicht größer als die lokale Datei ist; sonst neu beginnen.</summary>
    public static long UploadOffset(long localLength, long? remoteSize) =>
        remoteSize is { } size && size <= localLength ? size : 0;

    /// <summary>Beim Fortsetzen eines Ordners: Datei ist schon vollständig da (gleiche Größe, keine Teildatei).</summary>
    public static bool IsComplete(string localPath, long remoteSize)
    {
        var target = new FileInfo(localPath);
        return target.Exists && target.Length == remoteSize && !File.Exists(PartPath(localPath));
    }

    /// <summary>Teildatei öffnen: bei Offset 0 neu anlegen, sonst anhängen.</summary>
    public static FileStream OpenPart(string localPath, long offset) => offset > 0
        ? new FileStream(PartPath(localPath), FileMode.Append, FileAccess.Write, FileShare.None, 81920, true)
        : new FileStream(PartPath(localPath), FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

    /// <summary>Download fertig: Teildatei wird zur Zieldatei.</summary>
    public static void Complete(string localPath) => File.Move(PartPath(localPath), localPath, overwrite: true);

    public static void Discard(string localPath)
    {
        try { File.Delete(PartPath(localPath)); } catch (IOException) { /* evtl. gesperrt */ }
    }

    /// <summary>Alle Teildateien unterhalb eines Ordners löschen (abgebrochener Ordner-Download wird verworfen).</summary>
    public static void DiscardAll(string localDir)
    {
        if (!Directory.Exists(localDir)) return;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var f in Directory.EnumerateFiles(localDir, "*" + Suffix, options))
            try { File.Delete(f); } catch (IOException) { /* best effort */ }
    }

    /// <summary>Kopieren mit Fortschritt; <paramref name="start"/> = bereits vorhandener Teil.</summary>
    public static async Task CopyAsync(Stream from, Stream to, IProgress<long>? progress, long start, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var total = start;
        progress?.Report(total);
        int n;
        while ((n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            total += n;
            progress?.Report(total);
        }
        await to.FlushAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Ordner-Übertragungen für alle Dateibrowser-Protokolle, aufgebaut auf den Grundoperationen.</summary>
public static class RemoteFileSystemExtensions
{
    /// <summary>Lokalen Ordner samt Inhalt hochladen (Verknüpfungen/Links werden übersprungen). Fortschritt in Bytes über alles.</summary>
    public static async Task UploadDirectoryAsync(this IRemoteFileSystem fs, string localDir, string remoteDir, IProgress<long>? progress, CancellationToken ct, bool resume = false)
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
                    await fs.UploadAsync(item.FullName, target, new Relay(n => progress?.Report(start + n)), ct, resume).ConfigureAwait(false);
                    done = start + ((FileInfo)item).Length;
                    progress?.Report(done);
                }
            }
        }
    }

    /// <summary>Entfernten Ordner samt Inhalt in einen lokalen Ordner laden (Links werden nicht verfolgt). Liefert die Zahl der Dateien.</summary>
    public static async Task<int> DownloadDirectoryAsync(this IRemoteFileSystem fs, string remoteDir, string localDir, IProgress<long>? progress, CancellationToken ct, bool resume = false)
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
                    // Fortsetzen: schon vollständige Dateien überspringen, angefangene ab der Teildatei weiterladen.
                    if (!(resume && PartialTransfer.IsComplete(target, f.Size)))
                        await fs.DownloadAsync(f.FullPath, target, new Relay(n => progress?.Report(start + n)), ct, resume).ConfigureAwait(false);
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

    // Fortschritt direkt weiterreichen (Progress<T> würde in den Synchronisationskontext posten und Werte vertauschen).
    private sealed class Relay(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private static async Task<bool> DirectoryExistsAsync(IRemoteFileSystem fs, string path, CancellationToken ct)
    {
        try { await fs.ListAsync(path, ct).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }
}
