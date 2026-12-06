#nullable enable
namespace youtube_dl_gui;

using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

// Compiled into both application and standalone updater. A signed object
// that fails trust verification is never eligible for hash-only fallback.
internal static class ExecutableTrust {
    internal enum SignatureStatus { Unsigned, Valid, Invalid }
    private enum CertificateTable { Absent, Present, Malformed }
    private enum CatalogStatus { Missing, Valid, Invalid }

    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_WHOLECHAIN = 1;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_CHOICE_CATALOG = 2;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT = 0x80;
    private const uint TRUST_E_NOSIGNATURE = 0x800B0100;
    private const uint CRYPT_E_NOT_FOUND = 0x80092004;
    private const int ERROR_NOT_FOUND = 1168;
    private const int MAX_PATH = 260;
    private static readonly Guid GenericVerifyAction = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private static readonly Guid DriverActionVerify = new("F750E6C3-38EE-11D1-85E5-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustCatalogInfo {
        public uint cbStruct;
        public uint dwCatalogVersion;
        public IntPtr pcwszCatalogFilePath;
        public IntPtr pcwszMemberTag;
        public IntPtr pcwszMemberFilePath;
        public IntPtr hMemberFile;
        public IntPtr pbCalculatedFileHash;
        public uint cbCalculatedFileHash;
        public IntPtr pcCatalogContext;
        public IntPtr hCatAdmin;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CatalogInfo {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MAX_PATH)]
        public string wszCatalogFile;
    }

    // CRYPT_PROVIDER_CERT starts with these fields. Read the leaf certificate
    // of the signer selected by the same native trust operation, not an
    // independently parsed (potentially different) embedded signature.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertPrefix {
        public uint cbStruct;
        public IntPtr pCert;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WinTrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr data, uint signerIndex,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certIndex);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void SetLastError(uint error);

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptCATAdminAcquireContext2(out IntPtr admin, ref Guid subsystem,
        string? hashAlgorithm, IntPtr strongHashPolicy, uint flags);
    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr admin, IntPtr file,
        ref uint hashLength, [Out] byte[]? hash, uint flags);
    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern IntPtr CryptCATAdminEnumCatalogFromHash(IntPtr admin, byte[] hash,
        uint hashLength, uint flags, IntPtr previous);
    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptCATCatalogInfoFromContext(IntPtr context, ref CatalogInfo info, uint flags);
    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern bool CryptCATAdminReleaseCatalogContext(IntPtr admin, IntPtr context, uint flags);
    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern bool CryptCATAdminReleaseContext(IntPtr admin, uint flags);

    private static WinTrustData CreateTrustData(IntPtr fileInfoPointer) => new() {
        cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
        dwUIChoice = WTD_UI_NONE,
        fdwRevocationChecks = WTD_REVOKE_WHOLECHAIN,
        dwUnionChoice = WTD_CHOICE_FILE,
        pFile = fileInfoPointer,
        dwStateAction = WTD_STATEACTION_VERIFY,
        dwProvFlags = WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT,
    };

    private static string? VerifiedSignerSha256(IntPtr state) {
        if (state == IntPtr.Zero) return null;
        IntPtr data = WTHelperProvDataFromStateData(state);
        if (data == IntPtr.Zero) return null;
        IntPtr signer = WTHelperGetProvSignerFromChain(data, 0, false, 0);
        if (signer == IntPtr.Zero) return null;
        IntPtr certificate = WTHelperGetProvCertFromChain(signer, 0);
        if (certificate == IntPtr.Zero) return null;
        ProviderCertPrefix prefix = Marshal.PtrToStructure<ProviderCertPrefix>(certificate);
        if (prefix.cbStruct < Marshal.SizeOf<ProviderCertPrefix>() || prefix.pCert == IntPtr.Zero) return null;
        using X509Certificate2 leaf = new(prefix.pCert);
        using SHA256 sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(leaf.RawData)).Replace("-", "").ToLowerInvariant();
    }

    private static uint VerifyTrust(IntPtr subject, uint choice, out int lastError, out string? publisher) {
        WinTrustData data = CreateTrustData(subject);
        data.dwUnionChoice = choice;
        Guid action = GenericVerifyAction;
        publisher = null;
        try {
            SetLastError(0);
            uint result = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            lastError = Marshal.GetLastWin32Error();
            if (result == 0) publisher = VerifiedSignerSha256(data.hWVTStateData);
            return result;
        }
        finally {
            // Release the native verification state even when signer extraction
            // or verification fails. Keep subject memory alive until after CLOSE.
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            WinVerifyTrust(new IntPtr(-1), ref action, ref data);
        }
    }

    private static uint VerifyFile(string path, FileStream stream, out int lastError, out string? publisher) {
        IntPtr name = IntPtr.Zero, info = IntPtr.Zero;
        try {
            name = Marshal.StringToCoTaskMemUni(path);
            WinTrustFileInfo file = new() {
                cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                pcwszFilePath = name,
                hFile = stream.SafeFileHandle.DangerousGetHandle(),
            };
            info = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(file, info, false);
            stream.Position = 0;
            return VerifyTrust(info, WTD_CHOICE_FILE, out lastError, out publisher);
        }
        finally {
            if (info != IntPtr.Zero) Marshal.FreeCoTaskMem(info);
            if (name != IntPtr.Zero) Marshal.FreeCoTaskMem(name);
        }
    }

    private static CatalogStatus VerifyCatalog(string path, FileStream stream, string algorithm, out string? publisher) {
        publisher = null;
        IntPtr admin = IntPtr.Zero, context = IntPtr.Zero;
        IntPtr catalogPath = IntPtr.Zero, memberTag = IntPtr.Zero, memberPath = IntPtr.Zero;
        IntPtr hashPointer = IntPtr.Zero, trustInfo = IntPtr.Zero;
        try {
            Guid driver = DriverActionVerify;
            if (!CryptCATAdminAcquireContext2(out admin, ref driver, algorithm, IntPtr.Zero, 0))
                return CatalogStatus.Invalid;
            IntPtr handle = stream.SafeFileHandle.DangerousGetHandle();
            uint length = 0;
            stream.Position = 0;
            if (!CryptCATAdminCalcHashFromFileHandle2(admin, handle, ref length, null, 0)
                || length == 0 || length > 4096) return CatalogStatus.Invalid;
            byte[] hash = new byte[length];
            stream.Position = 0;
            if (!CryptCATAdminCalcHashFromFileHandle2(admin, handle, ref length, hash, 0)
                || length != hash.Length) return CatalogStatus.Invalid;
            SetLastError(0);
            context = CryptCATAdminEnumCatalogFromHash(admin, hash, length, 0, IntPtr.Zero);
            int error = Marshal.GetLastWin32Error();
            if (context == IntPtr.Zero)
                return error == 0 || error == ERROR_NOT_FOUND || unchecked((uint)error) == CRYPT_E_NOT_FOUND
                    ? CatalogStatus.Missing : CatalogStatus.Invalid;

            CatalogInfo catalog = new() {
                cbStruct = (uint)Marshal.SizeOf<CatalogInfo>(),
                wszCatalogFile = string.Empty,
            };
            if (!CryptCATCatalogInfoFromContext(context, ref catalog, 0)
                || string.IsNullOrWhiteSpace(catalog.wszCatalogFile)) return CatalogStatus.Invalid;
            // Verify membership and signer together, using the same opened file,
            // hash and catalog admin context (not just the catalog's own signature).
            catalogPath = Marshal.StringToCoTaskMemUni(catalog.wszCatalogFile);
            memberTag = Marshal.StringToCoTaskMemUni(BitConverter.ToString(hash).Replace("-", ""));
            memberPath = Marshal.StringToCoTaskMemUni(path);
            hashPointer = Marshal.AllocCoTaskMem(hash.Length);
            Marshal.Copy(hash, 0, hashPointer, hash.Length);
            WinTrustCatalogInfo info = new() {
                cbStruct = (uint)Marshal.SizeOf<WinTrustCatalogInfo>(),
                pcwszCatalogFilePath = catalogPath,
                pcwszMemberTag = memberTag,
                pcwszMemberFilePath = memberPath,
                hMemberFile = handle,
                pbCalculatedFileHash = hashPointer,
                cbCalculatedFileHash = length,
                hCatAdmin = admin,
            };
            trustInfo = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustCatalogInfo>());
            Marshal.StructureToPtr(info, trustInfo, false);
            stream.Position = 0;
            return VerifyTrust(trustInfo, WTD_CHOICE_CATALOG, out _, out publisher) == 0
                && publisher is not null ? CatalogStatus.Valid : CatalogStatus.Invalid;
        }
        finally {
            foreach (IntPtr pointer in new[] { trustInfo, hashPointer, memberPath, memberTag, catalogPath })
                if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer);
            if (context != IntPtr.Zero && admin != IntPtr.Zero) CryptCATAdminReleaseCatalogContext(admin, context, 0);
            if (admin != IntPtr.Zero) CryptCATAdminReleaseContext(admin, 0);
        }
    }

    // Independently inspect the PE security directory. A corrupt or unreadable
    // embedded signature can cause WinVerifyTrust to report NOSIGNATURE; that
    // must not make an object eligible for legacy unsigned compatibility.
    private static CertificateTable ReadCertificateTable(Stream stream) {
        if (!stream.CanSeek || stream.Length < 64) return CertificateTable.Malformed;
        using BinaryReader reader = new(stream, System.Text.Encoding.UTF8, true);
        stream.Position = 0;
        if (reader.ReadUInt16() != 0x5A4D) return CertificateTable.Malformed;
        stream.Position = 0x3C;
        long pe = reader.ReadUInt32();
        if (pe < 64 || pe > stream.Length - 24) return CertificateTable.Malformed;
        stream.Position = pe;
        if (reader.ReadUInt32() != 0x00004550) return CertificateTable.Malformed;
        stream.Position = pe + 20;
        int optionalSize = reader.ReadUInt16();
        ushort characteristics = reader.ReadUInt16();
        if ((characteristics & 2) == 0 || (characteristics & 0x2000) != 0)
            return CertificateTable.Malformed;
        long optional = pe + 24;
        if (optionalSize < 2 || optionalSize > stream.Length - optional) return CertificateTable.Malformed;
        stream.Position = optional;
        ushort magic = reader.ReadUInt16();
        int directories = magic == 0x10B ? 96 : magic == 0x20B ? 112 : 0;
        if (directories == 0 || optionalSize < directories + 40) return CertificateTable.Malformed;
        stream.Position = optional + directories - 4;
        uint count = reader.ReadUInt32();
        if (count < 5 || count > (optionalSize - directories) / 8) return CertificateTable.Malformed;
        stream.Position = optional + directories + 4 * 8;
        uint offset = reader.ReadUInt32(), length = reader.ReadUInt32();
        if (offset == 0 && length == 0) return CertificateTable.Absent;
        if (offset == 0 || length < 8 || (offset & 7) != 0
            || (long)offset + length > stream.Length) return CertificateTable.Malformed;
        return CertificateTable.Present;
    }

    private static SignatureStatus InspectOpened(string path, FileStream stream, out string? publisher) {
        publisher = null;
        CertificateTable table = ReadCertificateTable(stream);
        if (table == CertificateTable.Malformed) return SignatureStatus.Invalid;
        uint status = VerifyFile(path, stream, out int lastError, out publisher);
        if (status == 0) return publisher is not null ? SignatureStatus.Valid : SignatureStatus.Invalid;
        publisher = null;
        if (table != CertificateTable.Absent || status != TRUST_E_NOSIGNATURE
            || (lastError != 0 && unchecked((uint)lastError) != TRUST_E_NOSIGNATURE))
            return SignatureStatus.Invalid;

        foreach (string algorithm in new[] { "SHA256", "SHA1" }) {
            CatalogStatus catalog = VerifyCatalog(path, stream, algorithm, out publisher);
            if (catalog == CatalogStatus.Valid) return SignatureStatus.Valid;
            if (catalog == CatalogStatus.Invalid) return SignatureStatus.Invalid;
        }
        return SignatureStatus.Unsigned;
    }

    internal static SignatureStatus GetStatus(string path) => Inspect(path, out _);

    internal static SignatureStatus Inspect(string path, out string? publisher) {
        publisher = null;
        if (string.IsNullOrWhiteSpace(path)) return SignatureStatus.Invalid;
        try {
            using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return InspectOpened(path, stream, out publisher);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or CryptographicException or ExternalException or DllNotFoundException or EntryPointNotFoundException
            or System.Security.SecurityException or NotSupportedException) {
            publisher = null;
            return SignatureStatus.Invalid;
        }
    }
    // Reviewed, compiled-in SHA-256 hashes of the DER signing certificates.
    // Empty until the owner independently enrolls a publisher. No value from
    // GitHub metadata, environment, a candidate certificate, or an INI file
    // can enroll itself. Explicit rotation may add multiple reviewed pins.
    private static readonly string[] ApprovedApplicationPublisherSha256 = [];
    private const bool AllowLegacyUnsignedApplication = true;

    private static bool IsSha256(string? value) => value is not null && value.Length == 64 && value.All(Uri.IsHexDigit);

    internal static bool IsApplicationSignatureAllowed(SignatureStatus candidate, string? publisher,
            SignatureStatus? installed, string[] approved, bool allowLegacyUnsigned, out string detail) {
        if (candidate == SignatureStatus.Unsigned && publisher is null) {
            if (allowLegacyUnsigned && (installed is null || installed == SignatureStatus.Unsigned)) {
                detail = "Legacy unsigned release: SHA-256 integrity only; publisher not authenticated.";
                return true;
            }
            detail = "Unsigned release refused: signed or indeterminate installed application, or legacy compatibility disabled.";
            return false;
        }
        if (candidate != SignatureStatus.Valid || !IsSha256(publisher)) {
            detail = "Application signature is invalid, revoked, or indeterminate.";
            return false;
        }
        if (approved is null || approved.Length == 0 || approved.Any(pin => !IsSha256(pin))
            || !approved.Any(pin => string.Equals(pin, publisher, StringComparison.OrdinalIgnoreCase))) {
            detail = "Application publisher is not independently enrolled in this updater.";
            return false;
        }
        detail = "Application publisher and certificate-chain trust verified.";
        return true;
    }

    internal static bool VerifyApplicationRelease(string stagedPath, string installedPath,
            string expectedDigest, out string detail) {
        detail = "Application release could not be verified.";
        if (!IsSha256(expectedDigest) || string.IsNullOrWhiteSpace(stagedPath)
            || string.IsNullOrWhiteSpace(installedPath)) return false;
        try {
            if ((File.GetAttributes(stagedPath) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return false;
            // Bind the mandatory digest and signature evaluation to a single
            // opened file, denying writes/deletes during both checks.
            using FileStream staged = File.Open(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using SHA256 sha = SHA256.Create();
            string digest = BitConverter.ToString(sha.ComputeHash(staged)).Replace("-", "");
            if (!string.Equals(digest, expectedDigest, StringComparison.OrdinalIgnoreCase)) {
                detail = "Application release SHA-256 mismatch.";
                return false;
            }
            if (!string.Equals(System.Reflection.AssemblyName.GetAssemblyName(stagedPath).Name,
                    "youtube-dl-gui", StringComparison.OrdinalIgnoreCase)) {
                detail = "Downloaded executable is not the application assembly.";
                return false;
            }
            SignatureStatus candidate = InspectOpened(stagedPath, staged, out string? publisher);
            SignatureStatus? installed = null;
            try {
                FileAttributes attributes = File.GetAttributes(installedPath);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) {
                    detail = "Installed application path is not an ordinary executable.";
                    return false;
                }
                installed = Inspect(installedPath, out _);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            return IsApplicationSignatureAllowed(candidate, publisher, installed,
                ApprovedApplicationPublisherSha256, AllowLegacyUnsignedApplication, out detail);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or CryptographicException or BadImageFormatException or ExternalException
            or DllNotFoundException or EntryPointNotFoundException or System.Security.SecurityException
            or NotSupportedException) {
            detail = "Application release verification could not establish trust (" + ex.GetType().Name + ").";
            return false;
        }
    }

}
