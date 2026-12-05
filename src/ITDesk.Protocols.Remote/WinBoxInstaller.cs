using System.IO.Compression;

namespace ITDesk.Protocols.Remote;

/// <summary>
/// Lädt WinBox vom offiziellen MikroTik-Server und legt es im Benutzerordner von IT-Desk ab (keine Administratorrechte nötig):
/// Windows <c>%LOCALAPPDATA%\IT-Desk\Tools\WinBox</c>, Linux <c>~/.local/share/IT-Desk/Tools/WinBox</c>.
/// macOS liefert ein DMG, das der Benutzer selbst installiert – dort gibt es keine automatische Installation.
/// </summary>
public static class WinBoxInstaller
{
    /// <summary>Nur von diesem Server wird geladen.</summary>
    public const string AllowedHost = "download.mikrotik.com";

    /// <summary>Obergrenze für den Download (WinBox ist rund 20–40 MB).</summary>
    public const long MaxDownloadBytes = 200L * 1024 * 1024;

    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    public static string InstallDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IT-Desk", "Tools", "WinBox");

    /// <summary>Ist die Adresse ein erlaubter Download (https, MikroTik-Server, ZIP)?</summary>
    public static bool IsAllowedUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && string.Equals(uri.Host, AllowedHost, StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    /// <summary>Herunterladen, entpacken, ausführbar machen. Liefert den Pfad zur WinBox-Datei.</summary>
    public static async Task<string> InstallAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!IsSupported) throw new PlatformNotSupportedException("Unter macOS bitte das DMG von MikroTik selbst installieren.");
        var url = WinBoxLauncher.DownloadUrl;
        if (!IsAllowedUrl(url)) throw new InvalidOperationException("Unerwartete Download-Adresse.");

        var temp = Path.Combine(Path.GetTempPath(), $"itdesk-winbox-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var zip = Path.Combine(temp, "winbox.zip");
            progress?.Report("WinBox wird bei MikroTik heruntergeladen …");
            using (var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(5) })
            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxDownloadBytes) throw new InvalidDataException("Die Datei ist unerwartet groß.");
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = File.Create(zip);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > MaxDownloadBytes) throw new InvalidDataException("Die Datei ist unerwartet groß.");
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    progress?.Report($"WinBox wird heruntergeladen … {total / (1024 * 1024)} MB");
                }
            }

            progress?.Report("WinBox wird entpackt …");
            // Neben dem Zielordner entpacken (gleiches Laufwerk), erst danach die alte Version ersetzen.
            var dir = InstallDirectory;
            var staging = dir + ".neu-" + Guid.NewGuid().ToString("N")[..8];
            Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
            try
            {
                // ExtractToDirectory weist Pfade außerhalb des Zielordners ab („Zip Slip“).
                await Task.Run(() => ZipFile.ExtractToDirectory(zip, staging), ct);
                var exe = FindExecutable(staging) ?? throw new InvalidDataException("Im Download wurde keine WinBox-Datei gefunden.");
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                Directory.Move(Path.GetDirectoryName(exe)!, dir);
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
            var installed = FindExecutable(dir) ?? throw new InvalidDataException("WinBox konnte nicht abgelegt werden.");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(installed, File.GetUnixFileMode(installed) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute);
            progress?.Report("WinBox ist installiert.");
            return installed;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>WinBox-Datei im entpackten Ordner (auch in einem Unterordner).</summary>
    public static string? FindExecutable(string folder)
    {
        var name = OperatingSystem.IsWindows() ? "WinBox.exe" : "WinBox";
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .FirstOrDefault(f => string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
    }
}
