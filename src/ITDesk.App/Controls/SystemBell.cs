using System.Runtime.InteropServices;

namespace ITDesk.App.Controls;

/// <summary>Systemton für die Terminal-Glocke (Windows: Standard-Hinweiston; sonst ohne Ton).</summary>
internal static class SystemBell
{
    public static void Ring()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { _ = MessageBeep(0 /* MB_OK: Standardton */); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { /* kein Ton */ }
    }

    // Klassisches DllImport (ohne unsicheren Code), nur blittbare Typen.
    [DllImport("user32.dll", EntryPoint = "MessageBeep")]
    private static extern int MessageBeep(uint type);
}
