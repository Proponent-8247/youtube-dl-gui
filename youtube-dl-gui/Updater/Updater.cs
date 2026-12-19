#nullable enable
namespace youtube_dl_gui;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using murrty.controls;
using murrty.logging;
using murrty.updater;

internal static class Updater {
    private const int MaxRetries = 5;
    private const int RetryDelay = 1_000; // Time between retries.

    /// <summary>
    /// This is the known SHA-256 hash of the updater.
    /// </summary>
    private const string KnownUpdaterHash = GeneratedUpdaterHash.Value;

    /// <summary>
    /// This is the direct ffmpeg download link.
    /// </summary>
    private const string FfmpegDownloadLink = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

    private static int UpdateCheckerRunning;
    // Shared across provider metadata lookups and modal provider replacement.
    // A modal dialog runs a nested message loop: without one gate, another
    // check/install could mutate the same release state and executable path.
    private static int ProviderOperationRunning;
    private static CancellationTokenSource UpdateToken = new();

    #region Properties
    private static int ApplicationUpdaterRunning;
    private static int ApplicationUpdatePromptRunning;
    internal static bool IsApplicationUpdateRunning => Volatile.Read(ref ApplicationUpdaterRunning) != 0;

    /// <summary>
    /// Represents the very last checked repository release.
    /// </summary>
    public static GithubData? LastChecked { get; private set; }
    /// <summary>
    /// Represents the last checked latest release from a repository.
    /// </summary>
    public static GithubData? LastCheckedLatestRelease { get; private set; }
    /// <summary>
    /// Represents the last checked any release from a repository (this can include pre-releases).
    /// </summary>
    public static GithubData? LastCheckedAllRelease { get; private set; }

    /// <summary>
    /// Represents the latest youtube-dl provider release.
    /// </summary>
    public static GithubData? LatestYoutubeDl { get; private set; }
    private static int LatestYoutubeDlType = -1;
    #endregion

    #region Major methods
    [MemberNotNullWhen(true, nameof(LastChecked)), MemberNotNullWhen(false, nameof(LastChecked))]
    public static async Task<bool?> CheckForUpdate(bool ForceCheck) {
        if (!Program.UpdaterEnabled) {
            Log.Write("Cannot check for updates: TLS 1.2+ is not in use.");
            Program.TryOpenWebUrl(GithubLinks.ApplicationReleasesUrl);
            return null;
        }

        if (Interlocked.CompareExchange(ref UpdateCheckerRunning, 1, 0) != 0) {
            return null;
        }

        bool IncludePreReleases = General.DownloadBetaVersions;
        try {
            if (ForceCheck || (IncludePreReleases ? LastCheckedAllRelease is null : LastCheckedLatestRelease is null)) {
                await RefreshRelease(IncludePreReleases);
            }

            LastChecked = IncludePreReleases ? LastCheckedAllRelease : LastCheckedLatestRelease;
            return LastChecked?.IsNewerVersion == true;
        }
        finally {
            Interlocked.Exchange(ref UpdateCheckerRunning, 0);
        }
    }
    public static bool IsSkipped() {
        if (LastChecked?.IsBetaVersion == true) {
            return LastChecked.Version == Initialization.SkippedBetaVersion;
        }
        else {
            return LastChecked?.Version == Initialization.SkippedVersion;
        }
    }
    public static void AbortUpdateCheck() {
        UpdateToken.Cancel();
        UpdateToken = new();
    }
    public static async Task ShowUpdateForm(Form Owner, bool AllowSkip) {
        if (IsApplicationUpdateRunning ||
            Interlocked.CompareExchange(ref ApplicationUpdatePromptRunning, 1, 0) != 0) return;
        try {
            bool IncludePreReleases = General.DownloadBetaVersions;
            if (IncludePreReleases ? LastCheckedAllRelease is null : LastCheckedLatestRelease is null)
                await CheckForUpdate(false);

            if (Owner.IsDisposed || Owner.Disposing || !Owner.IsHandleCreated || IsApplicationUpdateRunning) return;
            GithubData? release = IncludePreReleases ? LastCheckedAllRelease : LastCheckedLatestRelease;
            if (release?.IsNewerVersion != true) return;

            // Capture the displayed release before the nested modal message loop.
            // A later refresh must not change either the approved packet or skipped version.
            UpdateData approved = new(AppDomain.CurrentDomain.FriendlyName, release.Version,
                release.ExecutableHash ?? string.Empty);
            using frmUpdateAvailable UpdateDialog = new(release) {
                BlockSkip = !AllowSkip,
            };
            DialogResult result = UpdateDialog.ShowDialog(Owner);
            if (Owner.IsDisposed || Owner.Disposing || !Owner.IsHandleCreated) return;
            switch (result) {
                case DialogResult.Yes:
                    BeginUpdate(approved);
                    break;
                case DialogResult.Ignore when AllowSkip:
                    Log.Write($"Ignoring update v{approved.NewVersion}");
                    if (IncludePreReleases)
                        Initialization.SkippedBetaVersion = approved.NewVersion;
                    else
                        Initialization.SkippedVersion = approved.NewVersion;
                    break;
            }
        }
        finally { Interlocked.Exchange(ref ApplicationUpdatePromptRunning, 0); }
    }
    private static bool UpdaterFileMatchesKnownHash(string UpdaterPath) {
        try {
            return File.Exists(UpdaterPath) &&
                Program.CalculateSha256Hash(UpdaterPath).Equals(KnownUpdaterHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) {
            return false;
        }
        catch (UnauthorizedAccessException) {
            return false;
        }
        catch (CryptographicException) {
            return false;
        }
    }

    private static bool TryParseSha256Digest(string? Value, out string Digest) {
        Digest = string.Empty;
        if (Value.IsNullEmptyWhitespace()) {
            return false;
        }

        string Candidate = Value!.Trim();
        if (Candidate.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) {
            Candidate = Candidate[7..].Trim();
        }
        if (Candidate.Length != 64 || !Candidate.All(Uri.IsHexDigit)) {
            return false;
        }

        Digest = Candidate.ToLowerInvariant();
        return true;
    }

    private static bool TryParseSha256Checksum(string? Content, string FileName, out string Digest) {
        Digest = string.Empty;
        if (Content.IsNullEmptyWhitespace() || FileName.IsNullEmptyWhitespace()) {
            return false;
        }

        string[] Lines = Content!.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < Lines.Length; i++) {
            string Line = Lines[i].Trim();
            if (Line.Length < 66) {
                continue;
            }

            int Separator = Line.IndexOfAny([' ', '\t']);
            if (Separator != 64 || !TryParseSha256Digest(Line[..Separator], out string Parsed)) {
                continue;
            }

            string Name = Line[(Separator + 1)..].TrimStart();
            if (Name.StartsWith("*", StringComparison.Ordinal)) {
                Name = Name[1..];
            }
            if (!Name.Equals(FileName, StringComparison.Ordinal)) {
                continue;
            }

            Digest = Parsed;
            return true;
        }
        return false;
    }

