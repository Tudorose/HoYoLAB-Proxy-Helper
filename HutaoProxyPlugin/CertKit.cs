using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HutaoProxyPlugin;

internal static class CertKit
{
    private const string CaSubject = "CN=HutaoProxyPlugin CA";
    private const string LegacyCaPassword = "hutao-proxy-plugin";
    private const string CaFileName = "ca.pfx";

    // The CA private key stays in ca.pfx, but the PFX password is random per install and is kept in
    // the Windows Credential Manager (never hardcoded, never written to disk in cleartext). The file
    // ACL is tightened to the current user. The key is loaded with EphemeralKeySet (memory only), so
    // this never touches the CNG user key store and cannot hit the boot-time key-store race.
    // Returns a live certificate; do not dispose it.
    public static X509Certificate2 LoadOrCreateCa(string dir)
    {
        Directory.CreateDirectory(dir);
        string pfxPath = Path.Combine(dir, CaFileName);

        if (File.Exists(pfxPath))
        {
            string? password = CredentialStore.GetCaPassword();
            if (password != null)
            {
                // The credential and the file can drift out of sync (e.g. the file was replaced by
                // an older backup). Fall back to the legacy migration instead of failing hard.
                try
                {
                    return LoadPfx(pfxPath, password);
                }
                catch (CryptographicException) when (IsLegacyPfx(pfxPath))
                {
                    Logger.Write("stored CA password does not open ca.pfx; migrating the legacy file");
                }
            }

            return MigrateLegacyPfx(pfxPath);
        }

        return CreateCa(pfxPath);
    }

    private static X509Certificate2 LoadPfx(string pfxPath, string password)
    {
        return new X509Certificate2(pfxPath, password, X509KeyStorageFlags.EphemeralKeySet);
    }

