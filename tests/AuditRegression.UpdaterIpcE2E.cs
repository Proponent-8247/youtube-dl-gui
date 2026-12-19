using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

internal static partial class AuditRegression {
    // Evidence is appended by a live debug executable. A default ReadAllLines
    // handle denies concurrent writes and can cause its debug-only writer to
    // discard a marker on IOException. Never block that writer while polling.
    private static FileStream V011OpenEvidence(string path) {
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    private static Dictionary<string, string> V011ReadResult(string path) {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try {
            if (!File.Exists(path)) return values;
            using (var stream = V011OpenEvidence(path))
            using (var reader = new StreamReader(stream, Encoding.UTF8, true)) {
                string snapshot = reader.ReadToEnd();
                int end = snapshot.LastIndexOf('\n');
                if (end < 0) return values;
                // Ignore a trailing record until the writer finishes its line.
                foreach (string record in snapshot.Substring(0, end + 1).Split('\n')) {
                    string line = record.TrimEnd('\r');
                    int equals = line.IndexOf('=');
                    if (equals > 0) values[line.Substring(0, equals)] = line.Substring(equals + 1);
                }
            }
        }
        catch (IOException) { }
        return values;
    }

    private static string V011RequireValue(Dictionary<string, string> values, string key, string owner) {
        string value;
        Require(values.TryGetValue(key, out value), "Missing " + owner + " evidence '" + key + "': " + V011Describe(values));
        return value;
    }

    private static void V011EvidencePollingDoesNotBlockAppendOrAcceptPartialRecords() {
        string path = Path.Combine(Path.GetTempPath(), "v011-evidence-" + Guid.NewGuid().ToString("N") + ".txt");
        try {
            File.WriteAllText(path, "first=1" + Environment.NewLine, Encoding.UTF8);
            using (FileStream polling = V011OpenEvidence(path)) {
                File.AppendAllText(path, "second=2" + Environment.NewLine, Encoding.UTF8);
                File.AppendAllText(path, "terminal=par", Encoding.UTF8);
                var partial = V011ReadResult(path);
                Equal("1", V011RequireValue(partial, "first", "fixture"));
                Equal("2", V011RequireValue(partial, "second", "fixture"));
                Require(!partial.ContainsKey("terminal"), "Polling accepted a partial terminal record");
                File.AppendAllText(path, "tial" + Environment.NewLine, Encoding.UTF8);
                Equal("partial", V011RequireValue(V011ReadResult(path), "terminal", "fixture"));
            }
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    private static string V011Describe(Dictionary<string, string> values) {
        if (values == null || values.Count == 0) return "<none>";
        return string.Join(", ", values.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key + "=" + pair.Value));
    }

    private static Dictionary<string, string> V011WaitFor(string path, string key, int timeoutMilliseconds) {
        Dictionary<string, string> values = null;
        PumpUntil(() => {
            values = V011ReadResult(path);
            return values.ContainsKey(key);
        }, timeoutMilliseconds, "Timed out waiting for updater IPC evidence: " + key);
        return values;
    }

    private static Dictionary<string, string> V011WaitForOutcome(V011Scenario state, string successKey, int timeoutMilliseconds, params string[] failureKeys) {
        Dictionary<string, string> values = null;
        string terminalFailure = null;
        bool updaterExited = false;
        PumpUntil(() => {
            values = V011ReadResult(state.UpdaterResult);
            if (values.ContainsKey(successKey)) return true;
            foreach (string failureKey in failureKeys) {
                if (values.ContainsKey(failureKey)) {
                    terminalFailure = failureKey;
                    return true;
                }
            }
            try {
                if (state.Updater != null && state.Updater.HasExited) {
                    updaterExited = true;
                    return true;
                }
            }
            catch (InvalidOperationException) { }
            return false;
        }, timeoutMilliseconds, "Timed out waiting for updater IPC terminal evidence: " + successKey +
            "; updater=" + V011Describe(V011ReadResult(state.UpdaterResult)) +
            "; main=" + V011Describe(V011ReadResult(state.MainResult)));

        if (terminalFailure != null) {
            throw new Exception("Updater reached unexpected terminal state '" + terminalFailure + "' while waiting for '" + successKey +
                "'. Updater evidence: " + V011Describe(values) + "; main evidence: " + V011Describe(V011ReadResult(state.MainResult)));
        }
        if (updaterExited && !values.ContainsKey(successKey)) {
            throw new Exception("Updater exited before recording '" + successKey + "'. Updater evidence: " + V011Describe(values) +
                "; main evidence: " + V011Describe(V011ReadResult(state.MainResult)));
        }
        return values;
    }

    private static string V011Sha256(byte[] data) {
        using (SHA256 sha = SHA256.Create()) {
            return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }
    }

    private static void V011Kill(Process process) {
        if (process == null) return;
        try {
            if (!process.HasExited) {
                process.Kill();
                process.WaitForExit(5000);
            }
        }
        catch { }
    }

    private static int V011FaultMainPid;
    private static int V011FaultUpdaterPid;
    private static string V011FaultRoot;

    private static bool V011ProcessSurvives(int pid) {
        try {
            using (Process process = Process.GetProcessById(pid)) return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    private sealed class V011Scenario : IDisposable {
        internal string Root;
        internal string AppPath;
        internal string MainResult;
        internal string UpdaterResult;
        internal string OriginalHash;
        internal string PayloadHash;
        internal byte[] Payload;
        internal Process Main;
        internal Process Updater;
        internal LoopbackResponse Server;

        public void Dispose() {
            V011Kill(Updater);
            // The updater may have been launched but the factory may have thrown
            // before attaching its Process wrapper. Verify the executable path
            // before terminating a PID found in the fixture's own result file.
            if (Updater == null && !string.IsNullOrEmpty(MainResult) &&
                !string.IsNullOrEmpty(Root)) {
                int pid;
                Dictionary<string, string> values = V011ReadResult(MainResult);
                string recorded;
                if (values.TryGetValue("updater-pid", out recorded) &&
                    int.TryParse(recorded, out pid) && pid > 0) {
                    try {
                        using (Process orphan = Process.GetProcessById(pid)) {
                            string expected = Path.GetFullPath(Path.Combine(Root, "youtube-dl-gui-updater.exe"));
                            string actual = Path.GetFullPath(orphan.MainModule.FileName);
                            if (string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                                V011Kill(orphan);
                        }
                    }
                    catch (Exception) {
                        // A child that already exited may be absent; cleanup remains best-effort.
                    }
                }
            }
            // A fault can occur before the child's PID is published. Kill the
            // process tree, not only the parent, to avoid orphaned updater windows.
            StopHarnessProcess(Main);
            if (Updater != null) Updater.Dispose();
            if (Main != null) Main.Dispose();
            if (Server != null) Server.Dispose();
            if (!string.IsNullOrEmpty(Root)) {
                try { Directory.Delete(Root, true); } catch { }
            }
        }
    }

    private static V011Scenario V011Start(string scenario, bool servePayload,
        bool failAfterUpdaterPid = false, int identityPublicationDelayMs = 0,
        bool failAfterListenerCreation = false, bool stallPayload = false) {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(App.Location), "..", "..", ".."));
        string debugApp = Path.Combine(root, "youtube-dl-gui", "bin", "Debug", "youtube-dl-gui.exe");
        string debugUpdater = Path.Combine(root, "youtube-dl-gui-updater", "bin", "Debug", "youtube-dl-gui-updater.exe");
        Require(File.Exists(debugApp), "Debug application executable is unavailable for V011");
        Require(File.Exists(debugUpdater), "Debug updater executable is unavailable for V011");

        var state = new V011Scenario();
        try {
        state.Root = Path.Combine(Environment.CurrentDirectory, "v011-" + scenario + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(state.Root);
        state.AppPath = Path.Combine(state.Root, "youtube-dl-gui-\u03bb.exe");
        string updaterPath = Path.Combine(state.Root, "youtube-dl-gui-updater.exe");
        File.Copy(debugApp, state.AppPath);
        File.Copy(debugUpdater, updaterPath);
        state.OriginalHash = FileSha256(state.AppPath);
        // Actual unsigned application PE with a distinct digest; the
        // production authenticity gate must execute even in DEBUG IPC tests.
        state.Payload = File.ReadAllBytes(debugApp).Concat(
            Encoding.ASCII.GetBytes("AUDIT-UPDATE-" + Guid.NewGuid().ToString("N"))).ToArray();
        if (scenario == "wrong-application" || scenario == "recover-then-reject")
            state.Payload = File.ReadAllBytes(debugUpdater);
        state.PayloadHash = V011Sha256(state.Payload);
        state.MainResult = Path.Combine(state.Root, "main-result.txt");
        state.UpdaterResult = Path.Combine(state.Root, "updater-result.txt");
        if (servePayload) state.Server = new LoopbackResponse(200, state.Payload, null, stallPayload, "/youtube-dl-gui.exe");
        if (failAfterListenerCreation) {
            V011FaultRoot = state.Root;
            throw new InvalidOperationException("Injected V011 setup failure after listener creation");
        }

        var start = new ProcessStartInfo(state.AppPath, "--audit-updater-ipc");
        start.UseShellExecute = false;
        start.WorkingDirectory = state.Root;
        start.EnvironmentVariables["YTDL_AUDIT_IPC"] = "1";
        start.EnvironmentVariables["YTDL_AUDIT_IPC_SCENARIO"] = scenario;
        if (identityPublicationDelayMs > 0)
            start.EnvironmentVariables["YTDL_AUDIT_IPC_DELAY_IDENTITY_MS"] =
                identityPublicationDelayMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.EnvironmentVariables["YTDL_AUDIT_IPC_HASH"] = state.PayloadHash;
        start.EnvironmentVariables["YTDL_AUDIT_IPC_MAIN_RESULT"] = state.MainResult;
        start.EnvironmentVariables["YTDL_AUDIT_IPC_UPDATER_RESULT"] = state.UpdaterResult;
        start.EnvironmentVariables["YTDL_AUDIT_UPDATER_PATH"] = updaterPath;
        start.EnvironmentVariables["YTDL_AUDIT_UPDATE_URL"] = servePayload ? state.Server.Uri.AbsoluteUri : "http://127.0.0.1:1/not-used.exe";
        state.Main = Process.Start(start);
        Require(state.Main != null, "Actual debug application process did not start");

        Dictionary<string, string> mainValues;
        try {
            // On Windows runners a newly copied signed/unsigned EXE can spend
            // significant time in process loader/AV scanning before managed
            // Main executes. That is distinct from the IPC handshake deadline.
            // Observe the earliest Main marker with its own bounded startup
            // deadline rather than misclassifying it as a handshake deadlock.
            PumpUntil(() => state.Main.HasExited ||
                V011ReadResult(state.MainResult).ContainsKey("bootstrap-entered"),
                25000, "Debug application never reached its entrypoint");
            Require(V011ReadResult(state.MainResult).ContainsKey("bootstrap-entered"),
                "Debug application exited before its first startup marker");
            mainValues = V011WaitFor(state.MainResult, "updater-pid", 10000);
        }
        catch (Exception ex) {
            throw new InvalidOperationException(
                "Updater launch did not publish PID; parent-pid=" + state.Main.Id +
                "; parent=" + V011Describe(V011ReadResult(state.MainResult)) +
                "; updater=" + V011Describe(V011ReadResult(state.UpdaterResult)) +
                "; parent-exited=" + state.Main.HasExited, ex);
        }
        int updaterPid;
        Require(int.TryParse(mainValues["updater-pid"], out updaterPid) && updaterPid > 0, "Actual updater process id was not recorded");
        if (failAfterUpdaterPid) {
            V011FaultMainPid = state.Main.Id;
            V011FaultUpdaterPid = updaterPid;
            V011FaultRoot = state.Root;
            throw new InvalidOperationException("Injected V011 startup failure after updater PID");
        }
        state.Updater = Process.GetProcessById(updaterPid);
        return state;
        }
        catch {
            // Covers failures in binary copy, listener startup, process launch,
            // PID evidence and Process attachment BEFORE caller ownership begins.
            state.Dispose();
            throw;
        }
    }

    private static void ActualUpdaterExecutablesExchangeBoundPacket() {
        using (V011Scenario state = V011Start("success", true)) {
            Dictionary<string, string> main = V011WaitFor(state.MainResult, "ack", 10000);
            PumpUntil(() => state.Server.Sent.WaitOne(0) || state.Updater.HasExited, 10000,
                "Actual updater never requested the loopback payload; updater=" + V011Describe(V011ReadResult(state.UpdaterResult)) +
                "; main=" + V011Describe(V011ReadResult(state.MainResult)));
            Require(state.Server.Error == null, "Loopback payload fixture failed: " + state.Server.Error);
            Dictionary<string, string> updater = V011WaitForOutcome(state, "replacement", 15000, "rollback", "cancelled");
            Require(state.Main.WaitForExit(10000), "Actual application did not exit after updater acknowledgement");
            Require(state.Updater.WaitForExit(10000), "Actual updater did not exit after replacement");
            Equal(0, state.Main.ExitCode);
            // Terminal markers can be observed before all buffered evidence is
            // readable. Both owners have exited: assert their final snapshots.
            main = V011ReadResult(state.MainResult);
            updater = V011ReadResult(state.UpdaterResult);
            // The updater Process is attached with GetProcessById because production launches it.
            // Its clean exit is proven by WaitForExit plus the updater-owned replacement evidence;
            // Process.ExitCode is not portable for a Process object that this harness did not start.
            Equal("1", V011RequireValue(main, "pipe-peer-verified", "main"));
            Equal("1", V011RequireValue(updater, "accepted", "updater"));
            Equal("1", V011RequireValue(updater, "ack-sent", "updater"));
            Equal("1", V011RequireValue(updater, "ack-transport", "updater"));
            Equal("1", V011RequireValue(updater, "ack-accepted", "updater"));
            Require(V011RequireValue(updater, "target", "updater").EndsWith("youtube-dl-gui-\u03bb.exe", StringComparison.Ordinal), "Unicode application filename was not preserved through live IPC");
            Equal("9.8.7-6", V011RequireValue(updater, "version", "updater"));
            Equal(state.PayloadHash, V011RequireValue(updater, "hash", "updater"));
            Equal(state.Main.Id.ToString(), V011RequireValue(updater, "app-pid", "updater"));
            Equal(state.Updater.Id.ToString(), V011RequireValue(updater, "updater-pid", "updater"));
            Equal("1", V011RequireValue(main, "pipe-protocol", "main"));
            Equal("1", V011RequireValue(updater, "pipe-protocol", "updater"));
            Equal(state.PayloadHash, FileSha256(state.AppPath));
            Require(V011RequireValue(updater, "application-trust", "updater").Contains("publisher not authenticated"),
                "Unsigned compatibility path was not explicitly classified");
        }
    }

    private static void ActualUpdaterRejectsWrongAssemblyEvenWithMatchingReleaseHash() {
        using (V011Scenario state = V011Start("wrong-application", true)) {
            V011WaitFor(state.MainResult, "ack", 10000);
            Dictionary<string, string> updater = V011WaitForOutcome(state, "rollback", 20000,
                "cancelled", "replacement");
            Require(state.Main.WaitForExit(10000), "Parent did not exit after acknowledgement");
            Require(state.Updater.WaitForExit(10000), "Updater did not exit after authenticity refusal");
            updater = V011ReadResult(state.UpdaterResult);
            Equal("1", V011RequireValue(updater, "trust-rejected", "updater"));
            Require(!updater.ContainsKey("replacement"), "Unrelated executable was installed");
            Equal(state.OriginalHash, FileSha256(state.AppPath));
            Require(!File.Exists(state.AppPath + ".old"), "Refused release changed backup state");
            Equal(0, Directory.GetFiles(state.Root, "update.*.part").Length);
        }
    }

    private static void ActualUpdaterRecoversPriorTransactionBeforeRejectedRedownload() {
        Type form = LoadUpdaterAssembly().GetType("youtube_dl_gui_updater.frmUpdater", true);
        using (V011Scenario state = V011Start("recover-then-reject", true)) {
            V011WaitFor(state.MainResult, "ack", 10000);
            V011WaitFor(state.UpdaterResult, "after-parent-pending", 15000);
            Require(state.Main.WaitForExit(10000), "Parent did not exit before recovery fixture");
            string staged = (string)Call(form, null, "CreateUpdateDestinationPath", state.AppPath);
            File.Copy(state.AppPath, staged);
            File.AppendAllText(staged, "prior interrupted update", new UTF8Encoding(false));
            Call(form, null, "CreateReplacementReceipt", state.AppPath, staged, FileSha256(staged), CancellationToken.None);
            File.Move(state.AppPath, state.AppPath + ".old");
            Require(!File.Exists(state.AppPath), "Fixture did not produce an interrupted transaction");
            File.WriteAllText(state.UpdaterResult + ".resume", "ready");
            Dictionary<string, string> updater = V011WaitForOutcome(state, "rollback", 25000,
                "cancelled", "replacement", "recovery-refused");
            Require(state.Updater.WaitForExit(10000), "Updater did not exit after rejected redownload");
            updater = V011ReadResult(state.UpdaterResult);
            Equal("1", V011RequireValue(updater, "recovery-complete", "updater"));
            Equal("1", V011RequireValue(updater, "trust-rejected", "updater"));
            Require(!updater.ContainsKey("replacement"), "Rejected redownload was installed");
            Equal(state.OriginalHash, FileSha256(state.AppPath));
            Require(!File.Exists(state.AppPath + ".old"), "Restored backup was not retired");
            Require(!File.Exists(state.AppPath + ".update-state"), "Restored receipt was not retired");
            Equal(0, Directory.GetFiles(state.Root, "update.*.part").Length);
        }
    }

    private static void ActualUpdaterCancellationLeavesApplicationUntouched() {
        using (V011Scenario state = V011Start("cancel", false)) {
            Dictionary<string, string> main = V011WaitFor(state.MainResult, "ack", 10000);
            Dictionary<string, string> updater = V011WaitForOutcome(state, "cancelled", 10000, "rollback", "replacement");
            Require(state.Updater.WaitForExit(10000), "Actual updater did not exit after cancellation");
            Require(!state.Main.HasExited, "Cancellation unexpectedly terminated the application under test");
            main = V011ReadResult(state.MainResult);
            updater = V011ReadResult(state.UpdaterResult);
            Equal("1", V011RequireValue(main, "pipe-peer-verified", "main"));
            Equal("1", V011RequireValue(updater, "accepted", "updater"));
            Equal(state.OriginalHash, FileSha256(state.AppPath));
            Require(!File.Exists(state.AppPath + ".old"), "Cancellation left an application backup sidecar");
            Require(Directory.GetFiles(state.Root, "update.*.part").Length == 0, "Cancellation left an update partial file");
        }
    }

    private static void ActualUpdaterRollbackRestoresApplication() {
        using (V011Scenario state = V011Start("rollback", true)) {
            V011WaitFor(state.MainResult, "ack", 10000);
            PumpUntil(() => state.Server.Sent.WaitOne(0) || state.Updater.HasExited, 10000,
                "Rollback updater never requested the loopback payload; updater=" + V011Describe(V011ReadResult(state.UpdaterResult)) +
                "; main=" + V011Describe(V011ReadResult(state.MainResult)));
            Require(state.Server.Error == null, "Rollback loopback payload fixture failed: " + state.Server.Error);
            Dictionary<string, string> updater = V011WaitForOutcome(state, "rollback", 15000, "cancelled", "replacement");
            Require(state.Main.WaitForExit(10000), "Actual application did not exit for rollback scenario");
            Require(state.Updater.WaitForExit(10000), "Actual updater did not exit after rollback");
            updater = V011ReadResult(state.UpdaterResult);
            Equal("1", V011RequireValue(updater, "rollback-injected", "updater"));
            Equal(state.OriginalHash, FileSha256(state.AppPath));
            Require(!File.Exists(state.AppPath + ".old"), "Rollback left the old application sidecar behind");
            Require(!File.Exists(state.AppPath + ".update-state"), "Rollback left a transaction receipt behind");
            Require(Directory.GetFiles(state.Root, "update.*.part").Length == 0, "Rollback left an update partial file");
        }
    }

    private static void UpdaterRestartNeverDiscardsSoleRecoveryExecutable() {
        string repo = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(App.Location), "..", "..", ".."));
        string appExe = Path.Combine(repo, "youtube-dl-gui", "bin", "Debug", "youtube-dl-gui.exe");
        string updaterExe = Path.Combine(repo, "youtube-dl-gui-updater", "bin", "Debug", "youtube-dl-gui-updater.exe");
        Require(File.Exists(appExe) && File.Exists(updaterExe), "Updater recovery fixtures were not built");
        Assembly assembly = Assembly.LoadFrom(updaterExe);
        Type form = assembly.GetType("youtube_dl_gui_updater.frmUpdater", true);
        MethodInfo recover = form.GetMethod("TryRestoreInterruptedBackup", BindingFlags.NonPublic | BindingFlags.Static);
        Require(recover != null, "Standalone updater has no crash-recovery preflight");
        string scratch = Path.Combine(Path.GetTempPath(), "updater-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try {
            string live = Path.Combine(scratch, "youtube-dl-gui.exe");
            string backup = live + ".old";
            byte[] valid = File.ReadAllBytes(appExe);
            // A legacy/unowned application-shaped backup is not sufficient
            // proof of ownership. Preserve it rather than promoting it.
            File.WriteAllBytes(backup, valid);
            Equal(false, recover.Invoke(null, new object[] { live }));
            Require(!File.Exists(live) && valid.SequenceEqual(File.ReadAllBytes(backup)),
                "Unowned application-shaped backup was promoted or modified");
            File.Move(backup, live);
            string staged = (string)Call(form, null, "CreateUpdateDestinationPath", live);
            File.WriteAllBytes(staged, valid.Concat(Encoding.ASCII.GetBytes("NEW")).ToArray());
            Call(form, null, "CreateReplacementReceipt", live, staged, FileSha256(staged), CancellationToken.None);
            File.Move(live, backup);
            Equal(true, recover.Invoke(null, new object[] { live }));
            Require(File.Exists(live) && !File.Exists(backup) &&
                valid.SequenceEqual(File.ReadAllBytes(live)),
                "Updater failed to restore the only recoverable previous application");
            Require(!File.Exists(live + ".update-state") && !File.Exists(staged),
                "Restored transaction retained its owned receipt or staged executable");
            // A subsequent network failure cannot delete the recovered executable.
            Require(valid.SequenceEqual(File.ReadAllBytes(live)), "Recovered executable was modified");

            // Crash after a new file became live, or a pre-existing unrelated backup:
            // both files must survive for deliberate review rather than auto-deletion.
            byte[] unowned = Encoding.UTF8.GetBytes("UNOWNED USER BACKUP - NEVER REMOVE");
            File.WriteAllBytes(backup, unowned);
            Equal(false, recover.Invoke(null, new object[] { live }));
            Require(unowned.SequenceEqual(File.ReadAllBytes(backup)) &&
                valid.SequenceEqual(File.ReadAllBytes(live)),
                "Updater replaced or destroyed an ambiguous pre-existing backup");
            File.Delete(live);
            Equal(false, recover.Invoke(null, new object[] { live }));
            Require(!File.Exists(live) && unowned.SequenceEqual(File.ReadAllBytes(backup)),
                "Updater promoted unrelated or corrupt backup data into an executable");
            File.Delete(backup);
            Equal(true, recover.Invoke(null, new object[] { live }));
        }
        finally { try { Directory.Delete(scratch, true); } catch { } }
    }

    private static void UpdaterEarlyConnectionWaitsForAuthenticatedHandshake() {
        // Delay the parent's acceptance of an early connection. The one-use pipe
        // must wait for the retained child process identity, rather than admitting
        // data or authorizing shutdown based on connection/delivery alone.
        using (V011Scenario state = V011Start("success", true, false, 4000)) {
            Dictionary<string, string> early = V011WaitFor(state.MainResult, "identity-delay-complete", 10000);
            Equal("1", early["identity-delay-complete"]);
            Dictionary<string, string> updater = V011WaitForOutcome(state, "replacement", 20000,
                "rollback", "cancelled");
            Dictionary<string, string> main = V011WaitFor(state.MainResult, "pipe-peer-verified", 10000);
            Require(state.Main.WaitForExit(10000), "Parent did not complete after retried accepted handshake");
            Require(state.Updater.WaitForExit(10000), "Updater did not exit after retried accepted handshake");
            main = V011ReadResult(state.MainResult);
            updater = V011ReadResult(state.UpdaterResult);
            Equal("1", V011RequireValue(main, "pipe-peer-verified", "main"));
            Equal("1", V011RequireValue(updater, "accepted", "updater"));
            Equal("1", V011RequireValue(updater, "ack-sent", "updater"));
            Equal("1", V011RequireValue(updater, "ack-transport", "updater"));
            Equal("1", V011RequireValue(updater, "ack-accepted", "updater"));
            Equal(state.PayloadHash, FileSha256(state.AppPath));
        }
    }

    private static void ActualUpdaterRejectsForgedWindowMessagesBeforeAuthenticatedPipe() {
        using (V011Scenario state = V011Start("forged-window", true)) {
            Dictionary<string, string> main = V011WaitFor(state.MainResult, "pipe-accept-pending", 10000);
            Dictionary<string, string> updater = V011WaitFor(state.UpdaterResult, "updater-window", 10000);
            IntPtr parentWindow = new IntPtr(long.Parse(V011RequireValue(main, "app-window", "main"),
                System.Globalization.CultureInfo.InvariantCulture));
            IntPtr childWindow = new IntPtr(long.Parse(V011RequireValue(updater, "updater-window", "updater"),
                System.Globalization.CultureInfo.InvariantCulture));
            // This harness is a third process. Supply the real parent's HWND
            // and a valid-format packet while the genuine pipe is paused.
            Equal(IntPtr.Zero, SendLegacyUpdatePacket(childWindow, parentWindow,
                UpdatePacket("other.exe", new string('a', 64))));
            object[] ready = { parentWindow, 0x1002, childWindow, IntPtr.Zero, (uint)2000, IntPtr.Zero };
            Equal(true, Call(T("youtube_dl_gui_shared.CopyData"), null, "TrySendMessageReentrantWithResult", ready));
            Equal(IntPtr.Zero, ready[5]);
            Require(!V011ReadResult(state.UpdaterResult).ContainsKey("accepted"),
                "Forged packet was accepted before the authenticated pipe exchange");
            Require(!V011ReadResult(state.MainResult).ContainsKey("ack") && !state.Main.HasExited,
                "Forged READY authorized parent shutdown");
            File.WriteAllText(state.MainResult + ".resume-ipc", "continue");
            V011WaitForOutcome(state, "replacement", 20000, "rollback", "cancelled");
            Require(state.Main.WaitForExit(10000), "Authentic parent did not complete shutdown");
            Require(state.Updater.WaitForExit(10000), "Authentic update did not finish");
            Equal(state.PayloadHash, FileSha256(state.AppPath));
            Equal("1", V011RequireValue(V011ReadResult(state.MainResult), "pipe-peer-verified", "main"));
            Equal("1", V011RequireValue(V011ReadResult(state.UpdaterResult), "ack-accepted", "updater"));
        }
    }

    private static void UpdaterScenarioFactoryDisposesPrelaunchServerOnFailure() {
        V011FaultRoot = null;
        bool observed = false;
        try { V011Start("success", true, false, 0, true); }
        catch (InvalidOperationException ex) {
            observed = ex.Message.Contains("Injected V011 setup failure after listener creation");
        }
        Require(observed, "Scenario startup did not exercise listener-before-launch failure");
        Require(!string.IsNullOrEmpty(V011FaultRoot), "Failure did not record its scenario root");
        Require(!Directory.Exists(V011FaultRoot),
            "Updater IPC prelaunch failure leaked its listener-owned scenario files");
    }

    private static void UpdaterScenarioFactoryDisposesAfterPartialStartup() {
        V011FaultMainPid = 0;
        V011FaultUpdaterPid = 0;
        V011FaultRoot = null;
        try {
            V011Start("cancel", false, true);
            throw new Exception("V011 startup fault injection did not trigger");
        }
        catch (InvalidOperationException ex) {
            Require(ex.Message.Contains("Injected V011 startup failure"),
                "Unexpected startup fault, not the controlled injection: " + ex);
        }
        Require(V011FaultMainPid > 0 && V011FaultUpdaterPid > 0 &&
            !string.IsNullOrEmpty(V011FaultRoot), "Fault injection did not start both live processes");
        Require(!V011ProcessSurvives(V011FaultMainPid),
            "Partially constructed V011 left its main application process running");
        Require(!V011ProcessSurvives(V011FaultUpdaterPid),
            "Partially constructed V011 left its updater child process running");
        Require(!Directory.Exists(V011FaultRoot),
            "Partially constructed V011 leaked its scenario files after cleanup");
    }


    private static void ActualUpdaterCloseAtPhase(string phase) {
        bool download = phase == "download";
        using (V011Scenario state = V011Start("cancel-" + phase, phase != "after-parent",
                stallPayload: download)) {
            V011WaitFor(state.MainResult, "ack", 10000);
            V011WaitFor(state.UpdaterResult, phase + "-pending", 25000);
            Require(state.Main.WaitForExit(10000), "Parent has not exited at " + phase);
            if (download) {
                Require(state.Server.Sent.WaitOne(5000), "Download fixture did not send its partial response");
                PumpUntil(() => Directory.GetFiles(state.Root, "update.*.part").Any(path => new FileInfo(path).Length > 0),
                    5000, "Real download did not write staged bytes");
            }
            string backup = state.AppPath + ".old";
            if (phase == "old-moved") {
                Require(!File.Exists(state.AppPath), "Old-moved fixture did not reach the actual rename");
                Equal(state.OriginalHash, FileSha256(backup));
            }
            else if (phase == "new-moved") {
                Equal(state.PayloadHash, FileSha256(state.AppPath));
                Equal(state.OriginalHash, FileSha256(backup));
            }
            else Equal(state.OriginalHash, FileSha256(state.AppPath));
            state.Updater.Refresh();
            Require(!state.Updater.HasExited && state.Updater.CloseMainWindow(),
                "Could not close actual updater window at " + phase);
            V011WaitForOutcome(state, "cancelled", 15000, "rollback", "replacement", "thread-exception");
            Require(state.Updater.WaitForExit(10000), "Updater did not finish after closing at " + phase);
            var result = V011ReadResult(state.UpdaterResult);
            Equal("1", V011RequireValue(result, "exit-code", "updater"));
            Require(!result.ContainsKey("thread-exception") && !result.ContainsKey("replacement"),
                "Unexpected terminal state at " + phase + ": " + V011Describe(result));
            Equal(state.OriginalHash, FileSha256(state.AppPath));
            Require(!File.Exists(backup), "Cancellation left a backup after restoring original at " + phase);
            Require(!File.Exists(state.AppPath + ".update-state"), "Cancellation left a receipt after restoring original at " + phase);
            Equal(0, Directory.GetFiles(state.Root, "update.*.part").Length);
        }
    }

    private static void ActualUpdaterCrashPreservesRecoveryStateAtMoveBoundaries() {
        Type form = LoadUpdaterAssembly().GetType("youtube_dl_gui_updater.frmUpdater", true);
        foreach (string phase in new[] { "receipt-created", "old-moved", "new-moved" }) {
            using (V011Scenario state = V011Start("crash-" + phase, true)) {
                V011WaitFor(state.MainResult, "ack", 10000);
                V011WaitFor(state.UpdaterResult, phase + "-pending", 25000);
                Require(state.Main.WaitForExit(10000), "Parent did not exit for crash fixture");
                string backup = state.AppPath + ".old";
                if (phase == "receipt-created") {
                    Equal(state.OriginalHash, FileSha256(state.AppPath));
                    Require(!File.Exists(backup), "Receipt was not durable before old move");
                }
                else Equal(state.OriginalHash, FileSha256(backup));
                Require(File.Exists(state.AppPath + ".update-state"), "Durable recovery receipt missing before termination");
                Require(!state.Updater.HasExited, "Updater exited before hard termination");
                state.Updater.Kill();
                Require(state.Updater.WaitForExit(10000), "Hard-terminated updater still running");
                // No cooperative finally or rollback ran: inspect crash residue
                // before invoking the actual Release recovery preflight.
                if (phase == "receipt-created") {
                    Equal(true, Call(form, null, "TryRestoreInterruptedBackup", state.AppPath));
                    Equal(state.OriginalHash, FileSha256(state.AppPath));
                    Require(!File.Exists(state.AppPath + ".update-state"), "Pre-move crash receipt not cleared after recovery");
                    Equal(0, Directory.GetFiles(state.Root, "update.*.part").Length);
                }
                else if (phase == "old-moved") {
                    Require(!File.Exists(state.AppPath), "Crash-before-new-live unexpectedly restored old");
                    Equal(1, Directory.GetFiles(state.Root, "update.*.part").Length);
                    Equal(true, Call(form, null, "TryRestoreInterruptedBackup", state.AppPath));
                    Equal(state.OriginalHash, FileSha256(state.AppPath));
                    Require(!File.Exists(backup), "Recovered original retained its old filename");
                    Require(!File.Exists(state.AppPath + ".update-state"), "Recovered receipt was not cleared");
                    Equal(0, Directory.GetFiles(state.Root, "update.*.part").Length);
                }
                else {
                    Equal(state.PayloadHash, FileSha256(state.AppPath));
                    Equal(false, Call(form, null, "TryRestoreInterruptedBackup", state.AppPath));
                    Equal(state.PayloadHash, FileSha256(state.AppPath));
                    Equal(state.OriginalHash, FileSha256(backup));
                }
            }
        }
    }

    private static void ActualMainStartupConfirmsRecordedUpdate() {
        Type recovery = T("youtube_dl_gui.UpdateTransactionRecovery");
        foreach (bool deleteBackup in new[] { false, true }) {
            string root = Path.Combine(Path.GetTempPath(), "actual-update-startup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Process child = null;
            try {
                string live = Path.Combine(root, "youtube-dl-gui.exe");
                File.Copy(App.Location, live);
                string oldHash = FileSha256(live);
                string staged = Path.Combine(root, "update." + Process.GetCurrentProcess().Id + "." + Guid.NewGuid().ToString("N") + ".part");
                File.Copy(live, staged);
                File.AppendAllText(staged, "audit startup candidate", new UTF8Encoding(false));
                string newHash = FileSha256(staged);
                Call(recovery, null, "CreateReplacementReceipt", live, staged, newHash, CancellationToken.None);
                File.Move(live, live + ".old");
                File.Move(staged, live);
                File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"),
                    "[youtube-dl-gui]\r\nfirstTime=False\r\n" +
                    "[General]\r\nCheckForUpdatesOnLaunch=False\r\nAutoUpdateYoutubeDl=False\r\n" +
                    "DeleteUpdaterOnStartup=False\r\nDeleteBackupOnStartup=" + deleteBackup + "\r\n");
                // This is the ordinary real executable entry point and actual
                // main-form Shown handler, not the updater IPC test entry point.
                child = Process.Start(new ProcessStartInfo(live) { UseShellExecute = false, WorkingDirectory = root });
                Require(child != null, "Could not launch replacement application");
                var watch = Stopwatch.StartNew();
                while (File.Exists(live + ".update-state") && !child.HasExited && watch.ElapsedMilliseconds < 20000)
                    Thread.Sleep(50);
                Require(!child.HasExited, "Replacement application exited before startup confirmation");
                Require(!File.Exists(live + ".update-state"), "Actual main startup did not confirm its recorded executable");
                Require(!File.Exists(live + ".old"), "Actual main startup left a fixed backup name");
                Equal(newHash, FileSha256(live));
                string[] retained = Directory.GetFiles(root, "youtube-dl-gui.exe.old.retained.*");
                Equal(deleteBackup ? 0 : 1, retained.Length);
                if (!deleteBackup) Equal(oldHash, FileSha256(retained.Single()));
            }
            finally {
                if (child != null) {
                    StopHarnessProcess(child);
                    child.Dispose();
                }
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }

    private static void UpdaterStartupRetiresOnlyMatchingOwnedBackup() {
        Type form = LoadUpdaterAssembly().GetType("youtube_dl_gui_updater.frmUpdater", true);
        Type recovery = T("youtube_dl_gui.UpdateTransactionRecovery");
        foreach (bool deleteBackup in new[] { false, true }) {
            string root = Path.Combine(Path.GetTempPath(), "update-startup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try {
                string live = Path.Combine(root, "youtube-dl-gui.exe"), backup = live + ".old";
                string marker = live + ".update-state";
                File.Copy(App.Location, live);
                string oldHash = FileSha256(live);
                File.Copy(live, backup);
                Equal(false, Call(recovery, null, "TryConfirmStartedApplication", live, deleteBackup));
                Equal(oldHash, FileSha256(backup)); // legacy .old is never removed
                File.Delete(backup);
                string staged = (string)Call(form, null, "CreateUpdateDestinationPath", live);
                File.Copy(live, staged);
                File.AppendAllText(staged, "new startup fixture", new UTF8Encoding(false));
                string newHash = FileSha256(staged);
                Call(form, null, "CreateReplacementReceipt", live, staged, newHash, CancellationToken.None);
                Equal(false, Call(recovery, null, "TryConfirmStartedApplication", live, deleteBackup));
                File.Move(live, backup);
                File.Move(staged, live);
                byte[] receipt = File.ReadAllBytes(marker);
                File.AppendAllText(marker, "corrupt", new UTF8Encoding(false));
                Equal(false, Call(recovery, null, "TryConfirmStartedApplication", live, deleteBackup));
                Equal(oldHash, FileSha256(backup));
                Equal(newHash, FileSha256(live));
                File.WriteAllBytes(marker, receipt);
                // The receipt and both executable hashes are now consistent.
                Equal(true, Call(recovery, null, "TryConfirmStartedApplication", live, deleteBackup));
                Equal(newHash, FileSha256(live));
                Require(!File.Exists(marker) && !File.Exists(backup), "Fixed transaction names were not retired");
                string[] retained = Directory.GetFiles(root, "youtube-dl-gui.exe.old.retained.*");
                Equal(deleteBackup ? 0 : 1, retained.Length);
                if (!deleteBackup) Equal(oldHash, FileSha256(retained.Single()));
                Equal(true, Call(form, null, "TryRestoreInterruptedBackup", live));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
    }

    private static void RunV011Tests() {
        Test("V011.UpdaterStartupRetiresOnlyMatchingOwnedBackup", UpdaterStartupRetiresOnlyMatchingOwnedBackup);
        Test("V011.ActualMainStartupConfirmsRecordedUpdate", ActualMainStartupConfirmsRecordedUpdate);
        foreach (string phase in new[] { "after-parent", "download", "hash", "receipt-created", "old-moved", "new-moved" }) {
            string captured = phase;
            Test("V011.ActualUpdaterCloseAtPhase." + captured, () => ActualUpdaterCloseAtPhase(captured));
        }
        Test("V011.ActualUpdaterCrashPreservesRecoveryStateAtMoveBoundaries", ActualUpdaterCrashPreservesRecoveryStateAtMoveBoundaries);
        Test("V011.EvidencePollingDoesNotBlockAppendOrAcceptPartialRecords", V011EvidencePollingDoesNotBlockAppendOrAcceptPartialRecords);
        Test("V011.ActualUpdaterExecutablesExchangeBoundPacket", ActualUpdaterExecutablesExchangeBoundPacket);
        Test("V011.ActualUpdaterRejectsWrongAssemblyEvenWithMatchingReleaseHash", ActualUpdaterRejectsWrongAssemblyEvenWithMatchingReleaseHash);
        Test("V011.ActualUpdaterRecoversPriorTransactionBeforeRejectedRedownload", ActualUpdaterRecoversPriorTransactionBeforeRejectedRedownload);
        Test("V011.ActualUpdaterCancellationLeavesApplicationUntouched", ActualUpdaterCancellationLeavesApplicationUntouched);
        Test("V011.ActualUpdaterRollbackRestoresApplication", ActualUpdaterRollbackRestoresApplication);
        Test("V011.UpdaterRestartNeverDiscardsSoleRecoveryExecutable", UpdaterRestartNeverDiscardsSoleRecoveryExecutable);
        Test("V011.UpdaterScenarioFactoryDisposesAfterPartialStartup", UpdaterScenarioFactoryDisposesAfterPartialStartup);
        Test("V011.UpdaterScenarioFactoryDisposesPrelaunchServerOnFailure", UpdaterScenarioFactoryDisposesPrelaunchServerOnFailure);
        Test("V011.UpdaterEarlyConnectionWaitsForAuthenticatedHandshake", UpdaterEarlyConnectionWaitsForAuthenticatedHandshake);
        Test("SECURITY.ActualUpdaterRejectsForgedWindowMessagesBeforeAuthenticatedPipe", ActualUpdaterRejectsForgedWindowMessagesBeforeAuthenticatedPipe);
    }
}
