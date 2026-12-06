using System;
using System.Reflection;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static void UpdaterAsyncCloseWaitsForCancellationAndCatchesOuterErrors() {
        Assembly updater = LoadUpdaterAssembly();
        Type program = updater.GetType("youtube_dl_gui_updater.Program", true);
        Type updaterForm = updater.GetType("youtube_dl_gui_updater.frmUpdater", true);
        object previousToken = program.GetProperty("CancelToken", All).GetValue(null, null);
        int previousExit = (int)program.GetProperty("ExitCode", All).GetValue(null, null);
        using (CancellationTokenSource token = new CancellationTokenSource()) {
            Form form = null;
            try {
                Set(program, null, "CancelToken", token);
                Set(program, null, "ExitCode", 0);
                form = (Form)Activator.CreateInstance(updaterForm, true);
                var blocked = new TaskCompletionSource<bool>();
                Field(form, "UpdateWorkflow", blocked.Task);

                var request = new FormClosingEventArgs(CloseReason.UserClosing, false);
                Call(updaterForm, form, "OnFormClosing", request);
                Require(request.Cancel && token.IsCancellationRequested,
                    "User-initiated close disposed updater while its task was still active");
                Require((bool)Field(form, "CloseWhenFinished"),
                    "Pending updater close did not arm a close-after-cancellation gate");

                blocked.SetResult(true);
                var completedClose = new FormClosingEventArgs(CloseReason.UserClosing, false);
                Call(updaterForm, form, "OnFormClosing", completedClose);
                Require(!completedClose.Cancel,
                    "Completed updater workflow still prevented normal form closure");
            }
            finally {
                if (form != null) form.Dispose();
                Set(program, null, "CancelToken", previousToken);
                Set(program, null, "ExitCode", previousExit);
            }
        }

        using (CancellationTokenSource cancelled = new CancellationTokenSource()) {
            cancelled.Cancel();
            Form form = null;
            try {
                Set(program, null, "CancelToken", cancelled);
                Set(program, null, "ExitCode", 0);
                form = (Form)Activator.CreateInstance(updaterForm, true);
                Task safeRun = (Task)Call(updaterForm, form, "RunUpdateSafelyAsync");
                Require(safeRun.Wait(2000),
                    "Pre-cancelled updater task escaped its protected outer lifetime");
                Equal(1, program.GetProperty("ExitCode", All).GetValue(null, null));
            }
            finally {
                if (form != null) form.Dispose();
                Set(program, null, "CancelToken", previousToken);
                Set(program, null, "ExitCode", previousExit);
            }
        }
    }
    private static void UpdaterDirectFetchCloseCancelsWithoutUiException() {
        // Execute the real Debug updater with its normal initialization and
        // WinForms message pump. In-process forms corrupt shared harness state.
        string root = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(App.Location), "..", "..", ".."));
        string updaterExe = Path.Combine(root, "youtube-dl-gui-updater",
            "bin", "Debug", "youtube-dl-gui-updater.exe");
        Require(File.Exists(updaterExe), "Debug updater binary missing");
        string fixture = Path.Combine(Path.GetTempPath(),
            "updater-direct-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        string evidence = Path.Combine(fixture, "updater-result.txt");
        Process child = null;
        try {
            var start = new ProcessStartInfo(updaterExe, "--audit-direct-fetch-cancel") {
                UseShellExecute = false,
                WorkingDirectory = fixture
            };
            start.EnvironmentVariables["YTDL_AUDIT_IPC"] = "1";
            start.EnvironmentVariables["YTDL_AUDIT_IPC_SCENARIO"] = "direct-fetch-cancel";
            start.EnvironmentVariables["YTDL_AUDIT_IPC_UPDATER_RESULT"] = evidence;
            child = Process.Start(start);
            Require(child != null, "Could not start real direct-mode updater");
            PumpUntil(() => child.HasExited ||
                V011ReadResult(evidence).ContainsKey("direct-fetch-pending"),
                25000, "Updater did not reach the pending release await");
            string prior = V011Describe(V011ReadResult(evidence));
            Require(prior.Contains("direct-fetch-pending=1") && !child.HasExited,
                "Updater exited before pending release await; evidence=" + prior);
            Require(child.CloseMainWindow(), "Could not close the updater's actual window");
            PumpUntil(() => child.HasExited, 10000,
                "Updater did not finish cooperative cancellation after close");
            Require(child.WaitForExit(1000), "Updater process did not fully terminate");
            string result = V011Describe(V011ReadResult(evidence));
            Equal(1, child.ExitCode);
            Require(result.Contains("cancelled=1"),
                "Updater ended without cancellation evidence: " + result);
            Require(!result.Contains("thread-exception="),
                "Updater escaped cancellation into the UI handler: " + result);
            Require(!result.Contains("replacement=1"),
                "Canceled updater unexpectedly replaced application bytes");
        }
        finally {
            StopHarnessProcess(child);
            if (child != null) child.Dispose();
            try { Directory.Delete(fixture, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class CancelOnReadStream : MemoryStream {
        private readonly CancellationTokenSource cancellation;
        internal int Reads;
        internal CancelOnReadStream(byte[] bytes, CancellationTokenSource cancellation) : base(bytes) {
            this.cancellation = cancellation;
        }
        public override int Read(byte[] buffer, int offset, int count) {
            int read = base.Read(buffer, offset, count);
            Reads++;
            cancellation.Cancel();
            return read;
        }
    }

    private static void UpdaterHashLoopAndReleaseJsonHonorCancellation() {
        Assembly updater = LoadUpdaterAssembly();
        Type form = updater.GetType("youtube_dl_gui_updater.frmUpdater", true);
        byte[] bytes = new byte[200000];
        using (var token = new CancellationTokenSource())
        using (var stream = new CancelOnReadStream(bytes, token)) {
            Throws<OperationCanceledException>(() =>
                Call(form, null, "ComputeHashWithCancellation", stream, token.Token));
            Equal(1, stream.Reads);
        }
        using (MemoryStream stream = new MemoryStream(bytes))
        using (var sha = System.Security.Cryptography.SHA256.Create()) {
            byte[] expected = sha.ComputeHash(bytes);
            byte[] actual = (byte[])Call(form, null, "ComputeHashWithCancellation", stream, CancellationToken.None);
            Equal(Convert.ToBase64String(expected), Convert.ToBase64String(actual));
        }
        Type serializer = updater.GetType("youtube_dl_gui_updater.Serializer", true);
        MethodInfo method = serializer.GetMethod("JsonDeserializeAsync", All).MakeGenericMethod(typeof(string));
        using (var cancellation = new CancellationTokenSource()) {
            cancellation.Cancel();
            Task task = (Task)method.Invoke(null, new object[] { "\"fixture\"", cancellation.Token });
            PumpUntil(() => task.IsCompleted, 2000, "Precancelled JSON parse did not finish");
            Require(task.IsCanceled, "Precancelled release JSON parse was not cancelled");
        }
    }

}
