using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ITDesk.Core;

namespace ITDesk.App.Services;

/// <summary>Ergebnis einer Registrierung am Sicherheitsschlüssel.</summary>
public sealed record WebAuthnRegistration(byte[] AuthenticatorData, byte[] CredentialId);

/// <summary>Ergebnis einer Anmeldung am Sicherheitsschlüssel.</summary>
public sealed record WebAuthnAssertion(byte[] CredentialId, byte[] AuthenticatorData, byte[] Signature);

/// <summary>Abbruch oder Fehler der Windows-Abfrage, mit verständlicher Meldung.</summary>
public sealed class WebAuthnException(string message, bool cancelled) : Exception(message)
{
    public bool Cancelled { get; } = cancelled;
}

/// <summary>
/// FIDO2-Sicherheitsschlüssel (YubiKey u. a.) und Windows Hello über die Windows-Schnittstelle webauthn.dll
/// (ab Windows 10 1903). Windows zeigt dabei seinen eigenen Dialog (Schlüssel einstecken, berühren, ggf. PIN).
/// Kein Zusatzpaket, AOT-tauglich. Die Prüfung der Antworten macht <see cref="SecurityKeys"/>.
/// </summary>
public static unsafe partial class WebAuthn
{
    private const int TimeoutMs = 60_000;
    private const int NteUserCancelled = unchecked((int)0x80090036);
    private const int ErrorCancelled = unchecked((int)0x800704C7);
    private const uint UserVerificationDiscouraged = 3;
    private const uint AttestationNone = 1;

    private static bool? _available;

