using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ITDesk.Protocols.Console;

/// <summary>
/// Startet ein Kommandozeilenprogramm (kubectl, docker, az, aws, ipmitool …) in einer Windows-Pseudokonsole (ConPTY)
/// und verbindet sie mit dem Terminal-Tab. Passwörter werden nie in der Befehlszeile übergeben, höchstens über
/// Umgebungsvariablen des Kindprozesses (<see cref="Environment"/>).
/// </summary>
/// <summary>Prüfung ohne Plattformbindung (für Aufrufer auf allen Systemen).</summary>
public static class ConPty
{
    /// <summary>Pseudokonsole verfügbar (ab Windows 10 1809).</summary>
    [SupportedOSPlatformGuard("windows")]
    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);
}

[SupportedOSPlatform("windows")]
public sealed partial class PseudoConsoleProcess(string executable, IReadOnlyList<string> arguments, string description) : IConsoleTransport
{
    private IntPtr _pseudoConsole;
    private SafeFileHandle? _inputWrite;
    private SafeFileHandle? _outputRead;
    private FileStream? _input;
    private IntPtr _process;
    private readonly Lock _sendLock = new();
    private bool _disposed;

    /// <summary>Zusätzliche Umgebungsvariablen nur für den Kindprozess (z. B. PGPASSWORD).</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    public string Description => description;

    /// <summary>Pseudokonsole verfügbar (ab Windows 10 1809).</summary>
    public static bool IsSupported => ConPty.IsSupported;

    public event Action<ReadOnlyMemory<byte>>? DataReceived;
    public event Action<string?>? Closed;
    public event Action<string, bool>? Info;

    public Task ConnectAsync(int columns, int rows, CancellationToken ct)
    {
        if (!IsSupported) throw new ConsoleConnectException("Die eingebettete Konsole braucht Windows 10 (1809) oder neuer.");
        if (!CreatePipe(out var inputRead, out var inputWrite, IntPtr.Zero, 0) || !CreatePipe(out var outputRead, out var outputWrite, IntPtr.Zero, 0))
            throw new ConsoleConnectException("Pipes für die Konsole konnten nicht angelegt werden.");

        var hr = CreatePseudoConsole(new Coord((short)Math.Clamp(columns, 2, 500), (short)Math.Clamp(rows, 2, 300)), inputRead, outputWrite, 0, out _pseudoConsole);
        // Die Gegenstücke gehören jetzt der Pseudokonsole.
        inputRead.Dispose();
        outputWrite.Dispose();
        if (hr != 0)
        {
            inputWrite.Dispose();
            outputRead.Dispose();
            throw new ConsoleConnectException($"Die Pseudokonsole konnte nicht erstellt werden (0x{hr:X8}).");
        }
        _inputWrite = inputWrite;
        _outputRead = outputRead;
        _input = new FileStream(inputWrite, FileAccess.Write, 1, false);

        StartProcess();
        Info?.Invoke($"Gestartet: {description}", false);
        var output = new FileStream(outputRead, FileAccess.Read, 1, false);
        _ = Task.Run(() => ReadLoop(output), CancellationToken.None);
        _ = Task.Run(WaitForExit, CancellationToken.None);
        return Task.CompletedTask;
    }