    private static bool FileMatchesSha256(string FilePath, string ExpectedHash) {
        if (!TryParseSha256Digest(ExpectedHash, out string Parsed) || !File.Exists(FilePath)) {
            return false;
        }
        try {
            return Program.CalculateSha256Hash(FilePath).Equals(Parsed, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) {
            return false;
        }
    }

    private static bool VerifyFfmpegArchive(string FilePath, string ExpectedSha256) =>
        FileMatchesSha256(FilePath, ExpectedSha256);

    private static bool TryParseFfmpegChecksum(string? Content, out string Digest) {
        if (TryParseSha256Digest(Content, out Digest)) {
            return true;
        }
        return TryParseSha256Checksum(Content, Path.GetFileName(FfmpegDownloadLink), out Digest);
    }

    private static async Task<string?> GetFfmpegArchiveDigest() {
        try {
            byte[] ChecksumBytes = await Program.HttpClient.DownloadBytesTaskAsync(
                new Uri(FfmpegDownloadLink + ".sha256"), UpdateToken.Token, 4096);
            string Checksum = System.Text.Encoding.UTF8.GetString(ChecksumBytes).Trim();
            return TryParseFfmpegChecksum(Checksum, out string Digest) ? Digest : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpException or TimeoutException or OperationCanceledException) {
            if (ex is OperationCanceledException) throw;
            Log.Write($"Could not retrieve the FFmpeg publisher checksum: {ex.Message}");
            return null;
        }
    }

    private static bool VerifyDownloadedExecutable(string FilePath, string ExpectedHash) {
        if (!FileMatchesSha256(FilePath, ExpectedHash)) {
            return false;
        }
        return ExecutableTrust.GetStatus(FilePath) != ExecutableTrust.SignatureStatus.Invalid;
    }

    private const long MaxFfmpegExecutableBytes = 512L * 1024L * 1024L;

    private static void ExtractZipEntryBounded(ZipArchiveEntry Entry, string OutputPath, long MaxBytes) =>
        ExtractZipEntryBoundedCore(Entry, OutputPath, MaxBytes, false);

    private static void ExtractZipEntryBoundedCreateOnly(ZipArchiveEntry Entry, string OutputPath, long MaxBytes) =>
        ExtractZipEntryBoundedCore(Entry, OutputPath, MaxBytes, true);

    private static void ExtractZipEntryBoundedCore(ZipArchiveEntry Entry, string OutputPath, long MaxBytes,
        bool CreateOnly) {
        if (Entry is null) throw new ArgumentNullException(nameof(Entry));
        if (MaxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaxBytes));
        if (Entry.Length < 0 || Entry.Length > MaxBytes) {
            throw new InvalidDataException("ZIP entry exceeds the configured extraction limit.");
        }

        long Written = 0;
        bool created = false;
        byte[] Buffer = new byte[81920];
        try {
            using Stream Input = Entry.Open();
            using FileStream Output = new(OutputPath, CreateOnly ? FileMode.CreateNew : FileMode.Create,
                FileAccess.Write, FileShare.None);
            created = true;
            while (true) {
                int Read = Input.Read(Buffer, 0, Buffer.Length);
                if (Read <= 0) break;
                Written += Read;
                if (Written > MaxBytes) {
                    throw new InvalidDataException("ZIP entry exceeded the configured extraction limit while streaming.");
                }
                Output.Write(Buffer, 0, Read);
            }
        }
        catch {
            // Never delete a pre-existing custom-path collision when CreateNew fails.
            if (created) {
                try { File.Delete(OutputPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    private static bool CanUseProviderSelfUpdater() => false;

    private static bool TryGetProviderAsset(GithubData Release, string FileName, out string? DownloadUrl, out string? Digest, out string? ChecksumUrl, out long Length) {
        DownloadUrl = null;
        Digest = null;
        ChecksumUrl = null;
        Length = 0;
        if (Release.Files is null || FileName.IsNullEmptyWhitespace()) return false;

        GithubAsset? Executable = null;
        GithubAsset? Checksums = null;
        for (int i = 0; i < Release.Files.Length; i++) {
            GithubAsset Asset = Release.Files[i];
            if (Asset.Name?.Equals(FileName, StringComparison.Ordinal) == true) Executable = Asset;
            else if (Asset.Name?.Equals("SHA2-256SUMS", StringComparison.Ordinal) == true) Checksums = Asset;
        }
        if (Executable is null || Executable.Value.DownloadUrl.IsNullEmptyWhitespace()) return false;

        DownloadUrl = Executable.Value.DownloadUrl;
        Length = Executable.Value.Length;
        if (TryParseSha256Digest(Executable.Value.Digest, out string ParsedDigest)) {
            Digest = ParsedDigest;
            return true;
        }
        if (Checksums is not null && !Checksums.Value.DownloadUrl.IsNullEmptyWhitespace()) {
            ChecksumUrl = Checksums.Value.DownloadUrl;
            return true;
        }
        DownloadUrl = null;
        Length = 0;
        return false;
    }

    private static bool CommitVerifiedFile(string StagedPath, string DestinationPath, Func<string, bool> Verify) {
        if (!Verify(StagedPath)) {
            try { if (File.Exists(StagedPath)) File.Delete(StagedPath); } catch { }
            return false;
        }

        string BackupPath = DestinationPath + ".verified." + Guid.NewGuid().ToString("N") + ".bck";
        bool MovedOld = false;
        try {
            if (File.Exists(DestinationPath)) {
                File.Move(DestinationPath, BackupPath);
                MovedOld = true;
            }
            try {
                File.Move(StagedPath, DestinationPath);
            }
            catch {
                if (MovedOld && !File.Exists(DestinationPath) && File.Exists(BackupPath)) File.Move(BackupPath, DestinationPath);
                throw;
            }
            try { if (File.Exists(BackupPath)) File.Delete(BackupPath); }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException) {
                Log.Write($"Could not remove verified replacement backup: {cleanupEx.Message}");
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.Write($"Could not commit verified replacement: {ex.Message}");
            try {
                if (!File.Exists(DestinationPath) && File.Exists(BackupPath)) File.Move(BackupPath, DestinationPath);
            } catch (Exception rollbackEx) { Log.Write($"Could not roll back verified replacement: {rollbackEx.Message}"); }
            return false;
        }
        finally { try { if (File.Exists(StagedPath)) File.Delete(StagedPath); } catch { } }
    }

    private static bool CommitVerifiedExecutable(string StagedPath, string DestinationPath, string ExpectedHash) =>
        CommitVerifiedFile(StagedPath, DestinationPath, Path => VerifyDownloadedExecutable(Path, ExpectedHash));

    private static bool GithubBlobMatches(string FilePath, string ExpectedObjectId) {
        if (ExpectedObjectId.IsNullEmptyWhitespace() || ExpectedObjectId.Length != 40 || !ExpectedObjectId.All(Uri.IsHexDigit) || !File.Exists(FilePath)) {
            return false;
        }
        try {
            using FileStream Input = File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using SHA1 Hash = SHA1.Create();
            byte[] Header = System.Text.Encoding.UTF8.GetBytes($"blob {Input.Length}\0");
            Hash.TransformBlock(Header, 0, Header.Length, Header, 0);
            byte[] Buffer = new byte[81920];
            while (true) {
                int Read = Input.Read(Buffer, 0, Buffer.Length);
                if (Read <= 0) break;
                Hash.TransformBlock(Buffer, 0, Read, Buffer, 0);
            }
            Hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            string Actual = BitConverter.ToString(Hash.Hash!).Replace("-", string.Empty).ToLowerInvariant();
            return Actual.Equals(ExpectedObjectId, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) {
            return false;
        }
    }

    internal static bool CommitVerifiedGithubBlob(string StagedPath, string DestinationPath, string ExpectedObjectId) =>
        CommitVerifiedFile(StagedPath, DestinationPath, Path => GithubBlobMatches(Path, ExpectedObjectId));

#if DEBUG
    internal static int BeginAuditUpdate(string Hash, string UpdaterPath) {
        if (Hash.IsNullEmptyWhitespace() || Hash.Length != 64 || !Hash.All(Uri.IsHexDigit))
            throw new ArgumentException("Audit update hash must be SHA-256.", nameof(Hash));
        if (UpdaterPath.IsNullEmptyWhitespace() || !File.Exists(UpdaterPath))
            throw new FileNotFoundException("Audit updater executable was not found.", UpdaterPath);

        LastChecked = new GithubData {
            ExecutableHash = Hash.ToLowerInvariant(),
            Version = new murrty.updater.Version(9, 8, 7, 6),
            IsNewerVersion = true
        };
        return LaunchUpdater(Path.GetFullPath(UpdaterPath), new UpdateData(
            AppDomain.CurrentDomain.FriendlyName, LastChecked.Version, LastChecked.ExecutableHash!));
    }
#endif

    private static int LaunchUpdater(string path, UpdateData data) {
        if (Interlocked.CompareExchange(ref ApplicationUpdaterRunning, 1, 0) != 0)
            throw new InvalidOperationException("An application update is already running.");
        NamedPipeServerStream? pipe = null;
        Process? child = null;
        bool transferred = false;
        try {
            string name = LocalPipe.NewUpdateName();
            pipe = LocalPipe.CreateServer(name);
            using Process current = Process.GetCurrentProcess();
            child = new Process {
                StartInfo = new ProcessStartInfo {
                    Arguments = $"-pid {current.Id} -pipe {name}",
                    FileName = path,
                    WorkingDirectory = Path.GetDirectoryName(path) ?? Environment.CurrentDirectory,
                    UseShellExecute = false,
                }
            };
            if (!child.Start()) throw new InvalidOperationException("Updater process did not start.");
            _ = child.Handle;
            int pid = child.Id;
            Program.BeginBackgroundAction();
            transferred = true;
            _ = CompleteUpdaterHandshakeAsync(pipe, child, data);
            return pid;
        }
        finally {
            if (!transferred) {
                pipe?.Dispose();
                child?.Dispose();
                Interlocked.Exchange(ref ApplicationUpdaterRunning, 0);
            }
        }
    }

    private static async Task CompleteUpdaterHandshakeAsync(NamedPipeServerStream pipe, Process child, UpdateData data) {
        bool approved = false;
        try {
            using (pipe)
            using (child)
            using (CancellationTokenSource deadline = new(LocalPipe.UpdateTimeoutMilliseconds))
            using (CancellationTokenRegistration abort = deadline.Token.Register(() => pipe.Dispose())) {
#if DEBUG
                if (Program.AuditUpdaterIpcMode && Program.AuditUpdaterIpcScenario == "forged-window") {
                    string? evidence = Environment.GetEnvironmentVariable("YTDL_AUDIT_IPC_MAIN_RESULT");
                    if (string.IsNullOrWhiteSpace(evidence)) throw new IOException("Audit evidence path unavailable.");
                    Program.WriteAuditUpdaterIpcResult("pipe-accept-pending=1");
                    while (!File.Exists(evidence + ".resume-ipc"))
                        await Task.Delay(25, deadline.Token);
                }
                if (Program.AuditUpdaterIpcMode &&
                    int.TryParse(Environment.GetEnvironmentVariable("YTDL_AUDIT_IPC_DELAY_IDENTITY_MS"), out int delay) &&
                    delay is > 0 and <= 5000) {
                    await Task.Delay(delay, deadline.Token);
                    Program.WriteAuditUpdaterIpcResult("identity-delay-complete=1");
                }
#endif
                while (true) {
                    await pipe.WaitForConnectionAsync(deadline.Token);
                    if (LocalPipe.IsExpectedPeer(pipe, child, server: true)) break;
                    pipe.Disconnect();
#if DEBUG
                    if (Program.AuditUpdaterIpcMode) Program.WriteAuditUpdaterIpcResult("foreign-peer-rejected=1");
#endif
                    if (child.HasExited) throw new InvalidOperationException("Updater exited before authenticating.");
                }
#if DEBUG
                if (Program.AuditUpdaterIpcMode) Program.WriteAuditUpdaterIpcResult("pipe-peer-verified=1");
#endif
                await LocalPipe.WriteUpdateAsync(pipe, data, deadline.Token);
                if (await LocalPipe.ReadByteAsync(pipe, deadline.Token) != 1 ||
                    !LocalPipe.IsExpectedPeer(pipe, child, server: true) || !Program.CanAuthorizeUpdateShutdown())
                    throw new InvalidOperationException("Updater READY was not authenticated.");
                await LocalPipe.WriteByteAsync(pipe, 1, deadline.Token);
                // Wait for receipt of the authorization before closing the
                // parent or disposing its end of the pipe.
                if (await LocalPipe.ReadByteAsync(pipe, deadline.Token) != 1)
                    throw new InvalidDataException("Updater did not confirm shutdown authorization.");
                approved = true;
                Program.KillForUpdate();
            }
        }
        catch (Exception ex) {
            Log.Write("Application updater handshake failed: " + ex.Message);
        }
        finally {
            if (!approved) Interlocked.Exchange(ref ApplicationUpdaterRunning, 0);
            Program.EndBackgroundAction();
        }
    }

    private static void BeginUpdate(UpdateData approved) {
        if (IsApplicationUpdateRunning) return;
        if (approved.UpdateHash is not string hash || hash.Length != 64 || !hash.All(Uri.IsHexDigit)) {
            Log.MessageBox("The selected release does not include a valid executable SHA-256 hash. The update cannot continue.");
            return;
        }

        string UpdaterPath = Environment.CurrentDirectory + Path.DirectorySeparatorChar + "youtube-dl-gui-updater.exe";

        // Delete the file that already exists
        if (File.Exists(UpdaterPath)) {
            if (Program.CalculateSha256Hash(UpdaterPath) != KnownUpdaterHash.ToLowerInvariant()) {
                // Delete the old one & Write the one from resource.
                File.Delete(UpdaterPath);

                // Write it.
                File.WriteAllBytes(UpdaterPath, Properties.Resources.youtube_dl_gui_updater);
            }
        }
        else {
            // Write it.
            File.WriteAllBytes(UpdaterPath, Properties.Resources.youtube_dl_gui_updater);
        }

        // Sanity check the updater. A cryptographic mismatch is terminal; user consent cannot make untrusted bytes safe.
        if (!UpdaterFileMatchesKnownHash(UpdaterPath)) {
            Log.MessageBox("The updater failed its SHA-256 integrity check and will not be executed.", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            try {
                File.Delete(UpdaterPath);
            }
            catch (Exception ex) {
                Log.Write($"Failed to remove the untrusted updater after its integrity check failed: {ex.Message}");
            }
            return;
        }

        try {
            LaunchUpdater(UpdaterPath, approved);
        }
        catch (Exception ex) {
            Log.MessageBox("The application updater could not start: " + ex.Message);
        }
    }

    /// <summary>
    /// Checks for a update to youtube-dl, and forks.
    /// </summary>
    /// <param name="ForceCheck"></param>
    internal enum ProviderUpdateOutcome { Busy, SelectionChanged, Current, Available, Refused, Installed }

    // Capture identity and the ownership decision before yielding for metadata.
    // An operation must never calculate its write target from a later selection.
    private sealed class ProviderUpdateSelection {
        internal readonly int TypeIndex = Verification.GetYoutubeDlType();
        internal readonly bool StaticConfigured = General.UseStaticYtdl;
        internal readonly string StaticPath = General.ytdlPath;
        internal readonly string ManagedPath;
        internal readonly bool CanManage;
        internal readonly string? FirstRunPath;

        internal ProviderUpdateSelection(bool FirstRun) {
            ManagedPath = Verification.GetManagedYoutubeDlUpdatePath(TypeIndex);
            CanManage = Verification.CanManageConfiguredYoutubeDlPath(StaticConfigured, StaticPath, ManagedPath);
            FirstRunPath = FirstRun && !CanManage
                ? Verification.GetExplicitFirstRunYoutubeDlInstallPath(TypeIndex, StaticConfigured, StaticPath) : null;
        }

        internal bool IsCurrent() =>
            TypeIndex == Verification.GetYoutubeDlType()
            && StaticConfigured == General.UseStaticYtdl
            && (!StaticConfigured || string.Equals(StaticPath, General.ytdlPath, StringComparison.OrdinalIgnoreCase));
    }

    // Startup, settings, and first-run use one lease across release lookup,
    // the decision, and the modal replacement. Busy is not "up to date."
    internal static async Task<ProviderUpdateOutcome> RunProviderUpdateAsync(bool ForceCheck,
        bool Internal, System.Drawing.Point? Location, bool FirstRun) {
        if (Interlocked.CompareExchange(ref ProviderOperationRunning, 1, 0) != 0) {
            Log.Write("Provider operation busy: another provider check/install owns the lease.");
            return ProviderUpdateOutcome.Busy;
        }
        try {
            ProviderUpdateSelection selection = new(FirstRun);
            if (Internal) {
                Log.Write("Provider self-update is disabled because the replacement cannot be independently verified.");
                return ProviderUpdateOutcome.Refused;
            }
            ProviderUpdateOutcome check = await CheckProviderCoreAsync(ForceCheck, selection);
            if (check != ProviderUpdateOutcome.Available) return check;
            return InstallProviderCore(selection, LatestYoutubeDl, Location);
        }
        finally { Interlocked.Exchange(ref ProviderOperationRunning, 0); }
    }

    // Kept for existing check-only callers. The normal update transaction
    // uses RunProviderUpdateAsync and never releases its lease between phases.
    public static async Task<bool> CheckForYoutubeDlUpdate(bool ForceCheck = false) {
        if (Interlocked.CompareExchange(ref ProviderOperationRunning, 1, 0) != 0) {
            Log.Write("Provider update check skipped: another provider operation is running.");
            return false;
        }
        try {
            return await CheckProviderCoreAsync(ForceCheck, new(false)) == ProviderUpdateOutcome.Available;
        }
        finally { Interlocked.Exchange(ref ProviderOperationRunning, 0); }
    }

    private static async Task<ProviderUpdateOutcome> CheckProviderCoreAsync(bool ForceCheck, ProviderUpdateSelection selection) {
        int TypeIndex = selection.TypeIndex;
        GithubData? release = LatestYoutubeDlType == TypeIndex ? LatestYoutubeDl : null;
        if (release is null || release.VersionTag is null || ForceCheck) {
            while (true) {
                if (!selection.IsCurrent()) return ProviderUpdateOutcome.SelectionChanged;
                try {
                    release = await GetLatestYoutubeDl(TypeIndex);
                    break;
                }
                catch (ApiParsingException ex) {
                    if (!selection.IsCurrent()) return ProviderUpdateOutcome.SelectionChanged;
                    if (Log.ReportRetriableException(ex) != DialogResult.Retry) return ProviderUpdateOutcome.Refused;
                }
                catch (WebException ex) {
                    if (!selection.IsCurrent()) return ProviderUpdateOutcome.SelectionChanged;
                    if (Log.ReportRetriableException(ex, GithubLinks.ApplicationDownloadUrl.Format(
                        GithubLinks.ProviderRepos[TypeIndex].User,
                        GithubLinks.ProviderRepos[TypeIndex].Repo,
                        GithubLinks.ProviderRepos[TypeIndex].FriendlyName,
                        release?.VersionTag ?? "0")) != DialogResult.Retry) return ProviderUpdateOutcome.Refused;
                }
                catch (ThreadAbortException) { return ProviderUpdateOutcome.Refused; }
                catch (OperationCanceledException) { return ProviderUpdateOutcome.Refused; }
                catch (Exception ex) {
                    if (!selection.IsCurrent()) return ProviderUpdateOutcome.SelectionChanged;
                    if (Log.ReportRetriableException(ex) != DialogResult.Retry) return ProviderUpdateOutcome.Refused;
                }
            }
        }
        if (!selection.IsCurrent()) {
            Log.Write("Provider selection changed during release lookup; discard the outdated check.");
            return ProviderUpdateOutcome.SelectionChanged;
        }
        if (release is null || string.IsNullOrWhiteSpace(release.VersionTag)) return ProviderUpdateOutcome.Refused;
        // The cache is presentation/check-only state, published only after
        // the original provider identity has been revalidated.
        release.IsNewerVersion = !Verification.YoutubeDlAvailable || Verification.YoutubeDlVersion != release.VersionTag;
        LatestYoutubeDl = release;
        LatestYoutubeDlType = TypeIndex;
        return release.IsNewerVersion ? ProviderUpdateOutcome.Available : ProviderUpdateOutcome.Current;
    }

    // First-run provisioning consent for legacy callers and FFmpeg is
    // confined to the current async flow. The combined provider operation
    // receives first-run consent explicitly, rather than through UI state.
    private static readonly AsyncLocal<bool> FirstRunProvisioningConsent = new();

    internal static bool InstallFirstTimeYoutubeDl(System.Drawing.Point? Location) {
        bool previous = FirstRunProvisioningConsent.Value;
        FirstRunProvisioningConsent.Value = true;
        try { return UpdateYoutubeDl(false, Location); }
        finally { FirstRunProvisioningConsent.Value = previous; }
    }

    internal static async Task<bool> InstallFirstTimeFfmpeg(System.Drawing.Point? Location) {
        bool previous = FirstRunProvisioningConsent.Value;
        FirstRunProvisioningConsent.Value = true;
        try { return await UpdateFfmpeg(Location); }
        finally { FirstRunProvisioningConsent.Value = previous; }
    }

    public static bool UpdateYoutubeDl(bool Internal, System.Drawing.Point? Location = null) {
        if (Interlocked.CompareExchange(ref ProviderOperationRunning, 1, 0) != 0) {
            Log.Write("Provider installation refused: another provider check/install is already running.");
            return false;
        }
        try {
            if (Internal) {
                Log.Write("Provider self-update is disabled because the replacement executable cannot be independently verified before installation.");
                return CanUseProviderSelfUpdater();
            }
            ProviderUpdateSelection selection = new(FirstRunProvisioningConsent.Value);
            return InstallProviderCore(selection, LatestYoutubeDlType == selection.TypeIndex ? LatestYoutubeDl : null,
                Location) == ProviderUpdateOutcome.Installed;
        }
        finally { Interlocked.Exchange(ref ProviderOperationRunning, 0); }
    }

    private static ProviderUpdateOutcome InstallProviderCore(ProviderUpdateSelection selection,
        GithubData? release, System.Drawing.Point? Location) {
        if (!selection.IsCurrent()) return ProviderUpdateOutcome.SelectionChanged;
        if (!selection.CanManage && selection.FirstRunPath is null) {
            Log.Write("Provider update refused: external static path or occupied first-run target.");
            return ProviderUpdateOutcome.Refused;
        }
        if (release is null || LatestYoutubeDlType != selection.TypeIndex) return ProviderUpdateOutcome.Refused;
        if (Verification.YoutubeDlAvailable && !release.IsNewerVersion) return ProviderUpdateOutcome.Current;

        string ProviderFileName = GithubLinks.ProviderRepos[selection.TypeIndex].FriendlyName + ".exe";
        if (!TryGetProviderAsset(release, ProviderFileName, out string? DownloadUrl, out _, out _, out _) ||
            DownloadUrl.IsNullEmptyWhitespace() || release.ExecutableHash.IsNullEmptyWhitespace()) {
            Log.Write("The provider release does not expose a verifiable executable asset.");
            return ProviderUpdateOutcome.Refused;
        }
        // All inputs to the modal downloader are operation-local. A
        // selection change during its nested message loop cannot redirect
        // the install or change its expected digest.
        string expectedHash = release.ExecutableHash!;
        string destination = selection.FirstRunPath ?? selection.ManagedPath;
        if (!selection.IsCurrent()) return ProviderUpdateOutcome.SelectionChanged;
        using frmGenericDownloadProgress downloader = new(
            DownloadUrl!, destination, Location,
            tempPath => VerifyDownloadedExecutable(tempPath, expectedHash),
            selection.FirstRunPath is not null);
        if (downloader.ShowDialog() != DialogResult.OK) return ProviderUpdateOutcome.Refused;

        Verification.RefreshYoutubeDlLocation();
        release.IsNewerVersion = false;
        return ProviderUpdateOutcome.Installed;
    }

    private static bool TryDeleteFfmpegArchive(string FilePath) {
        try {
            File.Delete(FilePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.Write($"Could not remove downloaded FFmpeg archive: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Updates ffmpeg.
    /// </summary>
    /// <returns><see langword="true"/> if it was updated; otherwise, <see langword="false"/>.</returns>
    public static async Task<bool> UpdateFfmpeg(System.Drawing.Point? Location) {
        bool managed = Verification.CanManageConfiguredFfmpegPath();
        string? firstRunTarget = !managed && FirstRunProvisioningConsent.Value
            ? Verification.GetExplicitFirstRunFfmpegInstallPath() : null;
        if (!managed && firstRunTarget is null) {
            Log.Write("FFmpeg update refused: the configured static executable is externally managed or the requested new first-run path is occupied.");
            return false;
        }
        string installTarget = firstRunTarget ?? Verification.GetManagedFfmpegUpdatePath();
        bool createOnly = firstRunTarget is not null;
        Log.Write("Downloading the latest ffmpeg release.");
        string FfmpegZipPath = Environment.CurrentDirectory + "\\ffmpeg.zip";
        string? ExpectedArchiveHash = await GetFfmpegArchiveDigest();
        if (ExpectedArchiveHash.IsNullEmptyWhitespace()) {
            Log.Write("FFmpeg update aborted because the publisher checksum could not be verified.");
            return false;
        }

        using frmGenericDownloadProgress Downloader = new(FfmpegDownloadLink, FfmpegZipPath, Location);
        if (Downloader.ShowDialog() != DialogResult.OK) {
            return false;
        }
        if (!VerifyFfmpegArchive(FfmpegZipPath, ExpectedArchiveHash!)) {
            Log.Write("FFmpeg update aborted because the downloaded archive did not match the publisher SHA-256 checksum.");
            _ = TryDeleteFfmpegArchive(FfmpegZipPath);
            return false;
        }

        bool CanRetry = true;
        do {
            try {
                string FfmpegPath = Path.GetDirectoryName(installTarget) ??
                    Environment.CurrentDirectory;

                using ZipArchive archive = ZipFile.OpenRead(FfmpegZipPath);
                ZipArchiveEntry[] Files = archive.Entries
                    .Where(e => e.Name.ToLower() switch {
                        "ffmpeg.exe" or "ffprobe.exe" => true,
                        _ => false
                    })
                    .ToArray();

                ZipArchiveEntry[] FfmpegEntries = Files.Where(e => e.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
                ZipArchiveEntry[] FfprobeEntries = Files.Where(e => e.Name.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (FfmpegEntries.Length != 1 || FfprobeEntries.Length != 1) {
                    return false;
                }

                ZipArchiveEntry FfmpegEntry = FfmpegEntries[0];
                ZipArchiveEntry FfprobeEntry = FfprobeEntries[0];

                string FfmpegOutputPath = installTarget;
                string FfprobeOutputPath = Path.Combine(FfmpegPath, "ffprobe.exe");
                string FfmpegTempPath = FfmpegOutputPath + ".update";
                string FfprobeTempPath = FfprobeOutputPath + ".update";
                string FfmpegBackupPath = FfmpegOutputPath + ".bck";
                string FfprobeBackupPath = FfprobeOutputPath + ".bck";

                if (createOnly) {
                    string[] reserved = [FfmpegOutputPath, FfprobeOutputPath, FfmpegTempPath,
                        FfprobeTempPath, FfmpegBackupPath, FfprobeBackupPath];
                    if (reserved.Any(path => File.Exists(path) || Directory.Exists(path))) {
                        Log.Write("First-run FFmpeg installation refused: custom executable or companion path is occupied.");
                        return false;
                    }
                }
                bool ownsFfmpegTemp = false;
                bool ownsFfprobeTemp = false;
                try {
                    if (!createOnly && !File.Exists(FfmpegOutputPath) && File.Exists(FfmpegBackupPath)) {
                        File.Move(FfmpegBackupPath, FfmpegOutputPath);
                    }
                    else if (!createOnly && File.Exists(FfmpegBackupPath)) {
                        File.Delete(FfmpegBackupPath);
                    }

                    if (!createOnly && !File.Exists(FfprobeOutputPath) && File.Exists(FfprobeBackupPath)) {
                        File.Move(FfprobeBackupPath, FfprobeOutputPath);
                    }
                    else if (!createOnly && File.Exists(FfprobeBackupPath)) {
                        File.Delete(FfprobeBackupPath);
                    }

                    if (!createOnly && File.Exists(FfmpegTempPath)) {
                        File.Delete(FfmpegTempPath);
                    }
                    if (!createOnly && File.Exists(FfprobeTempPath)) {
                        File.Delete(FfprobeTempPath);
                    }

                    await Task.Run(() => {
                        if (createOnly) ExtractZipEntryBoundedCreateOnly(FfmpegEntry, FfmpegTempPath, MaxFfmpegExecutableBytes);
                        else ExtractZipEntryBounded(FfmpegEntry, FfmpegTempPath, MaxFfmpegExecutableBytes);
                    });
                    ownsFfmpegTemp = true;
                    await Task.Run(() => {
                        if (createOnly) ExtractZipEntryBoundedCreateOnly(FfprobeEntry, FfprobeTempPath, MaxFfmpegExecutableBytes);
                        else ExtractZipEntryBounded(FfprobeEntry, FfprobeTempPath, MaxFfmpegExecutableBytes);
                    });
                    ownsFfprobeTemp = true;

                    bool FfmpegMovedOld = false;
                    bool FfprobeMovedOld = false;
                    bool FfmpegMovedNew = false;
                    bool FfprobeMovedNew = false;

                    try {
                        if (File.Exists(FfmpegOutputPath) || Directory.Exists(FfmpegOutputPath)) {
                            if (createOnly) throw new IOException("First-run FFmpeg destination became occupied.");
                            File.Move(FfmpegOutputPath, FfmpegBackupPath);
                            FfmpegMovedOld = true;
                        }
                        File.Move(FfmpegTempPath, FfmpegOutputPath);
                        FfmpegMovedNew = true;

                        if (File.Exists(FfprobeOutputPath) || Directory.Exists(FfprobeOutputPath)) {
                            if (createOnly) throw new IOException("First-run ffprobe destination became occupied.");
                            File.Move(FfprobeOutputPath, FfprobeBackupPath);
                            FfprobeMovedOld = true;
                        }
                        File.Move(FfprobeTempPath, FfprobeOutputPath);
                        FfprobeMovedNew = true;
                    }
                    catch {
                        try {
                            if (FfprobeMovedNew && File.Exists(FfprobeOutputPath)) {
                                File.Delete(FfprobeOutputPath);
                            }
                            if (FfprobeMovedOld && File.Exists(FfprobeBackupPath)) {
                                File.Move(FfprobeBackupPath, FfprobeOutputPath);
                            }
                        }
                        catch (Exception rollbackEx) {
                            Log.Write($"Failed to roll back ffprobe after an update error: {rollbackEx.Message}");
                        }

                        try {
                            if (FfmpegMovedNew && File.Exists(FfmpegOutputPath)) {
                                File.Delete(FfmpegOutputPath);
                            }
                            if (FfmpegMovedOld && File.Exists(FfmpegBackupPath)) {
                                File.Move(FfmpegBackupPath, FfmpegOutputPath);
                            }
                        }
                        catch (Exception rollbackEx) {
                            Log.Write($"Failed to roll back ffmpeg after an update error: {rollbackEx.Message}");
                        }

                        throw;
                    }
                }
                finally {
                    try {
                        if ((!createOnly || ownsFfmpegTemp) && File.Exists(FfmpegTempPath)) {
                            File.Delete(FfmpegTempPath);
                        }
                        if ((!createOnly || ownsFfprobeTemp) && File.Exists(FfprobeTempPath)) {
                            File.Delete(FfprobeTempPath);
                        }
                    }
                    catch (Exception cleanupEx) {
                        Log.Write($"Failed to clean up temporary ffmpeg update files: {cleanupEx.Message}");
                    }
                }

                CanRetry = false;
            }
            catch (Exception ex) {
                if (Log.ReportRetriableException(ex) != DialogResult.Retry) {
                    CanRetry = false;
                    return false;
                }
            }
        } while (CanRetry);

        // The replacement is already complete; archive cleanup must not turn success into failure.
        _ = TryDeleteFfmpegArchive(FfmpegZipPath);
        Verification.RefreshFFmpegLocation();
        return true;
    }

    /// <summary>
    /// Retrieves the available youtube-dl-gui languages.
    /// </summary>
    /// <returns></returns>
    /// <exception cref="ArgumentOutOfRangeException"></exception>
    public static async Task<GithubRepoContent[]> GetAvailableLanguages() {
        Log.Write("Enumerating languages available.");
        const string Url = GithubLinks.ApplicationLanguagesApiUrl;

        string? JSON = await GetJSON(Url);

        if (JSON.IsNullEmptyWhitespace()) {
            throw new NullReferenceException("Github api is null empty or whitespace.");
        }

        GithubRepoContent[] ParsedLanguages = JSON.JsonDeserialize<GithubRepoContent[]>()
            ?? throw new ApiParsingException("Could not deserialize language metadata.", Url);
        var AvailableLanguages = ParsedLanguages
            .Where(x => x.name != "English.ini")
            .ToArray();

        return AvailableLanguages.Length > 0 ? AvailableLanguages : throw new ArgumentOutOfRangeException(nameof(AvailableLanguages));
    }
    #endregion

    #region Supporting methods
    /// <summary>
    /// Gets a JSON string using an internal web-client.
    /// </summary>
    /// <param name="Url">The URL to download the string from.</param>
    /// <returns>A string from the URL.</returns>
    private static async Task<string?> GetJSON(string Url) {
        CancellationToken Token = UpdateToken.Token;
        string? Json = null;
        bool CanRetry;
        int Retries = 0;
        do {
            try {
                Json = await Program.HttpClient.DownloadStringTaskAsync(new Uri(Url), Token);
                CanRetry = false;
            }
            catch (Exception ex) {
                while (ex.InnerException is not null) {
                    ex = ex.InnerException;
                }

                if (ex is ThreadAbortException or TaskCanceledException or OperationCanceledException) {
                    throw;
                }

                if (Retries != MaxRetries && (ex is not HttpException hex || (int)hex.StatusCode > 499)) {
                    Log.Write("An exception occurred, retrying...");
                    await Task.Delay(RetryDelay, Token);
                    Retries++;
                    CanRetry = true;
                    continue;
                }

                switch (Log.ReportRetriableException(ex, $"URL: \"{Url}\"")) {
                    case DialogResult.Retry: {
                        CanRetry = true;
                    } break;
                    default: return null;
                }
            }
        } while (CanRetry);

        return Json;
    }

    /// <summary>
    /// Refreshes the release data within the application.
    /// </summary>
    private static async Task RefreshRelease(bool IncludePreReleases) {
        string ReleaseUrl = GithubLinks.GetApplicationReleaseMetadataUrl(IncludePreReleases);
        string? Json = await GetJSON(ReleaseUrl);

        if (Json.IsNullEmptyWhitespace()) {
            throw new InvalidOperationException("JSON downloaded was empty");
        }

        GithubData[] Releases = Json.JsonDeserialize<GithubData[]>()
            ?? throw new ApiParsingException("Could not deserialize release metadata.", ReleaseUrl);
        GithubData[] EligibleReleases = IncludePreReleases
            ? Releases
            : Releases.Where(Release => !Release.VersionPreRelease).ToArray();

        if (EligibleReleases.Length == 0) {
            if (IncludePreReleases) {
                LastCheckedAllRelease = null;
                Log.Write("No application releases were found.");
            }
            else {
                LastCheckedLatestRelease = null;
                Log.Write("No stable application releases were found.");
            }
            LastChecked = null;
            return;
        }

        GithubData CurrentCheck = GithubData.GetNewestRelease(EligibleReleases);
        if (IncludePreReleases) {
            LastCheckedAllRelease = CurrentCheck;
        }
        else {
            LastCheckedLatestRelease = CurrentCheck;
        }
        LastChecked = CurrentCheck;
    }

    /// <summary>
    /// Gets the latest github version of the specified fork ID.
    /// </summary>
    /// <param name="GitID">The youtube-dl fork ID from <seealso cref="GithubLinks.GitLinks.Repos"/>, authored by <seealso cref="GithubLinks.GitLinks.Users"/></param>
    /// <returns>The string of the latest version of the specified fork ID.</returns>
    private static async Task<GithubData> GetLatestYoutubeDl(int GitID) {
        if (GitID < 0 || GitID + 1 > GithubLinks.ProviderRepos.Length) {
            throw new ArgumentOutOfRangeException(nameof(GitID), GitID, "The GitID is invalid, youtube-dl cannot be redownloaded.");
        }

        Log.Write("Retrieving Github release data for youtube-dl");

        string Url = GithubLinks.GithubLatestJson.Format(GithubLinks.ProviderRepos[GitID].User, GithubLinks.ProviderRepos[GitID].Repo);
        string Json = await GetJSON(Url)
            .ConfigureAwait(true) ?? throw new ApiParsingException("The retrieved xml returned null.", Url);

        GithubData CurrentRelease = Json.JsonDeserialize<GithubData>()
            ?? throw new ApiParsingException("Could not deserialize provider release metadata.", Url);

        string ProviderFileName = GithubLinks.ProviderRepos[GitID].FriendlyName + ".exe";
        if (!TryGetProviderAsset(CurrentRelease, ProviderFileName, out _, out string? ProviderDigest, out string? ChecksumUrl, out _)) {
            throw new ApiParsingException("The provider release does not expose an executable with authoritative SHA-256 metadata.", Url);
        }
        if (ProviderDigest is null) {
            if (ChecksumUrl.IsNullEmptyWhitespace()) throw new ApiParsingException("The provider release checksum URL is missing.", Url);
            string ChecksumText = await Program.HttpClient.DownloadStringTaskAsync(new Uri(ChecksumUrl!), UpdateToken.Token).ConfigureAwait(true);
            if (!TryParseSha256Checksum(ChecksumText, ProviderFileName, out ProviderDigest)) {
                throw new ApiParsingException("The provider release checksum manifest does not contain the expected executable.", ChecksumUrl!);
            }
        }
        CurrentRelease.ExecutableHash = ProviderDigest;

        return CurrentRelease;
    }
    #endregion
}