    /// <summary>Windows mit webauthn.dll (API-Version 1 oder neuer).</summary>
    public static bool IsAvailable
    {
        get
        {
            if (_available is { } a) return a;
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362)) return (_available = false).Value;
            try { _available = GetApiVersion() >= 1; }
            catch (DllNotFoundException) { _available = false; }
            catch (EntryPointNotFoundException) { _available = false; }
            return _available.Value;
        }
    }

    /// <summary>Neuen Schlüssel registrieren. <paramref name="exclude"/>: schon registrierte Schlüssel.</summary>
    [SupportedOSPlatform("windows")]
    public static Task<WebAuthnRegistration> RegisterAsync(byte[] userId, string userName, IReadOnlyList<byte[]> exclude)
    {
        var hwnd = GetForegroundWindow();
        var clientData = SecurityKeys.ClientData(SecurityKeys.NewChallenge(), create: true);
        return Task.Run(() => Register(hwnd, userId, userName, clientData, exclude));
    }

    /// <summary>Anmelden mit einem der erlaubten Schlüssel; <paramref name="clientDataJson"/> enthält die Challenge.</summary>
    [SupportedOSPlatform("windows")]
    public static Task<WebAuthnAssertion> AssertAsync(byte[] clientDataJson, IReadOnlyList<byte[]> allowed)
    {
        var hwnd = GetForegroundWindow();
        return Task.Run(() => Assert(hwnd, clientDataJson, allowed));
    }

    private static WebAuthnRegistration Register(nint hwnd, byte[] userId, string userName, byte[] clientData, IReadOnlyList<byte[]> exclude)
    {
        var strings = new List<nint>();
        nint Str(string s) { var p = Marshal.StringToHGlobalUni(s); strings.Add(p); return p; }
        var pinned = new List<GCHandle>();
        nint Pin(byte[] b) { var h = GCHandle.Alloc(b, GCHandleType.Pinned); pinned.Add(h); return h.AddrOfPinnedObject(); }
        var credentials = (Credential*)NativeMemory.AllocZeroed((nuint)Math.Max(1, exclude.Count), (nuint)sizeof(Credential));
        try
        {
            var rp = new RpEntity { Version = 1, Id = Str(SecurityKeys.RpId), Name = Str("IT-Desk") };
            var user = new UserEntity
            {
                Version = 1, IdLength = (uint)userId.Length, Id = Pin(userId),
                Name = Str(userName), DisplayName = Str(userName),
            };
            var param = new CoseParameter { Version = 1, CredentialType = Str("public-key"), Alg = SecurityKeys.CoseAlgEs256 };
            var parameters = new CoseParameters { Count = 1, Items = (nint)(&param) };
            var client = new ClientData { Version = 1, Length = (uint)clientData.Length, Data = Pin(clientData), HashAlgId = Str("SHA-256") };
            var publicKeyType = Str("public-key");
            for (var i = 0; i < exclude.Count; i++)
                credentials[i] = new Credential { Version = 1, IdLength = (uint)exclude[i].Length, Id = Pin(exclude[i]), CredentialType = publicKeyType };
            var options = new MakeCredentialOptions
            {
                Version = 1,
                TimeoutMs = TimeoutMs,
                CredentialList = new Credentials { Count = (uint)exclude.Count, Items = (nint)credentials },
                // Zweiter Faktor ist der Besitz des Schlüssels: Berühren genügt, die PIN fragt Windows nur bei Bedarf.
                UserVerification = UserVerificationDiscouraged,
                Attestation = AttestationNone,
            };
            Check(MakeCredential(hwnd, &rp, &user, &parameters, &client, &options, out var result));
            try
            {
                var r = (CredentialAttestation*)result;
                return new WebAuthnRegistration(
                    new ReadOnlySpan<byte>((void*)r->AuthenticatorData, (int)r->AuthenticatorDataLength).ToArray(),
                    new ReadOnlySpan<byte>((void*)r->CredentialId, (int)r->CredentialIdLength).ToArray());
            }
            finally { FreeCredentialAttestation(result); }
        }
        finally
        {
            NativeMemory.Free(credentials);
            foreach (var h in pinned) h.Free();
            foreach (var s in strings) Marshal.FreeHGlobal(s);
        }
    }

    private static WebAuthnAssertion Assert(nint hwnd, byte[] clientData, IReadOnlyList<byte[]> allowed)
    {
        var strings = new List<nint>();
        nint Str(string s) { var p = Marshal.StringToHGlobalUni(s); strings.Add(p); return p; }
        var pinned = new List<GCHandle>();
        nint Pin(byte[] b) { var h = GCHandle.Alloc(b, GCHandleType.Pinned); pinned.Add(h); return h.AddrOfPinnedObject(); }
        var credentials = (Credential*)NativeMemory.AllocZeroed((nuint)Math.Max(1, allowed.Count), (nuint)sizeof(Credential));
        try
        {
            var client = new ClientData { Version = 1, Length = (uint)clientData.Length, Data = Pin(clientData), HashAlgId = Str("SHA-256") };
            var publicKeyType = Str("public-key");
            for (var i = 0; i < allowed.Count; i++)
                credentials[i] = new Credential { Version = 1, IdLength = (uint)allowed[i].Length, Id = Pin(allowed[i]), CredentialType = publicKeyType };
            var options = new GetAssertionOptions
            {
                Version = 1,
                TimeoutMs = TimeoutMs,
                CredentialList = new Credentials { Count = (uint)allowed.Count, Items = (nint)credentials },
                UserVerification = UserVerificationDiscouraged,
            };
            var rpId = Str(SecurityKeys.RpId);
            Check(GetAssertion(hwnd, rpId, &client, &options, out var result));
            try
            {
                var a = (Assertion*)result;
                return new WebAuthnAssertion(
                    new ReadOnlySpan<byte>((void*)a->Credential.Id, (int)a->Credential.IdLength).ToArray(),
                    new ReadOnlySpan<byte>((void*)a->AuthenticatorData, (int)a->AuthenticatorDataLength).ToArray(),
                    new ReadOnlySpan<byte>((void*)a->Signature, (int)a->SignatureLength).ToArray());
            }
            finally { FreeAssertion(result); }
        }
        finally
        {
            NativeMemory.Free(credentials);
            foreach (var h in pinned) h.Free();
            foreach (var s in strings) Marshal.FreeHGlobal(s);
        }
    }

    private static void Check(int hr)
    {
        if (hr >= 0) return;
        if (hr is NteUserCancelled or ErrorCancelled)
            throw new WebAuthnException("Abgebrochen oder Zeit abgelaufen.", cancelled: true);
        var name = Marshal.PtrToStringUni(GetErrorName(hr)) ?? $"0x{hr:X8}";
        throw new WebAuthnException(name switch
        {
            "InvalidStateError" => "Dieser Schlüssel ist schon registriert.",
            "NotAllowedError" => "Abgebrochen, Zeit abgelaufen oder kein passender Schlüssel.",
            "NotSupportedError" => "Der Schlüssel unterstützt das Verfahren nicht.",
            _ => $"Windows meldet: {name}",
        }, cancelled: name == "NotAllowedError");
    }

    // ---- webauthn.h (Strukturversion 1; neuere Windows-Versionen verstehen ältere Versionen) ----

    [StructLayout(LayoutKind.Sequential)]
    private struct RpEntity { public uint Version; public nint Id; public nint Name; public nint Icon; }

    [StructLayout(LayoutKind.Sequential)]
    private struct UserEntity { public uint Version; public uint IdLength; public nint Id; public nint Name; public nint Icon; public nint DisplayName; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CoseParameter { public uint Version; public nint CredentialType; public int Alg; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CoseParameters { public uint Count; public nint Items; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientData { public uint Version; public uint Length; public nint Data; public nint HashAlgId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential { public uint Version; public uint IdLength; public nint Id; public nint CredentialType; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credentials { public uint Count; public nint Items; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Extensions { public uint Count; public nint Items; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MakeCredentialOptions
    {
        public uint Version;
        public uint TimeoutMs;
        public Credentials CredentialList;
        public Extensions Extensions;
        public uint AuthenticatorAttachment;
        public int RequireResidentKey;
        public uint UserVerification;
        public uint Attestation;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GetAssertionOptions
    {
        public uint Version;
        public uint TimeoutMs;
        public Credentials CredentialList;
        public Extensions Extensions;
        public uint AuthenticatorAttachment;
        public uint UserVerification;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CredentialAttestation
    {
        public uint Version;
        public nint FormatType;
        public uint AuthenticatorDataLength;
        public nint AuthenticatorData;
        public uint AttestationLength;
        public nint Attestation;
        public uint AttestationDecodeType;
        public nint AttestationDecode;
        public uint AttestationObjectLength;
        public nint AttestationObject;
        public uint CredentialIdLength;
        public nint CredentialId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Assertion
    {
        public uint Version;
        public uint AuthenticatorDataLength;
        public nint AuthenticatorData;
        public uint SignatureLength;
        public nint Signature;
        public Credential Credential;
        public uint UserIdLength;
        public nint UserId;
    }

    [LibraryImport("webauthn.dll", EntryPoint = "WebAuthNGetApiVersionNumber")]
    private static partial uint GetApiVersion();

    [LibraryImport("webauthn.dll", EntryPoint = "WebAuthNAuthenticatorMakeCredential")]
    private static partial int MakeCredential(nint hwnd, RpEntity* rp, UserEntity* user, CoseParameters* parameters,
        ClientData* clientData, MakeCredentialOptions* options, out nint attestation);

    [LibraryImport("webauthn.dll", EntryPoint = "WebAuthNAuthenticatorGetAssertion")]
    private static partial int GetAssertion(nint hwnd, nint rpId, ClientData* clientData, GetAssertionOptions* options, out nint assertion);

    [LibraryImport("webauthn.dll", EntryPoint = "WebAuthNFreeCredentialAttestation")]
    private static partial void FreeCredentialAttestation(nint attestation);

    [LibraryImport("webauthn.dll", EntryPoint = "WebAuthNFreeAssertion")]
    private static partial void FreeAssertion(nint assertion);

    [LibraryImport("webauthn.dll", EntryPoint = "WebAuthNGetErrorName")]
    private static partial nint GetErrorName(int hr);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();
}
