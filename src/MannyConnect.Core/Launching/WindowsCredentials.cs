using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace MannyConnect.Core.Launching;

/// <summary>
/// Stores a temporary credential for mstsc through the Windows Credential Manager API
/// (instead of cmdkey.exe, whose command line would expose the password to other processes).
/// Credentials are written for the current logon session only and removed after mstsc has read them.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsCredentials
{
    private const int CredTypeGeneric = 1;
    private const int CredPersistSession = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    public static bool Exists(string target)
    {
        if (!CredRead(target, CredTypeGeneric, 0, out var ptr)) return false;
        CredFree(ptr);
        return true;
    }

    public static bool Write(string target, string userName, string password)
    {
        var blob = Encoding.Unicode.GetBytes(password);
        var handle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var cred = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                UserName = userName,
                CredentialBlob = handle.AddrOfPinnedObject(),
                CredentialBlobSize = blob.Length,
                Persist = CredPersistSession,
            };
            return CredWrite(ref cred, 0);
        }
        finally
        {
            Array.Clear(blob);
            handle.Free();
        }
    }

    public static void Delete(string target) => CredDelete(target, CredTypeGeneric, 0);
}
