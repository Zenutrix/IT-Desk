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
}
