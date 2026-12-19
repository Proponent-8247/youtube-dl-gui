#nullable enable
namespace youtube_dl_gui;

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

internal enum DownloadHistoryState {
    Disabled,
    Dormant,
    Healthy,
    Migratable,
    Missing,
    Partial,
    Unsafe,
    Unavailable,
    Invalid
}

internal sealed class DownloadHistoryReport {
    public DownloadHistoryState State { get; set; }
    public int ArchiveEntries { get; set; }
    public int CompletedMedia { get; set; }
    public int IdentifiedMedia { get; set; }
    public int MetadataRecovered { get; set; }
    public int FilenameRecovered { get; set; }
    public int UnresolvedMedia { get; set; }
    public int MigrationCount { get; set; }
    public bool CanReconcile { get; set; }
    public string Message { get; set; } = string.Empty;
    internal string ArchiveDigest { get; set; } = string.Empty;
    internal string[] ArchiveSnapshot { get; set; } = Array.Empty<string>();
}

internal sealed class DownloadHistoryLease : IDisposable {
    private Mutex? mutex;
    private FileStream? fileLock;
    private readonly List<Microsoft.Win32.SafeHandles.SafeFileHandle> outputGuards = [];

    internal void HoldOutputDirectory(Microsoft.Win32.SafeHandles.SafeFileHandle handle) => outputGuards.Add(handle);
    internal Microsoft.Win32.SafeHandles.SafeFileHandle? FileLockHandle => fileLock?.SafeFileHandle;

    private DownloadHistoryLease(Mutex ownedMutex) {
        mutex = ownedMutex;
    }

    internal DownloadHistoryLease(string name, Func<bool>? cancellationRequested = null) {
        Mutex candidate = new(false, name);
        try {
            while (true) {
                if (cancellationRequested?.Invoke() == true) throw new OperationCanceledException("Download History lease wait was cancelled.");
                try {
                    if (candidate.WaitOne(100)) break;
                }
                catch (AbandonedMutexException) {
                    // The previous owner terminated without releasing the archive lease.
                    // Ownership transfers to this process, so protected work can continue safely.
                    break;
                }
            }
            mutex = candidate;
        }
        catch {
            candidate.Dispose();
            throw;
        }
    }

    internal static bool TryAcquire(string name, out DownloadHistoryLease? lease) {
        Mutex candidate = new(false, name);
        bool acquired;
        try { acquired = candidate.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) {
            candidate.Dispose();
            lease = null;
            return false;
        }
        lease = new DownloadHistoryLease(candidate);
        return true;
    }

    internal void AcquireFileLock(string path, Func<bool>? cancellationRequested = null) {
        if (fileLock is not null) return;
        string? parent = Path.GetDirectoryName(path);
        while (true) {
            if (cancellationRequested?.Invoke() == true) throw new OperationCanceledException("Download History file-lock wait was cancelled.");
            try {
                fileLock = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (IOException ex) {
                int nativeError = ex.HResult & 0xFFFF;
                if (nativeError is not 32 and not 33 || parent.IsNullEmptyWhitespace() || !Directory.Exists(parent)) throw;
                if (cancellationRequested?.Invoke() == true) throw new OperationCanceledException("Download History file-lock wait was cancelled.");
                Thread.Sleep(100);
            }
        }
    }

    internal bool TryAcquireFileLock(string path) {
        try {
            fileLock = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException ex) {
            int nativeError = ex.HResult & 0xFFFF;
            if (nativeError is not 32 and not 33) throw;
            return false;
        }
    }

    public void Dispose() {
        for (int i = outputGuards.Count - 1; i >= 0; i--) outputGuards[i].Dispose();
        outputGuards.Clear();
        FileStream? lockFile = Interlocked.Exchange(ref fileLock, null);
        lockFile?.Dispose();

        Mutex? owned = Interlocked.Exchange(ref mutex, null);
        if (owned is null) return;
        try { owned.ReleaseMutex(); }
        finally { owned.Dispose(); }
    }
}

internal sealed class DownloadHistoryExecution {
    internal string ArchivePath { get; }
    internal bool KeepBackup { get; }
    private readonly string[] PreparedArchiveEntries;
    private readonly string LibraryRoot;
    private string OutputDirectory;

    internal DownloadHistoryExecution(string archivePath, bool keepBackup, IEnumerable<string> preparedArchiveEntries,
        string libraryRoot, string outputDirectory) {
        ArchivePath = archivePath;
        KeepBackup = keepBackup;
        LibraryRoot = libraryRoot;
        OutputDirectory = outputDirectory;
        PreparedArchiveEntries = preparedArchiveEntries as string[] ??
            preparedArchiveEntries.Distinct(StringComparer.Ordinal).OrderBy(entry => entry, StringComparer.Ordinal).ToArray();
    }


    internal bool TryBindOutputTemplate(string template, out string safeTemplate, out string error) {
        if (!DownloadHistory.TryValidateOutputTemplate(LibraryRoot, template, out string directory, out safeTemplate, out error))
            return false;
        OutputDirectory = directory;
        return true;
    }

    public DownloadHistoryLease AcquireValidatedLease() => AcquireValidatedLeaseCore(null);

    public DownloadHistoryLease AcquireValidatedLease(Func<bool> cancellationRequested) => AcquireValidatedLeaseCore(cancellationRequested);

    private DownloadHistoryLease AcquireValidatedLeaseCore(Func<bool>? cancellationRequested) {
        DownloadHistoryLease lease = DownloadHistory.AcquireValidatedExecutionLease(ArchivePath, KeepBackup, PreparedArchiveEntries, cancellationRequested);
        try {
            DownloadHistory.AcquireOutputDirectoryGuards(lease, LibraryRoot, OutputDirectory, cancellationRequested);
            return lease;
        }
        catch {
            lease.Dispose();
            throw;
        }
    }


    // This overload deliberately assumes the execution lease is still held by the caller.
    public void RefreshBackupAfterRun() => DownloadHistory.RefreshBackupAfterRun(ArchivePath, KeepBackup);
}

// Owns the same lease and guarded process-start boundary for all three
// download workers. Tests can exercise the compiled boundary without a
// network provider or a noninteractive WinForms desktop.
internal sealed class DownloadHistoryProviderLaunch : IDisposable {
    private readonly DownloadHistoryExecution? Execution;
    private readonly Func<bool> CancellationRequested;
    private DownloadHistoryLease? Lease;
    private bool Disposed;
    internal bool Started { get; private set; }

    internal DownloadHistoryProviderLaunch(DownloadHistoryExecution? execution, Func<bool> cancellationRequested) {
        Execution = execution;
        CancellationRequested = cancellationRequested ?? throw new ArgumentNullException(nameof(cancellationRequested));
        if (!CancellationRequested())
            Lease = Execution?.AcquireValidatedLease(CancellationRequested);
    }

    internal bool TryStart(Process process) {
        if (Disposed) throw new ObjectDisposedException(nameof(DownloadHistoryProviderLaunch));
        if (Started) throw new InvalidOperationException("The provider launch already started a process.");
        // Cancellation must be checked after waiting for the lease, even
        // when history is disabled. Never start a protected process without
        // the same lease and directory guards it will use for its lifetime.
        if (CancellationRequested() || (Execution is not null && Lease is null)) return false;
        if (!DownloadHistory.TryStartProvider(process, Execution, CancellationRequested)) return false;
        Started = true;
        return true;
    }

    public void Dispose() {
        if (Disposed) return;
        Disposed = true;
        Lease?.Dispose();
        Lease = null;
    }
}

internal sealed class DownloadHistorySettingsSnapshot {
    internal bool SettingsCommitPending { get; init; }
    internal bool Enabled { get; init; }
    internal string ArchivePath { get; init; } = string.Empty;
    internal bool KeepBackup { get; init; }
    internal bool FailIfUnavailable { get; init; }
    internal bool EverEnabled { get; init; }
    internal bool NeedsReconciliation { get; init; }
    internal string BoundLibraryRoot { get; init; } = string.Empty;
    internal string BoundArchivePath { get; init; } = string.Empty;
    internal string InventoryRoots { get; init; } = string.Empty;
    internal string? PreparedKey { get; init; }
    internal string? PreparedArchiveFloorPath { get; init; }
    internal string[] PreparedArchiveFloor { get; init; } = Array.Empty<string>();
    internal DownloadHistoryReport LastReport { get; init; } = new();
}

internal sealed class DownloadHistoryAnalysis {
    internal DownloadHistoryReport Report { get; } = new();
    internal string LibraryRoot { get; init; } = string.Empty;
    internal string ArchivePath { get; init; } = string.Empty;
    internal bool ArchiveExists { get; set; }
    internal bool ArchiveValid { get; set; }
    internal bool ArchiveNeedsRewrite { get; set; }
    internal bool ArchiveWasInvalid { get; set; }
    internal bool UsedBackup { get; set; }
    internal bool RecoverMissingEntries { get; set; }
    internal HashSet<string> ArchiveEntries { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> RecoveredEntries { get; } = new(StringComparer.Ordinal);
}

internal static class DownloadHistory {
    private const string ConfigName = "DownloadHistory";
    internal const string ProtectedIsolationArguments = "--ignore-config --no-plugin-dirs";