    private static bool IsLegacyPfx(string pfxPath)
    {
        try
        {
            using X509Certificate2 probe = new(pfxPath, LegacyCaPassword, X509KeyStorageFlags.EphemeralKeySet);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static X509Certificate2 MigrateLegacyPfx(string pfxPath)
    {
        // Re-exporting a PFX needs the private key in an exportable form, so load with
        // UserKeySet|Exportable for this one-shot migration (writes exactly one key file, the same
        // as the pre-3.0 behavior did on every start). EphemeralKeySet keys cannot be exported
        // ("key not valid for use in its specified state"). Everything afterwards loads memory-only.
        using X509Certificate2 legacy = new(pfxPath, LegacyCaPassword,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
        string newPassword = NewRandomPassword();
        byte[] pfx = legacy.Export(X509ContentType.Pfx, newPassword);
        WritePfx(pfxPath, pfx);
        CryptographicOperations.ZeroMemory(pfx);
        CredentialStore.SetCaPassword(newPassword);
        Logger.Write($"CA PFX migrated to a random Credential-Manager-backed password (thumbprint {legacy.Thumbprint})");
        return LoadPfx(pfxPath, newPassword);
    }

    private static X509Certificate2 CreateCa(string pfxPath)
    {
        using RSA rsa = RSA.Create(2048);
        var req = new CertificateRequest(CaSubject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        using X509Certificate2 created = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));

        string password = NewRandomPassword();
        byte[] pfx = created.Export(X509ContentType.Pfx, password);
        WritePfx(pfxPath, pfx);
        CryptographicOperations.ZeroMemory(pfx);
        CredentialStore.SetCaPassword(password);
        Logger.Write($"new CA created with a random Credential-Manager-backed password (thumbprint {created.Thumbprint})");
        return LoadPfx(pfxPath, password);
    }

    private static string NewRandomPassword()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    }

    private static void WritePfx(string pfxPath, byte[] pfx)
    {
        try
        {
            // Write to a sibling temp file first: Windows keeps an open-handle cache for the old
            // file content while it is being replaced, and an in-place overwrite can leave readers
            // (including this same process) seeing stale bytes on some configurations.
            string tmpPath = pfxPath + ".tmp";
            File.WriteAllBytes(tmpPath, pfx);
            TightenAcl(tmpPath);
            File.Delete(pfxPath);
            File.Move(tmpPath, pfxPath);
        }
        catch (Exception ex)
        {
            Logger.Write($"ca.pfx write/ACL failed: {ex.Message}");
            throw;
        }
    }

    // Replace the file's ACL with an allow list for the current user, SYSTEM and administrators,
    // denying everyone else. Failures are logged but do not block loading (the file still works with
    // the default profile ACL, just less tightly locked down).
    private static void TightenAcl(string path)
    {
        try
        {
            FileInfo fi = new FileInfo(path);
            FileSecurity acl = fi.GetAccessControl();
            acl.SetAccessRuleProtection(true, preserveInheritance: false);
            foreach (FileSystemAccessRule existing in acl.GetAccessRules(true, true, typeof(NTAccount)).Cast<FileSystemAccessRule>().ToList())
            {
                acl.RemoveAccessRuleSpecific(existing);
            }

            string currentUser = WindowsIdentity.GetCurrent().Name ?? "";
            acl.AddAccessRule(new FileSystemAccessRule(
                currentUser, FileSystemRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(
                "NT AUTHORITY\\SYSTEM", FileSystemRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(
                "BUILTIN\\Administrators", FileSystemRights.FullControl, AccessControlType.Allow));

            fi.SetAccessControl(acl);
        }
        catch (Exception ex)
        {
            Logger.Write($"TightenAcl failed for {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    private static readonly object LeafLock = new();
    private static readonly Dictionary<string, X509Certificate2> LeafCache = new(StringComparer.OrdinalIgnoreCase);

    // SChannel fallback path only (the helper uses ManagedTls instead). Windows SChannel
    // cannot use ephemeral (in-memory) keys - it requires a persisted key, so this writes one
    // leaf key container per host. That is a known residual of the in-process fallback path
    // (used only when the helper is not running); the helper's primary ManagedTls path keeps
    // every key in memory and writes nothing.
    public static X509Certificate2 GetLeaf(X509Certificate2 ca, string host)
    {
        lock (LeafLock)
        {
            if (LeafCache.TryGetValue(host, out X509Certificate2? cached))
            {
                return cached;
            }
        }

        using RSA rsa = RSA.Create(2048);
        var req = CreateLeafRequest(host, rsa);
        byte[] serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using X509Certificate2 signed = req.Create(ca, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30), serial);
        using X509Certificate2 withKey = signed.CopyWithPrivateKey(rsa);
        byte[] pfx = withKey.Export(X509ContentType.Pfx, "hutao-proxy-leaf");
        X509Certificate2 leaf = new(pfx, "hutao-proxy-leaf", X509KeyStorageFlags.UserKeySet);

        lock (LeafLock)
        {
            LeafCache[host] = leaf;
        }
        return leaf;
    }

    // Returns (leaf DER, CA DER, private key) without touching the user profile.
    // The CA DER lets the TLS server send a full chain so clients with their own trust
    // stores (Go/Node/mobile) can build the chain without consulting the Windows store.
    // Used by ManagedTls (the helper's TLS server).
    public static (byte[] LeafCertificate, byte[] CaCertificate, RSA PrivateKey) CreateLeaf(X509Certificate2 ca, string host)
    {
        RSA rsa = RSA.Create(2048);
        var req = CreateLeafRequest(host, rsa);
        byte[] serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using X509Certificate2 leaf = req.Create(ca, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30), serial);
        return (leaf.Export(X509ContentType.Cert), ca.Export(X509ContentType.Cert), rsa);
    }

    private static CertificateRequest CreateLeafRequest(string host, RSA rsa)
    {
        var req = new CertificateRequest($"CN={host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true)); // serverAuth EKU
        req.CertificateExtensions.Add(BuildDnsSanExtension(host));
        return req;
    }

    private static X509Extension BuildDnsSanExtension(string host)
    {
        byte[] dns = System.Text.Encoding.ASCII.GetBytes(host);
        byte[] tagged = DerTagLengthValue(0x82, dns);   // [2] dNSName
        byte[] sequence = DerTagLengthValue(0x30, tagged); // SEQUENCE
        return new X509Extension("2.5.29.17", sequence, false);
    }

    private static byte[] DerTagLengthValue(int tag, byte[] payload)
    {
        if (payload.Length < 128)
        {
            byte[] out1 = new byte[2 + payload.Length];
            out1[0] = (byte)tag;
            out1[1] = (byte)payload.Length;
            payload.CopyTo(out1, 2);
            return out1;
        }
        byte[] lenBytes = BitConverter.GetBytes(payload.Length);
        if (BitConverter.IsLittleEndian) Array.Reverse(lenBytes);
        int lenLen = lenBytes.Length;
        while (lenLen > 1 && lenBytes[^lenLen] == 0) lenLen--;
        byte[] outN = new byte[2 + lenLen + payload.Length];
        outN[0] = (byte)tag;
        outN[1] = (byte)(0x80 | lenLen);
        Array.Copy(lenBytes, lenBytes.Length - lenLen, outN, 2, lenLen);
        payload.CopyTo(outN, 2 + lenLen);
        return outN;
    }

    public static bool IsCaInstalled(X509Certificate2 ca, StoreLocation location = StoreLocation.CurrentUser)
    {
        using X509Store store = new(StoreName.Root, location);
        store.Open(OpenFlags.ReadOnly);
        foreach (X509Certificate2 c in store.Certificates)
        {
            if (c.Thumbprint == ca.Thumbprint)
            {
                return true;
            }
        }
        return false;
    }

    public static void InstallCa(X509Certificate2 ca, StoreLocation location = StoreLocation.CurrentUser)
    {
        // Never place a certificate carrying a private key into the Root trust store.
        X509Certificate2 publicOnly = ca.HasPrivateKey ? new X509Certificate2(ca.RawData) : ca;
        try
        {
            using X509Store store = new(StoreName.Root, location);
            store.Open(OpenFlags.ReadWrite);
            if (!store.Certificates.Contains(publicOnly))
            {
                store.Add(publicOnly);
            }
        }
        finally
        {
            if (!ReferenceEquals(publicOnly, ca)) publicOnly.Dispose();
        }
    }

    public static void UninstallCa(X509Certificate2 ca, string? dir = null, StoreLocation location = StoreLocation.CurrentUser)
    {
        string thumb = ca.Thumbprint;

        try
        {
            using X509Store store = new(StoreName.Root, location);
            store.Open(OpenFlags.ReadWrite);
            var hits = new List<X509Certificate2>();
            foreach (X509Certificate2 c in store.Certificates)
            {
                if (c.Thumbprint == thumb) hits.Add(c);
            }
            foreach (X509Certificate2 c in hits)
            {
                try { store.Remove(c); } catch { }
                c.Dispose();
            }
        }
        catch { }

        try
        {
            if (dir != null)
            {
                string pfxPath = Path.Combine(dir, CaFileName);
                if (File.Exists(pfxPath)) File.Delete(pfxPath);
            }
        }
        catch { }

        try { CredentialStore.DeleteCaPassword(); } catch { }
    }
}
