using System.Runtime.InteropServices;
using System.Text;

namespace HutaoProxyPlugin;

// Windows Credential Manager (generic credentials) backed token store.
// The plugin setting page is the single source of truth: saving writes here,
// every consumer (helper / in-process proxy / token endpoint) reads from here.
internal static class CredentialStore
{
    private const string TargetName = "HutaoProxyPlugin.ProxyToken";
    private const string CaPasswordTargetName = "HutaoProxyPlugin.CaKeyPassword";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref CREDENTIAL cred, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int reserved, out IntPtr credPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
    private static extern void CredFree(IntPtr cred);

    // The CA private-key PFX password is random per install and stored here so it is never
    // hardcoded in the binary and never written to disk in cleartext.
    public static string? GetCaPassword()
    {
        if (!CredRead(CaPasswordTargetName, 1, 0, out IntPtr p)) return null;
        try
        {
            var cred = (CREDENTIAL)Marshal.PtrToStructure(p, typeof(CREDENTIAL))!;
            if (cred.CredentialBlobSize <= 0) return null;
            byte[] blob = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, blob, 0, blob.Length);
            return Encoding.Unicode.GetString(blob).TrimEnd('\0');
        }
        finally { CredFree(p); }
    }

    public static void SetCaPassword(string password)
    {
        byte[] blob = Encoding.Unicode.GetBytes(password ?? "");
        IntPtr blobPtr = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, blobPtr, blob.Length);
            var c = new CREDENTIAL
            {
                Type = 1,
                TargetName = CaPasswordTargetName,
                Comment = "HoYoLAB Proxy Helper - CA key PFX password",
                CredentialBlobSize = blob.Length,
                CredentialBlob = blobPtr,
                Persist = 2, // local machine, survives reboots
                UserName = "HutaoProxyPlugin",
            };
            if (!CredWrite(ref c, 0))
            {
                Logger.Write($"CredWrite (CA password) failed: {Marshal.GetLastWin32Error()}");
            }
        }
        finally { Marshal.FreeHGlobal(blobPtr); }
    }

    public static void DeleteCaPassword()
    {
        CredDelete(CaPasswordTargetName, 1, 0);
    }

    // Returns the credential-manager token, or null when absent.
    public static string? Get()
    {
        if (!CredRead(TargetName, 1, 0, out IntPtr p)) return null;
        try
        {
            var cred = (CREDENTIAL)Marshal.PtrToStructure(p, typeof(CREDENTIAL))!;
            if (cred.CredentialBlobSize <= 0) return null;
            byte[] blob = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, blob, 0, blob.Length);
            return Encoding.Unicode.GetString(blob).TrimEnd('\0');
        }
        finally { CredFree(p); }
    }

    // Convenience overload: fall back to the provided value when the store is empty.
    public static string GetProxyToken(string fallback) => Get() ?? fallback;

    public static void Set(string token)
    {
        byte[] blob = Encoding.Unicode.GetBytes(token ?? "");
        IntPtr blobPtr = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, blobPtr, blob.Length);
            var c = new CREDENTIAL
            {
                Type = 1,
                TargetName = TargetName,
                Comment = "HoYoLAB Proxy Helper - Worker access token",
                CredentialBlobSize = blob.Length,
                CredentialBlob = blobPtr,
                Persist = 2, // local machine, survives reboots
                UserName = "HutaoProxyPlugin",
            };
            if (!CredWrite(ref c, 0))
            {
                Logger.Write($"CredWrite failed: {Marshal.GetLastWin32Error()}");
            }
        }
        finally { Marshal.FreeHGlobal(blobPtr); }
    }

    public static void Delete()
    {
        CredDelete(TargetName, 1, 0);
    }
}
