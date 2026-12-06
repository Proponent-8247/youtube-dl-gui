namespace youtube_dl_gui_updater;

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using murrty.controls;

internal partial class frmUpdater : Form {
    private const int MaxRetries = 5;
    private const int RetryDelay = 1_000;
    private const uint ParentMessageTimeoutMilliseconds = 2_000;
    private const string ApplicationDownloadUrl = "https://github.com/Proponent-8247/{0}/releases/download/{1}/{0}.exe";

    private UpdateData UpdateData;
    private Process ProgramProcess;
    private readonly ApplicationHandles ApplicationData;
    private readonly bool DownloadLatest = false;
    private bool WaitingForApplication;
    private bool UpdateDataAccepted;
    // Data transfer is one-shot; READY authorization is a separate state.
    // Denied READY must never allow a second WM_COPYDATA to mutate UpdateData.
    private bool UpdateReadyAcknowledged;
    // The WinForms event must own this task until its cancellation/rollback has
    // completed; no continuation may operate on a disposed updater form.
    private Task? UpdateWorkflow;
    private bool CloseWhenFinished;
#if DEBUG
    private static bool AuditIpcMode => Environment.GetEnvironmentVariable("YTDL_AUDIT_IPC") == "1";
    private static string AuditScenario => Environment.GetEnvironmentVariable("YTDL_AUDIT_IPC_SCENARIO") ?? string.Empty;
    private static void AuditWrite(string Value) {
        string PathValue = Environment.GetEnvironmentVariable("YTDL_AUDIT_IPC_UPDATER_RESULT");
        if (string.IsNullOrWhiteSpace(PathValue)) return;
        try { File.AppendAllText(PathValue, Value + Environment.NewLine); }
        catch (IOException) {
            // Antivirus or concurrent readers may transiently lock the
            // evidence file. Retry only the DEBUG diagnostic, not the update.
            for (int retry = 0; retry < 5; retry++) {
                Thread.Sleep(10);
                try { File.AppendAllText(PathValue, Value + Environment.NewLine); return; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { return; }
            }
        }
        catch (UnauthorizedAccessException) { }
    }

    // Real-process cancellation/crash fixtures pause with the actual file and
    // UI lifetimes still active. No such gate is compiled into Release.
    private static async Task AuditPauseAtPhaseAsync(string phase, CancellationToken cancellation) {
        if (!AuditIpcMode || (!AuditScenario.Equals("cancel-" + phase, StringComparison.Ordinal)
            && !AuditScenario.Equals("crash-" + phase, StringComparison.Ordinal))) return;
        AuditWrite(phase + "-pending=1");
        await Task.Delay(System.Threading.Timeout.Infinite, cancellation);
    }
#endif


    private frmUpdater() {
        InitializeComponent();
        LoadLanguage();

        ManagedHttpClient.UpdateSyncContext(SynchronizationContext.Current);
        lbUpdaterVersion.Text = Program.CurrentVersion.ToString();
        pbDownloadProgress.Style = ProgressBarStyle.Marquee;
    }
    public frmUpdater(ApplicationHandles? ApplicationData) : this() {
        if (ApplicationData is null || !ApplicationData.HasValue) {
            DownloadLatest = true;
            pbDownloadProgress.Text = "getting latest version...";
        }
        else {
            this.ApplicationData = ApplicationData.Value;
            ProgramProcess = Process.GetProcessById(this.ApplicationData.ProcessID);
            pbDownloadProgress.Text = "waiting for update data...";
        }
    }
    public frmUpdater(UpdateData? UpdateData) : this() {
        if (UpdateData is null || !UpdateData.HasValue) {
            DownloadLatest = true;
            pbDownloadProgress.Text = "getting latest version...";
        }
        else this.UpdateData = UpdateData.Value;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint WindowHandle, out uint ProcessId);

    private bool IsExpectedApplicationWindow(nint WindowHandle) {
        if (WindowHandle == 0 || ApplicationData.ProcessID <= 0
        || GetWindowThreadProcessId(WindowHandle, out uint ProcessId) == 0
        || ProcessId != (uint)ApplicationData.ProcessID) return false;
        return true;
    }

    private static bool IsSimpleExecutableName(string FileName) {
        if (string.IsNullOrWhiteSpace(FileName) || Path.IsPathRooted(FileName)
        || FileName.IndexOf('\\') >= 0 || FileName.IndexOf('/') >= 0
        || FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        return string.Equals(Path.GetFileName(FileName), FileName, StringComparison.Ordinal);
    }

    private static bool IsSha256(string Hash) => Hash?.Length == 64 && Hash.All(Uri.IsHexDigit);

    private bool TryGetExpectedApplicationPath(out string FileName) {
        FileName = null;
        if (ApplicationData.ProcessID <= 0) return false;
        try {
            using Process ExpectedProcess = Process.GetProcessById(ApplicationData.ProcessID);
            if (ExpectedProcess.HasExited) return false;
            string Candidate = ExpectedProcess.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(Candidate)) return false;
            FileName = Path.GetFullPath(Candidate);
            return FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                or System.ComponentModel.Win32Exception
                                or NotSupportedException or IOException) {
            return false;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e) {
        CancellationTokenSource Cancellation = Program.CancelToken;
        if (!Cancellation.IsCancellationRequested) Cancellation.Cancel();
        // WM_CLOSE sent by another process can be classified as TaskManagerClosing.
        // Both interactive close reasons require cooperative cancellation before disposal.
        if ((e.CloseReason == CloseReason.UserClosing || e.CloseReason == CloseReason.TaskManagerClosing) &&
            UpdateWorkflow is not null && !UpdateWorkflow.IsCompleted) {
            // Cancel, but keep controls alive until every async checkpoint and
            // transactional rollback has completed. frmUpdater_Shown closes later.
            CloseWhenFinished = true;
            e.Cancel = true;
        }
#if DEBUG
        if (AuditIpcMode) AuditWrite($"close-requested={e.CloseReason};deferred={e.Cancel};workflow={UpdateWorkflow?.Status}");
#endif
        base.OnFormClosing(e);
    }

    protected override void WndProc(ref Message m) {
        switch (m.Msg) {
            case CopyData.WM_COPYDATA: {
                if (UpdateDataAccepted || ApplicationData.MessageHandle == 0
                || m.WParam != ApplicationData.MessageHandle || m.LParam == IntPtr.Zero
                || !IsExpectedApplicationWindow(m.WParam)) {
                    m.Result = IntPtr.Zero;
                    break;
                }
                CopyDataStruct DataStruct;
                try { DataStruct = m.GetCopyDataStructure(); }
                catch { m.Result = IntPtr.Zero; break; }
                if (DataStruct.lpData == IntPtr.Zero || DataStruct.cbData != Marshal.SizeOf<UpdateData>()) {
                    m.Result = IntPtr.Zero;
                    break;
                }
                UpdateData Candidate = CopyData.GetParam<UpdateData>(m.LParam);
                if (!IsSimpleExecutableName(Candidate.FileName) || !IsSha256(Candidate.UpdateHash)
                || !TryGetExpectedApplicationPath(out string ExpectedApplicationPath)) {
                    m.Result = IntPtr.Zero;
                    break;
                }
                Candidate.UpdateHash = Candidate.UpdateHash.ToLowerInvariant();
                Candidate.FileName = ExpectedApplicationPath;
                UpdateData = Candidate;
                UpdateDataAccepted = true;
#if DEBUG
                if (AuditIpcMode) {
                    AuditWrite("accepted=1");
                    AuditWrite($"target={Candidate.FileName}");
                    AuditWrite($"version={Candidate.NewVersion}");
                    AuditWrite($"hash={Candidate.UpdateHash}");
                    AuditWrite($"app-pid={ApplicationData.ProcessID}");
                    AuditWrite($"updater-pid={Process.GetCurrentProcess().Id}");
                    AuditWrite($"ptr-size={IntPtr.Size}");
                    AuditWrite($"update-size={Marshal.SizeOf<UpdateData>()}");
                    AuditWrite($"copydata-size={Marshal.SizeOf<CopyDataStruct>()}");
                }
#endif
                // The parent is synchronously inside SendMessage(WM_COPYDATA).
                // Using SMTO_BLOCK here prevents the sender from dispatching the
                // nested WM_UPDATERREADY and can deadlock for the full timeout.
                // Permit reentrant send-message processing on the parent thread.
                bool readyDelivered = CopyData.TrySendMessageReentrantWithResult(
                    ApplicationData.MessageHandle, CopyData.WM_UPDATERREADY,
                    this.Handle, 0, ParentMessageTimeoutMilliseconds, out nint readyResult);
                bool readyAccepted = readyDelivered && readyResult == 1;
                // Do not clear UpdateDataAccepted when READY fails. A packet was
                // already accepted, and the one-shot target/hash freeze must
                // remain in force even if the parent rejects authorization.
                UpdateReadyAcknowledged = readyAccepted;
#if DEBUG
                if (AuditIpcMode) {
                    AuditWrite("ack-sent=1");
                    AuditWrite("ack-transport=" + (readyDelivered ? "1" : "0"));
                    AuditWrite("ack-accepted=" + (readyAccepted ? "1" : "0"));
                    if (AuditScenario.Equals("cancel", StringComparison.OrdinalIgnoreCase)) {
                        BeginInvoke((Action)(() => Program.CancelToken.Cancel()));
                    }
                }
#endif
                m.Result = IntPtr.Zero;
            } break;
            default: base.WndProc(ref m); break;
        }
    }

    // A single outer boundary covers every RunUpdate checkpoint, including
    // release lookup and the gap between parent-exit wait and replacement.
    // No exception may escape the async-void event into WinForms exception UI.
    private async Task RunUpdateSafelyAsync() {
        try {
            await RunUpdate();
        }
        catch (OperationCanceledException) when (Program.CancelToken.IsCancellationRequested) {
            Program.ExitCode = 1;
#if DEBUG
            if (AuditIpcMode) AuditWrite("cancelled=1");
#endif
        }
        catch (Exception ex) {
            Program.ExitCode = 1;
            if (!IsDisposed && !Disposing) {
                try { Log.ReportException(ex, "The updater failed outside the protected replacement phase.", this); }
                catch (Exception reportError) { Debug.WriteLine(reportError); }
            }
            else Debug.WriteLine(ex);
        }
    }

    private async void frmUpdater_Shown(object sender, EventArgs e) {
        if (UpdateWorkflow is not null) return;
        // Publish the lifetime gate before entering any synchronous work.
        // Native control calls can pump messages before the first await.
        var completion = new TaskCompletionSource<bool>();
        UpdateWorkflow = completion.Task;
        try { await RunUpdateSafelyAsync(); }
        finally { completion.TrySetResult(true); }
        if (CloseWhenFinished && !IsDisposed && !Disposing) {
            CloseWhenFinished = false;
            Close();
        }
    }

    private static string CreateUpdateDestinationPath(string applicationPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(applicationPath))!,
            $"update.{Process.GetCurrentProcess().Id}.{Guid.NewGuid():N}.part");

    // A receipt is written and flushed before either executable is moved.
    // It is crash-recovery provenance, not an authentication boundary against
    // an attacker already able to modify the installation directory.
    private const string ReceiptVersion = "YTDL-GUI-UPDATE-TRANSACTION-1";
    private const int MaxReceiptBytes = 16384;
    private sealed class ReplacementReceipt {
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

    private static bool PathPresent(string path) {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void RequireOrdinaryFile(string path) {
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

    private static bool MatchesApplicationHash(string path, string expected) =>
        IsDigest(expected) && PathPresent(path) &&
        string.Equals(HashApplicationFile(path, CancellationToken.None), expected, StringComparison.OrdinalIgnoreCase);

    private static bool ValidStagedName(string name) {
        string[] components = name.Split('.');
        return components.Length == 4 && components[0] == "update" &&
            int.TryParse(components[1], out int pid) && pid > 0 &&
            Guid.TryParseExact(components[2], "N", out _) && components[3] == "part";
    }

    private static ReplacementReceipt CreateReplacementReceipt(string applicationPath, string stagedPath,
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

    private static void AssertReceiptUnchanged(ReplacementReceipt receipt) {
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
    private static bool TryRestoreInterruptedBackup(string applicationPath) {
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
            or BadImageFormatException or FormatException or CryptographicException or System.Security.SecurityException
            or NotSupportedException) {
            Debug.WriteLine($"Updater preserved an ambiguous or unrecoverable transaction: {ex}");
            return false;
        }
    }

    private static void RollbackReplacement(ReplacementReceipt receipt) {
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

    private void LoadLanguage() {
        this.Text = Language.frmUpdater;
        lbUpdaterHeader.Text = Language.lbUpdaterHeader;
        lbUpdaterDetails.Text = Language.lbUpdaterDetails;
        pbDownloadProgress.Text = Language.pbDownloadProgressPreparing;
    }
    private async Task RunUpdate() {
        // Fail closed unless the successful launch path explicitly clears the exit code.
        Program.ExitCode = 1;
        CancellationToken Cancellation = Program.CancelToken.Token;
        Cancellation.ThrowIfCancellationRequested();

        // Check if the latest version needs to be downloaded.
        if (DownloadLatest) {
            await GetVersionFromGithub();
            Cancellation.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(UpdateData.FileName)) {
                Program.ExitCode = 1;
                return;
            }
        }

        // Wait for the main application to exit.
        if (ProgramProcess is not null) {
            try {
                await WaitForApplication();
            }
            catch (OperationCanceledException) {
#if DEBUG
                if (AuditIpcMode) {
                    AuditWrite("cancelled=1");
                    BeginInvoke((Action)Dispose);
                }
#endif
                return;
            }
            catch (Exception ex) {
                Log.ReportException(ex, "The updater could not wait for the main application to exit.", this);
                return;
            }
        }

#if DEBUG
        await AuditPauseAtPhaseAsync("after-parent", Cancellation);
#endif
        Cancellation.ThrowIfCancellationRequested();

        // Recover a recorded previous version before any network work.
        if (!TryRestoreInterruptedBackup(UpdateData.FileName)) {
            tmrForm.Stop();
            pbDownloadProgress.Style = ProgressBarStyle.Blocks;
            pbDownloadProgress.ProgressState = ProgressState.Error;
            pbDownloadProgress.Text = "An existing update transaction needs manual review. No unverified executable was deleted.";
#if DEBUG
            if (AuditIpcMode) {
                AuditWrite("recovery-refused=1");
                this.Dispose();
            }
#endif
            return;
        }

        // The temp path of the file.
        string UpdateDestination = CreateUpdateDestinationPath(UpdateData.FileName);

        // The URL that will be downloaded using the client
        string FileUrl = string.Format(ApplicationDownloadUrl, Language.ApplicationName, UpdateData.NewVersion.ToString());
#if DEBUG
        if (AuditIpcMode) {
            string AuditUrl = Environment.GetEnvironmentVariable("YTDL_AUDIT_UPDATE_URL");
            if (!string.IsNullOrWhiteSpace(AuditUrl)) FileUrl = AuditUrl;
        }
#endif

        ReplacementReceipt? Receipt = null;
        var downloadClient = Program.DownloadClient;

        try {
            Cancellation.ThrowIfCancellationRequested();
            // Never pre-delete the old backup: the preflight either restored the
            // sole surviving copy or rejected an ambiguous pre-existing sidecar.

            // Add the events.
            if (downloadClient is null) throw new InvalidOperationException("Updater download client is unavailable.");
            downloadClient.ProgressChanged += DownloadProgressChanged;
            downloadClient.DownloadComplete += DownloadCompleted;

            // Download the update.
#if DEBUG
            if (AuditIpcMode && AuditScenario.Equals("cancel-download", StringComparison.Ordinal))
                AuditWrite("download-pending=1");
#endif
            await GetUpdate(FileUrl, UpdateDestination);
            Cancellation.ThrowIfCancellationRequested();

            // Check the file size.
            if (new FileInfo(UpdateDestination).Length <= 512) {
                File.Delete(UpdateDestination);
                tmrForm.Stop();
                this.Text = this.Text.Trim('.');
                pbDownloadProgress.Style = ProgressBarStyle.Blocks;
                pbDownloadProgress.ProgressState = ProgressState.Error;
                pbDownloadProgress.Text = Language.pbDownloadProgressDownloadTooSmall;
                return;
            }

            if (string.IsNullOrWhiteSpace(UpdateData.UpdateHash)) {
                throw new CryptographicException("The selected release does not include a valid executable SHA-256 hash.");
            }

            // Verify the file hash.
            pbDownloadProgress.Text = "calculating new update hash...";
            await VerifyHash(FileUrl, UpdateDestination);
            Cancellation.ThrowIfCancellationRequested();

            // Hash consistency is necessary but not publisher authenticity.
            // Inspect the staged bytes before the live/backup names are changed.
            pbDownloadProgress.Text = "verifying application authenticity...";
            var trust = await Task.Run(() => {
                bool allowed = youtube_dl_gui.ExecutableTrust.VerifyApplicationRelease(
                    UpdateDestination, UpdateData.FileName, UpdateData.UpdateHash, out string detail);
                return (Allowed: allowed, Detail: detail);
            }, Cancellation);
            Cancellation.ThrowIfCancellationRequested();
            if (!trust.Allowed) throw new CryptographicException(trust.Detail);
            pbDownloadProgress.Text = trust.Detail;
            Debug.WriteLine(trust.Detail);
#if DEBUG
            if (AuditIpcMode) AuditWrite("application-trust=" + trust.Detail);
#endif

            // Persist exact old/new hashes before changing either live name.
            Receipt = await Task.Run(() => CreateReplacementReceipt(UpdateData.FileName,
                UpdateDestination, UpdateData.UpdateHash, Cancellation), Cancellation);
#if DEBUG
            await AuditPauseAtPhaseAsync("receipt-created", Cancellation);
#endif
            Cancellation.ThrowIfCancellationRequested();
            if (Receipt.OldHash != "-") {
                AssertReceiptUnchanged(Receipt);
                if (!MatchesApplicationHash(Receipt.Application, Receipt.OldHash))
                    throw new IOException("The prior application changed after recording its recovery hash.");
                File.Move(Receipt.Application, Receipt.Backup);
                if (!MatchesApplicationHash(Receipt.Backup, Receipt.OldHash))
                    throw new IOException("The prior application changed during the backup move.");
#if DEBUG
                await AuditPauseAtPhaseAsync("old-moved", Cancellation);
#endif
            }

            // Move the new update to the last location.
            Cancellation.ThrowIfCancellationRequested();
            AssertReceiptUnchanged(Receipt);
            if (!MatchesApplicationHash(Receipt.Staged, Receipt.NewHash))
                throw new CryptographicException("The staged executable changed before replacement.");
            File.Move(Receipt.Staged, Receipt.Application);
            if (!MatchesApplicationHash(Receipt.Application, Receipt.NewHash))
                throw new CryptographicException("The replacement executable changed during its move.");
#if DEBUG
            await AuditPauseAtPhaseAsync("new-moved", Cancellation);
            if (AuditIpcMode && AuditScenario.Equals("rollback", StringComparison.OrdinalIgnoreCase)) {
                AuditWrite("rollback-injected=1");
                throw new InvalidOperationException("Audit-only rollback injection.");
            }
            if (AuditIpcMode) {
                AuditWrite("replacement=1");
                Program.ExitCode = 0;
                this.DialogResult = DialogResult.OK;
                this.Dispose();
                return;
            }
#endif

            // Finally, run it.
            Cancellation.ThrowIfCancellationRequested();
            pbDownloadProgress.Value = pbDownloadProgress.Maximum;
            pbDownloadProgress.Style = ProgressBarStyle.Blocks;
            pbDownloadProgress.Text = Language.pbDownloadProgressDownloadFinishedLaunching;
            Process.Start(UpdateData.FileName);

            // Process.Start is not proof of application health. Retain
            // the old executable and durable receipt for explicit review
            // until an independently verified startup acknowledgement exists.
            Debug.WriteLine("Updater retained the prior application and recovery receipt pending health confirmation.");

            // Kill this process.
            Program.ExitCode = 0;
            this.DialogResult = DialogResult.OK;
            this.Dispose();
        }
        catch (OperationCanceledException) {
            try {
                if (Receipt is not null) RollbackReplacement(Receipt);
                else if (!PathPresent(UpdateData.FileName + ".update-state") && File.Exists(UpdateDestination)) {
                    RequireOrdinaryFile(UpdateDestination);
                    File.Delete(UpdateDestination);
                }
            }
            catch (Exception rollbackEx) { Debug.WriteLine($"Updater cancellation rollback failed: {rollbackEx}"); }
#if DEBUG
            if (AuditIpcMode) {
                AuditWrite("cancelled=1");
                this.Dispose();
            }
#endif
        }
        catch (Exception failure) {
            tmrForm.Stop();
            this.Text = this.Text.Trim('.');
            pbDownloadProgress.Style = ProgressBarStyle.Blocks;
            pbDownloadProgress.ProgressState = ProgressState.Error;
            pbDownloadProgress.Text = Language.pbDownloadProgressErrorProcessingDownload;

            try {
                if (Receipt is not null) RollbackReplacement(Receipt);
                else if (!PathPresent(UpdateData.FileName + ".update-state") && File.Exists(UpdateDestination)) {
                    RequireOrdinaryFile(UpdateDestination);
                    File.Delete(UpdateDestination);
                    pbDownloadProgress.Text = Language.pbDownloadProgressErrorDownloading;
                }
            }
            catch (Exception rollbackEx) {
                Log.ReportException(rollbackEx, "The update failed and the previous application version could not be restored.", this);
            }
            if (failure is CryptographicException) {
                pbDownloadProgress.Text = "Update verification failed: " + failure.Message;
                Debug.WriteLine(pbDownloadProgress.Text);
#if DEBUG
                if (AuditIpcMode) AuditWrite("trust-rejected=1");
#endif
            }
#if DEBUG
            if (AuditIpcMode) {
                AuditWrite("rollback=1");
                this.Dispose();
            }
#endif
        }
        finally {
            // The shared client can still have posted progress notifications.
            // Detach on every outcome, including pre-replacement refusal.
            if (downloadClient is not null) {
                downloadClient.ProgressChanged -= DownloadProgressChanged;
                downloadClient.DownloadComplete -= DownloadCompleted;
            }
        }
    }
    private async Task GetVersionFromGithub() {
        try {
            Program.CancelToken.Token.ThrowIfCancellationRequested();
#if DEBUG
            if (AuditIpcMode && AuditScenario.Equals("direct-fetch-cancel", StringComparison.OrdinalIgnoreCase)) {
                // Live WinForms regression: block exactly at the direct-mode
                // release lookup await until OnFormClosing cancels the token.
                AuditWrite("direct-fetch-pending=1");
                await Task.Delay(System.Threading.Timeout.Infinite, Program.CancelToken.Token);
                return;
            }
#endif
            UpdateData = await Github.GetUpdateData();
            Program.CancelToken.Token.ThrowIfCancellationRequested();
            Process RunningProcess = Process.GetProcessesByName(Language.ApplicationName).FirstOrDefault();
            if (RunningProcess != default)
                ProgramProcess = RunningProcess;
        }
        catch (OperationCanceledException) when (Program.CancelToken.IsCancellationRequested) { throw; }
        catch {
            if (!this.IsDisposed) pbDownloadProgress.Text = "could not get latest version.";
        }
    }
    private async Task WaitForApplication() {
        WaitingForApplication = true;
        try {
            Program.CancelToken.Token.ThrowIfCancellationRequested();

            // A transport-delivered WM_UPDATEDATAREQUEST is not proof that the
            // parent accepted the updater's identity. The parent can reject it
            // while its newly launched child PID has not yet been published.
            // Only receiving and validating WM_COPYDATA sets UpdateDataAccepted.
            // Retry that transient rejection with a strict overall deadline.
            Stopwatch requestTimer = Stopwatch.StartNew();
            while (!UpdateDataAccepted) {
                Program.CancelToken.Token.ThrowIfCancellationRequested();
                if (ProgramProcess.HasExited) {
                    throw new InvalidOperationException("The application exited before accepting updater data.");
                }
                _ = CopyData.TrySendMessageReentrant(
                    ApplicationData.MessageHandle,
                    CopyData.WM_UPDATEDATAREQUEST,
                    this.Handle,
                    0,
                    ParentMessageTimeoutMilliseconds);
                if (UpdateDataAccepted) break;
                if (requestTimer.ElapsedMilliseconds >= 2000) {
                    throw new TimeoutException("The main application did not authenticate the updater request within 2 seconds.");
                }
                await Task.Delay(100, Program.CancelToken.Token);
            }
            if (!UpdateReadyAcknowledged) {
                throw new InvalidOperationException(
                    "The main application never authenticated updater READY. Refusing executable replacement.");
            }
            pbDownloadProgress.Text = Language.pbDownloadProgressWaitingForClose;

            // Wait for the exit without terminating the main application when updater cancellation is requested.
            await Task.Run(() => {
                while (!ProgramProcess.WaitForExit(100)) {
                    Program.CancelToken.Token.ThrowIfCancellationRequested();
                }
            }, Program.CancelToken.Token);
        }
        finally {
            WaitingForApplication = false;
        }
    }
    private async Task GetUpdate(string FileUrl, string FileDestination) {
        // The progress bar has a max of 200. Half of it is used for the download progress.
        pbDownloadProgress.Invoke(() => {
            pbDownloadProgress.Style = ProgressBarStyle.Blocks;
            pbDownloadProgress.Value = 50;
        });

        // Delete the previous download part file, if it exists.
        if (File.Exists(FileDestination))
            File.Delete(FileDestination);

        // Set the style to blocks so progress can be reported.
        pbDownloadProgress.Invoke(() => {
            pbDownloadProgress.Style = ProgressBarStyle.Blocks;
            pbDownloadProgress.Text = "0%";
        });

        bool CanRetry;
        int Retries = 0;

        // Going to attempt 5 times to download the update.
        // Additionally allows retrying in case it errors.
        do {
            try {
                // zzz
                await Program.DownloadClient.DownloadFileTaskAsync(new Uri(FileUrl, UriKind.Absolute), FileDestination, Program.CancelToken.Token);
                CanRetry = false;
            }

            // zzz
            catch (Exception ex) {
                // Disposing a response on cancellation may surface an IO or
                // transport exception instead of OperationCanceledException.
                // Preserve the user cancellation before unwrapping it.
                Program.CancelToken.Token.ThrowIfCancellationRequested();
                while (ex.InnerException is not null)
                    ex = ex.InnerException;

                if (ex is ThreadAbortException or TaskCanceledException or OperationCanceledException)
                    throw ex;

                if (Retries != MaxRetries && (ex is not HttpException hex || (int)hex.StatusCode > 499)) {
                    await Task.Delay(RetryDelay, Program.CancelToken.Token);
                    Retries++;
                    CanRetry = true;
                    continue;
                }

                switch ((DialogResult)this.Invoke(() => Log.ReportException(ex, true, true, this))) {
                    case DialogResult.Abort: throw new OperationCanceledException("Abort requested");
                    case DialogResult.Retry: {
                        CanRetry = true;
                    } break;
                    default: throw;
                }
            }
        } while (CanRetry);

        // zzz
    }
    private static byte[] ComputeHashWithCancellation(Stream stream, CancellationToken cancellation) {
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

    private async Task VerifyHash(string Url, string FileName) {
        while (true) {
            Program.CancelToken.Token.ThrowIfCancellationRequested();
            pbDownloadProgress.Text = Language.pbDownloadProgressCalculatingHash;

            byte[] Data;
            CancellationToken cancellation = Program.CancelToken.Token;
            using (FileStream UpdateFileStream = File.OpenRead(FileName)) {
#if DEBUG
                await AuditPauseAtPhaseAsync("hash", cancellation);
#endif
                Data = await Task.Run(() => ComputeHashWithCancellation(UpdateFileStream, cancellation), cancellation);
            }
            cancellation.ThrowIfCancellationRequested();

            string ReceivedHash = BitConverter.ToString(Data).Replace("-", "").ToLowerInvariant();
            string ExpectedHash = UpdateData.UpdateHash.ToLowerInvariant();
            if (ReceivedHash == ExpectedHash) {
                return;
            }

            pbDownloadProgress.Invoke(() => {
                pbDownloadProgress.Text = Language.pbDownloadProgressHashNoMatch;
                pbDownloadProgress.ProgressState = ProgressState.Paused;
            });

            switch ((DialogResult)this.Invoke(() => MessageBox.Show(this, string.Format(Language.dlgUpdaterUpdatedVersionHashNoMatch, ExpectedHash, ReceivedHash), Language.ApplicationName, MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning))) {
                case DialogResult.Retry:
                    Program.CancelToken.Token.ThrowIfCancellationRequested();
                    File.Delete(FileName);
                    this.Invoke(() => {
                        tmrForm.Start();
                        pbDownloadProgress.Value = 50;
                        pbDownloadProgress.ProgressState = ProgressState.Normal;
                    });
                    await GetUpdate(Url, FileName);
                    continue;

                case DialogResult.Cancel:
                    throw new CryptographicException("The known hash of the file does not match the hash calculated by the updater.");
            }
        }
    }

    private void DownloadProgressChanged(object sender, DownloadProgressChangedEventArgs e) {
        if (this.IsDisposed || !this.IsHandleCreated) {
            return;
        }

        try {
            this.Invoke(() => {
                pbDownloadProgress.Value = (int)e.Percentage + 50;
                pbDownloadProgress.Text = e.Percentage.ToString();
            });
        }
        catch (InvalidOperationException) {
            // The updater can close after the handle check while a timer callback is being marshalled.
        }
    }
    private void DownloadCompleted(object sender, DownloadFinishedEventArgs e) {
        if (this.IsDisposed || !this.IsHandleCreated) {
            return;
        }

        try {
            pbDownloadProgress.Invoke(() => pbDownloadProgress.Text = "100%");
        }
        catch (InvalidOperationException) {
            // The updater can close after the handle check while completion is being marshalled.
        }
    }
    private void tmrForm_Tick(object sender, EventArgs e) {
        // This really is just for appearance.
        this.Text = this.Text.EndsWith("...") ? this.Text.Trim('.') : this.Text + ".";
    }
}