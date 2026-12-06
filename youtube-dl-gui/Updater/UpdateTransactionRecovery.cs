#nullable enable
namespace youtube_dl_gui;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

// One implementation compiled into the main application and updater.
internal static class UpdateTransactionRecovery {
    // A receipt is written and flushed before either executable is moved.
    // It is crash-recovery provenance, not an authentication boundary against
    // an attacker already able to modify the installation directory.
    private const string ReceiptVersion = "YTDL-GUI-UPDATE-TRANSACTION-1";
    private const int MaxReceiptBytes = 16384;
    internal sealed class ReplacementReceipt {
        internal string Application = string.Empty;
        internal string Staged = string.Empty;
        internal string OldHash = string.Empty;
        internal string NewHash = string.Empty;
        internal byte[] Bytes = Array.Empty<byte>();
        internal string Backup => Application + ".old";
        internal string PathName => Application + ".update-state";
    }

    private static bool IsDigest(string? value) =>
        value is not null && value.Length == 64 && value.All(Uri.IsHexDigit);

    internal static bool PathPresent(string path) {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static void RequireOrdinaryFile(string path) {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Updater refuses a directory or reparse-point transaction entry: " + path);
    }

    private static string HashApplicationFile(string path, CancellationToken cancellation) {
        RequireOrdinaryFile(path);
        using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!string.Equals(AssemblyName.GetAssemblyName(path).Name, "youtube-dl-gui", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Updater transaction file is not the application assembly.");
        return BitConverter.ToString(ComputeHashWithCancellation(stream, cancellation)).Replace("-", "").ToLowerInvariant();
    }

    internal static bool MatchesApplicationHash(string path, string expected) =>
        IsDigest(expected) && PathPresent(path) &&
        string.Equals(HashApplicationFile(path, CancellationToken.None), expected, StringComparison.OrdinalIgnoreCase);

    private static bool ValidStagedName(string name) {
        string[] components = name.Split('.');
        return components.Length == 4 && components[0] == "update" &&
            int.TryParse(components[1], out int pid) && pid > 0 &&
            Guid.TryParseExact(components[2], "N", out _) && components[3] == "part";
    }

    internal static ReplacementReceipt CreateReplacementReceipt(string applicationPath, string stagedPath,
            string expectedNewHash, CancellationToken cancellation) {
        string application = Path.GetFullPath(applicationPath), staged = Path.GetFullPath(stagedPath);
        if (!string.Equals(Path.GetDirectoryName(application), Path.GetDirectoryName(staged), StringComparison.OrdinalIgnoreCase)
            || !ValidStagedName(Path.GetFileName(staged)) || !IsDigest(expectedNewHash))
            throw new InvalidDataException("Updater replacement is not a same-directory verified transaction.");
        if (PathPresent(application + ".old") || PathPresent(application + ".update-state"))
            throw new IOException("An existing updater transaction requires review before replacement.");
        string oldHash = PathPresent(application) ? HashApplicationFile(application, cancellation) : "-";
        string newHash = HashApplicationFile(staged, cancellation);
        if (!string.Equals(newHash, expectedNewHash, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("Staged executable changed after verification.");
        var receipt = new ReplacementReceipt {
            Application = application, Staged = staged, OldHash = oldHash, NewHash = newHash
        };
        string payload = string.Join("\n", ReceiptVersion,
            Convert.ToBase64String(new UTF8Encoding(false, true).GetBytes(application)),
            Path.GetFileName(staged), oldHash, newHash);
        receipt.Bytes = new UTF8Encoding(false, true).GetBytes(payload);
        if (receipt.Bytes.Length > MaxReceiptBytes) throw new IOException("Updater transaction receipt exceeds its limit.");
        cancellation.ThrowIfCancellationRequested();
        // A colliding or partially written receipt must never be overwritten.
        using (FileStream stream = new(receipt.PathName, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
            stream.Write(receipt.Bytes, 0, receipt.Bytes.Length);
            stream.Flush(true);
        }
        return receipt;
    }

    private static byte[] ReadReceiptBytes(string path) {
        RequireOrdinaryFile(path);
        using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length <= 0 || stream.Length > MaxReceiptBytes) throw new InvalidDataException("Invalid updater receipt length.");
        byte[] bytes = new byte[(int)stream.Length];
        int offset = 0;
        while (offset < bytes.Length) {
            int read = stream.Read(bytes, offset, bytes.Length - offset);
            if (read == 0) throw new EndOfStreamException("Incomplete updater receipt.");
            offset += read;
        }
        if (stream.ReadByte() != -1) throw new InvalidDataException("Updater receipt changed during reading.");
        return bytes;
    }

    private static ReplacementReceipt ReadReplacementReceipt(string applicationPath) {
        string application = Path.GetFullPath(applicationPath);
        byte[] bytes = ReadReceiptBytes(application + ".update-state");
        string[] fields = new UTF8Encoding(false, true).GetString(bytes).Split('\n');
        if (fields.Length != 5 || fields[0] != ReceiptVersion || !ValidStagedName(fields[2])
            || (fields[3] != "-" && !IsDigest(fields[3])) || !IsDigest(fields[4])
            || !string.Equals(new UTF8Encoding(false, true).GetString(Convert.FromBase64String(fields[1])),
                application, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid or mismatched updater transaction receipt.");
        return new ReplacementReceipt {
            Application = application,
            Staged = Path.Combine(Path.GetDirectoryName(application)!, fields[2]),
            OldHash = fields[3], NewHash = fields[4], Bytes = bytes
        };
    }

    internal static void AssertReceiptUnchanged(ReplacementReceipt receipt) {
        if (!ReadReceiptBytes(receipt.PathName).SequenceEqual(receipt.Bytes))
            throw new IOException("The updater transaction receipt changed.");
    }

    // Cleanup only after the old application is back at the live path.
    // An unexpected staged object is preserved, as is the receipt for review.
    private static void FinishRestoredTransaction(ReplacementReceipt receipt) {
        AssertReceiptUnchanged(receipt);
        if (!MatchesApplicationHash(receipt.Application, receipt.OldHash) || PathPresent(receipt.Backup))
            throw new IOException("The prior application could not be proven restored.");
        if (PathPresent(receipt.Staged)) {
            if (!MatchesApplicationHash(receipt.Staged, receipt.NewHash))
                throw new IOException("The staged recovery file is not the recorded executable.");
            File.Delete(receipt.Staged);
        }
        AssertReceiptUnchanged(receipt);
        File.Delete(receipt.PathName);
    }

    // Reconstruct the last known executable BEFORE a redownload. Never
    // promote an inherited .old solely on a managed assembly-name match.
    // Old updater versions without a receipt require manual review.
    internal static bool TryRestoreInterruptedBackup(string applicationPath) {
        if (string.IsNullOrWhiteSpace(applicationPath)) return false;
        try {
            string application = Path.GetFullPath(applicationPath);
            string backup = application + ".old", marker = application + ".update-state";
            if (!PathPresent(marker)) return !PathPresent(backup);
            ReplacementReceipt receipt = ReadReplacementReceipt(application);
            if (PathPresent(application) && PathPresent(backup))
                return false; // Both versions survive; do not guess which is healthy.
            if (!PathPresent(application) && MatchesApplicationHash(backup, receipt.OldHash)) {
                AssertReceiptUnchanged(receipt);
                File.Move(backup, application);
            }
            if (!MatchesApplicationHash(application, receipt.OldHash)) return false;
            FinishRestoredTransaction(receipt);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or BadImageFormatException or InvalidDataException or FormatException or CryptographicException or System.Security.SecurityException
            or NotSupportedException) {
            Debug.WriteLine($"Updater preserved an ambiguous or unrecoverable transaction: {ex}");
            return false;
        }
    }

    internal static void RollbackReplacement(ReplacementReceipt receipt) {
        AssertReceiptUnchanged(receipt);
        if (receipt.OldHash == "-") {
            // A first installation has no prior copy. Preserve a verified
            // candidate if it has reached the live name; do not delete the
            // only potentially recoverable executable.
            if (PathPresent(receipt.Application)) return;
            if (PathPresent(receipt.Staged)) return;
            File.Delete(receipt.PathName);
            return;
        }
        if (PathPresent(receipt.Backup)) {
            if (!MatchesApplicationHash(receipt.Backup, receipt.OldHash))
                throw new IOException("The recorded prior executable changed; both files have been preserved.");
            if (PathPresent(receipt.Application)) {
                if (!MatchesApplicationHash(receipt.Application, receipt.NewHash))
                    throw new IOException("The live file is not the recorded replacement; both files have been preserved.");
                File.Replace(receipt.Backup, receipt.Application, null, true);
            }
            else File.Move(receipt.Backup, receipt.Application);
        }
        FinishRestoredTransaction(receipt);
    }

    internal static byte[] ComputeHashWithCancellation(Stream stream, CancellationToken cancellation) {
        using SHA256 hash = SHA256.Create();
        byte[] buffer = new byte[81920];
        while (true) {
            cancellation.ThrowIfCancellationRequested();
            int read = stream.Read(buffer, 0, buffer.Length);
            cancellation.ThrowIfCancellationRequested();
            if (read == 0) break;
            hash.TransformBlock(buffer, 0, read, buffer, 0);
        }
        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        cancellation.ThrowIfCancellationRequested();
        return hash.Hash;
    }

    // Called only after the real main window has completed its startup
    // load and Shown event. It confirms startup, not every application feature
    // or the authenticity of a hostile same-user installation directory.
    internal static bool TryConfirmStartedApplication(string applicationPath, bool deleteBackup) {
        try {
            string application = Path.GetFullPath(applicationPath);
            if (!PathPresent(application + ".update-state"))
                return !PathPresent(application + ".old"); // never delete a legacy/unowned backup
            ReplacementReceipt receipt = ReadReplacementReceipt(application);
            if (!MatchesApplicationHash(application, receipt.NewHash) || PathPresent(receipt.Staged))
                return false;
            AssertReceiptUnchanged(receipt);
            if (PathPresent(receipt.Backup)) {
                if (!MatchesApplicationHash(receipt.Backup, receipt.OldHash)) return false;
                // Honor the application's existing backup retention preference.
                // When retaining, free the fixed transaction name by moving
                // the verified previous copy to a unique create-only name.
                if (deleteBackup) File.Delete(receipt.Backup);
                else {
                    string retained = receipt.Backup + ".retained." + Guid.NewGuid().ToString("N");
                    File.Move(receipt.Backup, retained);
                    if (!MatchesApplicationHash(retained, receipt.OldHash))
                        return false; // preserve the moved bytes for manual review
                }
            }
            // If a crash interrupted cleanup after retiring the backup,
            // confirming the same live hash can finish removing the receipt.
            AssertReceiptUnchanged(receipt);
            File.Delete(receipt.PathName);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or BadImageFormatException or InvalidDataException or FormatException or CryptographicException
            or System.Security.SecurityException or NotSupportedException) {
            Debug.WriteLine("Updater startup confirmation preserved an ambiguous transaction: " + ex);
            return false;
        }
    }

}