    // Win32 BY_HANDLE_FILE_INFORMATION identifies the underlying file across
    // NTFS hard links, 8.3 names and alternate directory junction aliases.
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime {
        internal uint Low;
        internal uint High;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileInfo {
        internal uint Attributes;
        internal NativeFileTime Creation;
        internal NativeFileTime LastAccess;
        internal NativeFileTime LastWrite;
        internal uint VolumeSerial;
        internal uint SizeHigh;
        internal uint SizeLow;
        internal uint LinkCount;
        internal uint IndexHigh;
        internal uint IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, out NativeFileInfo info);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenDirectoryHandle(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    private static IEnumerable<string> OutputDescendants(string root, string directory) {
        string parent = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string target = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(parent, target, StringComparison.OrdinalIgnoreCase)) yield break;
        if (!target.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The protected output directory escapes the active library.");
        string current = parent + Path.DirectorySeparatorChar;
        foreach (string component in target.Substring(parent.Length + 1).Split(Path.DirectorySeparatorChar)) {
            if (component.Length == 0 || component == "." || component == ".." ||
                component.TrimEnd(' ', '.') != component || component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidOperationException("The protected output directory contains an ambiguous Windows path component.");
            current = Path.Combine(current, component);
            yield return current;
        }
    }

    internal static bool TryValidateOutputTemplate(string root, string template, out string directory,
        out string safeTemplate, out string error) {
        directory = safeTemplate = error = string.Empty;
        try {
            if (template.IndexOf('"') >= 0 || template.Any(char.IsControl))
                throw new InvalidOperationException("The protected output path contains quotes or control characters.");
            int separator = Math.Max(template.LastIndexOf('/'), template.LastIndexOf('\\'));
            if (separator < 0 || separator == template.Length - 1)
                throw new InvalidOperationException("The protected output template has no directory or filename.");
            string rawDirectory = template.Substring(0, separator + 1);
            // Metadata-dependent directory names cannot be pinned before the
            // provider resolves them. The filename itself remains a template.
            directory = ResolveActiveDownloadRoot(rawDirectory);
            foreach (string descendant in OutputDescendants(root, directory)) {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(descendant); }
                catch (FileNotFoundException) { break; }
                catch (DirectoryNotFoundException) { break; }
                if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                    throw new InvalidOperationException("Download History refuses a reparse-point or non-directory output descendant: " + descendant);
            }
            // The emitted directory is the exact absolute directory we checked,
            // not a second environment expansion or lexical alias at launch.
            string safeDirectory = EscapeYtDlpLiteralPathForArgument(directory.TrimEnd('\\', '/')) + "\\";
            if (!PathEquals(ResolveActiveDownloadRoot(safeDirectory), directory))
                throw new InvalidOperationException("The protected output directory cannot be emitted without ambiguous template expansion.");
            safeTemplate = safeDirectory + template.Substring(separator + 1);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or NotSupportedException or System.Security.SecurityException) {
            error = "Download History cannot safely protect the output directory: " + ex.Message;
            return false;
        }
    }

    private static bool HoldDirectory(DownloadHistoryLease lease, string path, bool follow, bool permitReparse) {
        const uint readDirectory = 0x81, shareRead = 1, openExisting = 3;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        var handle = OpenDirectoryHandle(path, readDirectory, shareRead, IntPtr.Zero, openExisting,
            backupSemantics | (follow ? 0U : openReparsePoint), IntPtr.Zero);
        if (handle.IsInvalid) {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new InvalidOperationException("Download History cannot pin the output directory " + path + " (Win32 " + error + ").");
        }
        try {
            if (!GetFileInformationByHandle(handle, out NativeFileInfo info))
                throw new InvalidOperationException("Download History cannot verify the pinned output directory: " + path);
            bool reparse = (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0;
            if ((info.Attributes & (uint)FileAttributes.Directory) == 0 || (!permitReparse && reparse))
                throw new InvalidOperationException("Download History refuses a reparse-point or non-directory output descendant: " + path);
            // Deny write/delete opens on the directory object itself while the
            // provider runs. Child media files remain independently writable.
            lease.HoldOutputDirectory(handle);
            return reparse;
        }
        catch {
            handle.Dispose();
            throw;
        }
    }

    internal static void AcquireOutputDirectoryGuards(DownloadHistoryLease lease, string root,
        string directory, Func<bool>? cancellationRequested) {
        // Prepared commands retain the root and output directory they were
        // generated for. The native archive is path-independent; later GUI
        // root changes must not redirect an already prepared command. Pin
        // the original destination, never the current mutable setting.
        if (cancellationRequested?.Invoke() == true) throw new OperationCanceledException();
        string rootPath = Path.GetFullPath(root);
        // The explicitly selected library root may itself be a mount/junction.
        // Pin both that link and its followed target, never permit descendants.
        if (HoldDirectory(lease, rootPath, false, true)) HoldDirectory(lease, rootPath, true, false);
        foreach (string descendant in OutputDescendants(root, directory)) {
            if (cancellationRequested?.Invoke() == true) throw new OperationCanceledException();
            // Each parent is pinned before creating/checking its direct child.
            // A racing junction at the new child is opened no-follow and refused.
            if (!Directory.Exists(descendant)) Directory.CreateDirectory(descendant);
            HoldDirectory(lease, descendant, false, false);
        }
    }

    private static bool TryGetExistingFileInfo(string path, out NativeFileInfo info) {
        info = default;
        if (!File.Exists(path)) return false;
        // Query with read-only access; never write to or truncate a foreign alias.
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out info)) {
            throw new IOException("Could not verify Windows file identity (Win32 error " +
                Marshal.GetLastWin32Error() + ").");
        }
        return true;
    }

    private static bool SamePhysicalFile(NativeFileInfo left, NativeFileInfo right) =>
        left.VolumeSerial == right.VolumeSerial && left.IndexHigh == right.IndexHigh &&
        left.IndexLow == right.IndexLow;

    private static void AssertNoStateHardLinks(string path) {
        try {
            if (TryGetExistingFileInfo(path, out NativeFileInfo info) && info.LinkCount != 1) {
                throw new InvalidOperationException(
                    "Download History refuses a protected state file with multiple hard links: " + path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Security.SecurityException) {
            throw new InvalidOperationException(
                "Download History cannot establish protected state hard link ownership: " + path, ex);
        }
    }

    private static void AssertArchiveStateNotHardLinked(string archive) {
        AssertNoStateHardLinks(archive);
        AssertNoStateHardLinks(archive + ".bak");
    }

    private static void AssertAcquiredLockNotHardLinked(DownloadHistoryLease lease, string lockPath) {
        // Never reopen an externally held exclusive lock: the existing lease
        // operation must continue to report Busy rather than an alias error.
        // Once acquired, inspect the actual handle so a racing hard link cannot
        // bypass a separate pre-open path check.
        Microsoft.Win32.SafeHandles.SafeFileHandle? handle = lease.FileLockHandle;
        if (handle is null) return;
        if (!GetFileInformationByHandle(handle, out NativeFileInfo info)) {
            throw new InvalidOperationException("Download History cannot verify the acquired lock identity: " +
                lockPath + " (Win32 " + Marshal.GetLastWin32Error() + ").");
        }
        if (info.LinkCount != 1) {
            throw new InvalidOperationException(
                "Download History refuses a lock state file with multiple hard links: " + lockPath);
        }
    }

    private static readonly object Sync = new();
    private static string? PreparedKey;
    private static string? PreparedArchiveFloorPath;
    private static string[] PreparedArchiveFloor = Array.Empty<string>();
    private static DownloadHistoryReport LastReportInternal = new() { State = DownloadHistoryState.Disabled };

    // Written before any dependent setting and cleared only after a complete
    // commit or rollback. Old INIs without the key remain compatible.
    private const string SettingsCommitPendingKey = "SettingsCommitPending";
    private const string SettingsCommitInterruptedMessage = "Download History settings were interrupted and may be inconsistent. Downloads and history changes are blocked. Close the application, restore a known-good [DownloadHistory] INI section, then restart and validate the archive. Do not simply clear the pending marker.";
    private static volatile bool fSettingsCommitPending = !string.Equals(
        IniProvider.Read(string.Empty, "False", ConfigName, SettingsCommitPendingKey), "False", StringComparison.OrdinalIgnoreCase);
    private static bool fEnabled = IniProvider.Read(false, false, ConfigName, nameof(Enabled));
    private static string fArchivePath = IniProvider.Read(string.Empty, string.Empty, ConfigName, nameof(ArchivePath));
    private static bool fKeepBackup = IniProvider.Read(false, true, ConfigName, nameof(KeepBackup));
    private static bool fFailIfUnavailable = IniProvider.Read(false, true, ConfigName, nameof(FailIfUnavailable));
    private static bool fEverEnabled = IniProvider.Read(false, false, ConfigName, nameof(EverEnabled));
    private static bool fNeedsReconciliation = IniProvider.Read(false, false, ConfigName, nameof(NeedsReconciliation));
    private static string fBoundLibraryRoot = IniProvider.Read(string.Empty, string.Empty, ConfigName, nameof(BoundLibraryRoot));
    private static string fBoundArchivePath = IniProvider.Read(string.Empty, string.Empty, ConfigName, nameof(BoundArchivePath));
    private static string fInventoryRoots = IniProvider.Read(string.Empty, string.Empty, ConfigName, nameof(InventoryRoots));
    private static string fKnownFileNameSchemas = IniProvider.Read(string.Empty, string.Empty, ConfigName, "KnownFileNameSchemas");

    private sealed class FileNameIdentityMatcher {
        private sealed class Candidate {
            internal string Value { get; }
            internal string[] Entries { get; }

            internal Candidate(string value, IEnumerable<string> entries) {
                Value = value;
                Entries = entries.OrderBy(entry => entry, StringComparer.Ordinal).ToArray();
            }
        }

        private sealed class Node {
            internal Dictionary<char, Node> Next { get; } = new();
            internal Node? Failure { get; set; }
            internal List<Candidate> Outputs { get; } = [];
        }

        private readonly Node root = new();

        internal FileNameIdentityMatcher(IEnumerable<string> archiveEntries) {
            Dictionary<string, HashSet<string>> candidates = new(StringComparer.Ordinal);
            foreach (string entry in archiveEntries) {
                int separator = entry.IndexOf(' ');
                if (separator <= 0 || separator == entry.Length - 1) continue;
                string sourceId = entry.Substring(separator + 1);
                foreach (string value in DownloadHistory.SourceIdFileNameCandidates(sourceId)) {
                    if (!candidates.TryGetValue(value, out HashSet<string>? matches)) {
                        matches = new HashSet<string>(StringComparer.Ordinal);
                        candidates.Add(value, matches);
                    }
                    matches.Add(entry);
                }
            }

            foreach (KeyValuePair<string, HashSet<string>> item in candidates) Add(item.Key, item.Value);
            BuildFailureLinks();
        }

        private void Add(string value, IEnumerable<string> entries) {
            Node node = root;
            foreach (char character in value) {
                if (!node.Next.TryGetValue(character, out Node? next)) {
                    next = new Node();
                    node.Next.Add(character, next);
                }
                node = next;
            }
            node.Outputs.Add(new Candidate(value, entries));
        }

        private void BuildFailureLinks() {
            root.Failure = root;
            Queue<Node> pending = new();
            foreach (Node child in root.Next.Values) {
                child.Failure = root;
                pending.Enqueue(child);
            }

            while (pending.Count > 0) {
                Node current = pending.Dequeue();
                foreach (KeyValuePair<char, Node> edge in current.Next) {
                    Node fallback = current.Failure ?? root;
                    while (!ReferenceEquals(fallback, root) && !fallback.Next.ContainsKey(edge.Key)) {
                        fallback = fallback.Failure ?? root;
                    }

                    if (fallback.Next.TryGetValue(edge.Key, out Node? nextFallback) && !ReferenceEquals(nextFallback, edge.Value)) {
                        edge.Value.Failure = nextFallback;
                    }
                    else {
                        edge.Value.Failure = root;
                    }

                    if (edge.Value.Failure.Outputs.Count > 0) edge.Value.Outputs.AddRange(edge.Value.Failure.Outputs);
                    pending.Enqueue(edge.Value);
                }
            }
        }

        private IEnumerable<Candidate> MatchingCandidates(string mediaPath) {
            string fileName = Path.GetFileName(mediaPath);
            Node node = root;
            HashSet<string> evaluated = new(StringComparer.Ordinal);

            foreach (char character in fileName) {
                while (!ReferenceEquals(node, root) && !node.Next.ContainsKey(character)) {
                    node = node.Failure ?? root;
                }

                if (node.Next.TryGetValue(character, out Node? next)) node = next;
                else node = root;

                foreach (Candidate candidate in node.Outputs) {
                    if (evaluated.Add(candidate.Value)) yield return candidate;
                }
            }
        }

        internal bool HasCanonicalStem(string mediaPath) =>
            MatchingCandidates(mediaPath).Any(candidate =>
                DownloadHistory.IsCanonicalRecoveryStem(mediaPath, candidate.Value));

        internal string? Match(string mediaPath) {
            string? match = null;
            foreach (Candidate candidate in MatchingCandidates(mediaPath)) {
                if (!DownloadHistory.FileNameMatchesSourceId(mediaPath, candidate.Value)) continue;
                foreach (string entry in candidate.Entries) {
                    if (match is not null && !string.Equals(match, entry, StringComparison.Ordinal)) return null;
                    match = entry;
                }
            }
            return match;
        }
    }

    public static bool Enabled {
        get => fEnabled;
        set {
            if (fEnabled == value) return;
            if (!value && (fEnabled || fEverEnabled)) {
                NeedsReconciliation = true;
            }
            fEnabled = value;
            IniProvider.Write(value, ConfigName, nameof(Enabled));
            if (value) EverEnabled = true;
            PreparedKey = null;
        }
    }

    public static string ArchivePath {
        get => fArchivePath;
        set {
            value ??= string.Empty;
            if (fArchivePath == value) return;
            if (!fEnabled) ValidateDisabledArchiveBinding(value);
            fArchivePath = value;
            IniProvider.Write(value, ConfigName, nameof(ArchivePath));
            NeedsReconciliation = true;
            PreparedKey = null;
        }
    }

    public static bool KeepBackup {
        get => fKeepBackup;
        set {
            if (fKeepBackup == value) return;
            fKeepBackup = value;
            IniProvider.Write(value, ConfigName, nameof(KeepBackup));
        }
    }

    public static bool FailIfUnavailable {
        get => fFailIfUnavailable;
        set {
            if (fFailIfUnavailable == value) return;
            fFailIfUnavailable = value;
            IniProvider.Write(value, ConfigName, nameof(FailIfUnavailable));
        }
    }

    public static bool EverEnabled {
        get => fEverEnabled;
        private set {
            if (fEverEnabled == value) return;
            fEverEnabled = value;
            IniProvider.Write(value, ConfigName, nameof(EverEnabled));
        }
    }

    public static bool NeedsReconciliation {
        get => fNeedsReconciliation;
        private set {
            if (fNeedsReconciliation == value) return;
            fNeedsReconciliation = value;
            IniProvider.Write(value, ConfigName, nameof(NeedsReconciliation));
        }
    }

    public static string BoundLibraryRoot {
        get => fBoundLibraryRoot;
        private set {
            value ??= string.Empty;
            if (string.Equals(fBoundLibraryRoot, value, StringComparison.Ordinal)) return;
            fBoundLibraryRoot = value;
            IniProvider.Write(value, ConfigName, nameof(BoundLibraryRoot));
        }
    }

    public static string BoundArchivePath {
        get => fBoundArchivePath;
        private set {
            value ??= string.Empty;
            if (string.Equals(fBoundArchivePath, value, StringComparison.Ordinal)) return;
            fBoundArchivePath = value;
            IniProvider.Write(value, ConfigName, nameof(BoundArchivePath));
        }
    }

    public static string InventoryRoots => fInventoryRoots;

    public static DownloadHistoryReport LastReport => fSettingsCommitPending ? InterruptedSettingsReport() : LastReportInternal;

    private static DownloadHistoryReport InterruptedSettingsReport() => new() {
        State = DownloadHistoryState.Unsafe,
        CanReconcile = false,
        Message = SettingsCommitInterruptedMessage
    };

    private static void ThrowIfSettingsCommitPending() {
        if (fSettingsCommitPending) throw new InvalidOperationException(SettingsCommitInterruptedMessage);
    }

    public static DownloadHistorySettingsSnapshot CaptureSettings() => new() {
        SettingsCommitPending = fSettingsCommitPending,
        Enabled = fEnabled,
        ArchivePath = fArchivePath,
        KeepBackup = fKeepBackup,
        FailIfUnavailable = fFailIfUnavailable,
        EverEnabled = fEverEnabled,
        NeedsReconciliation = fNeedsReconciliation,
        BoundLibraryRoot = fBoundLibraryRoot,
        BoundArchivePath = fBoundArchivePath,
        InventoryRoots = fInventoryRoots,
        PreparedKey = PreparedKey,
        PreparedArchiveFloorPath = PreparedArchiveFloorPath,
        PreparedArchiveFloor = PreparedArchiveFloor,
        LastReport = LastReportInternal
    };

    public static void RestoreSettings(DownloadHistorySettingsSnapshot snapshot) {
        lock (Sync) {
            if (snapshot.SettingsCommitPending) throw new InvalidOperationException(SettingsCommitInterruptedMessage);
            // Only publish a known-good snapshot in memory after the complete
            // durable settings write. The regression harness uses this to restore
            // its isolated configuration; normal UI commits use CommitSettings.
            PersistSettingsFailClosed(snapshot.Enabled, snapshot.ArchivePath, snapshot.KeepBackup,
                snapshot.FailIfUnavailable, snapshot.EverEnabled, snapshot.NeedsReconciliation,
                snapshot.BoundLibraryRoot, snapshot.BoundArchivePath, snapshot.InventoryRoots);
            fEnabled = snapshot.Enabled;
            fArchivePath = snapshot.ArchivePath;
            fKeepBackup = snapshot.KeepBackup;
            fFailIfUnavailable = snapshot.FailIfUnavailable;
            fEverEnabled = snapshot.EverEnabled;
            fNeedsReconciliation = snapshot.NeedsReconciliation;
            fBoundLibraryRoot = snapshot.BoundLibraryRoot;
            fBoundArchivePath = snapshot.BoundArchivePath;
            fInventoryRoots = snapshot.InventoryRoots;
            PreparedKey = snapshot.PreparedKey;
            PreparedArchiveFloorPath = snapshot.PreparedArchiveFloorPath;
            PreparedArchiveFloor = snapshot.PreparedArchiveFloor;
            LastReportInternal = snapshot.LastReport;
        }
    }

    public static void ResetHistory() {
        lock (Sync) {
            ThrowIfSettingsCommitPending();
            if (Enabled) throw new InvalidOperationException("Disable Download History before resetting it.");
            // A configured future archive is not proof of ownership. Only a successful
            // enable/reconciliation establishes the durable bound archive.
            if (!EverEnabled || BoundArchivePath.IsNullEmptyWhitespace()) {
                throw new InvalidOperationException("Download History cannot be reset because no previously enabled, durably bound archive exists.");
            }
            string archive;
            try { archive = Path.GetFullPath(BoundArchivePath); }
            catch (Exception ex) { throw new InvalidOperationException("The bound Download History archive path is invalid.", ex); }
            string? parent = Path.GetDirectoryName(archive);
            if (parent.IsNullEmptyWhitespace() || !Directory.Exists(parent)) {
                throw new InvalidOperationException("Download History cannot be reset because the archive storage is unavailable.");
            }

            using DownloadHistoryLease lease = AcquireManagementLease(archive, "reset");
            AssertArchiveStateNotReparse(archive);
            AssertArchiveStateNotHardLinked(archive);
            foreach (string path in new[] { archive, archive + ".bak" }) {
                if (File.Exists(path)) File.Delete(path);
            }
            EverEnabled = false;
            BoundLibraryRoot = string.Empty;
            BoundArchivePath = string.Empty;
            NeedsReconciliation = true;
            PreparedKey = null;
            PreparedArchiveFloorPath = null;
            PreparedArchiveFloor = Array.Empty<string>();
            LastReportInternal = new DownloadHistoryReport {
                State = DownloadHistoryState.Dormant,
                CanReconcile = true,
                Message = "Download History was reset. Existing media must be reconciled before protection can be enabled again."
            };
        }
    }

    public static void RefreshBackupAfterRun() {
        if (fSettingsCommitPending || !Enabled) return;
        string archive = EffectiveArchivePath;
        using DownloadHistoryLease lease = AcquireArchiveLease(archive);
        RefreshBackupAfterRun(archive, KeepBackup);
    }

    internal static void RefreshBackupAfterRun(string archive, bool keepBackup) {
        if (fSettingsCommitPending) return;
        try {
            HashSet<string> entries = new(StringComparer.Ordinal);
            if (!TryReadArchive(archive, entries, out string error)) {
                if (!error.IsNullEmptyWhitespace()) {
                    Log.Write("Download History did not refresh its session ledger floor because the primary archive failed validation: " + error);
                }
                lock (Sync) PreparedKey = null;
                return;
            }

            lock (Sync) {
                if (!TryValidatePreparedArchiveFloor(archive, entries, out string floorError)) {
                    PreparedKey = null;
                    Log.Write(floorError);
                    return;
                }
                AdvancePreparedArchiveFloor(archive, entries);
            }

            if (!keepBackup) return;

            HashSet<string> backupEntries = new(StringComparer.Ordinal);
            if (TryReadArchive(archive + ".bak", backupEntries, out _) && backupEntries.Any(entry => !entries.Contains(entry))) {
                lock (Sync) PreparedKey = null;
                Log.Write("Download History preserved its previous backup because the primary archive lost existing entries. The next protected operation will reconcile the ledger before downloading.");
                return;
            }
            CopyArchiveToBackupAtomically(archive);
        }
        catch (Exception ex) {
            lock (Sync) PreparedKey = null;
            Log.Write("Download History could not refresh its backup/session ledger floor after the provider exited: " + ex.Message);
        }
    }

    public static bool IsCurrentLibraryPath(string? candidateDownloadPath) {
        try {
            string candidate = candidateDownloadPath.IsNullEmptyWhitespace() ? Downloads.DefaultDownloadPath : candidateDownloadPath!;
            return PathEquals(GetLibraryRoot(), ResolveActiveDownloadRoot(candidate));
        }
        catch { return false; }
    }

    public static string DefaultArchivePath => Path.Combine(GetLibraryRoot(), "yt-dlp-archive.txt");

    public static string EffectiveArchivePath {
        get {
            if (!ArchivePath.IsNullEmptyWhitespace()) {
                return ResolveYtDlpDirectPath(ArchivePath);
            }
            if (EverEnabled && !BoundArchivePath.IsNullEmptyWhitespace()) {
                return Path.GetFullPath(BoundArchivePath);
            }
            return DefaultArchivePath;
        }
    }

    private static bool HasActiveTemplateToken(string template, string token) {
        int search = 0;
        while (search < template.Length) {
            int tokenStart = template.IndexOf(token, search, StringComparison.Ordinal);
            if (tokenStart < 0) return false;

            int percentStart = tokenStart;
            while (percentStart > 0 && template[percentStart - 1] == '%') percentStart--;
            int percentCount = tokenStart - percentStart + 1;
            if ((percentCount & 1) == 1) return true;
            search = tokenStart + token.Length;
        }
        return false;
    }

    public static bool HasRequiredIdTemplate(string? schema) {
        if (schema.IsNullEmptyWhitespace()) return false;
        string fileTemplate = GetSchemaFileTemplate(schema!);
        return !fileTemplate.IsNullEmptyWhitespace() && HasActiveTemplateToken(fileTemplate, "%(id)s");
    }

    public static bool HasRequiredExtensionTemplate(string? schema) {
        if (schema.IsNullEmptyWhitespace()) return false;
        string fileTemplate = GetSchemaFileTemplate(schema!);
        return !fileTemplate.IsNullEmptyWhitespace() &&
            fileTemplate.EndsWith(".%(ext)s", StringComparison.Ordinal);
    }

    public static string AddRequiredIdTemplate(string? schema) {
        string value = schema.IsNullEmptyWhitespace() ? "%(title)s.%(ext)s" : schema!;
        if (HasRequiredIdTemplate(value)) return value;
        const string ext = ".%(ext)s";
        int index = value.LastIndexOf(ext, StringComparison.Ordinal);
        return index >= 0 ? value.Insert(index, "-%(id)s") : value + "-%(id)s.%(ext)s";
    }

    public static string AddRequiredExtensionTemplate(string? schema) {
        string value = schema.IsNullEmptyWhitespace() ? "%(title)s-%(id)s" : schema!;
        return HasRequiredExtensionTemplate(value) ? value : value + ".%(ext)s";
    }

    private static bool HasBalancedArgumentQuotes(string? arguments) {
        if (arguments.IsNullEmptyWhitespace()) return true;
        bool inQuotes = false;
        for (int index = 0; index < arguments!.Length; index++) {
            if (arguments[index] != '"') continue;
            int backslashes = 0;
            for (int previous = index - 1; previous >= 0 && arguments[previous] == '\\'; previous--) backslashes++;
            if ((backslashes & 1) == 0) inQuotes = !inQuotes;
        }
        return !inQuotes;
    }

    private static string ExpandYtDlpUserPath(string path) {
        if (!path.StartsWith("~", StringComparison.Ordinal)) return path;
        int separator = 1;
        while (separator < path.Length && path[separator] != '\\' && path[separator] != '/') separator++;
        string? userHome = Environment.GetEnvironmentVariable("USERPROFILE");
        if (userHome.IsNullEmptyWhitespace()) {
            string? homePath = Environment.GetEnvironmentVariable("HOMEPATH");
            if (homePath.IsNullEmptyWhitespace()) return path;
            userHome = (Environment.GetEnvironmentVariable("HOMEDRIVE") ?? string.Empty) + homePath;
        }
        if (separator != 1) {
            string targetUser = path.Substring(1, separator - 1);
            string? currentUser = Environment.GetEnvironmentVariable("USERNAME");
            string trimmedHome = userHome!.TrimEnd('\\', '/');
            if (!string.Equals(targetUser, currentUser, StringComparison.Ordinal)) {
                if (!string.Equals(currentUser, Path.GetFileName(trimmedHome), StringComparison.Ordinal)) return path;
                string? parent = Path.GetDirectoryName(trimmedHome);
                if (parent.IsNullEmptyWhitespace()) return path;
                userHome = Path.Combine(parent!, targetUser);
            }
        }
        return userHome + path.Substring(separator);
    }

    private static string ExpandYtDlpEnvironmentVariables(string path) {
        const string pattern = @"'[^']*'?|%(?<percent>%|[^%]*%?)|\$(?<dollar>\$|[-A-Za-z0-9_]+|\{[^}]*\}?)";
        return Regex.Replace(path, pattern, match => {
            if (match.Value.StartsWith("'", StringComparison.Ordinal)) return match.Value;
            string name;
            if (match.Groups["percent"].Success) {
                string value = match.Groups["percent"].Value;
                if (value == "%") return "%";
                if (!value.EndsWith("%", StringComparison.Ordinal)) return match.Value;
                name = value.Substring(0, value.Length - 1);
            }
            else {
                string value = match.Groups["dollar"].Value;
                if (value == "$") return "$";
                if (value.StartsWith("{", StringComparison.Ordinal)) {
                    if (!value.EndsWith("}", StringComparison.Ordinal)) return match.Value;
                    name = value.Substring(1, value.Length - 2);
                }
                else name = value;
            }
            return Environment.GetEnvironmentVariable(name) ?? match.Value;
        });
    }

    private static string ExpandYtDlpOutputTemplateEnvironmentPath(string path) {
        string sentinel = Guid.NewGuid().ToString("N");
        string protectedPath = path.Replace("%%", "%" + sentinel + "%").Replace("$$", "$" + sentinel + "$");
        return ExpandYtDlpEnvironmentVariables(ExpandYtDlpUserPath(protectedPath)).Replace(sentinel, string.Empty);
    }

    private static bool HasActiveOutputTemplateField(string value) {
        const string conversionTypes = "diouxXeEfFgGcrsBjhlqDSU";
        int search = 0;
        while (search < value.Length) {
            int tokenStart = value.IndexOf("%(", search, StringComparison.Ordinal);
            if (tokenStart < 0) return false;
            int percentStart = tokenStart;
            while (percentStart > 0 && value[percentStart - 1] == '%') percentStart--;
            int percentCount = tokenStart - percentStart + 1;

            int close = value.IndexOf(')', tokenStart + 2);
            if (close < 0) return false;
            int tokenEnd = close + 1;
            while (tokenEnd < value.Length && conversionTypes.IndexOf(value[tokenEnd]) < 0) tokenEnd++;
            if ((percentCount & 1) == 1 && tokenEnd < value.Length) return true;
            search = tokenEnd < value.Length ? tokenEnd + 1 : close + 1;
        }
        return false;
    }

    internal static string ResolveYtDlpDirectPath(string path) =>
        Path.GetFullPath(ExpandYtDlpEnvironmentVariables(ExpandYtDlpUserPath(path)));

    internal static string ResolveActiveDownloadRoot(string path) {
        string candidate = path;
        if (candidate.StartsWith("./") || candidate.StartsWith(".\\")) {
            candidate = Path.Combine(Program.ProgramPath, candidate.Substring(2));
        }

        string expanded = ExpandYtDlpOutputTemplateEnvironmentPath(candidate);
        if (HasActiveOutputTemplateField(expanded)) {
            throw new InvalidOperationException("The active download path contains an yt-dlp metadata template field and cannot be represented as one protected inventory root.");
        }

        // After environment/user expansion, yt-dlp's output-template formatting converts %% to a literal %.
        expanded = expanded.Replace("%%", "%");
        return Path.GetFullPath(expanded);
    }

    internal static string EscapeYtDlpLiteralPathForArgument(string path) {
        StringBuilder escaped = new(path.Length + 8);
        bool inSingleQuotes = false;
        foreach (char character in path) {
            if (character == '\'') {
                inSingleQuotes = !inSingleQuotes;
                escaped.Append(character);
                continue;
            }
            if (!inSingleQuotes && (character == '$' || character == '%')) escaped.Append(character);
            escaped.Append(character);
        }
        return escaped.ToString();
    }

    internal static string NormalizeConfiguredArchivePathForUi(string value) {
        if (value.IsNullEmptyWhitespace()) return string.Empty;
        string full = ResolveYtDlpDirectPath(value);
        string implicitPath = EverEnabled && !BoundArchivePath.IsNullEmptyWhitespace()
            ? Path.GetFullPath(BoundArchivePath)
            : DefaultArchivePath;
        return PathEquals(full, implicitPath) ? string.Empty : value.Trim();
    }

    private static bool TryNormalizeCookiePath(string path, out string normalized, out string error) {
        normalized = string.Empty;
        error = string.Empty;
        try {
            string expanded = ExpandYtDlpEnvironmentVariables(ExpandYtDlpUserPath(path));
            normalized = Path.GetFullPath(expanded);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException) {
            error = "The cookie file path is invalid for protected Download History: " + ex.Message;
            return false;
        }
    }

    private static bool IsProtectedStatePath(string cookiePath, string archivePath, out string error) {
        error = string.Empty;
        if (!TryNormalizeCookiePath(cookiePath, out string normalizedCookie, out error)) return true;

        string normalizedArchive;
        try { normalizedArchive = Path.GetFullPath(archivePath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException) {
            error = "The protected Download History archive path is invalid: " + ex.Message;
            return true;
        }

        string[] protectedPaths = { normalizedArchive, normalizedArchive + ".bak", normalizedArchive + ".lock" };
        if (protectedPaths.Any(p => string.Equals(normalizedCookie, p, StringComparison.OrdinalIgnoreCase))) return true;
        // Path string comparisons do not detect alternate names of one NTFS file.
        try {
            if (!TryGetExistingFileInfo(normalizedCookie, out NativeFileInfo cookieInfo)) return false;
            foreach (string protectedPath in protectedPaths) {
                if (TryGetExistingFileInfo(protectedPath, out NativeFileInfo stateInfo) &&
                    SamePhysicalFile(cookieInfo, stateInfo)) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or InvalidOperationException) {
            error = "Download History cannot safely verify cookie and archive file identity: " + ex.Message;
            return true; // Uninspectable protected files must not be treated as safe.
        }
    }

    private static bool IsAsciiEnvironmentNameCharacter(char value) =>
        value == '-' || value == '_' ||
        value >= '0' && value <= '9' ||
        value >= 'A' && value <= 'Z' ||
        value >= 'a' && value <= 'z';

    private static bool HasActiveEnvironmentExpansion(string value) {
        for (int index = 0; index < value.Length;) {
            if (value[index] == '\'') {
                int closeQuote = value.IndexOf('\'', index + 1);
                if (closeQuote < 0) return false;
                index = closeQuote + 1;
                continue;
            }

            if (value[index] == '%') {
                int start = index;
                while (index < value.Length && value[index] == '%') index++;
                int percentCount = index - start;

                if (index < value.Length && value[index] == '(') {
                    int close = value.IndexOf(')', index + 1);
                    if (close < 0) continue;
                    index = close + 1;
                    continue;
                }

                int closePercent = value.IndexOf('%', index);
                if (closePercent >= 0) {
                    if ((percentCount & 1) == 1) return true;
                    index = closePercent + 1;
                    continue;
                }
                continue;
            }

            if (value[index] == '$') {
                int start = index;
                while (index < value.Length && value[index] == '$') index++;
                int dollarCount = index - start;
                bool canExpand = dollarCount == 1 || (dollarCount & 1) == 0;

                if (index < value.Length && value[index] == '{') {
                    int closeBrace = value.IndexOf('}', index + 1);
                    if (canExpand && closeBrace >= 0) return true;
                    index = closeBrace >= 0 ? closeBrace + 1 : value.Length;
                    continue;
                }

                int nameEnd = index;
                while (nameEnd < value.Length && IsAsciiEnvironmentNameCharacter(value[nameEnd])) nameEnd++;
                if (canExpand && nameEnd > index) return true;
                index = nameEnd > index ? nameEnd : index;
                continue;
            }

            index++;
        }
        return false;
    }

    private static void AppendStaticTemplateLiteral(StringBuilder literal, string value) {
        for (int index = 0; index < value.Length; index++) {
            if (value[index] == '%' && index + 1 < value.Length && value[index + 1] == '%') {
                literal.Append('%');
                index++;
            }
            else literal.Append(value[index]);
        }
    }

    private static bool DirectoryComponentMayResolveToParent(string component) {
        if (component == "..") return true;
        const string conversionTypes = "diouxXeEfFgGcrsBjhlqDSU";
        StringBuilder literal = new();
        bool hasDynamicToken = false;
        int position = 0;
        while (position < component.Length) {
            int tokenStart = component.IndexOf("%(", position, StringComparison.Ordinal);
            if (tokenStart < 0) {
                AppendStaticTemplateLiteral(literal, component.Substring(position));
                break;
            }
            int percentStart = tokenStart;
            while (percentStart > position && component[percentStart - 1] == '%') percentStart--;
            AppendStaticTemplateLiteral(literal, component.Substring(position, percentStart - position));
            int close = component.IndexOf(')', tokenStart + 2);
            if (close < 0) {
                AppendStaticTemplateLiteral(literal, component.Substring(percentStart));
                break;
            }
            int tokenEnd = close + 1;
            while (tokenEnd < component.Length && conversionTypes.IndexOf(component[tokenEnd]) < 0) tokenEnd++;
            if (tokenEnd >= component.Length) {
                AppendStaticTemplateLiteral(literal, component.Substring(percentStart));
                break;
            }
            int percentCount = tokenStart - percentStart + 1;
            if (percentCount > 1) literal.Append('%', percentCount / 2);
            string token = component.Substring(tokenStart, tokenEnd + 1 - tokenStart);
            if ((percentCount & 1) == 1) hasDynamicToken = true;
            else literal.Append(token.Substring(1));
            position = tokenEnd + 1;
        }
        if (!hasDynamicToken || literal.Length > 2) return false;
        return literal.ToString().All(character => character == '.');
    }

    private static bool HasUnsafeFilenameSchemaPath(string schema) {
        if (HasActiveEnvironmentExpansion(schema)) return true;
        string[] components = schema.Split(new[] { '\\', '/' }, StringSplitOptions.None);
        for (int index = 0; index + 1 < components.Length; index++) {
            if (DirectoryComponentMayResolveToParent(components[index])) return true;
        }
        return false;
    }

    internal static bool ValidateAuthenticationCookiePath(string? cookiePath, DownloadHistoryExecution? execution, out string error) {
        error = string.Empty;
        if (execution is null || cookiePath.IsNullEmptyWhitespace()) return true;
        if (!IsProtectedStatePath(cookiePath!, execution.ArchivePath, out string pathError)) {
            if (!pathError.IsNullEmptyWhitespace()) {
                error = pathError;
                return false;
            }
            return true;
        }
        error = "The authentication cookie file cannot use the Download History archive, backup, or lock path because yt-dlp writes the cookie jar back at shutdown.";
        return false;
    }

    public static bool TryGetArchiveArguments(string fileNameSchema, string? customArguments, out string archiveArguments, out string error) =>
        TryGetArchiveArguments(fileNameSchema, customArguments, out archiveArguments, out error, out _);

    public static bool TryGetArchiveArguments(string fileNameSchema, string? customArguments, out string archiveArguments, out string error, out DownloadHistoryExecution? execution) {
        lock (Sync) {
            archiveArguments = string.Empty;
            error = string.Empty;
            execution = null;
            if (fSettingsCommitPending) {
                LastReportInternal = InterruptedSettingsReport();
                error = SettingsCommitInterruptedMessage;
                return false;
            }
            if (!Enabled) {
                LastReportInternal = DisabledReport();
                return true;
            }

            if (Downloads.YtdlType is not ((int)GitID.YtDlp) and not ((int)GitID.YtDlpNightly)) {
                LastReportInternal = new DownloadHistoryReport { State = DownloadHistoryState.Unsafe, Message = "Download History requires yt-dlp or yt-dlp nightly." };
                error = "Download History uses yt-dlp archive semantics and is not enabled for the selected youtube-dl provider. Select yt-dlp/yt-dlp-nightly or disable Download History.";
                return false;
            }

            if (customArguments != null && customArguments.IndexOf('\0') >= 0) {
                LastReportInternal = new DownloadHistoryReport { State = DownloadHistoryState.Unsafe, Message = "Custom arguments contain an embedded NUL that can truncate the Windows command line." };
                error = "Download History cannot protect custom arguments containing an embedded NUL because Windows command-line processing can truncate the app-owned yt-dlp archive options.";
                return false;
            }

            if (!HasBalancedArgumentQuotes(customArguments)) {
                LastReportInternal = new DownloadHistoryReport { State = DownloadHistoryState.Unsafe, Message = "Custom arguments contain an unterminated quoted region that can escape the protected argument boundary." };
                error = "Download History cannot protect custom arguments with unbalanced quotes because they can absorb the app-owned yt-dlp archive options. Balance or remove the quote, or disable Download History.";
                return false;
            }

            try {
                _ = GetLibraryRoot();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or PathTooLongException or System.Security.SecurityException) {
                LastReportInternal = new DownloadHistoryReport { State = DownloadHistoryState.Unsafe, Message = "The active download path cannot be represented as a single protected inventory root." };
                error = "Download History cannot protect the active download path: " + ex.Message;
                return false;
            }

            if (fileNameSchema.IndexOf('"') >= 0 || fileNameSchema.Any(char.IsControl)) {
                LastReportInternal = new DownloadHistoryReport { State = DownloadHistoryState.Unsafe, Message = "The filename format contains characters that can escape the protected output argument." };
                error = "Download History cannot protect a filename schema containing quotes or control characters because they can escape the yt-dlp output argument boundary. Remove those characters or disable Download History.";
                return false;
            }
            if (HasUnsafeFilenameSchemaPath(fileNameSchema)) {
                LastReportInternal = new DownloadHistoryReport { State = DownloadHistoryState.Unsafe, Message = "The filename format can resolve outside the active download directory." };
                error = "Download History cannot protect a filename schema that can produce a parent-directory component or expand environment variables into path separators. Use static nested directories or give dynamic directory components a literal prefix/suffix.";
                return false;
            }
            if (!HasRequiredIdTemplate(fileNameSchema)) {
                LastReportInternal = new DownloadHistoryReport { State = DownloadHistoryState.Unsafe, Message = "The filename format does not contain %(id)s in the output filename." };
                error = "Download History requires %(id)s in the output filename so the library can be validated or reconstructed.";
                return false;
            }
            if (!HasRequiredExtensionTemplate(fileNameSchema)) {
                LastReportInternal = new DownloadHistoryReport { State = DownloadHistoryState.Unsafe, Message = "The filename format does not end in .%(ext)s in the output filename." };
                error = "Download History requires the output filename to end in .%(ext)s so downloaded media keeps its provider media extension and remains recoverable during archive rebuild.";
                return false;
            }

            if (ContainsOption(customArguments, "--download-archive")) {
                error = "Download History is enabled and owns --download-archive. Remove the custom --download-archive argument or disable Download History.";
                return false;
            }
            if (ContainsOption(customArguments, "--no-write-info-json")) {
                error = "Download History requires per-media --write-info-json metadata so native provider identities can be rebuilt after total archive loss. Remove --no-write-info-json or disable Download History.";
                return false;
            }
            if (RequestsUnsafeExtensionCompatibility(customArguments)) {
                error = "Download History cannot allow yt-dlp's allow-unsafe-ext compatibility mode because it disables protected extension and path-boundary checks. Remove that compatibility request or disable Download History.";
                return false;
            }
            if (ContainsOption(customArguments, "--break-on-existing") || ContainsOption(customArguments, "--break-per-input")) {
                error = "--break-on-existing and --break-per-input are not allowed while Download History protection is enabled because they can stop collection traversal before new media is discovered.";
                return false;
            }
            if (ContainsOption(customArguments, "--concat-playlist")) {
                error = "--concat-playlist is not allowed while Download History protection is enabled because concatenation can delete the per-entry media files needed to rebuild native archive identities. Disable Download History if playlist concatenation is required.";
                return false;
            }
            if (ContainsOption(customArguments, "--download-sections")) {
                error = "--download-sections is not allowed while Download History protection is enabled because yt-dlp's native archive records only the parent source ID and cannot distinguish partial time ranges. Disable Download History for intentional section/range downloads.";
                return false;
            }
            if (ContainsLongOptionOrAbbreviation(customArguments, "--test", "--te")) {
                error = "--test is not allowed while Download History protection is enabled because yt-dlp records the native source identity after a successful partial test sample. Disable Download History for extractor test downloads.";
                return false;
            }
            if (ContainsShortOption(customArguments, "-i") ||
                ContainsLongOptionOrAbbreviation(customArguments, "--ignore-errors", "--ignore-e") ||
                ContainsLongOptionOrAbbreviation(customArguments, "--ignore-no-formats-error", "--ignore-n")) {
                error = "Error-suppression modes that can publish a native archive identity without a completed requested media artifact are not allowed while Download History protection is enabled. Remove --ignore-errors/--ignore-no-formats-error or disable Download History.";
                return false;
            }
            if (ContainsLongOptionOrAbbreviation(customArguments, "--skip-unavailable-fragments", "--skip-u") ||
                ContainsLongOptionOrAbbreviation(customArguments, "--no-abort-on-unavailable-fragments", "--no-abort-on-u")) {
                error = "Skipping unavailable media fragments is not allowed while Download History protection is enabled because yt-dlp can record the native source identity after producing an incomplete fragmented file. Use --abort-on-unavailable-fragments or disable Download History.";
                return false;
            }
            if (ContainsShortOption(customArguments, "-U") ||
                ContainsLongOptionOrAbbreviation(customArguments, "--update", "--update") ||
                ContainsLongOptionOrAbbreviation(customArguments, "--update-to", "--update-")) {
                error = "Provider self-update options are not allowed while Download History protection is enabled because the validated yt-dlp executable must not be replaced or restarted inside a protected run.";
                return false;
            }
            if (ContainsLongOptionOrAbbreviation(customArguments, "--ffmpeg-location", "--ffmpeg")) {
                error = "Custom --ffmpeg-location is not allowed while Download History protection is enabled because protected runs use the app-owned verified FFmpeg executable.";
                return false;
            }
            foreach (string downloader in GetOptionValues(customArguments, "--downloader")
                .Concat(GetOptionValues(customArguments, "--external-downloader"))) {
                if (!IsAllowedProtectedDownloaderValue(downloader)) {
                    error = "Path-qualified or unknown external downloader executables are not allowed while Download History protection is enabled. Use a built-in downloader name such as native, aria2c, curl, ffmpeg, wget, axel, or http.";
                    return false;
                }
            }
            foreach (string runtime in GetOptionValues(customArguments, "--js-runtimes")) {
                if (JsRuntimeUsesExplicitPath(runtime)) {
                    error = "Path-qualified JavaScript runtimes are not allowed while Download History protection is enabled because they can execute an arbitrary user-selected binary. Use the runtime name without a path.";
                    return false;
                }
            }
            // Remote components can supply JavaScript to the configured runtime.
            // Protected history cannot prove the origin or hash of a caller-selected
            // EJS distribution, including cached copies fetched by an earlier run.
            if (ContainsOption(customArguments, "--remote-components")) {
                error = "Custom --remote-components is not permitted while Download History protection is enabled because remote JavaScript can bypass the validated executable trust boundary. Disable history to use unverified remote components.";
                return false;
            }
            foreach (string extractorArgs in GetOptionValues(customArguments, "--extractor-args")) {
                // yt-dlp's youtube-ejs developer namespace can choose a custom
                // repository/tag and disable script hashes; deny that entire
                // namespace while preserving ordinary non-EJS extractor tuning.
                if (extractorArgs.TrimStart().StartsWith("youtube-ejs:", StringComparison.OrdinalIgnoreCase)) {
                    error = "Custom youtube-ejs extractor arguments are not allowed in protected Download History: EJS developer controls can select and execute unverified JavaScript sources.";
                    return false;
                }
            }

            if (ContainsShortOption(customArguments, "-o") || ContainsOption(customArguments, "--output") || ContainsOption(customArguments, "--id") ||
                ContainsShortOption(customArguments, "-P") || ContainsOption(customArguments, "--paths")) {
                error = "Custom output templates or paths are not allowed while Download History protection is enabled because the app must keep %(id)s-bearing media inside the validated library namespace.";
                return false;
            }
            if (ContainsLongOptionOrAbbreviation(customArguments, "--write-pages", "--write-pa")) {
                error = "Extractor page-file writes are not allowed while Download History protection is enabled because yt-dlp writes deterministic .dump files in the provider working directory and can overwrite protected state. Use --dump-pages for console debugging or disable Download History.";
                return false;
            }
            if (ContainsOption(customArguments, "--load-info-json") ||
                ContainsLongOptionOrAbbreviation(customArguments, "--load-pages", "--load-p") ||
                ContainsOption(customArguments, "--use-extractors") || ContainsOption(customArguments, "--ies") ||
                ContainsOption(customArguments, "--force-generic-extractor")) {
                error = "Custom source or extractor identity overrides are not allowed while Download History protection is enabled because the native archive must use the app-requested source and authoritative extractor identity. Remove the override or disable Download History.";
                return false;
            }
            if (ContainsOption(customArguments, "--parse-metadata") || ContainsOption(customArguments, "--replace-in-metadata") ||
                ContainsOption(customArguments, "--metadata-from-title")) {
                error = "Custom metadata rewriting is not allowed while Download History protection is enabled because changing source identity fields can corrupt archive identity. Remove the metadata rewrite or disable Download History.";
                return false;
            }
            if (ContainsOption(customArguments, "--force-write-archive") ||
                ContainsOption(customArguments, "--force-write-download-archive") ||
                ContainsOption(customArguments, "--force-download-archive")) {
                error = "Forced archive writes are not allowed while Download History protection is enabled because simulated or skipped downloads must not be recorded as completed media.";
                return false;
            }
            if (ContainsOption(customArguments, "--no-part") || ContainsOption(customArguments, "--trim-filenames") || ContainsOption(customArguments, "--trim-file-names")) {
                error = "--no-part and --trim-filenames/--trim-file-names are not allowed while Download History protection is enabled because incomplete or truncated filenames can defeat safe ID-based recovery.";
                return false;
            }
            if (ContainsOption(customArguments, "--plugin-dirs")) {
                error = "Custom yt-dlp plugin directories are not allowed while Download History protection is enabled because plugins can replace extractors or mutate protected state. Disable Download History if plugins are required.";
                return false;
            }
            if (ContainsOption(customArguments, "--config-locations") || ContainsOption(customArguments, "--alias")) {
                error = "Custom yt-dlp config locations and runtime aliases are not allowed while Download History protection is enabled because they can inject options that bypass archive and filename integrity checks. Move compatible options into the app's custom arguments instead.";
                return false;
            }
            if (ContainsOption(customArguments, "--exec") || ContainsOption(customArguments, "--exec-before-download") ||
                ContainsOption(customArguments, "--use-postprocessor")) {
                error = "Arbitrary exec and plugin postprocessor hooks are not allowed while Download History protection is enabled because they can change protected identities or files outside the validated postprocessing model. Use built-in yt-dlp postprocessing options or disable Download History.";
                return false;
            }
            if (ContainsLongOptionOrAbbreviation(customArguments, "--print-to-file", "--print-to") ||
                ContainsLongOptionOrAbbreviation(customArguments, "--netrc-cmd", "--netrc-c")) {
                error = "Arbitrary file-write and shell-command hooks are not allowed while Download History protection is enabled because they can mutate the protected archive or other validated state. Use ordinary --print/static authentication options or disable Download History.";
                return false;
            }
            if (ContainsLongOptionOrAbbreviation(customArguments, "--postprocessor-args", "--postp") ||
                ContainsLongOptionOrAbbreviation(customArguments, "--ppa", "--ppa") ||
                ContainsLongOptionOrAbbreviation(customArguments, "--downloader-args", "--downloader-a") ||
                ContainsLongOptionOrAbbreviation(customArguments, "--external-downloader-args", "--external-downloader-a")) {
                error = "Raw postprocessor and external-downloader arguments are not allowed while Download History protection is enabled because child tools can write outside the validated protected-state model. Use built-in yt-dlp postprocessing/downloader controls or disable Download History.";
                return false;
            }
            if (ContainsOption(customArguments, "--rm-cache-dir")) {
                error = "--rm-cache-dir is not allowed while Download History protection is enabled because yt-dlp can recursively delete a user-selected cache tree. Run cache maintenance separately or disable Download History.";
                return false;
            }
            if (ContainsOption(customArguments, "--")) {
                error = "A standalone -- option terminator is not allowed while Download History protection is enabled because it would turn the app's native archive protection arguments into positional inputs. Remove the terminator or disable Download History.";
                return false;
            }

            if (ContainsOptionWithoutExplicitValue(customArguments, "--cookies")) {
                error = "Custom --cookies requires an explicit cookie file path while Download History protection is enabled because a missing value can consume an app-owned argument and turn it into a cookie writeback target.";
                return false;
            }

            string protectedArchive = EffectiveArchivePath;
            foreach (string cookiePath in GetOptionValues(customArguments, "--cookies")) {
                if (IsProtectedStatePath(cookiePath, protectedArchive, out string cookiePathError)) {
                    error = "The custom cookie file cannot use the Download History archive, backup, or lock path because yt-dlp writes the cookie jar back at shutdown.";
                    return false;
                }
                if (!cookiePathError.IsNullEmptyWhitespace()) {
                    error = cookiePathError;
                    return false;
                }
            }

            string preparedRoot;
            try { preparedRoot = GetLibraryRoot(); }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or
                UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException) {
                error = "Download History cannot safely resolve the active download path: " + ex.Message;
                return false;
            }
            if (!TryValidateOutputTemplate(preparedRoot,
                EscapeYtDlpLiteralPathForArgument(preparedRoot.TrimEnd('\\', '/')) + "\\" + fileNameSchema,
                out string preparedOutputDirectory, out _, out error)) return false;

            if (!EnsureReady(out error)) return false;
            string preparedArchive = EffectiveArchivePath;
            if (!TryResolveEffectiveYtDlpCacheRoot(customArguments, out string? cacheRoot, out string cacheError)) {
                error = cacheError;
                return false;
            }
            if (cacheRoot is not null && IsPotentialYtDlpCacheEntry(preparedArchive, cacheRoot)) {
                error = "The Download History archive cannot use a yt-dlp cache entry path because built-in cache writes can replace that JSON file. Move the archive outside the effective cache entry namespace, choose a non-colliding cache root, or disable filesystem caching.";
                return false;
            }
            if (!RememberFileNameSchema(fileNameSchema, out error)) return false;
            execution = new DownloadHistoryExecution(preparedArchive, KeepBackup, LastReportInternal.ArchiveSnapshot,
                preparedRoot, preparedOutputDirectory);
            string preparedArchiveArgument = EscapeYtDlpLiteralPathForArgument(preparedArchive);
            string preparedChapterRootArgument = EscapeYtDlpLiteralPathForArgument(GetLibraryRoot());
            string preparedChapterPathArgument = ArgumentList.EscapeArgument("chapter:" + preparedChapterRootArgument);
            archiveArguments = $"{ProtectedIsolationArguments} --compat-options -allow-unsafe-ext --write-info-json --download-archive \"{preparedArchiveArgument}\" --paths {preparedChapterPathArgument} --no-break-on-existing --concat-playlist never --abort-on-unavailable-fragments";
            return true;
        }
    }

    // A selected storage root may itself be a user-managed mount or junction.
    // Inspect only the final archive and companion entries: neither a symlink
    // nor a junction at these application-owned filenames grants ownership.
    private static void AssertStateFileNotReparse(string path) {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or NotSupportedException) {
            throw new InvalidOperationException("Download History cannot inspect the protected state file safely: " + path, ex);
        }
        if ((attributes & FileAttributes.ReparsePoint) != 0) {
            throw new InvalidOperationException("Download History refuses a reparse-point archive or companion state file: " + path);
        }
        if ((attributes & FileAttributes.Directory) != 0) {
            throw new InvalidOperationException("Download History refuses a directory at a protected state-file path: " + path);
        }
    }

    private static void AssertArchiveStateNotReparse(string archive) {
        AssertStateFileNotReparse(archive);
        AssertStateFileNotReparse(archive + ".bak");
        AssertStateFileNotReparse(archive + ".lock");
    }

    public static DownloadHistoryLease AcquireArchiveLease() => AcquireArchiveLease(EffectiveArchivePath);

    private static DownloadHistoryLease AcquireArchiveLease(string archivePath, Func<bool>? cancellationRequested = null) {
        DownloadHistoryLease lease = new(GetArchiveMutexName(archivePath), cancellationRequested);
        try {
            AssertArchiveStateNotReparse(archivePath);
            AssertArchiveStateNotHardLinked(archivePath);
            string? parent = Path.GetDirectoryName(archivePath);
            if (!parent.IsNullEmptyWhitespace() && Directory.Exists(parent)) {
                lease.AcquireFileLock(archivePath + ".lock", cancellationRequested);
                AssertAcquiredLockNotHardLinked(lease, archivePath + ".lock");
            }
            AssertArchiveStateNotReparse(archivePath);
            AssertArchiveStateNotHardLinked(archivePath);
            return lease;
        }
        catch {
            lease.Dispose();
            throw;
        }
    }

    private static bool TryAcquireArchiveLease(string archivePath, out DownloadHistoryLease? lease) {
        lease = null;
        if (!DownloadHistoryLease.TryAcquire(GetArchiveMutexName(archivePath), out DownloadHistoryLease? candidate)) return false;
        try {
            AssertArchiveStateNotReparse(archivePath);
            AssertArchiveStateNotHardLinked(archivePath);
            string? parent = Path.GetDirectoryName(archivePath);
            if (!parent.IsNullEmptyWhitespace() && Directory.Exists(parent)) {
                if (!candidate!.TryAcquireFileLock(archivePath + ".lock")) {
                    candidate.Dispose();
                    return false;
                }
                AssertAcquiredLockNotHardLinked(candidate!, archivePath + ".lock");
            }
            AssertArchiveStateNotReparse(archivePath);
            AssertArchiveStateNotHardLinked(archivePath);
            lease = candidate;
            return true;
        }
        catch {
            candidate?.Dispose();
            throw;
        }
    }

    private static DownloadHistoryLease AcquireManagementLease(string archivePath, string operation) {
        if (TryAcquireArchiveLease(archivePath, out DownloadHistoryLease? lease)) return lease!;
        throw new InvalidOperationException("Download History cannot " + operation + " while another protected download or history operation is using this archive. Try again after the active operation finishes.");
    }

    private static DownloadHistoryReport BusyReport(string operation) => new() {
        State = DownloadHistoryState.Unavailable,
        CanReconcile = true,
        Message = "Download History cannot " + operation + " while another protected download or history operation is using this archive. Try again after the active operation finishes."
    };

    internal static bool TryStartProvider(Process process, DownloadHistoryExecution? execution, Func<bool> cancellationRequested) {
        lock (Sync) {
            if (cancellationRequested()) return false;
            ThrowIfSettingsCommitPending();
            // A command generated while protection was off cannot silently
            // start after protection is enabled. Check again immediately
            // before starting, including for already prepared unprotected work.
            if (execution is null) {
                if (fEnabled) throw new InvalidOperationException("Download History was enabled after this command was prepared. Regenerate the command before starting the download.");
            }
            else ValidatePreparedExecution(execution.ArchivePath, execution.KeepBackup);
            if (!process.Start()) throw new InvalidOperationException("The provider process did not start.");
            return true;
        }
    }

    private static void ValidatePreparedExecution(string archivePath, bool keepBackup) {
        ThrowIfSettingsCommitPending();
        if (!fEnabled) {
            throw new InvalidOperationException("Download History was disabled after this download command was prepared. Regenerate the command before starting the download.");
        }
        if (Downloads.YtdlType is not ((int)GitID.YtDlp) and not ((int)GitID.YtDlpNightly)) {
            throw new InvalidOperationException("The download provider changed to a provider outside the yt-dlp family after this protected command was prepared. Regenerate the command before starting the download.");
        }
        if (!PathEquals(archivePath, EffectiveArchivePath) ||
            (!BoundArchivePath.IsNullEmptyWhitespace() && !PathEquals(archivePath, BoundArchivePath)) ||
            fKeepBackup != keepBackup) {
            throw new InvalidOperationException("Download History settings changed after this download command was prepared. Regenerate the command before starting the download.");
        }
    }

    internal static DownloadHistoryLease AcquireValidatedExecutionLease(string archivePath, bool keepBackup, IReadOnlyCollection<string> preparedArchiveEntries, Func<bool>? cancellationRequested = null) {
        lock (Sync) ValidatePreparedExecution(archivePath, keepBackup);
        DownloadHistoryLease lease = AcquireArchiveLease(archivePath, cancellationRequested);
        try {
            lock (Sync) ValidatePreparedExecution(archivePath, keepBackup);
            if (!File.Exists(archivePath)) {
                throw new InvalidOperationException("The prepared Download History archive is no longer available. Regenerate the download command after validating Download History.");
            }
            HashSet<string> entries = new(StringComparer.Ordinal);
            if (!TryReadArchive(archivePath, entries, out string error)) {
                throw new InvalidOperationException("The prepared Download History archive is no longer valid: " + error);
            }
            string backupPath = archivePath + ".bak";
            HashSet<string> backupEntries = new(StringComparer.Ordinal);
            bool backupValid = TryReadArchive(backupPath, backupEntries, out string backupError);
            if (IsArchiveBudgetError(backupError))
                throw new InvalidOperationException(backupError + " The archive and backup were preserved.");
            if (preparedArchiveEntries.Any(entry => !entries.Contains(entry))) {
                bool backupCoversPrepared = backupValid && preparedArchiveEntries.All(entry => backupEntries.Contains(entry));
                lock (Sync) {
                    PreparedKey = null;
                    if (!backupCoversPrepared) NeedsReconciliation = true;
                }
                throw new InvalidOperationException("The prepared Download History archive lost identities after the download command was generated. Validate or rebuild Download History before starting the download.");
            }
            if (keepBackup && !backupValid) {
                lock (Sync) {
                    PreparedKey = null;
                    NeedsReconciliation = true;
                }
                throw new InvalidOperationException("The prepared Download History backup is no longer available or valid. Regenerate the download command after validating Download History." + (backupError.IsNullEmptyWhitespace() ? string.Empty : " " + backupError));
            }
            if (backupValid && backupEntries.Any(entry => !entries.Contains(entry))) {
                lock (Sync) PreparedKey = null;
                throw new InvalidOperationException("The prepared Download History archive lost entries that remain in its last-good backup. Regenerate the download command so the ledger can be reconciled before downloading.");
            }
            lock (Sync) {
                if (!TryValidatePreparedArchiveFloor(archivePath, entries, out string floorError)) {
                    PreparedKey = null;
                    throw new InvalidOperationException(floorError);
                }
                AdvancePreparedArchiveFloor(archivePath, entries);
            }
            if (!CanWriteArchiveLocation(archivePath, out string writeError)) {
                throw new InvalidOperationException("The prepared Download History archive is no longer writable: " + writeError);
            }
            return lease;
        }
        catch {
            lease.Dispose();
            throw;
        }
    }

    public static DownloadHistoryReport AnalyzeLibrary() {
        if (fSettingsCommitPending) return InterruptedSettingsReport();
        if (!Enabled) {
            LastReportInternal = DisabledReport();
            return LastReportInternal;
        }
        DownloadHistoryReport report = AnalyzeLibrary(ArchivePath, fInventoryRoots);
        LastReportInternal = report;
        return report;
    }

    public static DownloadHistoryReport AnalyzeLibrary(string configuredArchivePath) => AnalyzeLibrary(configuredArchivePath, fInventoryRoots);

    public static DownloadHistoryReport AnalyzeLibrary(string configuredArchivePath, string configuredInventoryRoots) {
        lock (Sync) {
            if (fSettingsCommitPending) return InterruptedSettingsReport();
            if (!TryResolvePaths(configuredArchivePath, out string libraryRoot, out string archive, out DownloadHistoryReport? pathError)) {
                return pathError!;
            }
            if (!TryResolveInventoryRoots(libraryRoot, configuredInventoryRoots, out List<string> scanRoots, out DownloadHistoryReport? rootError)) return rootError!;
            if (!TryAcquireArchiveLease(archive, out DownloadHistoryLease? lease)) return BusyReport("validate the library");
            bool recoverMissingEntries = CandidateRequiresLibraryRecovery(libraryRoot, archive) || InventoryRootsChanged(configuredInventoryRoots);
            using (lease!) return AnalyzeCore(libraryRoot, scanRoots, archive, recoverMissingEntries).Report;
        }
    }

    public static DownloadHistoryReport ReconcileLibrary(string configuredArchivePath, bool keepBackup, bool allowMigration) =>
        ReconcileLibrary(configuredArchivePath, keepBackup, allowMigration, fInventoryRoots);

    public static DownloadHistoryReport ReconcileLibrary(string configuredArchivePath, bool keepBackup, bool allowMigration, string configuredInventoryRoots) {
        lock (Sync) {
            if (fSettingsCommitPending) return InterruptedSettingsReport();
            if (!TryResolvePaths(configuredArchivePath, out string libraryRoot, out string archive, out DownloadHistoryReport? pathError)) {
                return pathError!;
            }
            if (!TryResolveInventoryRoots(libraryRoot, configuredInventoryRoots, out List<string> scanRoots, out DownloadHistoryReport? rootError)) return rootError!;
            if (!TryAcquireArchiveLease(archive, out DownloadHistoryLease? lease)) return BusyReport("reconcile the library");
            using (lease!) {
                if (!TryInitializeNewDefaultLibrary(libraryRoot, archive, lease!, out DownloadHistoryReport? initializeError)) return initializeError!;
                bool recoverMissingEntries = CandidateRequiresLibraryRecovery(libraryRoot, archive) || InventoryRootsChanged(configuredInventoryRoots);
                DownloadHistoryAnalysis analysis = AnalyzeCore(libraryRoot, scanRoots, archive, recoverMissingEntries);
                return ReconcileAnalysis(analysis, keepBackup, allowMigration);
            }
        }
    }

    public static DownloadHistoryReport RebuildLibrary(string configuredArchivePath, bool keepBackup, bool allowMigration) =>
        RebuildLibrary(configuredArchivePath, keepBackup, allowMigration, fInventoryRoots);

    public static DownloadHistoryReport RebuildLibrary(string configuredArchivePath, bool keepBackup, bool allowMigration, string configuredInventoryRoots) {
        lock (Sync) {
            if (fSettingsCommitPending) return InterruptedSettingsReport();
            if (!TryResolvePaths(configuredArchivePath, out string libraryRoot, out string archive, out DownloadHistoryReport? pathError)) {
                return pathError!;
            }
            if (!TryResolveInventoryRoots(libraryRoot, configuredInventoryRoots, out List<string> scanRoots, out DownloadHistoryReport? rootError)) return rootError!;
            if (!TryAcquireArchiveLease(archive, out DownloadHistoryLease? lease)) return BusyReport("rebuild the library");
            using (lease!) {
                if (!TryInitializeNewDefaultLibrary(libraryRoot, archive, lease!, out DownloadHistoryReport? initializeError)) return initializeError!;
                // Rebuild is an explicit inventory operation: recover every authoritative identity
                // visible in the physical library while preserving all valid existing archive entries.
                DownloadHistoryAnalysis analysis = AnalyzeCore(libraryRoot, scanRoots, archive, true);
                return ReconcileAnalysis(analysis, keepBackup, allowMigration);
            }
        }
    }

    private static void PersistSettingsFailClosed(bool enabled, string archivePath, bool keepBackup, bool failIfUnavailable,
        bool everEnabled, bool needsReconciliation, string boundLibraryRoot, string boundArchivePath, string inventoryRoots,
        Action<string>? beforeWrite = null) {
        // Keep the in-memory latch set even if storage subsequently refuses
        // rollback. A restart sees the durable marker if dependent writes began.
        fSettingsCommitPending = true;
        beforeWrite?.Invoke(SettingsCommitPendingKey);
        IniProvider.Write(true, ConfigName, SettingsCommitPendingKey);
        beforeWrite?.Invoke(nameof(Enabled));
        IniProvider.Write(false, ConfigName, nameof(Enabled));
        beforeWrite?.Invoke(nameof(ArchivePath));
        IniProvider.Write(archivePath, ConfigName, nameof(ArchivePath));
        beforeWrite?.Invoke(nameof(KeepBackup));
        IniProvider.Write(keepBackup, ConfigName, nameof(KeepBackup));
        beforeWrite?.Invoke(nameof(FailIfUnavailable));
        IniProvider.Write(failIfUnavailable, ConfigName, nameof(FailIfUnavailable));
        beforeWrite?.Invoke(nameof(EverEnabled));
        IniProvider.Write(everEnabled, ConfigName, nameof(EverEnabled));
        beforeWrite?.Invoke(nameof(NeedsReconciliation));
        IniProvider.Write(needsReconciliation, ConfigName, nameof(NeedsReconciliation));
        beforeWrite?.Invoke(nameof(BoundLibraryRoot));
        IniProvider.Write(boundLibraryRoot, ConfigName, nameof(BoundLibraryRoot));
        beforeWrite?.Invoke(nameof(BoundArchivePath));
        IniProvider.Write(boundArchivePath, ConfigName, nameof(BoundArchivePath));
        beforeWrite?.Invoke(nameof(InventoryRoots));
        IniProvider.Write(inventoryRoots, ConfigName, nameof(InventoryRoots));
        beforeWrite?.Invoke(nameof(Enabled));
        IniProvider.Write(enabled, ConfigName, nameof(Enabled));
        beforeWrite?.Invoke(SettingsCommitPendingKey);
        IniProvider.Write(false, ConfigName, SettingsCommitPendingKey);
        fSettingsCommitPending = false;
    }

    public static void CommitSettings(bool enabled, string configuredArchivePath, bool keepBackup, DownloadHistoryReport? preparedReport) =>
        CommitSettings(enabled, configuredArchivePath, keepBackup, preparedReport, fInventoryRoots);

    public static void CommitSettings(bool enabled, string configuredArchivePath, bool keepBackup, DownloadHistoryReport? preparedReport, string configuredInventoryRoots) =>
        CommitSettingsCore(enabled, configuredArchivePath, keepBackup, preparedReport, configuredInventoryRoots, null);

    // Per-operation fault injection seam. Normal callers never supply a hook;
    // the harness injects failures before real INI writes and reads back disk.
    private static void CommitSettingsCore(bool enabled, string configuredArchivePath, bool keepBackup, DownloadHistoryReport? preparedReport, string configuredInventoryRoots, Action<string>? beforeWrite) {
        lock (Sync) {
            ThrowIfSettingsCommitPending();
            configuredArchivePath ??= string.Empty;
            if (!enabled) ValidateDisabledArchiveBinding(configuredArchivePath);
            string normalizedInventoryRoots;
            try { normalizedInventoryRoots = NormalizeInventoryRootsForStorage(configuredInventoryRoots); }
            catch (Exception ex) { throw new InvalidOperationException("Download History inventory path is invalid: " + ex.Message, ex); }
            string? preparedKey = null;
            DownloadHistoryLease? previousArchiveLease = null;
            DownloadHistoryLease? preparedArchiveLease = null;
            try {
            if (enabled) {
                if (Downloads.YtdlType is not ((int)GitID.YtDlp) and not ((int)GitID.YtDlpNightly)) {
                    throw new InvalidOperationException("Download History requires yt-dlp or yt-dlp nightly.");
                }
                if (!HasRequiredIdTemplate(Downloads.fileNameSchema)) {
                    throw new InvalidOperationException("Download History cannot be enabled until the output filename contains %(id)s.");
                }
                if (!HasRequiredExtensionTemplate(Downloads.fileNameSchema)) {
                    throw new InvalidOperationException("Download History cannot be enabled until the output filename ends in .%(ext)s.");
                }
                if (preparedReport?.State != DownloadHistoryState.Healthy) {
                    throw new InvalidOperationException("Download History settings cannot be enabled until the candidate library state is healthy.");
                }
                if (!TryResolvePaths(configuredArchivePath, out _, out string preparedArchive, out DownloadHistoryReport? pathError)) {
                    throw new InvalidOperationException(pathError?.Message ?? "Download History path is invalid.");
                }

                bool archiveTransition = ShouldWaitForPreviousArchive(preparedArchive);
                previousArchiveLease = archiveTransition ? AcquireManagementLease(BoundArchivePath, "change archive settings") : null;
                preparedArchiveLease = AcquireManagementLease(preparedArchive, "save settings");
                HashSet<string> entries = new(StringComparer.Ordinal);
                if (!TryReadArchive(preparedArchive, entries, out string archiveError)) {
                    throw new InvalidOperationException("Download History settings were not saved because the prepared archive is no longer valid: " + archiveError);
                }
                if (!CanWriteArchiveLocation(preparedArchive, out string writeError)) {
                    throw new InvalidOperationException("Download History settings were not saved because the prepared archive is no longer writable: " + writeError);
                }
                string preparedDigest = preparedReport!.ArchiveDigest;
                string currentDigest = ComputeArchiveDigest(entries);
                if (preparedDigest.IsNullEmptyWhitespace() || !string.Equals(preparedDigest, currentDigest, StringComparison.Ordinal)) {
                    throw new InvalidOperationException("Download History settings were not saved because the prepared archive changed after reconciliation. Re-run validation/reconciliation and try again.");
                }

                if (archiveTransition) {
                    if (!TryReadLedgerForArchiveTransition(BoundArchivePath, fKeepBackup, out HashSet<string> previousEntries, out string transitionError)) {
                        throw new InvalidOperationException(transitionError + " Reset History explicitly before changing the archive path if discarding prior history is intended.");
                    }

                    bool merged = false;
                    foreach (string entry in previousEntries) {
                        if (entries.Add(entry)) merged = true;
                    }
                    if (merged) WriteArchiveAtomically(preparedArchive, entries);
                    preparedReport.ArchiveEntries = entries.Count;
                    preparedReport.ArchiveDigest = ComputeArchiveDigest(entries);
                    preparedReport.Message = $"Download History is healthy. {entries.Count:N0} archive entr{(entries.Count == 1 ? "y" : "ies")} preserved across archive relocation.";
                }

                if (keepBackup) CopyArchiveToBackupAtomically(preparedArchive);
                preparedKey = preparedArchive;
            }

            bool oldEnabled = fEnabled;
            string oldArchivePath = fArchivePath;
            bool oldKeepBackup = fKeepBackup;
            bool oldFailIfUnavailable = fFailIfUnavailable;
            bool oldEverEnabled = fEverEnabled;
            bool oldNeedsReconciliation = fNeedsReconciliation;
            string oldBoundLibraryRoot = fBoundLibraryRoot;
            string oldBoundArchivePath = fBoundArchivePath;
            string oldInventoryRoots = fInventoryRoots;
            using DownloadHistoryLease? disableLease = !enabled && oldEnabled && !oldBoundArchivePath.IsNullEmptyWhitespace()
                ? AcquireManagementLease(oldBoundArchivePath, "disable protection")
                : null;
            bool pathChanged = !string.Equals(oldArchivePath, configuredArchivePath, StringComparison.Ordinal);
            bool nextEverEnabled = enabled || oldEverEnabled;
            string nextBoundLibraryRoot = enabled ? GetLibraryRoot() : oldBoundLibraryRoot;
            string nextBoundArchivePath = enabled
                ? (configuredArchivePath.IsNullEmptyWhitespace()
                    ? (oldEverEnabled && !oldBoundArchivePath.IsNullEmptyWhitespace() ? oldBoundArchivePath : Path.Combine(nextBoundLibraryRoot, "yt-dlp-archive.txt"))
                    : ResolveYtDlpDirectPath(configuredArchivePath))
                : oldBoundArchivePath;
            bool nextNeedsReconciliation = enabled
                ? false
                : oldNeedsReconciliation || oldEnabled || oldEverEnabled || pathChanged;

            try {
                PersistSettingsFailClosed(enabled, configuredArchivePath, keepBackup, true,
                    nextEverEnabled, nextNeedsReconciliation, nextBoundLibraryRoot, nextBoundArchivePath, normalizedInventoryRoots, beforeWrite);
            }
            catch (Exception commitError) {
                try {
                    PersistSettingsFailClosed(oldEnabled, oldArchivePath, oldKeepBackup, oldFailIfUnavailable,
                        oldEverEnabled, oldNeedsReconciliation, oldBoundLibraryRoot, oldBoundArchivePath, oldInventoryRoots, beforeWrite);
                }
                catch (Exception rollbackError) {
                    PreparedKey = null;
                    LastReportInternal = InterruptedSettingsReport();
                    throw new InvalidOperationException(SettingsCommitInterruptedMessage, new AggregateException(commitError, rollbackError));
                }
                throw;
            }

            fArchivePath = configuredArchivePath;
            fKeepBackup = keepBackup;
            fFailIfUnavailable = true;
            fEnabled = enabled;
            fEverEnabled = nextEverEnabled;
            fNeedsReconciliation = nextNeedsReconciliation;
            fBoundLibraryRoot = nextBoundLibraryRoot;
            fBoundArchivePath = nextBoundArchivePath;
            fInventoryRoots = normalizedInventoryRoots;
            if (enabled) {
                PreparedKey = preparedKey;
                LastReportInternal = preparedReport!;
            }
            else {
                PreparedKey = null;
                LastReportInternal = DisabledReport();
            }
            }
            finally {
                preparedArchiveLease?.Dispose();
                previousArchiveLease?.Dispose();
            }
        }
    }

    public static DownloadHistoryReport ValidateAndReconcile(bool force, bool allowMigration = false) {
        lock (Sync) {
            if (fSettingsCommitPending) return LastReportInternal = InterruptedSettingsReport();
            if (!Enabled) {
                LastReportInternal = DisabledReport();
                return LastReportInternal;
            }
            if (!TryResolvePaths(ArchivePath, out string libraryRoot, out string archive, out DownloadHistoryReport? pathError)) {
                LastReportInternal = pathError!;
                return LastReportInternal;
            }
            if (!TryResolveInventoryRoots(libraryRoot, fInventoryRoots, out List<string> scanRoots, out DownloadHistoryReport? rootError)) {
                LastReportInternal = rootError!;
                return LastReportInternal;
            }

            string key = archive;
            if (!force && !NeedsReconciliation && PreparedKey == key && LastReportInternal.State == DownloadHistoryState.Healthy) {
                return LastReportInternal;
            }

            if (!TryAcquireArchiveLease(archive, out DownloadHistoryLease? lease)) {
                LastReportInternal = BusyReport("validate or reconcile the library");
                return LastReportInternal;
            }
            DownloadHistoryReport report;
            using (lease!) {
                DownloadHistoryAnalysis analysis = AnalyzeCore(libraryRoot, scanRoots, archive, CandidateRequiresLibraryRecovery(libraryRoot, archive));
                report = ReconcileAnalysis(analysis, KeepBackup, allowMigration);
            }
            LastReportInternal = report;
            if (report.State == DownloadHistoryState.Healthy) {
                PreparedKey = key;
                NeedsReconciliation = false;
                EverEnabled = true;
                BoundLibraryRoot = libraryRoot;
                BoundArchivePath = archive;
            }
            return report;
        }
    }

    private static DownloadHistoryReport ReconcileAnalysis(DownloadHistoryAnalysis analysis, bool keepBackup, bool allowMigration) {
        DownloadHistoryReport report = analysis.Report;
        if (!report.CanReconcile) return report;

        if (keepBackup && !CanReplaceBackupSafely(analysis.ArchivePath, out string backupSafetyError)) {
            report.State = DownloadHistoryState.Invalid;
            report.CanReconcile = false;
            report.Message = "Download History refused to overwrite the existing backup path: " + backupSafetyError;
            return report;
        }

        bool changed = analysis.ArchiveNeedsRewrite || !analysis.ArchiveExists;
        if (analysis.RecoverMissingEntries) {
            foreach (string entry in analysis.RecoveredEntries) {
                if (analysis.ArchiveEntries.Add(entry)) changed = true;
            }
        }

        if (changed) {
            try {
                WriteArchiveAtomically(analysis.ArchivePath, analysis.ArchiveEntries);
            }
            catch (Exception ex) {
                report.State = DownloadHistoryState.Unavailable;
                report.CanReconcile = false;
                report.Message = "Download archive could not be written safely: " + ex.Message;
                return report;
            }
        }

        if (keepBackup) {
            try {
                CopyArchiveToBackupAtomically(analysis.ArchivePath);
            }
            catch (Exception ex) {
                report.State = DownloadHistoryState.Unavailable;
                report.CanReconcile = true;
                report.ArchiveEntries = analysis.ArchiveEntries.Count;
                report.Message = "The primary Download History archive is valid, but its backup could not be refreshed: " + ex.Message;
                return report;
            }
        }

        report.ArchiveEntries = analysis.ArchiveEntries.Count;
        report.ArchiveDigest = ComputeArchiveDigest(analysis.ArchiveEntries);
        report.State = DownloadHistoryState.Healthy;
        report.CanReconcile = true;
        report.Message = $"Download History is healthy. {report.ArchiveEntries:N0} archive entr{(report.ArchiveEntries == 1 ? "y" : "ies")} validated without modifying existing media.";
        return report;
    }

    private static string[] GetPreparedArchiveFloor(string archive) =>
        !PreparedArchiveFloorPath.IsNullEmptyWhitespace() && PathEquals(archive, PreparedArchiveFloorPath!)
            ? PreparedArchiveFloor
            : Array.Empty<string>();

    private static bool TryValidatePreparedArchiveFloor(string archive, IReadOnlyCollection<string> entries, out string error) {
        error = string.Empty;
        string[] floor = GetPreparedArchiveFloor(archive);
        if (floor.Length == 0 || floor.All(entries.Contains)) return true;
        error = "The Download History archive lost identities that were already validated during this application session. Restore the ledger or run Rebuild Archive before protected downloading.";
        return false;
    }

    private static string[] AdvancePreparedArchiveFloor(string archive, IReadOnlyCollection<string> entries) {
        ValidateNativeArchiveBudget(entries);
        string[] current = GetPreparedArchiveFloor(archive);
        if (current.Length == entries.Count && current.All(entries.Contains)) return current;
        string[] updated = entries.OrderBy(entry => entry, StringComparer.Ordinal).ToArray();
        PreparedArchiveFloorPath = archive;
        PreparedArchiveFloor = updated;
        return updated;
    }

    private static bool EnsureReady(out string error) {
        if (NeedsReconciliation) {
            LastReportInternal = new DownloadHistoryReport {
                State = DownloadHistoryState.Unsafe,
                CanReconcile = true,
                Message = "Download History requires explicit reconciliation before protected downloading can continue. Open Download History and validate or rebuild the archive."
            };
            error = LastReportInternal.Message;
            return false;
        }

        DownloadHistoryReport report = ValidateArchiveForProtectedExecution();
        LastReportInternal = report;
        if (report.State == DownloadHistoryState.Healthy) {
            PreparedKey = EffectiveArchivePath;
            error = string.Empty;
            return true;
        }
        error = report.Message.IsNullEmptyWhitespace() ? "Download History is not in a safe state." : report.Message;
        return false;
    }

    private static DownloadHistoryReport ValidateArchiveForProtectedExecution() {
        if (!TryResolvePaths(ArchivePath, out _, out string archive, out DownloadHistoryReport? pathError)) return pathError!;
        if (!TryAcquireArchiveLease(archive, out DownloadHistoryLease? lease)) return BusyReport("validate the archive");

        using (lease!) {
            HashSet<string> entries = new(StringComparer.Ordinal);
            bool primaryExists = File.Exists(archive);
            bool primaryValid = TryReadArchive(archive, entries, out string primaryError);
            string backup = archive + ".bak";
            HashSet<string> backupEntries = new(StringComparer.Ordinal);
            bool backupValid = TryReadArchive(backup, backupEntries, out string backupError);
            if (IsArchiveBudgetError(primaryError) || IsArchiveBudgetError(backupError))
                return new DownloadHistoryReport {
                    State = DownloadHistoryState.Unavailable, CanReconcile = false,
                    Message = ArchiveBudgetError + ". The archive and backup were preserved."
                };
            if (!TryValidateNativeArchiveBudget(entries.Concat(backupEntries.Where(entry => !entries.Contains(entry))), out string budgetError))
                return new DownloadHistoryReport { State = DownloadHistoryState.Unavailable, CanReconcile = false, Message = budgetError };

            if (!primaryValid && backupValid && !KeepBackup) {
                return new DownloadHistoryReport {
                    State = primaryExists ? DownloadHistoryState.Invalid : DownloadHistoryState.Missing,
                    CanReconcile = true,
                    ArchiveEntries = backupEntries.Count,
                    Message = "The primary Download History archive is unavailable or invalid while backup retention is disabled. The retained backup may be stale and will not be used as the sole automatic ledger. Run Rebuild Archive before protected downloading."
                };
            }

            if (!primaryValid && !backupValid) {
                return new DownloadHistoryReport {
                    State = primaryExists ? DownloadHistoryState.Invalid : DownloadHistoryState.Missing,
                    CanReconcile = false,
                    Message = primaryExists
                        ? "The Download History archive is invalid and no valid last-good backup is available. Run Rebuild Archive before protected downloading. " + primaryError
                        : "The Download History archive and its last-good backup are unavailable. Run Rebuild Archive before protected downloading." +
                          (backupError.IsNullEmptyWhitespace() ? string.Empty : " " + backupError)
                };
            }

            if (!CanWriteArchiveLocation(archive, out string writeError)) {
                return new DownloadHistoryReport {
                    State = DownloadHistoryState.Unavailable,
                    CanReconcile = false,
                    Message = "Download archive location is not writable: " + writeError
                };
            }

            bool changed = false;
            if (!primaryValid) {
                entries.Clear();
                foreach (string entry in backupEntries) entries.Add(entry);
                changed = true;
            }
            else if (backupValid) {
                foreach (string entry in backupEntries) {
                    if (entries.Add(entry)) changed = true;
                }
            }

            if (!TryValidatePreparedArchiveFloor(archive, entries, out string floorError)) {
                return new DownloadHistoryReport {
                    State = DownloadHistoryState.Invalid,
                    CanReconcile = true,
                    ArchiveEntries = entries.Count,
                    Message = floorError
                };
            }

            if (changed) {
                try { WriteArchiveAtomically(archive, entries); }
                catch (Exception ex) {
                    return new DownloadHistoryReport {
                        State = DownloadHistoryState.Unavailable,
                        CanReconcile = false,
                        Message = "Download History could not restore its native archive safely: " + ex.Message
                    };
                }
            }

            if (KeepBackup) {
                try { CopyArchiveToBackupAtomically(archive); }
                catch (Exception ex) {
                    return new DownloadHistoryReport {
                        State = DownloadHistoryState.Unavailable,
                        CanReconcile = false,
                        ArchiveEntries = entries.Count,
                        Message = "The Download History archive is valid, but its last-good backup could not be refreshed: " + ex.Message
                    };
                }
            }

            string[] archiveSnapshot = AdvancePreparedArchiveFloor(archive, entries);
            return new DownloadHistoryReport {
                State = DownloadHistoryState.Healthy,
                CanReconcile = true,
                ArchiveEntries = entries.Count,
                ArchiveSnapshot = archiveSnapshot,
                Message = $"Download History is healthy. {entries.Count:N0} native archive entr{(entries.Count == 1 ? "y" : "ies")} validated without scanning media roots."
            };
        }
    }

    private static DownloadHistoryReport DisabledReport() => new() {
        State = EverEnabled ? DownloadHistoryState.Dormant : DownloadHistoryState.Disabled,
        CanReconcile = true,
        Message = EverEnabled ? "Download History is disabled; archive preserved and potentially stale." : "Download History is disabled."
    };

    private static bool CandidateRequiresLibraryRecovery(string libraryRoot, string candidateArchive) {
        if (!Enabled || !EverEnabled || NeedsReconciliation) return true;
        if (BoundLibraryRoot.IsNullEmptyWhitespace() || !PathEquals(libraryRoot, BoundLibraryRoot)) return true;
        if (BoundArchivePath.IsNullEmptyWhitespace()) return true;
        return !PathEquals(candidateArchive, BoundArchivePath);
    }

    private static bool IsPreviouslyInitializedNamespace(string libraryRoot, string archive) {
        if (!EverEnabled) return false;
        if (BoundArchivePath.IsNullEmptyWhitespace()) return true;
        return PathEquals(archive, BoundArchivePath);
    }

    private static bool IsDefaultArchiveForLibrary(string libraryRoot, string archive) =>
        PathEquals(archive, Path.Combine(libraryRoot, "yt-dlp-archive.txt"));

    private static bool CanInitializeNewDefaultLibrary(string libraryRoot, string archive) {
        if (!IsDefaultArchiveForLibrary(libraryRoot, archive) || IsPreviouslyInitializedNamespace(libraryRoot, archive)) return false;
        string? root = Path.GetPathRoot(libraryRoot);
        return !root.IsNullEmptyWhitespace() && Directory.Exists(root);
    }

    private static bool TryInitializeNewDefaultLibrary(string libraryRoot, string archive, DownloadHistoryLease lease, out DownloadHistoryReport? error) {
        error = null;
        if (Directory.Exists(libraryRoot)) {
            if (IsDefaultArchiveForLibrary(libraryRoot, archive)) {
                try { lease.AcquireFileLock(archive + ".lock"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    error = new DownloadHistoryReport { State = DownloadHistoryState.Unavailable, CanReconcile = false, Message = "The default Download History archive lock could not be acquired safely: " + ex.Message };
                    return false;
                }
            }
            return true;
        }
        if (!CanInitializeNewDefaultLibrary(libraryRoot, archive)) {
            error = new DownloadHistoryReport { State = DownloadHistoryState.Unavailable, CanReconcile = false, Message = "Media library path is unavailable: " + libraryRoot };
            return false;
        }
        try {
            Directory.CreateDirectory(libraryRoot);
            lease.AcquireFileLock(archive + ".lock");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            error = new DownloadHistoryReport { State = DownloadHistoryState.Unavailable, CanReconcile = false, Message = "The new media library directory could not be initialized safely: " + ex.Message };
            return false;
        }
    }

    private static bool TryReadLedgerForArchiveTransition(string archive, bool backupMaintained, out HashSet<string> entries, out string error) {
        entries = new HashSet<string>(StringComparer.Ordinal);
        error = string.Empty;

        HashSet<string> primaryEntries = new(StringComparer.Ordinal);
        bool primaryValid = TryReadArchive(archive, primaryEntries, out string primaryError);
        HashSet<string> backupEntries = new(StringComparer.Ordinal);
        bool backupValid = TryReadArchive(archive + ".bak", backupEntries, out string backupError);
        if (IsArchiveBudgetError(primaryError) || IsArchiveBudgetError(backupError)) {
            error = ArchiveBudgetError + ". The archive and backup were preserved.";
            return false;
        }
        if (!TryValidateNativeArchiveBudget(primaryEntries.Concat(backupEntries.Where(entry => !primaryEntries.Contains(entry))), out error))
            return false;
        if (!primaryValid && backupValid && !backupMaintained) {
            error = "The previously bound primary Download History ledger is unavailable or invalid, and backup retention was disabled. The retained backup may be stale and cannot be treated as complete history for archive relocation.";
            return false;
        }
        if (!primaryValid && !backupValid) {
            error = "The previously bound Download History ledger is unavailable or invalid, so its identities cannot be preserved during archive relocation.";
            if (!primaryError.IsNullEmptyWhitespace()) error += " Primary: " + primaryError;
            if (!backupError.IsNullEmptyWhitespace()) error += " Backup: " + backupError;
            return false;
        }

        if (primaryValid) {
            foreach (string entry in primaryEntries) entries.Add(entry);
        }
        if (backupValid) {
            foreach (string entry in backupEntries) entries.Add(entry);
        }
        return true;
    }

    private static bool ShouldWaitForPreviousArchive(string preparedArchive) =>
        !BoundArchivePath.IsNullEmptyWhitespace() && !PathEquals(preparedArchive, BoundArchivePath);

    private static void ValidateDisabledArchiveBinding(string configuredArchivePath) {
        if (!fEverEnabled) return; // Never enabled: an archive path is only a future candidate.
        if (fBoundArchivePath.IsNullEmptyWhitespace()) {
            // Legacy/incomplete persisted state has no proved owner. Permit an unchanged
            // setting, but not a new physical target until enabled reconciliation succeeds.
            if (string.Equals(configuredArchivePath, fArchivePath, StringComparison.Ordinal)) return;
            throw new InvalidOperationException("Download History cannot change its archive while disabled because the previous bound archive is unknown. Enable and reconcile the library first.");
        }

        string candidate;
        try {
            candidate = configuredArchivePath.IsNullEmptyWhitespace()
                ? Path.GetFullPath(fBoundArchivePath)
                : ResolveYtDlpDirectPath(configuredArchivePath);
        }
        catch (Exception ex) {
            throw new InvalidOperationException("The Download History archive path cannot be resolved safely.", ex);
        }
        if (!PathEquals(candidate, fBoundArchivePath)) {
            throw new InvalidOperationException("Download History cannot change the physical archive while preserved history is disabled. Enable protection and reconcile the archive relocation first, or explicitly Reset History.");
        }
    }

    private static bool PathEquals(string left, string right) {
        try {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool TryResolvePaths(string configuredArchivePath, out string libraryRoot, out string archive, out DownloadHistoryReport? error) {
        libraryRoot = string.Empty;
        archive = string.Empty;
        error = null;
        try {
            libraryRoot = GetLibraryRoot();
            archive = configuredArchivePath.IsNullEmptyWhitespace()
                ? (EverEnabled && !BoundArchivePath.IsNullEmptyWhitespace()
                    ? Path.GetFullPath(BoundArchivePath)
                    : Path.Combine(libraryRoot, "yt-dlp-archive.txt"))
                : ResolveYtDlpDirectPath(configuredArchivePath);
            if (IsPathWithin(libraryRoot, archive) &&
                !string.Equals(Path.GetExtension(archive), ".txt", StringComparison.OrdinalIgnoreCase)) {
                error = new DownloadHistoryReport {
                    State = DownloadHistoryState.Invalid,
                    CanReconcile = false,
                    Message = "A Download History archive stored inside the active download directory must use a .txt filename so yt-dlp media and sidecar outputs cannot overwrite the protected ledger."
                };
                return false;
            }
            return true;
        }
        catch (Exception ex) {
            error = new DownloadHistoryReport {
                State = DownloadHistoryState.Invalid,
                CanReconcile = false,
                Message = "Download History path is invalid: " + ex.Message
            };
            return false;
        }
    }

    private static DownloadHistoryAnalysis AnalyzeCore(string libraryRoot, string archive, bool recoverMissingEntries) =>
        AnalyzeCore(libraryRoot, new[] { libraryRoot }, archive, recoverMissingEntries);

    private static IEnumerable<string> ParseConfiguredInventoryRoots(string configuredInventoryRoots) {
        if (configuredInventoryRoots.IsNullEmptyWhitespace()) yield break;
        foreach (string raw in configuredInventoryRoots.Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
            string candidate = raw.Trim();
            if (candidate.Length > 0) yield return ResolveLibraryRoot(candidate);
        }
    }

    private static bool IsPathWithin(string parent, string candidate) {
        string normalizedParent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedCandidate = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(normalizedParent, normalizedCandidate, StringComparison.OrdinalIgnoreCase)) return true;
        return normalizedCandidate.StartsWith(normalizedParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> MinimizeInventoryRoots(IEnumerable<string> roots) {
        List<string> result = [];
        foreach (string root in roots.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path.Length)) {
            if (result.Any(parent => IsPathWithin(parent, root))) continue;
            result.RemoveAll(child => IsPathWithin(root, child));
            result.Add(root);
        }
        return result;
    }

    private static string NormalizeInventoryRootsForStorage(string configuredInventoryRoots) =>
        string.Join("|", MinimizeInventoryRoots(ParseConfiguredInventoryRoots(configuredInventoryRoots)));

    private static bool InventoryRootsChanged(string configuredInventoryRoots) {
        try { return !string.Equals(NormalizeInventoryRootsForStorage(configuredInventoryRoots), fInventoryRoots, StringComparison.OrdinalIgnoreCase); }
        catch { return true; }
    }

    private static bool TryResolveInventoryRoots(string libraryRoot, string configuredInventoryRoots, out List<string> scanRoots, out DownloadHistoryReport? error) {
        scanRoots = [];
        error = null;
        try {
            List<string> candidates = [libraryRoot];
            candidates.AddRange(ParseConfiguredInventoryRoots(configuredInventoryRoots));
            scanRoots = MinimizeInventoryRoots(candidates);
            return true;
        }
        catch (Exception ex) {
            error = new DownloadHistoryReport {
                State = DownloadHistoryState.Invalid,
                CanReconcile = false,
                Message = "Download History inventory path is invalid: " + ex.Message
            };
            return false;
        }
    }

    private static DownloadHistoryAnalysis AnalyzeCore(string libraryRoot, IReadOnlyList<string> scanRoots, string archive, bool recoverMissingEntries) {
        DownloadHistoryAnalysis analysis = new() { LibraryRoot = libraryRoot, ArchivePath = archive };
        DownloadHistoryReport report = analysis.Report;

        if (!Directory.Exists(libraryRoot)) {
            if (CanInitializeNewDefaultLibrary(libraryRoot, archive)) {
                analysis.RecoverMissingEntries = true;
                report.State = DownloadHistoryState.Missing;
                report.CanReconcile = true;
                report.Message = "This is a new media library. Its download directory and initial Download History archive can be created safely.";
                return analysis;
            }
            report.State = DownloadHistoryState.Unavailable;
            report.CanReconcile = false;
            report.Message = "Media library path is unavailable: " + libraryRoot;
            return analysis;
        }

        foreach (string scanRoot in scanRoots) {
            if (!Directory.Exists(scanRoot)) {
                report.State = DownloadHistoryState.Unavailable;
                report.CanReconcile = false;
                report.Message = "Configured Download History inventory path is unavailable: " + scanRoot;
                return analysis;
            }
        }

        string? parent = Path.GetDirectoryName(archive);
        if (parent.IsNullEmptyWhitespace()) {
            report.State = DownloadHistoryState.Invalid;
            report.CanReconcile = false;
            report.Message = "Download archive location does not have a valid parent directory.";
            return analysis;
        }
        string? root = Path.GetPathRoot(parent!);
        if (!root.IsNullEmptyWhitespace() && !Directory.Exists(root)) {
            report.State = DownloadHistoryState.Unavailable;
            report.CanReconcile = false;
            report.Message = "Download archive storage is unavailable: " + root;
            return analysis;
        }
        if (!Directory.Exists(parent)) {
            report.State = DownloadHistoryState.Unavailable;
            report.CanReconcile = false;
            report.Message = "Configured download archive directory is unavailable: " + parent;
            return analysis;
        }
        if (!CanWriteArchiveLocation(archive, out string writeError)) {
            report.State = DownloadHistoryState.Unavailable;
            report.CanReconcile = false;
            report.Message = "Download archive location is not writable: " + writeError;
            return analysis;
        }

        analysis.ArchiveExists = File.Exists(archive);
        string backup = archive + ".bak";
        bool primaryValid = TryReadArchive(archive, analysis.ArchiveEntries, out string archiveError);
        HashSet<string> backupEntries = new(StringComparer.Ordinal);
        bool backupValid = TryReadArchive(backup, backupEntries, out string backupError);
        if (IsArchiveBudgetError(archiveError) || IsArchiveBudgetError(backupError)) {
            report.State = DownloadHistoryState.Unavailable;
            report.CanReconcile = false;
            report.Message = ArchiveBudgetError + ". The archive and backup were preserved.";
            return analysis;
        }
        if (analysis.ArchiveExists && !primaryValid && !backupValid) {
            report.State = DownloadHistoryState.Invalid;
            report.CanReconcile = false;
            report.Message = "The selected Download History archive file already exists but is not a valid native archive and has no valid backup. Refusing to overwrite the existing file automatically; reset or remove the saved archive explicitly before rebuilding." +
                (archiveError.IsNullEmptyWhitespace() ? string.Empty : " " + archiveError);
            return analysis;
        }
        analysis.ArchiveValid = primaryValid;
        analysis.ArchiveWasInvalid = analysis.ArchiveExists && !primaryValid;
        analysis.UsedBackup = !primaryValid && backupValid;
        analysis.ArchiveNeedsRewrite = analysis.UsedBackup;
        try {
            ValidateNativeArchiveBudget(analysis.ArchiveEntries.Concat(backupEntries.Where(entry => !analysis.ArchiveEntries.Contains(entry))));
            foreach (string entry in backupEntries) {
                if (analysis.ArchiveEntries.Add(entry)) analysis.ArchiveNeedsRewrite = true;
            }
            string[] floor = GetPreparedArchiveFloor(archive);
            ValidateNativeArchiveBudget(analysis.ArchiveEntries.Concat(floor.Where(entry => !analysis.ArchiveEntries.Contains(entry))));
            foreach (string entry in floor) {
                if (analysis.ArchiveEntries.Add(entry)) analysis.ArchiveNeedsRewrite = true;
            }
        }
        catch (InvalidDataException ex) {
            report.State = DownloadHistoryState.Unavailable;
            report.CanReconcile = false;
            report.Message = ex.Message;
            return analysis;
        }

        analysis.RecoverMissingEntries = recoverMissingEntries || !analysis.ArchiveExists || analysis.ArchiveWasInvalid || analysis.UsedBackup;

        FileNameIdentityMatcher filenameMatcher = new(analysis.ArchiveEntries);
        List<string> deferredDerivativeMedia = [];
        NativeArchiveBudget recoveryBudget = ValidateNativeArchiveBudget(analysis.ArchiveEntries);
        try {
            foreach (string scanRoot in scanRoots) {
                foreach (string media in EnumerateCompletedMedia(scanRoot)) {
                    if (PathEquals(media, archive)) continue;
                    if (IsPlaylistThumbnailSidecar(media) || IsIndexedThumbnailSidecar(media)) continue;
                    string? entry = TryRecoverFromInfoJson(media, out _, out _, out HashSet<string>? thumbnailExtensions);
                    bool fromMetadata = entry is not null;
                    if (entry is null) {
                        string? filenameEntry = filenameMatcher.Match(media);
                        // A known ledger ID may match the broad extension
                        // wildcard even when this is an owner's working file.
                        // Classify it before accepting that filename match, but
                        // never hide a different or canonically named identity.
                        string? workingOwner = TryGetOwnedPostprocessWorkingIdentity(media);
                        if (workingOwner is not null &&
                            (filenameEntry is null || string.Equals(filenameEntry, workingOwner, StringComparison.Ordinal)) &&
                            !filenameMatcher.HasCanonicalStem(media)) continue;
                        entry = filenameEntry;
                    }
                    if (entry is null && analysis.RecoverMissingEntries) {
                        entry = TryRecoverRetainedFormatComponent(media) ??
                            TryRecoverRetainedPostprocessOriginal(media);
                        if (entry is not null) fromMetadata = true;
                    }

                    // yt-dlp writes thumbnails and info JSON before the media download. If the metadata
                    // says this exact extension can be a thumbnail, the file cannot invent a new history
                    // identity by itself. A real, same-stem media sibling or an already-known ledger
                    // identity resolves the ambiguity without modifying either file.
                    string mediaExtension = Path.GetExtension(media).ToLowerInvariant();
                    bool couldBeThumbnail = thumbnailExtensions?.Contains(mediaExtension) == true;
                    if (couldBeThumbnail) {
                        if (HasSameStemUnambiguousMediaSibling(media, thumbnailExtensions!)) continue;
                        bool alreadyKnown = entry is not null && analysis.ArchiveEntries.Contains(entry);
                        if (!alreadyKnown) {
                            if (!analysis.RecoverMissingEntries && analysis.ArchiveValid) continue;
                            report.CompletedMedia++;
                            report.UnresolvedMedia++;
                            continue;
                        }
                    }

                    // A current valid native archive is the success marker. An unarchived final-looking
                    // file may be residue from a failed provider run and must remain eligible for retry.
                    // Recovery states deliberately trust authoritative physical-library identities instead.
                    if (!analysis.RecoverMissingEntries && analysis.ArchiveValid &&
                        (entry is null || !analysis.ArchiveEntries.Contains(entry))) {
                        continue;
                    }

                    if (entry is null && analysis.RecoverMissingEntries && IsSameScanDerivativeCandidate(media)) {
                        deferredDerivativeMedia.Add(media);
                        continue;
                    }

                    report.CompletedMedia++;
                    if (entry is null) {
                        report.UnresolvedMedia++;
                        continue;
                    }

                    if (fromMetadata) report.MetadataRecovered++;
                    else report.FilenameRecovered++;

                    report.IdentifiedMedia++;
                    if (analysis.RecoveredEntries.Add(entry) && !analysis.ArchiveEntries.Contains(entry))
                        recoveryBudget.Consume(entry);
                }
            }

            if (deferredDerivativeMedia.Count > 0) {
                FileNameIdentityMatcher recoveredMatcher = new(analysis.ArchiveEntries.Concat(analysis.RecoveredEntries));
                foreach (string media in deferredDerivativeMedia) {
                    report.CompletedMedia++;
                    string? entry = recoveredMatcher.Match(media);
                    if (entry is null) {
                        report.UnresolvedMedia++;
                        continue;
                    }

                    report.FilenameRecovered++;
                    report.IdentifiedMedia++;
                    if (analysis.RecoveredEntries.Add(entry) && !analysis.ArchiveEntries.Contains(entry))
                        recoveryBudget.Consume(entry);
                }
            }
        }
        catch (Exception ex) {
            report.State = DownloadHistoryState.Unavailable;
            report.CanReconcile = false;
            report.Message = "Media library cannot be scanned safely: " + ex.Message;
            return analysis;
        }
        report.MigrationCount = 0;
        report.ArchiveEntries = analysis.ArchiveEntries.Count;

        if (report.UnresolvedMedia > 0) {
            report.State = report.IdentifiedMedia > 0 ? DownloadHistoryState.Partial : DownloadHistoryState.Unsafe;
            report.CanReconcile = false;
            report.Message = $"Download History cannot safely enable protection: {report.UnresolvedMedia:N0} completed media file(s) have no authoritative recoverable source identity. No archive or media changes were written.";
            return analysis;
        }

        if (analysis.RecoverMissingEntries) {
            foreach (string entry in analysis.RecoveredEntries) {
                if (!analysis.ArchiveEntries.Contains(entry)) analysis.ArchiveNeedsRewrite = true;
            }
        }

        if (!analysis.ArchiveExists && !analysis.UsedBackup && report.CompletedMedia == 0 && IsPreviouslyInitializedNamespace(libraryRoot, archive)) {
            report.State = DownloadHistoryState.Missing;
            report.CanReconcile = false;
            report.Message = "The previously initialized Download History archive and its backup are missing, and the library contains no completed media from which history can be reconstructed. Reset History explicitly to start over.";
            return analysis;
        }
        if (analysis.ArchiveWasInvalid && !analysis.UsedBackup && report.CompletedMedia == 0) {
            report.State = DownloadHistoryState.Invalid;
            report.CanReconcile = false;
            report.Message = "The Download History archive is invalid, no valid backup exists, and the library contains no completed media from which history can be reconstructed.";
            return analysis;
        }

        report.CanReconcile = true;
        if (analysis.ArchiveWasInvalid) {
            report.State = DownloadHistoryState.Invalid;
            report.Message = analysis.UsedBackup
                ? "The primary archive is invalid but a valid backup can be restored and cross-checked against the library."
                : "The primary archive is invalid but the existing library can safely reconstruct it.";
        }
        else if (!analysis.ArchiveExists) {
            report.State = DownloadHistoryState.Missing;
            report.Message = analysis.UsedBackup
                ? "The primary archive is missing but a valid backup can be restored and cross-checked against the library."
                : report.CompletedMedia == 0
                    ? "This is a new empty library. Download History can initialize a new archive."
                    : "The archive is missing, but all completed media identities are recoverable and the archive can be rebuilt safely.";
        }
        else if (analysis.ArchiveNeedsRewrite) {
            report.State = DownloadHistoryState.Missing;
            report.Message = "The archive is incomplete relative to the existing library and can be reconciled safely before downloading.";
        }
        else {
            report.State = DownloadHistoryState.Healthy;
            report.Message = $"Download History is healthy. {report.ArchiveEntries:N0} archive entr{(report.ArchiveEntries == 1 ? "y" : "ies")} validated against {report.CompletedMedia:N0} trusted completed media file(s).";
        }
        return analysis;
    }

    private static string GetArchiveMutexName(string archivePath) {
        string normalized = Path.GetFullPath(archivePath).ToUpperInvariant();
        using SHA256 sha = SHA256.Create();
        byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
        return @"Local\youtube-dl-gui-download-history-" + string.Concat(digest.Take(12).Select(value => value.ToString("x2")));
    }

    private static string GetLibraryRoot() => ResolveActiveDownloadRoot(Downloads.downloadPath);

    private static string ResolveLibraryRoot(string path) =>
        Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));

    private static bool IsCompletedMediaExtension(string ext) =>
        ext is ".mp4" or ".mkv" or ".webm" or ".mov" or ".avi" or ".flv" or ".m4v" or ".3gp" or ".3g2" or
                    ".f4v" or ".mk3d" or ".divx" or ".ogv" or ".nut" or ".swf" or ".gif" or
                    ".ts" or ".m2ts" or ".mts" or ".vob" or ".wmv" or ".asf" or ".mpg" or ".mpeg" or ".mpe" or ".mpv" or ".m2v" or
                    ".3ga" or ".asx" or ".isma" or ".ismv" or ".m2t" or ".m4s" or ".mng" or ".mp2v" or ".mp4v" or ".mpeg1" or ".mpeg2" or ".mpeg4" or
                    ".mxf" or ".ogm" or ".qt" or ".rm" or ".vid" or ".vp9" or ".mhtml" or ".unknown_video" or
                    ".mp3" or ".mp2" or ".m4a" or ".m4b" or ".m4r" or ".aac" or ".opus" or ".ogg" or ".oga" or ".ogx" or ".spx" or ".vorbis" or ".weba" or
                    ".wav" or ".flac" or ".wma" or ".mka" or ".ape" or ".alac" or ".aiff" or ".aif" or ".aifc" or ".tta" or
                    ".f4a" or ".f4b" or ".ac3" or ".eac3" or ".dts" or ".adts" or ".au" or ".it" or ".mid" or ".mod" or ".mp1" or
                    ".mp4a" or ".mpa" or ".mpga" or ".ra" or ".shn" or ".xm";

    private static bool HasSameStemUnambiguousMediaSibling(string candidatePath, HashSet<string> thumbnailExtensions) {
        string directory = Path.GetDirectoryName(candidatePath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(candidatePath);
        foreach (string sibling in Directory.EnumerateFiles(directory, stem + ".*", SearchOption.TopDirectoryOnly)) {
            if (string.Equals(sibling, candidatePath, StringComparison.OrdinalIgnoreCase)) continue;
            string siblingExtension = Path.GetExtension(sibling).ToLowerInvariant();
            if (IsCompletedMediaExtension(siblingExtension) && !thumbnailExtensions.Contains(siblingExtension)) return true;
        }
        return false;
    }

    private static string GetThumbnailFileExtension(Dictionary<string, object> thumbnail) {
        string? extension = thumbnail.TryGetValue("ext", out object? extValue) ? extValue as string : null;
        if (extension.IsNullEmptyWhitespace() && thumbnail.TryGetValue("url", out object? urlValue) && urlValue is string url) {
            int delimiter = url.IndexOfAny(new[] { '?', '#' });
            string path = delimiter >= 0 ? url.Substring(0, delimiter) : url;
            extension = Path.GetExtension(path);
        }
        if (extension.IsNullEmptyWhitespace()) extension = ".jpg";
        string normalized = extension!.Trim();
        if (!normalized.StartsWith(".", StringComparison.Ordinal)) normalized = "." + normalized;
        return normalized.ToLowerInvariant();
    }

    private static HashSet<string> GetMetadataThumbnailExtensions(Dictionary<string, object> root) {
        HashSet<string> extensions = new(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetValue("thumbnails", out object? value) || value is not object[] thumbnails) return extensions;
        foreach (object thumbnailValue in thumbnails) {
            if (thumbnailValue is Dictionary<string, object> thumbnail) extensions.Add(GetThumbnailFileExtension(thumbnail));
        }
        return extensions;
    }

    private static bool IsPlaylistContainerMetadata(Dictionary<string, object> root) {
        if (!root.TryGetValue("_type", out object? value) || value is not string type) return false;
        return string.Equals(type, "playlist", StringComparison.Ordinal) ||
            string.Equals(type, "multi_video", StringComparison.Ordinal);
    }

    private static bool IsPlaylistThumbnailSidecar(string candidatePath) {
        string directory = Path.GetDirectoryName(candidatePath) ?? string.Empty;
        string infoPath = Path.Combine(directory, Path.GetFileNameWithoutExtension(candidatePath) + ".info.json");
        if (!File.Exists(infoPath)) return false;

        try {
            if (ReadBoundedInfoJson(infoPath) is not Dictionary<string, object> root ||
                !IsPlaylistContainerMetadata(root)) return false;

            string extension = Path.GetExtension(candidatePath).ToLowerInvariant();
            return GetMetadataThumbnailExtensions(root).Contains(extension);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool IsIndexedThumbnailSidecar(string candidatePath) {
        string directory = Path.GetDirectoryName(candidatePath) ?? string.Empty;
        string candidateStem = Path.GetFileNameWithoutExtension(candidatePath);
        string candidateExtension = Path.GetExtension(candidatePath).ToLowerInvariant();
        if (File.Exists(Path.Combine(directory, candidateStem + ".info.json"))) return false;

        for (int separator = candidateStem.LastIndexOf('.'); separator > 0; separator = candidateStem.LastIndexOf('.', separator - 1)) {
            string ownerStem = candidateStem.Substring(0, separator);
            string thumbnailId = candidateStem.Substring(separator + 1);
            string ownerInfoPath = Path.Combine(directory, ownerStem + ".info.json");
            if (!File.Exists(ownerInfoPath)) continue;

            try {
                if (ReadBoundedInfoJson(ownerInfoPath) is not Dictionary<string, object> root) continue;

                string? recoveredId = root.TryGetValue("id", out object? idValue) ? idValue as string : null;
                string? extractor = null;
                foreach (string key in new[] { "extractor_key", "ie_key" }) {
                    if (root.TryGetValue(key, out object? extractorValue) && extractorValue is string text && !text.IsNullEmptyWhitespace()) {
                        extractor = text;
                        break;
                    }
                }
                if (recoveredId.IsNullEmptyWhitespace() || extractor.IsNullEmptyWhitespace() ||
                    !TryCreateArchiveEntry(extractor!, recoveredId!, out _)) continue;
                if (!root.TryGetValue("thumbnails", out object? thumbnailValue) ||
                    thumbnailValue is not object[] thumbnails || thumbnails.Length <= 1) continue;

                foreach (object value in thumbnails) {
                    if (value is not Dictionary<string, object> thumbnail ||
                        !thumbnail.TryGetValue("id", out object? thumbnailIdValue)) continue;
                    string actualId = Convert.ToString(thumbnailIdValue, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
                    if (!string.Equals(actualId, thumbnailId, StringComparison.Ordinal)) continue;
                    if (string.Equals(GetThumbnailFileExtension(thumbnail), candidateExtension, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        return false;
    }

    private static bool IsSameScanDerivativeCandidate(string mediaPath) {
        string stem = Path.GetFileNameWithoutExtension(mediaPath);
        int close = stem.LastIndexOf(']');
        if (close != stem.Length - 1) return false;
        int open = stem.LastIndexOf('[', close);
        return open >= 0 && open < close - 1;
    }

    private static bool MetadataSelectsFormatId(string infoPath, string formatId) {
        try {
            if (ReadBoundedInfoJson(infoPath) is not Dictionary<string, object> root) return false;

            if (root.TryGetValue("requested_formats", out object? requestedValue)) {
                if (requestedValue is not object[] requestedFormats) return false;
                foreach (object value in requestedFormats) {
                    if (value is Dictionary<string, object> format &&
                        format.TryGetValue("format_id", out object? idValue) &&
                        string.Equals(Convert.ToString(idValue, System.Globalization.CultureInfo.InvariantCulture), formatId, StringComparison.Ordinal)) {
                        return true;
                    }
                }
                return false;
            }

            if (!root.TryGetValue("format_id", out object? combinedValue) || combinedValue is not string combined ||
                !root.TryGetValue("formats", out object? formatsValue) || formatsValue is not object[] formats) {
                return false;
            }

            HashSet<string> knownFormatIds = new(StringComparer.Ordinal);
            foreach (object value in formats) {
                if (value is not Dictionary<string, object> format ||
                    !format.TryGetValue("format_id", out object? idValue)) continue;
                string? knownId = Convert.ToString(idValue, System.Globalization.CultureInfo.InvariantCulture);
                if (!knownId.IsNullEmptyWhitespace()) knownFormatIds.Add(knownId!);
            }
            if (!knownFormatIds.Contains(formatId) || combined.Length == 0) return false;

            bool[] withoutTarget = new bool[combined.Length + 1];
            bool[] withTarget = new bool[combined.Length + 1];
            withoutTarget[0] = true;

            for (int position = 0; position < combined.Length; position++) {
                if (!withoutTarget[position] && !withTarget[position]) continue;

                foreach (string candidate in knownFormatIds) {
                    if (candidate.Length == 0 || position + candidate.Length > combined.Length ||
                        string.CompareOrdinal(combined, position, candidate, 0, candidate.Length) != 0) {
                        continue;
                    }

                    int end = position + candidate.Length;
                    int next;
                    if (end == combined.Length) next = end;
                    else {
                        if (combined[end] != '+') continue;
                        next = end + 1;
                    }

                    bool isTarget = string.Equals(candidate, formatId, StringComparison.Ordinal);
                    if (withoutTarget[position]) {
                        if (isTarget) withTarget[next] = true;
                        else withoutTarget[next] = true;
                    }
                    if (withTarget[position]) withTarget[next] = true;
                }
            }

            return withTarget[combined.Length] && !withoutTarget[combined.Length];
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    // Unlike the broad historical filename matcher, match the stem
    // against the schema without the terminal extension placeholder. A
    // wildcard %(ext)s must not consume ".temp.mp4" as one extension.
    private static bool IsCanonicalRecoveryStem(string mediaPath, string sourceId) {
        string stem = Path.GetFileNameWithoutExtension(mediaPath);
        foreach (string schema in RecoveryFileNameSchemas()) {
            string template = GetSchemaFileTemplate(schema);
            const string extension = ".%(ext)s";
            if (!template.EndsWith(extension, StringComparison.Ordinal) ||
                !HasRequiredIdTemplate(schema)) continue;
            string stemTemplate = template.Substring(0, template.Length - extension.Length);
            foreach (string id in SourceIdFileNameCandidates(sourceId)) {
                if (Regex.IsMatch(stem, BuildSchemaRegex(stemTemplate, Regex.Escape(id)),
                    RegexOptions.CultureInvariant)) return true;
            }
        }
        return false;
    }

    private static string? TryGetOwnedPostprocessWorkingIdentity(string mediaPath) {
        string directory = Path.GetDirectoryName(mediaPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(mediaPath);
        string extension = Path.GetExtension(mediaPath);
        // An adjacent sidecar belongs to the candidate, even when malformed.
        // Never hide it based on the existence of another family's sidecar.
        if (File.Exists(Path.Combine(directory, stem + ".info.json"))) return null;
        foreach (string marker in new[] { ".keyframes.temp", ".temp" }) {
            if (!stem.EndsWith(marker, StringComparison.Ordinal) || stem.Length <= marker.Length) continue;
            string ownerStem = stem.Substring(0, stem.Length - marker.Length);
            string ownerMedia = Path.Combine(directory, ownerStem + extension);
            string? entry = TryRecoverFromInfoJson(ownerMedia, out string? sourceId, out string? infoPath, out _);
            if (entry is null || sourceId.IsNullEmptyWhitespace() || infoPath.IsNullEmptyWhitespace()) continue;
            if ((File.GetAttributes(infoPath!) & FileAttributes.ReparsePoint) != 0) return null;
            // The owner metadata proves membership only, not success. A
            // missing canonical owner is allowed, but the transient never
            // invents completion. If this name is itself canonical under
            // any protected schema, leave it to normal fail-closed recovery.
            if (IsCanonicalRecoveryStem(ownerMedia, sourceId!) &&
                !IsCanonicalRecoveryStem(mediaPath, sourceId!)) return entry;
        }
        return null;
    }

    private static string? TryRecoverRetainedPostprocessOriginal(string mediaPath) {
        string directory = Path.GetDirectoryName(mediaPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(mediaPath);
        string extension = Path.GetExtension(mediaPath);

        foreach (string marker in new[] { ".uncut", ".orig" }) {
            if (!stem.EndsWith(marker, StringComparison.Ordinal) || stem.Length <= marker.Length) continue;
            string ownerStem = stem.Substring(0, stem.Length - marker.Length);
            string ownerMedia = Path.Combine(directory, ownerStem + extension);
            if (!File.Exists(ownerMedia)) return null;

            string? entry = TryRecoverFromInfoJson(ownerMedia, out string? sourceId, out _, out HashSet<string>? thumbnailExtensions);
            if (entry is null || sourceId.IsNullEmptyWhitespace()) return null;
            if (thumbnailExtensions?.Contains(extension.ToLowerInvariant()) == true &&
                !HasSameStemUnambiguousMediaSibling(ownerMedia, thumbnailExtensions)) {
                return null;
            }
            return FileNameMatchesSourceId(mediaPath, sourceId!) ? entry : null;
        }

        return null;
    }

    private static string? TryRecoverRetainedFormatComponent(string mediaPath) {
        string directory = Path.GetDirectoryName(mediaPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(mediaPath);
        string extension = Path.GetExtension(mediaPath);
        string? match = null;

        for (int marker = stem.LastIndexOf(".f", StringComparison.Ordinal);
             marker > 0;
             marker = stem.LastIndexOf(".f", marker - 1, StringComparison.Ordinal)) {
            string ownerStem = stem.Substring(0, marker);
            string formatId = stem.Substring(marker + 2);
            if (formatId.Length == 0) continue;

            string syntheticOwnerMedia = Path.Combine(directory, ownerStem + extension);
            string? entry = TryRecoverFromInfoJson(syntheticOwnerMedia, out string? sourceId, out string? infoPath, out _);
            if (entry is null || sourceId.IsNullEmptyWhitespace() || infoPath.IsNullEmptyWhitespace()) continue;
            if (!FileNameMatchesSourceId(mediaPath, sourceId!) || !MetadataSelectsFormatId(infoPath!, formatId)) continue;

            if (match is not null && !string.Equals(match, entry, StringComparison.Ordinal)) return null;
            match = entry;
        }

        return match;
    }

    private static IEnumerable<string> EnumerateCompletedMedia(string root) {
        if (!Directory.Exists(root)) yield break;
        Stack<string> pending = new();
        pending.Push(root);
        while (pending.Count > 0) {
            string directory = pending.Pop();
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)) {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) {
                    throw new IOException("Download History will not traverse reparse-point media files inside the protected library: " + file);
                }
                string name = Path.GetFileName(file);
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".info.json", StringComparison.OrdinalIgnoreCase) ||
                    ext is ".json" or ".jpg" or ".jpeg" or ".png" or ".webp" or ".srt" or ".vtt" or ".ass" or ".lrc" or ".description" or ".txt") {
                    continue;
                }
                if (IsCompletedMediaExtension(ext)) yield return file;
            }
            foreach (string child in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly)) {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) {
                    throw new IOException("Download History will not traverse reparse-point directories inside the protected library: " + child);
                }
                pending.Push(child);
            }
        }
    }

    // yt-dlp emits UTF-8 info JSON. Bound input bytes, nesting and
    // structural complexity before materializing any object graph.
    // Do not increase MaxJsonLength to accommodate untrusted input.
    internal const int MaxInfoJsonBytes = 8 * 1024 * 1024;
    internal const int MaxInfoJsonStructuralTokens = 200000;
    private const int MaxInfoJsonDepth = 256;

    private static Dictionary<string, object>? ReadBoundedInfoJson(string path) {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            return null;
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long size = stream.Length;
        if (size <= 0 || size > MaxInfoJsonBytes) return null;
        byte[] bytes = new byte[(int)size];
        int offset = 0;
        while (offset < bytes.Length) {
            int read = stream.Read(bytes, offset, bytes.Length - offset);
            if (read == 0) return null;
            offset += read;
        }
        // Also refuse a changing length on a filesystem that does not
        // implement Windows sharing semantics exactly.
        if (stream.ReadByte() != -1) return null;
        int bom = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
        string json = new UTF8Encoding(false, true).GetString(bytes, bom, bytes.Length - bom);
        bool inString = false, escaped = false;
        int depth = 0, tokens = 0;
        foreach (char ch in json) {
            if (inString) {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') { inString = true; continue; }
            if (ch is '{' or '[') {
                if (++depth > MaxInfoJsonDepth || ++tokens > MaxInfoJsonStructuralTokens) return null;
            }
            else if (ch is '}' or ']') {
                if (--depth < 0) return null;
            }
            else if (ch is ',' or ':') {
                if (++tokens > MaxInfoJsonStructuralTokens) return null;
            }
        }
        if (depth != 0 || inString || escaped) return null;
        JavaScriptSerializer serializer = new() {
            MaxJsonLength = MaxInfoJsonBytes,
            RecursionLimit = MaxInfoJsonDepth
        };
        return serializer.DeserializeObject(json) as Dictionary<string, object>;
    }

    private static string? TryRecoverFromInfoJson(string mediaPath, out string? sourceId, out string? infoPath, out HashSet<string>? thumbnailExtensions) {
        sourceId = null;
        infoPath = null;
        thumbnailExtensions = null;
        string directory = Path.GetDirectoryName(mediaPath) ?? string.Empty;
        string stem = Path.Combine(directory, Path.GetFileNameWithoutExtension(mediaPath));
        string candidate = stem + ".info.json";
        if (!File.Exists(candidate)) return null;
        try {
            if (ReadBoundedInfoJson(candidate) is not Dictionary<string, object> root) return null;
            thumbnailExtensions = GetMetadataThumbnailExtensions(root);
            if (IsPlaylistContainerMetadata(root)) return null;
            string? recoveredId = root.TryGetValue("id", out object? idValue) ? idValue as string : null;
            string? extractor = null;
            // Native yt-dlp archive IDs are keyed from extractor_key/ie_key. The display-style
            // "extractor" field can differ (for example youtube:clip vs YoutubeClip) and is not safe here.
            foreach (string key in new[] { "extractor_key", "ie_key" }) {
                if (root.TryGetValue(key, out object? value) && value is string text && !text.IsNullEmptyWhitespace()) {
                    extractor = text;
                    break;
                }
            }
            if (recoveredId.IsNullEmptyWhitespace() || extractor.IsNullEmptyWhitespace()) return null;
            string normalizedId = recoveredId!.Trim();
            if (!TryCreateArchiveEntry(extractor!, normalizedId, out string archiveEntry)) return null;
            sourceId = normalizedId;
            infoPath = candidate;
            return archiveEntry;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static IEnumerable<string> SourceIdFileNameCandidates(string sourceId) {
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string candidate in new[] {
            sourceId,
            SanitizeSourceIdForFileName(sourceId),
            SanitizeSourceIdRestrictedCurrent(sourceId),
            SanitizeSourceIdCompat(sourceId, false),
            SanitizeSourceIdCompat(sourceId, true)
        }) {
            if (!candidate.IsNullEmptyWhitespace() && seen.Add(candidate)) yield return candidate;
        }
    }

    private static string NormalizeSourceIdTimestamps(string sourceId) =>
        Regex.Replace(sourceId, @"[0-9]+(?::[0-9]+)+", match => match.Value.Replace(':', '_'), RegexOptions.CultureInvariant);

    private static string? RestrictedAccentReplacement(char value) => value switch {
        'Â' or 'Ã' or 'Ä' or 'À' or 'Á' or 'Å' => "A",
        'Æ' => "AE",
        'Ç' => "C",
        'È' or 'É' or 'Ê' or 'Ë' => "E",
        'Ì' or 'Í' or 'Î' or 'Ï' => "I",
        'Ð' => "D",
        'Ñ' => "N",
        'Ò' or 'Ó' or 'Ô' or 'Õ' or 'Ö' or 'Ő' or 'Ø' => "O",
        'Œ' => "OE",
        'Ù' or 'Ú' or 'Û' or 'Ü' or 'Ű' => "U",
        'Ý' => "Y",
        'Þ' => "TH",
        'ß' => "ss",
        'à' or 'á' or 'â' or 'ã' or 'ä' or 'å' => "a",
        'æ' => "ae",
        'ç' => "c",
        'è' or 'é' or 'ê' or 'ë' => "e",
        'ì' or 'í' or 'î' or 'ï' => "i",
        'ð' => "o",
        'ñ' => "n",
        'ò' or 'ó' or 'ô' or 'õ' or 'ö' or 'ő' or 'ø' => "o",
        'œ' => "oe",
        'ù' or 'ú' or 'û' or 'ü' or 'ű' => "u",
        'ý' => "y",
        'þ' => "th",
        'ÿ' => "y",
        _ => null
    };

    private static bool IsRestrictedDiscardCategory(char value) => char.GetUnicodeCategory(value) is
        System.Globalization.UnicodeCategory.Control or
        System.Globalization.UnicodeCategory.Format or
        System.Globalization.UnicodeCategory.Surrogate or
        System.Globalization.UnicodeCategory.PrivateUse or
        System.Globalization.UnicodeCategory.OtherNotAssigned or
        System.Globalization.UnicodeCategory.NonSpacingMark or
        System.Globalization.UnicodeCategory.SpacingCombiningMark or
        System.Globalization.UnicodeCategory.EnclosingMark;

    private static string SanitizeSourceIdForFileName(string sourceId) {
        StringBuilder result = new();
        foreach (char value in NormalizeSourceIdTimestamps(sourceId)) {
            if (value < 32 || value == 127) continue;
            result.Append(value switch {
                '/' => '\u29F8',
                '\\' => '\u29F9',
                '"' => '\uFF02',
                '*' => '\uFF0A',
                ':' => '\uFF1A',
                '<' => '\uFF1C',
                '>' => '\uFF1E',
                '?' => '\uFF1F',
                '|' => '\uFF5C',
                _ => value
            });
        }
        return result.Length == 0 ? "_" : result.ToString();
    }

    private static string SanitizeSourceIdRestrictedCurrent(string sourceId) {
        StringBuilder result = new();
        foreach (char value in NormalizeSourceIdTimestamps(sourceId.Normalize(NormalizationForm.FormKC))) {
            if (RestrictedAccentReplacement(value) is string accent) {
                result.Append(accent);
                continue;
            }
            if (value < 32 || value == 127 || value == '?' || value == '"') continue;
            if (value == ':') {
                result.Append('\0').Append('_').Append('\0').Append('-');
                continue;
            }
            if (value is '/' or '\\' or '|' or '*' or '<' or '>') {
                result.Append('\0').Append('_');
                continue;
            }
            if (char.IsWhiteSpace(value) || value > 127 || "!&'()[]{}$;`^,#".IndexOf(value) >= 0) {
                if (!IsRestrictedDiscardCategory(value)) result.Append('\0').Append('_');
                continue;
            }
            result.Append(value);
        }

        string sanitized = result.ToString();
        sanitized = Regex.Replace(sanitized, @"(\x00.)(?:(?=\1)..)+", "$1", RegexOptions.CultureInvariant);
        sanitized = Regex.Replace(sanitized,
            @"^\x00.(?:\x00.|[ _-])*|(?:\x00.|[ _-])*\x00.$",
            string.Empty, RegexOptions.CultureInvariant);
        sanitized = sanitized.Replace("\0", string.Empty);
        return sanitized.Length == 0 ? "_" : sanitized;
    }

    private static string SanitizeSourceIdCompat(string sourceId, bool restricted) {
        StringBuilder result = new();
        foreach (char value in NormalizeSourceIdTimestamps(sourceId)) {
            if (restricted && RestrictedAccentReplacement(value) is string accent) {
                result.Append(accent);
                continue;
            }
            if (value < 32 || value == 127 || value == '?') continue;
            if (value == '"') {
                if (!restricted) result.Append('\'');
                continue;
            }
            if (value == ':') {
                result.Append(restricted ? "_-" : " -");
                continue;
            }
            if (value is '/' or '\\' or '|' or '*' or '<' or '>') {
                result.Append('_');
                continue;
            }
            if (restricted && (char.IsWhiteSpace(value) || value > 127 || "!&'()[]{}$;`^,#".IndexOf(value) >= 0)) {
                result.Append('_');
                continue;
            }
            result.Append(value);
        }
        return result.Length == 0 ? "_" : result.ToString();
    }

    private static bool FileNameMatchesSourceId(string mediaPath, string sourceId) {
        if (SchemaFileNameContainsSourceId(mediaPath, sourceId)) return true;
        string name = Path.GetFileNameWithoutExtension(mediaPath);
        if (Regex.IsMatch(name, Regex.Escape("-" + sourceId) + "(?:_[A-Za-z0-9_-]+)?$", RegexOptions.CultureInvariant)) return true;
        return Regex.IsMatch(name, "\\[" + Regex.Escape(sourceId) + "\\]$", RegexOptions.CultureInvariant);
    }

    private const string KnownSchemaEncodingPrefix = "v2:";

    private static string[] DecodeKnownFileNameSchemas(string value) {
        if (value.IsNullEmptyWhitespace()) return Array.Empty<string>();
        if (!value.StartsWith(KnownSchemaEncodingPrefix, StringComparison.Ordinal)) {
            return value.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(candidate => candidate.Trim()).Where(candidate => candidate.Length > 0).ToArray();
        }

        List<string> decoded = [];
        foreach (string encoded in value.Substring(KnownSchemaEncodingPrefix.Length).Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries)) {
            try {
                string candidate = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)).Trim();
                if (candidate.Length > 0) decoded.Add(candidate);
            }
            catch (FormatException) { }
        }
        return decoded.ToArray();
    }

    private static string EncodeKnownFileNameSchemas(IEnumerable<string> schemas) => KnownSchemaEncodingPrefix + string.Join("|",
        schemas.Select(schema => Convert.ToBase64String(Encoding.UTF8.GetBytes(schema))));

    private static bool RememberFileNameSchema(string schema, out string error) {
        error = string.Empty;
        if (!HasRequiredIdTemplate(schema)) return true;
        string normalized = schema.Trim();
        List<string> known = DecodeKnownFileNameSchemas(fKnownFileNameSchemas).ToList();
        if (known.Any(value => string.Equals(value, normalized, StringComparison.Ordinal))) return true;
        try {
            known.Add(normalized);
            string updated = EncodeKnownFileNameSchemas(known);
            IniProvider.Write(updated, ConfigName, "KnownFileNameSchemas");
            fKnownFileNameSchemas = updated;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            error = "Download History could not persist the protected filename format needed for future archive recovery: " + ex.Message;
            return false;
        }
    }

    private static IEnumerable<string> RecoveryFileNameSchemas() {
        HashSet<string> seen = new(StringComparer.Ordinal);
        if (!Downloads.fileNameSchema.IsNullEmptyWhitespace() && seen.Add(Downloads.fileNameSchema)) {
            yield return Downloads.fileNameSchema;
        }
        foreach (string schema in DecodeKnownFileNameSchemas(fKnownFileNameSchemas)) {
            if (seen.Add(schema)) yield return schema;
        }
    }

    private static bool SchemaFileNameContainsSourceId(string mediaPath, string sourceId) {
        foreach (string schema in RecoveryFileNameSchemas()) {
            string template = GetSchemaFileTemplate(schema);
            if (template.IsNullEmptyWhitespace() || template.IndexOf("%(id)s", StringComparison.Ordinal) < 0) continue;
            string pattern = BuildSchemaRegex(template, Regex.Escape(sourceId));
            if (Regex.IsMatch(Path.GetFileName(mediaPath), pattern, RegexOptions.CultureInvariant)) return true;
        }
        return false;
    }

    private static string GetSchemaFileTemplate(string schema) {
        string normalized = schema.Replace('\\', '/');
        int separator = normalized.LastIndexOf('/');
        return separator >= 0 ? normalized.Substring(separator + 1) : normalized;
    }

    private static void AppendSchemaLiteralRegex(StringBuilder pattern, string literal) {
        for (int index = 0; index < literal.Length; index++) {
            if (literal[index] == '%' && index + 1 < literal.Length && literal[index + 1] == '%') {
                pattern.Append('%');
                index++;
            }
            else {
                pattern.Append(Regex.Escape(literal[index].ToString()));
            }
        }
    }

    private static string BuildSchemaRegex(string template, string idPattern) {
        const string idToken = "%(id)s";
        const string conversionTypes = "diouxXeEfFgGcrsBjhlqDSU";
        StringBuilder pattern = new("^");
        int position = 0;
        while (position < template.Length) {
            int tokenStart = template.IndexOf("%(", position, StringComparison.Ordinal);
            if (tokenStart < 0) {
                AppendSchemaLiteralRegex(pattern, template.Substring(position));
                break;
            }

            int percentStart = tokenStart;
            while (percentStart > position && template[percentStart - 1] == '%') percentStart--;
            AppendSchemaLiteralRegex(pattern, template.Substring(position, percentStart - position));

            int close = template.IndexOf(')', tokenStart + 2);
            if (close < 0) {
                AppendSchemaLiteralRegex(pattern, template.Substring(percentStart));
                break;
            }
            int tokenEnd = close + 1;
            while (tokenEnd < template.Length && conversionTypes.IndexOf(template[tokenEnd]) < 0) tokenEnd++;
            if (tokenEnd >= template.Length) {
                AppendSchemaLiteralRegex(pattern, template.Substring(percentStart));
                break;
            }

            int percentCount = tokenStart - percentStart + 1;
            if (percentCount > 1) pattern.Append(Regex.Escape(new string('%', percentCount / 2)));
            string token = template.Substring(tokenStart, tokenEnd + 1 - tokenStart);
            if ((percentCount & 1) == 1) {
                pattern.Append(string.Equals(token, idToken, StringComparison.Ordinal) ? idPattern : ".*?");
            }
            else {
                pattern.Append(Regex.Escape(token.Substring(1)));
            }
            position = tokenEnd + 1;
        }
        pattern.Append('$');
        return pattern.ToString();
    }

    private static string ComputeArchiveDigest(IEnumerable<string> entries) {
        ValidateNativeArchiveBudget(entries);
        using SHA256 sha = SHA256.Create();
        byte[] newline = { 10 };
        bool first = true;
        foreach (string entry in entries.OrderBy(entry => entry, StringComparer.Ordinal)) {
            if (!first) sha.TransformBlock(newline, 0, newline.Length, newline, 0);
            byte[] data = Encoding.UTF8.GetBytes(entry);
            sha.TransformBlock(data, 0, data.Length, data, 0);
            first = false;
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return string.Concat(sha.Hash!.Select(value => value.ToString("x2")));
    }

    private static bool CanWriteArchiveLocation(string archive, out string error) {
        error = string.Empty;
        try {
            AssertArchiveStateNotReparse(archive);
            AssertArchiveStateNotHardLinked(archive);
            if (File.Exists(archive)) {
                using FileStream stream = new(archive, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                return true;
            }
            string parent = Path.GetDirectoryName(archive)!;
            string probe = Path.Combine(parent, ".youtube-dl-gui-history-" + Guid.NewGuid().ToString("N") + ".tmp");
            try {
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            }
            finally { if (File.Exists(probe)) File.Delete(probe); }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryCreateArchiveEntry(string extractor, string sourceId, out string entry) {
        entry = string.Empty;
        if (extractor is null || sourceId is null) return false;
        string normalizedExtractor = extractor.Trim();
        string normalizedId = sourceId.Trim();
        if (normalizedExtractor.Length == 0 || normalizedId.Length == 0) return false;
        if (normalizedExtractor.Any(char.IsWhiteSpace) || normalizedExtractor.Any(char.IsControl) || normalizedId.Any(char.IsControl)) return false;
        entry = normalizedExtractor.ToLowerInvariant() + " " + normalizedId;
        return true;
    }

    private const int MaximumNativeArchiveLineCharacters = 8192;
    internal const int MaximumNativeArchiveEntries = 250_000;
    internal const int MaximumNativeArchiveBytes = 16 * 1024 * 1024;
    private const string ArchiveBudgetError = "Native Download History archive exceeds the aggregate resource limit";

    private sealed class NativeArchiveBudget {
        private static readonly UTF8Encoding Encoding = new(false, true);
        private int count;
        private long bytes;
        internal void Consume(string entry) {
            if (++count > MaximumNativeArchiveEntries ||
                (bytes += Encoding.GetByteCount(entry) + 2L) > MaximumNativeArchiveBytes)
                throw new InvalidDataException(ArchiveBudgetError + " (250,000 records or 16 MiB).");
        }
    }

    private static NativeArchiveBudget ValidateNativeArchiveBudget(IEnumerable<string> entries) {
        NativeArchiveBudget budget = new();
        foreach (string entry in entries) budget.Consume(entry);
        return budget;
    }

    private static bool TryValidateNativeArchiveBudget(IEnumerable<string> entries, out string error) {
        try { ValidateNativeArchiveBudget(entries); error = string.Empty; return true; }
        catch (InvalidDataException ex) { error = ex.Message; return false; }
    }

    private static bool IsArchiveBudgetError(string error) =>
        error.StartsWith(ArchiveBudgetError, StringComparison.Ordinal);

    // Consume at most one bounded line before validation; the reader also
    // limits the complete source and aggregate identities before publishing.
    private static string? ReadBoundedArchiveLine(StreamReader reader) {
        StringBuilder bounded = new(128);
        while (true) {
            int next = reader.Read();
            if (next == -1) {
                if (bounded.Length == 0) return null;
                break;
            }
            if (next == '\n') break;
            // CRLF is a terminator, not an additional identity character.
            // Preserve the old trailing-CR-at-EOF behavior; an embedded CR
            // remains part of the line and is checked by entry validation.
            if (next == '\r') {
                int following = reader.Peek();
                if (following == '\n') {
                    reader.Read();
                    break;
                }
                if (following == -1) break;
            }
            if (bounded.Length >= MaximumNativeArchiveLineCharacters) {
                throw new InvalidDataException("Native Download History archive entry exceeds the per-line size limit.");
            }
            bounded.Append((char)next);
        }
        return bounded.ToString();
    }

    private static bool IsValidArchiveEntry(string entry) {
        if (entry.Length > MaximumNativeArchiveLineCharacters) return false;
        int separator = entry.IndexOf(' ');
        if (separator <= 0 || separator == entry.Length - 1) return false;
        return TryCreateArchiveEntry(entry.Substring(0, separator), entry.Substring(separator + 1), out string normalized)
            && string.Equals(entry, normalized, StringComparison.Ordinal);
    }

    private static bool TryReadArchive(string path, HashSet<string> entries, out string error) {
        error = string.Empty;
        try {
            AssertStateFileNotReparse(path);
            AssertNoStateHardLinks(path);
        }
        catch (InvalidOperationException ex) {
            error = ex.Message;
            return false;
        }
        if (!File.Exists(path)) return false;
        HashSet<string> parsed = new(StringComparer.Ordinal);
        try {
            using FileStream input = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > MaximumNativeArchiveBytes)
                throw new InvalidDataException(ArchiveBudgetError + " (16 MiB input).");
            using StreamReader reader = new(input, new UTF8Encoding(false, true), false);
            bool firstLine = true;
            int lineNumber = 0;
            string? line;
            while ((line = ReadBoundedArchiveLine(reader)) is not null) {
                if (++lineNumber > MaximumNativeArchiveEntries)
                    throw new InvalidDataException(ArchiveBudgetError + " (250,000 physical records).");
                if (firstLine && line.Length > 0 && line[0] == '\uFEFF') {
                    error = "Download History archives must be plain UTF-8 without a byte-order mark.";
                    return false;
                }
                firstLine = false;
                string entry = line.Trim();
                if (entry.Length == 0) continue;
                if (!IsValidArchiveEntry(entry)) {
                    error = "Invalid native archive entry at line " + lineNumber + " (the entry content is not included in diagnostics).";
                    return false;
                }
                parsed.Add(entry);
            }
            ValidateNativeArchiveBudget(entries.Concat(parsed.Where(entry => !entries.Contains(entry))));
            entries.UnionWith(parsed);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException or InvalidDataException) {
            error = ex.Message;
            return false;
        }
    }

    private static FileStream CreateUniqueSiblingTempFile(string destination, out string temp) {
        temp = string.Empty;
        for (int attempt = 0; attempt < 16; attempt++) {
            string candidate = destination + ".youtube-dl-gui-" + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                FileStream stream = new(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                temp = candidate;
                return stream;
            }
            catch (IOException) when (File.Exists(candidate)) { }
        }
        throw new IOException("Could not allocate a unique temporary file beside the Download History archive.");
    }

    private static bool CanReplaceBackupSafely(string archive, out string error) {
        string backup = archive + ".bak";
        error = string.Empty;
        try {
            AssertStateFileNotReparse(backup);
            AssertNoStateHardLinks(backup);
        }
        catch (InvalidOperationException ex) { error = ex.Message; return false; }
        if (Directory.Exists(backup)) {
            error = "The backup path is an existing directory: " + backup;
            return false;
        }
        if (!File.Exists(backup)) return true;

        HashSet<string> entries = new(StringComparer.Ordinal);
        if (TryReadArchive(backup, entries, out string backupError)) return true;
        error = backupError.IsNullEmptyWhitespace()
            ? "The existing backup file is not a valid native archive: " + backup
            : "The existing backup file is not a valid native archive: " + backupError;
        return false;
    }

    private static void WriteArchiveAtomically(string path, HashSet<string> entries) {
        AssertArchiveStateNotReparse(path);
        AssertArchiveStateNotHardLinked(path);
        foreach (string entry in entries) {
            if (!IsValidArchiveEntry(entry)) throw new InvalidDataException("Refusing to write an invalid Download History archive entry.");
        }
        ValidateNativeArchiveBudget(entries);
        string temp = string.Empty;
        try {
            using (FileStream stream = CreateUniqueSiblingTempFile(path, out temp)) {
                using (StreamWriter writer = new(stream, new UTF8Encoding(false, true), 4096, true))
                    foreach (string entry in entries.OrderBy(x => x, StringComparer.Ordinal)) writer.WriteLine(entry);
                stream.Flush(true);
            }
            AssertArchiveStateNotReparse(path);
            AssertArchiveStateNotHardLinked(path);
            if (File.Exists(path)) File.Replace(temp, path, null, true);
            else File.Move(temp, path);
        }
        finally {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void CopyArchiveToBackupAtomically(string archive) {
        AssertArchiveStateNotReparse(archive);
        AssertArchiveStateNotHardLinked(archive);
        if (!File.Exists(archive)) return;
        if (!CanReplaceBackupSafely(archive, out string backupSafetyError)) {
            throw new InvalidDataException(backupSafetyError);
        }

        string backup = archive + ".bak";
        string temp = string.Empty;
        try {
            using (FileStream input = new(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (FileStream output = CreateUniqueSiblingTempFile(backup, out temp)) {
                if (input.Length > MaximumNativeArchiveBytes)
                    throw new InvalidDataException(ArchiveBudgetError + " (16 MiB backup input).");
                byte[] buffer = new byte[8192];
                long remaining = MaximumNativeArchiveBytes;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) != 0) {
                    if (read > remaining) throw new InvalidDataException(ArchiveBudgetError + " (16 MiB backup input).");
                    output.Write(buffer, 0, read);
                    remaining -= read;
                }
                output.Flush(true);
            }
            AssertArchiveStateNotReparse(archive);
            AssertArchiveStateNotHardLinked(archive);
            if (File.Exists(backup)) File.Replace(temp, backup, null, true);
            else File.Move(temp, backup);
        }
        finally {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static bool ContainsOptionWithoutExplicitValue(string? arguments, string option) {
        if (arguments.IsNullEmptyWhitespace()) return false;
        string[] tokens = TokenizeArguments(arguments!).ToArray();
        for (int index = 0; index < tokens.Length; index++) {
            string token = tokens[index];
            int equals = token.IndexOf('=');
            string name = equals >= 0 ? token.Substring(0, equals) : token;
            if (!name.Equals(option, StringComparison.OrdinalIgnoreCase)) continue;
            if (equals >= 0) continue;
            if (index + 1 >= tokens.Length) return true;
            index++;
        }
        return false;
    }

    private static IEnumerable<string> GetOptionValues(string? arguments, string option) {
        if (arguments.IsNullEmptyWhitespace()) yield break;
        string[] tokens = TokenizeArguments(arguments!).ToArray();
        for (int index = 0; index < tokens.Length; index++) {
            string token = tokens[index];
            int equals = token.IndexOf('=');
            string name = equals >= 0 ? token.Substring(0, equals) : token;
            bool matches = name.Equals(option, StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith("--", StringComparison.Ordinal) && option.StartsWith(name, StringComparison.OrdinalIgnoreCase));
            if (!matches) continue;
            if (equals >= 0) {
                yield return token.Substring(equals + 1);
            }
            else if (index + 1 < tokens.Length) {
                yield return tokens[index + 1];
            }
        }
    }

    private static bool TryResolveEffectiveYtDlpCacheRoot(string? arguments, out string? cacheRoot, out string error) {
        error = string.Empty;
        try {
            string cacheBase = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") ?? "~/.cache";
            cacheRoot = ResolveYtDlpDirectPath(Path.Combine(cacheBase, "yt-dlp"));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException) {
            cacheRoot = null;
            error = "The yt-dlp cache path is invalid for protected Download History: " + ex.Message;
            return false;
        }

        if (arguments.IsNullEmptyWhitespace()) return true;
        string[] tokens = TokenizeArguments(arguments!).ToArray();
        for (int index = 0; index < tokens.Length; index++) {
            string token = tokens[index];
            int equals = token.IndexOf('=');
            string name = equals >= 0 ? token.Substring(0, equals) : token;

            bool disablesCache = name.Equals("--no-cache-dir", StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith("--", StringComparison.Ordinal) &&
                 "--no-cache-dir".StartsWith(name, StringComparison.OrdinalIgnoreCase));
            if (disablesCache) {
                cacheRoot = null;
                continue;
            }

            bool configuresCache = name.Equals("--cache-dir", StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith("--", StringComparison.Ordinal) &&
                 "--cache-dir".StartsWith(name, StringComparison.OrdinalIgnoreCase));
            if (!configuresCache) continue;

            string value;
            if (equals >= 0) {
                value = token.Substring(equals + 1);
            }
            else {
                if (index + 1 >= tokens.Length) {
                    cacheRoot = null;
                    error = "Custom --cache-dir requires an explicit path while Download History protection is enabled.";
                    return false;
                }
                value = tokens[++index];
            }

            try {
                cacheRoot = ResolveYtDlpDirectPath(value);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException) {
                cacheRoot = null;
                error = "The custom yt-dlp cache path is invalid for protected Download History: " + ex.Message;
                return false;
            }
        }
        return true;
    }

    private static bool IsPotentialYtDlpCacheEntry(string archivePath, string cacheRoot) {
        string normalizedRoot = Path.GetFullPath(cacheRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedArchive = Path.GetFullPath(archivePath);
        if (string.Equals(normalizedRoot, normalizedArchive, StringComparison.OrdinalIgnoreCase)) return false;

        string prefix = normalizedRoot + Path.DirectorySeparatorChar;
        if (!normalizedArchive.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;

        string relative = normalizedArchive.Substring(prefix.Length);
        string[] parts = relative.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 &&
            Regex.IsMatch(parts[0], @"^[\w.-]+$", RegexOptions.CultureInvariant) &&
            string.Equals(Path.GetExtension(parts[1]), ".json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowedProtectedDownloaderValue(string rawValue) {
        string value = rawValue.Trim();
        int separator = value.IndexOf(':');
        if (separator >= 0) {
            string protocolList = value.Substring(0, separator);
            if (protocolList.Split(',').Any(protocol =>
                protocol.Trim().ToLowerInvariant() is not ("http" or "ftp" or "m3u8" or "dash" or "rtmp"))) {
                return false;
            }
            value = value.Substring(separator + 1).Trim();
        }

        return value.ToLowerInvariant() is
            "native" or "aria2c" or "axel" or "curl" or "ffmpeg" or "http" or "httpie" or "wget";
    }

    private static bool JsRuntimeUsesExplicitPath(string rawValue) {
        string value = rawValue.Trim();
        int separator = value.IndexOf(':');
        return separator >= 0 && separator < value.Length - 1;
    }

    private static bool RequestsUnsafeExtensionCompatibility(string? arguments) {
        bool unsafeExtensions = false;
        foreach (string optionValue in GetOptionValues(arguments, "--compat-options")) {
            foreach (string rawValue in optionValue.Split(',')) {
                string value = rawValue.Trim().ToLowerInvariant();
                switch (value) {
                    case "all":
                    case "allow-unsafe-ext":
                        unsafeExtensions = true;
                        break;
                    case "-all":
                    case "-allow-unsafe-ext":
                    case "youtube-dl":
                    case "youtube-dlc":
                        unsafeExtensions = false;
                        break;
                    case "-youtube-dl":
                    case "-youtube-dlc":
                        unsafeExtensions = true;
                        break;
                }
            }
        }
        return unsafeExtensions;
    }

    private static bool ContainsLongOptionOrAbbreviation(string? arguments, string option, string minimumPrefix) {
        if (arguments.IsNullEmptyWhitespace()) return false;
        foreach (string token in TokenizeArguments(arguments!)) {
            int equals = token.IndexOf('=');
            string name = equals >= 0 ? token.Substring(0, equals) : token;
            if (name.Equals(option, StringComparison.OrdinalIgnoreCase)) return true;
            if (name.Length >= minimumPrefix.Length &&
                name.StartsWith(minimumPrefix, StringComparison.OrdinalIgnoreCase) &&
                option.StartsWith(name, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsOption(string? arguments, string option) {
        if (arguments.IsNullEmptyWhitespace()) return false;
        foreach (string token in TokenizeArguments(arguments!)) {
            int equals = token.IndexOf('=');
            string name = equals >= 0 ? token.Substring(0, equals) : token;
            if (name.Equals(option, StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith("--", StringComparison.Ordinal) && option.StartsWith(name, StringComparison.OrdinalIgnoreCase))) {
                return true;
            }
        }
        return false;
    }

    private static bool ShortOptionTakesAttachedValue(char option) =>
        "tIup2fSNRrOaPo".IndexOf(option) >= 0;

    private static bool ContainsShortOption(string? arguments, string option) {
        if (arguments.IsNullEmptyWhitespace() || option.Length != 2 || option[0] != '-') return false;
        char target = option[1];
        foreach (string token in TokenizeArguments(arguments!)) {
            if (token.Length < 2 || token[0] != '-' || token[1] == '-') continue;
            for (int index = 1; index < token.Length; index++) {
                char current = token[index];
                if (current == target) return true;
                if (ShortOptionTakesAttachedValue(current)) break;
            }
        }
        return false;
    }

    private static IEnumerable<string> TokenizeArguments(string arguments) {
        StringBuilder current = new();
        bool inQuotes = false;

        for (int i = 0; i < arguments.Length;) {
            if (!inQuotes && char.IsWhiteSpace(arguments[i])) {
                if (current.Length > 0) {
                    yield return current.ToString();
                    current.Clear();
                }
                i++;
                continue;
            }

            int slashStart = i;
            while (i < arguments.Length && arguments[i] == '\\') i++;
            int slashes = i - slashStart;
            if (i < arguments.Length && arguments[i] == '"') {
                current.Append('\\', slashes / 2);
                if ((slashes & 1) == 0) inQuotes = !inQuotes;
                else current.Append('"');
                i++;
                continue;
            }

            current.Append('\\', slashes);
            if (i >= arguments.Length) break;
            if (arguments[i] == '"') {
                inQuotes = !inQuotes;
                i++;
                continue;
            }
            current.Append(arguments[i]);
            i++;
        }

        if (current.Length > 0) yield return current.ToString();
    }
}
