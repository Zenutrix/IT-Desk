using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
namespace ITDesk.Protocols.Rdp;

/// <summary>
/// Low-Level-Tastatur-Hook (wie mstsc): fängt Windows-Taste, Alt+Tab, Alt+Esc, Strg+Esc und Alt+Leertaste ab,
/// bevor Windows sie verarbeitet, und schickt sie an die RDP-Sitzung. Nur aktiv, solange die RDP-Ansicht
/// den Fokus hat und die Sitzung es erlaubt; läuft auf dem UI-Thread (dessen Nachrichtenschleife den Hook bedient).
/// </summary>
public static unsafe partial class RdpKeyboardHook
{
    private const int WhKeyboardLl = 13;
    private const int HcAction = 0;
    private const uint LlkhfExtended = 0x01, LlkhfAltDown = 0x20, LlkhfUp = 0x80;

    private static nint _hook;
    private static object? _owner;
    private static Action<RdpScancode, bool>? _send;
    private static readonly HashSet<uint> Swallowed = []; // abgefangene, noch gedrückte Tasten

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    /// <summary>Hook für <paramref name="owner"/> einschalten; abgefangene Tasten gehen an <paramref name="send"/> (Taste, gedrückt).</summary>
    [SupportedOSPlatform("windows")]
    public static void Activate(object owner, Action<RdpScancode, bool> send)
    {
        _owner = owner;
        _send = send;
        if (_hook != 0) return;
        _hook = SetWindowsHookExW(WhKeyboardLl, &HookProc, GetModuleHandleW(null), 0);
    }

    [SupportedOSPlatform("windows")]
    public static void Deactivate(object owner)
    {
        if (!ReferenceEquals(_owner, owner)) return;
        _owner = null;
        _send = null;
        Swallowed.Clear();
        if (_hook == 0) return;
        UnhookWindowsHookEx(_hook);
        _hook = 0;
    }

    /// <summary>Soll die Taste an den Server statt an Windows gehen?</summary>
    public static bool ShouldCapture(uint vk, bool altDown, bool ctrlDown) => vk switch
    {
        0x5B or 0x5C => true,                 // linke/rechte Windows-Taste
        0x09 => altDown,                      // Alt+Tab
        0x1B => altDown || ctrlDown,          // Alt+Esc, Strg+Esc, Strg+Umschalt+Esc
        0x20 => altDown,                      // Alt+Leertaste (Fenstermenü)
        _ => false,
    };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint HookProc(int code, nint wParam, nint lParam)
    {
        try
        {
            if (code == HcAction && _send is { } send)
            {
                var info = (KbdLlHookStruct*)lParam;
                var up = (info->Flags & LlkhfUp) != 0;
                var vk = info->VkCode;
                bool capture;
                if (up) capture = Swallowed.Remove(vk); // nur loslassen, was wir auch gedrückt abgefangen haben
                else
                {
                    var altDown = (info->Flags & LlkhfAltDown) != 0;
                    var ctrlDown = (GetAsyncKeyState(0x11) & 0x8000) != 0;
                    capture = ShouldCapture(vk, altDown, ctrlDown);
                    if (capture) Swallowed.Add(vk);
                }
                if (capture)
                {
                    send(new RdpScancode((byte)info->ScanCode, (info->Flags & LlkhfExtended) != 0), !up);
                    return 1;
                }
            }
        }
        catch (Exception)
        {
            // Ein Hook darf nie werfen – im Zweifel an Windows durchreichen.
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SetWindowsHookExW(int idHook, delegate* unmanaged[Stdcall]<int, nint, nint, nint> lpfn, nint hMod, uint dwThreadId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(nint hhk);

    [LibraryImport("user32.dll")]
    private static partial nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int vKey);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? lpModuleName);
}
