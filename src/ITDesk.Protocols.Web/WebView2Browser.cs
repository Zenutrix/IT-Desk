using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;

namespace ITDesk.Protocols.Web;

/// <summary>Zertifikatsfehler einer Seite (z. B. selbst signiertes Zertifikat einer Firewall).</summary>
public sealed record WebCertificateError(string Uri, string Subject, string Issuer, int ErrorStatus);

/// <summary>
/// Eingebetteter Browser über Microsoft Edge WebView2 (nur Windows).
/// Eigene, schlanke COM-Anbindung über Funktionszeiger statt der .NET-Hülle von Microsoft – die nutzt klassisches
/// COM-Interop, das unter Native AOT nicht verfügbar ist. Die Methoden-Indizes stammen aus WebView2.h (SDK 1.0.4314).
/// Alle Aufrufe müssen auf dem UI-Thread (STA) erfolgen; Ereignisse kommen dort ebenfalls an.
/// Der Browser lebt unabhängig vom Fenster: beim Tab-Wechsel wird er in ein verstecktes Fenster „geparkt“.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WebView2Browser : IDisposable
{
    private IntPtr _controller;
    private IntPtr _webView;
    private IntPtr _parking;
    private readonly List<IntPtr> _handlers = [];
    private int _basicAuthAttempts;
    private bool _disposed;

    private WebView2Browser() { }

    // ───────────────────────────── Ereignisse ─────────────────────────────

    public event Action<string>? SourceChanged;
    public event Action<string>? TitleChanged;
    /// <summary>Navigation beendet: Erfolg und WebView2-Fehlerstatus (0 = keiner).</summary>
    public event Action<bool, int>? NavigationCompleted;
    public event Action? NavigationStarting;
    public event Action? HistoryChanged;

    /// <summary>HTTP-Basic-Authentifizierung beantworten (Benutzer, Passwort) – null = Browser fragt selbst.</summary>
    public Func<string, (string User, string Password)?>? BasicAuthentication { get; set; }

    /// <summary>Zertifikatsfehler: true = für diese Sitzung zulassen.</summary>
    public Func<WebCertificateError, Task<bool>>? CertificateError { get; set; }

    // ───────────────────────────── Laufzeit ─────────────────────────────

    /// <summary>Installierte WebView2-Laufzeit (Edge), null wenn keine vorhanden ist bzw. der Loader fehlt.</summary>
    public static string? RuntimeVersion()
    {
        try
        {
            if (GetAvailableCoreWebView2BrowserVersionString(null, out var version) != 0 || version == IntPtr.Zero) return null;
            var s = Marshal.PtrToStringUni(version);
            Marshal.FreeCoTaskMem(version);
            return string.IsNullOrEmpty(s) ? null : s;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    /// <summary>Browser anlegen (im versteckten Parkfenster). Danach mit <see cref="Attach"/> in ein Fenster einhängen.</summary>
    public static async Task<WebView2Browser> CreateAsync(string userDataFolder)
    {
        Directory.CreateDirectory(userDataFolder);
        var browser = new WebView2Browser { _parking = CreateParkingWindow() };
        try
        {
            var envTcs = new TaskCompletionSource<IntPtr>();
            var envHandler = ComCallback.Create(IidEnvironmentCompleted, (a, b) =>
            {
                var hr = (int)a;
                if (hr < 0 || b == IntPtr.Zero) envTcs.TrySetException(new COMException("WebView2 konnte nicht gestartet werden.", hr));
                else { AddRef(b); envTcs.TrySetResult(b); }
            });
            var hr = CreateCoreWebView2EnvironmentWithOptions(null, userDataFolder, IntPtr.Zero, envHandler);
            ComCallback.Release(envHandler);
            Marshal.ThrowExceptionForHR(hr);
            var environment = await envTcs.Task.ConfigureAwait(true);

            var ctlTcs = new TaskCompletionSource<IntPtr>();
            var ctlHandler = ComCallback.Create(IidControllerCompleted, (a, b) =>
            {
                var hr2 = (int)a;
                if (hr2 < 0 || b == IntPtr.Zero) ctlTcs.TrySetException(new COMException("Der Browser konnte nicht angelegt werden.", hr2));
                else { AddRef(b); ctlTcs.TrySetResult(b); }
            });
            hr = Call<IntPtr, IntPtr, int>(environment, 3, browser._parking, ctlHandler); // CreateCoreWebView2Controller
            ComCallback.Release(ctlHandler);
            if (hr < 0) { Release(environment); Marshal.ThrowExceptionForHR(hr); }
            try { browser._controller = await ctlTcs.Task.ConfigureAwait(true); }
            finally { Release(environment); }

            browser._webView = GetPtr(browser._controller, 25); // get_CoreWebView2
            if (browser._webView == IntPtr.Zero) throw new COMException("Der Browser konnte nicht angelegt werden.");
            browser.Configure();
            return browser;
        }
        catch
        {
            browser.Dispose();
            throw;
        }
    }

    private void Configure()
    {
        // Einstellungen: keine Host-Objekte, keine Web-Nachrichten, Statusleiste an.
        if (GetPtr(_webView, 3) is var settings && settings != IntPtr.Zero)
        {
            Call<int, int>(settings, 6, 0);  // put_IsWebMessageEnabled
            Call<int, int>(settings, 16, 0); // put_AreHostObjectsAllowed
            Call<int, int>(settings, 10, 1); // put_IsStatusBarEnabled
            Release(settings);
        }

        AddHandler(_webView, 11, IidSourceChanged, (_, _) => SourceChanged?.Invoke(Source ?? ""));
        AddHandler(_webView, 46, IidDocumentTitleChanged, (_, _) => TitleChanged?.Invoke(Title ?? ""));
        AddHandler(_webView, 7, IidNavigationStarting, (_, _) => NavigationStarting?.Invoke());
        AddHandler(_webView, 13, IidHistoryChanged, (_, _) => HistoryChanged?.Invoke());
        AddHandler(_webView, 15, IidNavigationCompleted, (_, args) =>
        {
            NavigationCompleted?.Invoke(GetInt(args, 3) != 0, GetInt(args, 4));
        });
        // Neue Fenster (target=_blank) im selben Tab öffnen.
        AddHandler(_webView, 44, IidNewWindowRequested, (_, args) =>
        {
            if (TakeString(GetPtr(args, 3)) is { } target && IsWebUri(target))
            {
                Call<int, int>(args, 6, 1); // put_Handled
                Navigate(target);
            }
        });

        // Neuere Schnittstellen nur, wenn die installierte Laufzeit sie kennt.
        if (QueryInterface(_webView, IidWebView10) is var wv10 && wv10 != IntPtr.Zero)
        {
            AddHandler(wv10, 97, IidBasicAuthRequested, (_, args) => OnBasicAuthentication(args));
            Release(wv10);
        }
        if (QueryInterface(_webView, IidWebView14) is var wv14 && wv14 != IntPtr.Zero)
        {
            AddHandler(wv14, 106, IidCertificateErrorDetected, (_, args) => OnCertificateError(args));
            Release(wv14);
        }
    }

    private unsafe void OnBasicAuthentication(IntPtr args)
    {
        var uri = TakeString(GetPtr(args, 3)) ?? "";
        // Nur einmal automatisch antworten – bei falschen Daten fragt der Browser selbst (keine Schleife).
        if (BasicAuthentication is null || ++_basicAuthAttempts > 1 || BasicAuthentication(uri) is not { } cred) return;
        var response = GetPtr(args, 5);
        if (response == IntPtr.Zero) return;
        fixed (char* u = cred.User)
        fixed (char* p = cred.Password)
        {
            Call<IntPtr, int>(response, 4, (IntPtr)u); // put_UserName
            Call<IntPtr, int>(response, 6, (IntPtr)p); // put_Password
        }
        Release(response);
    }

    private void OnCertificateError(IntPtr args)
    {
        if (CertificateError is null) return; // Standard: Fehlerseite
        var status = GetInt(args, 3);
        var uri = TakeString(GetPtr(args, 4)) ?? "";
        string subject = "", issuer = "";
        if (GetPtr(args, 5) is var cert && cert != IntPtr.Zero)
        {
            subject = TakeString(GetPtr(cert, 3)) ?? "";
            issuer = TakeString(GetPtr(cert, 4)) ?? "";
            Release(cert);
        }
        var error = new WebCertificateError(uri, subject, issuer, status);
        var deferral = GetPtr(args, 8);
        if (deferral == IntPtr.Zero) return;
        AddRef(args);
        var callback = CertificateError;
        _ = Complete();

        async Task Complete()
        {
            var allow = false;
            try { allow = await callback(error).ConfigureAwait(true); }
            catch (Exception) { allow = false; }
            finally
            {
                if (!_disposed)
                {
                    Call<int, int>(args, 7, allow ? 0 : 1); // put_Action: ALWAYS_ALLOW / CANCEL
                    CallVoid(deferral, 3);                 // Complete
                }
                Release(deferral);
                Release(args);
            }
        }
    }

    // ───────────────────────────── Steuerung ─────────────────────────────

    public string? Source => GetString(_webView, 4);
    public string? Title => GetString(_webView, 48);
    public bool CanGoBack => GetBool(_webView, 38);
    public bool CanGoForward => GetBool(_webView, 39);

    public unsafe void Navigate(string uri)
    {
        if (_disposed || !IsWebUri(uri)) return;
        fixed (char* u = uri) Call<IntPtr, int>(_webView, 5, (IntPtr)u);
    }

    public void GoBack() { if (!_disposed) CallVoid(_webView, 40); }
    public void GoForward() { if (!_disposed) CallVoid(_webView, 41); }
    public void Reload() { if (!_disposed) CallVoid(_webView, 31); }
    public void Stop() { if (!_disposed) CallVoid(_webView, 43); }

    /// <summary>JavaScript in der Hauptseite ausführen; Ergebnis als JSON.</summary>
    public unsafe Task<string?> ExecuteScriptAsync(string script)
    {
        var tcs = new TaskCompletionSource<string?>();
        if (_disposed) { tcs.SetResult(null); return tcs.Task; }
        var handler = ComCallback.Create(IidExecuteScriptCompleted, (a, b) => tcs.TrySetResult((int)a < 0 ? null : Marshal.PtrToStringUni(b)));
        int hr;
        fixed (char* s = script) hr = Call<IntPtr, IntPtr, int>(_webView, 29, (IntPtr)s, handler);
        ComCallback.Release(handler);
        if (hr < 0) tcs.TrySetResult(null);
        return tcs.Task;
    }

    /// <summary>In ein Fenster einhängen und sichtbar machen.</summary>
    public void Attach(IntPtr parent)
    {
        if (_disposed) return;
        Call<IntPtr, int>(_controller, 22, parent); // put_ParentWindow
        Call<int, int>(_controller, 4, 1);          // put_IsVisible
    }

    /// <summary>Unsichtbar ins Parkfenster zurück (Tab nicht aktiv) – Sitzung und Anmeldung bleiben erhalten.</summary>
    public void Park()
    {
        if (_disposed) return;
        Call<int, int>(_controller, 4, 0);
        Call<IntPtr, int>(_controller, 22, _parking);
    }

    public unsafe void SetBounds(int width, int height)
    {
        if (_disposed) return;
        var rect = new Rect { Right = Math.Max(width, 0), Bottom = Math.Max(height, 0) };
        ((delegate* unmanaged[Stdcall]<IntPtr, Rect, int>)Vtbl(_controller, 6))(_controller, rect); // put_Bounds
        CallVoid(_controller, 23); // NotifyParentWindowPositionChanged
    }

    public void Focus()
    {
        if (!_disposed) Call<int, int>(_controller, 12, 0); // MoveFocus(PROGRAMMATIC)
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_controller != IntPtr.Zero) CallVoid(_controller, 24); // Close
        if (_webView != IntPtr.Zero) Release(_webView);
        if (_controller != IntPtr.Zero) Release(_controller);
        _webView = _controller = IntPtr.Zero;
        foreach (var h in _handlers) ComCallback.Release(h);
        _handlers.Clear();
        if (_parking != IntPtr.Zero) DestroyWindow(_parking);
        _parking = IntPtr.Zero;
    }

    // ───────────────────────────── Anmeldedaten ─────────────────────────────

    /// <summary>
    /// Skript, das Benutzername/Passwort in das sichtbare Anmeldeformular einträgt (ohne Absenden) – nur, wenn die
    /// Seite vom erwarteten Ursprung stammt. Werte als JSON-Zeichenketten, also nicht als Code interpretierbar.
    /// </summary>
    public static string FillCredentialsScript(string origin, string? user, string? password, bool overwrite)
    {
        static string Js(string? s) => s is null ? "null" : JsonSerializer.Serialize(s, WebJsonContext.Default.String);
        return $$"""
            (function(u,p,o,f){
              if (location.origin !== o) return 'origin';
              var desc = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value');
              function set(el, v){ desc.set.call(el, v); el.dispatchEvent(new Event('input', {bubbles:true})); el.dispatchEvent(new Event('change', {bubbles:true})); }
              function usable(el){ return !!(el.offsetWidth || el.offsetHeight || el.getClientRects().length) && !el.disabled && !el.readOnly; }
              var pw = Array.prototype.filter.call(document.querySelectorAll('input[type=password]'), usable)[0] || null;
              var scope = (pw && pw.form) || document;
              var texts = Array.prototype.filter.call(scope.querySelectorAll('input'), function(e){ return usable(e) && /^(text|email|tel|)$/i.test(e.type); });
              var user = null;
              if (pw) { for (var i = 0; i < texts.length; i++) if (texts[i].compareDocumentPosition(pw) & Node.DOCUMENT_POSITION_FOLLOWING) user = texts[i]; }
              else user = texts[0] || null;
              var r = '';
              if (user && u && (f || !user.value)) { set(user, u); r += 'u'; }
              if (pw && p && (f || !pw.value)) { set(pw, p); r += 'p'; }
              return r;
            })({{Js(user)}}, {{Js(password)}}, {{Js(origin)}}, {{(overwrite ? "true" : "false")}})
            """;
    }

    public static bool IsWebUri(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp);

    // ───────────────────────────── COM-Hilfen ─────────────────────────────

    private static unsafe IntPtr Vtbl(IntPtr obj, int index) => (*(IntPtr**)obj)[index];

    private static unsafe int Call<T1, TR>(IntPtr obj, int index, T1 a) where T1 : unmanaged where TR : unmanaged =>
        ((delegate* unmanaged[Stdcall]<IntPtr, T1, int>)Vtbl(obj, index))(obj, a);

    private static unsafe int Call<T1, T2, TR>(IntPtr obj, int index, T1 a, T2 b) where T1 : unmanaged where T2 : unmanaged where TR : unmanaged =>
        ((delegate* unmanaged[Stdcall]<IntPtr, T1, T2, int>)Vtbl(obj, index))(obj, a, b);

    private static unsafe int CallVoid(IntPtr obj, int index) => ((delegate* unmanaged[Stdcall]<IntPtr, int>)Vtbl(obj, index))(obj);

    private static unsafe uint AddRef(IntPtr obj) => ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vtbl(obj, 1))(obj);
    private static unsafe uint Release(IntPtr obj) => ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vtbl(obj, 2))(obj);

    private static unsafe IntPtr QueryInterface(IntPtr obj, Guid iid)
    {
        IntPtr result;
        return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Vtbl(obj, 0))(obj, &iid, &result) >= 0 ? result : IntPtr.Zero;
    }

    private static string? GetString(IntPtr obj, int index) => obj == IntPtr.Zero ? null : TakeString(GetPtr(obj, index));

    private static bool GetBool(IntPtr obj, int index) => obj != IntPtr.Zero && GetInt(obj, index) != 0;

    /// <summary>Getter mit Zeiger-Ergebnis (get_X(out IntPtr)); IntPtr.Zero bei Fehler.</summary>
    private static unsafe IntPtr GetPtr(IntPtr obj, int index)
    {
        IntPtr value = IntPtr.Zero;
        return Call<IntPtr, int>(obj, index, (IntPtr)(&value)) >= 0 ? value : IntPtr.Zero;
    }

    /// <summary>Getter mit int/BOOL-Ergebnis; 0 bei Fehler.</summary>
    private static unsafe int GetInt(IntPtr obj, int index)
    {
        int value = 0;
        return Call<IntPtr, int>(obj, index, (IntPtr)(&value)) >= 0 ? value : 0;
    }

    /// <summary>Von WebView2 gelieferte Zeichenkette übernehmen und freigeben (CoTaskMemFree).</summary>
    private static string? TakeString(IntPtr p)
    {
        if (p == IntPtr.Zero) return null;
        var s = Marshal.PtrToStringUni(p);
        Marshal.FreeCoTaskMem(p);
        return s;
    }

    /// <summary>Ereignis abonnieren (add_*: Handler, out EventRegistrationToken).</summary>
    private unsafe void AddHandler(IntPtr obj, int index, Guid iid, Action<IntPtr, IntPtr> callback)
    {
        var handler = ComCallback.Create(iid, callback);
        long token;
        if (Call<IntPtr, IntPtr, int>(obj, index, handler, (IntPtr)(&token)) >= 0) _handlers.Add(handler);
        else ComCallback.Release(handler);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    private static readonly Guid IidEnvironmentCompleted = new("4e8a3389-c9d8-4bd2-b6b5-124fee6cc14d");
    private static readonly Guid IidControllerCompleted = new("6c4819f3-c9b7-4260-8127-c9f5bde7f68c");
    private static readonly Guid IidNavigationCompleted = new("d33a35bf-1c49-4f98-93ab-006e0533fe1c");
    private static readonly Guid IidNavigationStarting = new("9adbe429-f36d-432b-9ddc-f8881fbd76e3");
    private static readonly Guid IidSourceChanged = new("3c067f9f-5388-4772-8b48-79f7ef1ab37c");
    private static readonly Guid IidHistoryChanged = new("c79a420c-efd9-4058-9295-3e8b4bcab645");
    private static readonly Guid IidDocumentTitleChanged = new("f5f2b923-953e-4042-9f95-f3a118e1afd4");
    private static readonly Guid IidNewWindowRequested = new("d4c185fe-c81c-4989-97af-2d3fa7ab5651");
    private static readonly Guid IidBasicAuthRequested = new("58b4d6c2-18d4-497e-b39b-9a96533fa278");
    private static readonly Guid IidExecuteScriptCompleted = new("49511172-cc67-4bca-9923-137112f4c4cc");
    private static readonly Guid IidCertificateErrorDetected = new("969b3a26-d85e-4795-8199-fef57344da22");
    private static readonly Guid IidWebView10 = new("b1690564-6f5a-4983-8e48-31d1143fecdb");
    private static readonly Guid IidWebView14 = new("6daa4f10-4a90-4753-8898-77c5df534165");

    // ───────────────────────────── Win32 / Loader ─────────────────────────────

    private static IntPtr CreateParkingWindow()
    {
        // Unsichtbares Popup-Fenster als Elternfenster, solange der Tab nicht angezeigt wird.
        const uint WsPopup = 0x80000000;
        var hwnd = CreateWindowExW(0x00000080 /* WS_EX_TOOLWINDOW */, "STATIC", "IT-Desk WebView", WsPopup, 0, 0, 800, 600,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("Fenster für den Browser konnte nicht angelegt werden.");
        return hwnd;
    }

    [LibraryImport("WebView2Loader.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateCoreWebView2EnvironmentWithOptions(string? browserFolder, string? userDataFolder, IntPtr options, IntPtr handler);

    [LibraryImport("WebView2Loader.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetAvailableCoreWebView2BrowserVersionString(string? browserFolder, out IntPtr version);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(IntPtr hwnd);
}

/// <summary>
/// Minimales COM-Objekt für WebView2-Rückrufe (Completed- und Event-Handler). Alle haben die Form
/// <c>Invoke(this, a, b)</c> mit zwei zeigergroßen Argumenten (HRESULT wird als Zeiger gelesen, nur die unteren 32 Bit zählen).
/// Speicher: [vtable][Referenzzähler][GCHandle][IID].
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe class ComCallback
{
    private struct Block
    {
        public IntPtr Vtable;
        public int RefCount;
        public IntPtr Handle;
        public Guid Iid;
    }

    private static readonly IntPtr VtablePtr = CreateVtable();
    private static readonly Guid IidUnknown = new("00000000-0000-0000-C000-000000000046");

    private static IntPtr CreateVtable()
    {
        var v = (IntPtr*)NativeMemory.Alloc((nuint)(4 * sizeof(IntPtr)));
        v[0] = (IntPtr)(delegate* unmanaged[Stdcall]<Block*, Guid*, IntPtr*, int>)&QueryInterface;
        v[1] = (IntPtr)(delegate* unmanaged[Stdcall]<Block*, uint>)&AddRef;
        v[2] = (IntPtr)(delegate* unmanaged[Stdcall]<Block*, uint>)&ReleaseEntry;
        v[3] = (IntPtr)(delegate* unmanaged[Stdcall]<Block*, IntPtr, IntPtr, int>)&Invoke;
        return (IntPtr)v;
    }

    /// <summary>Neues Objekt mit Referenzzähler 1 (gehört dem Aufrufer, mit <see cref="Release"/> freigeben).</summary>
    public static IntPtr Create(Guid iid, Action<IntPtr, IntPtr> callback)
    {
        var block = (Block*)NativeMemory.AllocZeroed((nuint)sizeof(Block));
        block->Vtable = VtablePtr;
        block->RefCount = 1;
        block->Handle = GCHandle.ToIntPtr(GCHandle.Alloc(callback));
        block->Iid = iid;
        return (IntPtr)block;
    }

    public static void Release(IntPtr obj) => ReleaseImpl((Block*)obj);

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int QueryInterface(Block* self, Guid* iid, IntPtr* result)
    {
        if (*iid == self->Iid || *iid == IidUnknown)
        {
            Interlocked.Increment(ref self->RefCount);
            *result = (IntPtr)self;
            return 0;
        }
        *result = IntPtr.Zero;
        return unchecked((int)0x80004002); // E_NOINTERFACE
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static uint AddRef(Block* self) => (uint)Interlocked.Increment(ref self->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static uint ReleaseEntry(Block* self) => ReleaseImpl(self);

    private static uint ReleaseImpl(Block* self)
    {
        var count = Interlocked.Decrement(ref self->RefCount);
        if (count == 0)
        {
            GCHandle.FromIntPtr(self->Handle).Free();
            NativeMemory.Free(self);
        }
        return (uint)Math.Max(count, 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int Invoke(Block* self, IntPtr a, IntPtr b)
    {
        try
        {
            if (GCHandle.FromIntPtr(self->Handle).Target is Action<IntPtr, IntPtr> callback) callback(a, b);
        }
        catch (Exception)
        {
            // Ausnahmen dürfen nicht über die COM-Grenze laufen.
        }
        return 0;
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class WebJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