    private unsafe void StartProcess()
    {
        nint size = 0;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var attributes = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                throw new ConsoleConnectException("Prozessattribute konnten nicht angelegt werden.");
            if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributePseudoConsole, _pseudoConsole, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new ConsoleConnectException("Die Pseudokonsole konnte nicht zugeordnet werden.");

            var startup = new StartupInfoEx { AttributeList = attributes };
            startup.StartupInfo.cb = sizeof(StartupInfoEx);
            startup.StartupInfo.dwFlags = StartfUseStdHandles; // keine geerbten Standard-Handles

            var commandLine = WindowsCommandLine.Build(executable, arguments) + "\0";
            var environment = BuildEnvironmentBlock(Environment);
            fixed (char* cmd = commandLine)
            fixed (char* env = environment)
            {
                if (!CreateProcessW(null, cmd, IntPtr.Zero, IntPtr.Zero, false, ExtendedStartupInfoPresent | CreateUnicodeEnvironment,
                        env, null, ref startup, out var info))
                {
                    var error = Marshal.GetLastPInvokeError();
                    throw new ConsoleConnectException(error == 2 ? $"Programm nicht gefunden: {executable}" : $"Programm konnte nicht gestartet werden (Fehler {error}).");
                }
                _process = info.hProcess;
                CloseHandle(info.hThread);
            }
        }
        finally
        {
            DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
        }
    }

    /// <summary>Umgebungsblock: aktuelle Umgebung plus Zusätze, sortiert, „Name=Wert\0…\0\0“.</summary>
    internal static string? BuildEnvironmentBlock(IReadOnlyDictionary<string, string>? extra)
    {
        if (extra is null || extra.Count == 0) return null;
        var vars = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in System.Environment.GetEnvironmentVariables())
            if (e.Key is string k && e.Value is string v) vars[k] = v;
        foreach (var (k, v) in extra) vars[k] = v;
        var sb = new StringBuilder();
        foreach (var (k, v) in vars)
        {
            if (k.Length == 0 || k.Contains('=') || k.Contains('\0') || v.Contains('\0')) continue;
            sb.Append(k).Append('=').Append(v).Append('\0');
        }
        return sb.Append('\0').ToString();
    }

    private void ReadLoop(FileStream output)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            int n;
            while ((n = output.Read(buffer, 0, buffer.Length)) > 0)
                DataReceived?.Invoke(buffer.AsSpan(0, n).ToArray());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* Pipe geschlossen */ }
        finally { output.Dispose(); }
    }

    private void WaitForExit()
    {
        WaitForSingleObject(_process, Infinite);
        var code = GetExitCodeProcess(_process, out var exit) ? exit : 0;
        if (_disposed) return;
        // Pseudokonsole schließen, damit der Lesefaden das Ende der Ausgabe sieht (Ausgabe wird dabei weiter gelesen).
        ClosePseudo();
        Closed?.Invoke(code == 0 ? null : $"Programm beendet mit Code {code}");
    }

    public void Send(ReadOnlySpan<byte> data)
    {
        if (_input is not { } s || _disposed) return;
        try
        {
            lock (_sendLock)
            {
                s.Write(data);
                s.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* Prozess beendet */ }
    }

    public void Resize(int columns, int rows)
    {
        if (_pseudoConsole != IntPtr.Zero)
            _ = ResizePseudoConsole(_pseudoConsole, new Coord((short)Math.Clamp(columns, 2, 500), (short)Math.Clamp(rows, 2, 300)));
    }

    private void ClosePseudo()
    {
        var pc = Interlocked.Exchange(ref _pseudoConsole, IntPtr.Zero);
        if (pc != IntPtr.Zero) ClosePseudoConsole(pc);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_process != IntPtr.Zero)
        {
            // Das Programm endet mit dem Tab.
            TerminateProcess(_process, 1);
        }
        _input?.Dispose();
        // ClosePseudoConsole kann blockieren, solange Ausgabe ansteht – daher im Hintergrund.
        var pc = Interlocked.Exchange(ref _pseudoConsole, IntPtr.Zero);
        var process = _process;
        _process = IntPtr.Zero;
        _ = Task.Run(() =>
        {
            if (pc != IntPtr.Zero) ClosePseudoConsole(pc);
            if (process != IntPtr.Zero) CloseHandle(process);
        });
    }

    // ───────────────────────────── Win32 ─────────────────────────────

    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int StartfUseStdHandles = 0x00000100;
    private const uint Infinite = 0xFFFFFFFF;
    private static readonly IntPtr ProcThreadAttributePseudoConsole = 0x00020016;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coord(short x, short y)
    {
        public readonly short X = x;
        public readonly short Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, int size);

    [LibraryImport("kernel32.dll")]
    private static partial int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr pseudoConsole);

    [LibraryImport("kernel32.dll")]
    private static partial int ResizePseudoConsole(IntPtr pseudoConsole, Coord size);

    [LibraryImport("kernel32.dll")]
    private static partial void ClosePseudoConsole(IntPtr pseudoConsole);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, nint size, IntPtr previous, IntPtr returnSize);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(IntPtr list);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessW(string? application, char* commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, char* environment, string? currentDirectory,
        ref StartupInfoEx startupInfo, out ProcessInformation processInformation);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(IntPtr process, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}

/// <summary>Befehlszeile für CreateProcess nach den Regeln der Microsoft-C-Laufzeit (wie <c>ProcessStartInfo.ArgumentList</c>).</summary>
public static class WindowsCommandLine
{
    public static string Build(string executable, IEnumerable<string> arguments)
    {
        var sb = new StringBuilder();
        Append(sb, executable);
        foreach (var a in arguments)
        {
            sb.Append(' ');
            Append(sb, a);
        }
        return sb.ToString();
    }

    public static void Append(StringBuilder sb, string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => c is ' ' or '\t' or '\n' or '\v' or '"'))
        {
            sb.Append(arg);
            return;
        }
        sb.Append('"');
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') sb.Append('\\', backslashes * 2 + 1);
            else sb.Append('\\', backslashes);
            backslashes = 0;
            sb.Append(c);
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
    }
}
