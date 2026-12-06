namespace ITDesk.App.Services;

/// <summary>
/// Ordner für Einstellungen, gemerkte Passwörter und den zweiten Faktor. Standard: <c>%APPDATA%\IT-Desk</c> bzw.
/// <c>%LOCALAPPDATA%\IT-Desk</c>. Nur Debug-Builds: <c>ITDESK_PROFILE_DIR</c> lenkt alles in einen eigenen Ordner um
/// (Screenshot-Modus, Tests ohne das echte Profil). Release-Builds ignorieren die Variable.
/// </summary>
public static class DevProfile
{
    public static string Directory(Environment.SpecialFolder folder)
    {
#if DEBUG
        if (Environment.GetEnvironmentVariable("ITDESK_PROFILE_DIR") is { Length: > 0 } dir) return dir;
#endif
        return Path.Combine(Environment.GetFolderPath(folder), "IT-Desk");
    }
}
