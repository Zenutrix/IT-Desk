using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace ITDesk.Protocols.Rdp;

/// <summary>Minimaler Zugriff auf den Windows-Anmeldeinformationsspeicher (CredWrite/CredDelete).</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsCredentials
{
    private const uint CredTypeDomainPassword = 2;
    private const uint CredPersistSession = 1;

    public static bool Write(string target, string user, string password)
    {
        var blob = Encoding.Unicode.GetBytes(password);
        var targetPtr = Marshal.StringToCoTaskMemUni(target);
        var userPtr = Marshal.StringToCoTaskMemUni(user);
        var blobPtr = Marshal.AllocCoTaskMem(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, blobPtr, blob.Length);
            var cred = new Credential
            {
                Type = CredTypeDomainPassword,
                TargetName = targetPtr,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistSession,
                UserName = userPtr,
            };
            return CredWrite(in cred, 0);
        }
        finally
        {
            // Klartext im Speicher überschreiben
            Array.Clear(blob);
            Marshal.Copy(new byte[blob.Length], 0, blobPtr, blob.Length);
            Marshal.FreeCoTaskMem(blobPtr);
            Marshal.FreeCoTaskMem(targetPtr);
            Marshal.FreeCoTaskMem(userPtr);
        }
    }

    public static void Delete(string target) => CredDelete(target, CredTypeDomainPassword, 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public uint LastWrittenLow;
        public uint LastWrittenHigh;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(in Credential credential, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDelete(string target, uint type, uint flags);
}
