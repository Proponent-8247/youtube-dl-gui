using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

internal static partial class AuditRegression {
    private static ProcessStartInfo Fixture(string mode, string pidFile) {
        return new ProcessStartInfo(Self, "--fixture " + mode + " " + Escape(pidFile)) { UseShellExecute = false, CreateNoWindow = true };
    }
    private static object RunOwned(ProcessStartInfo info, CancellationToken token, int timeout, int limit) {
        return Call(T("murrty.controls.OwnedProcess"), null, "Run", info, token, timeout, limit);
    }
    private static void WriteFixtureIdentity(string path) {
        // Keep the temporary component short for deeply nested fixture roots.
        string temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetRandomFileName());
        bool owned = false;
        try {
            using (Process current = Process.GetCurrentProcess())
            using (FileStream stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                owned = true;
                string image = System.Reflection.Assembly.GetExecutingAssembly().Location;
                using (StreamWriter writer = new StreamWriter(stream))
                    writer.Write(current.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" +
                        current.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + image);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
            owned = false;
        }
        catch (Exception ex) {
            Console.Error.WriteLine("Fixture identity publication failed: " + ex);
            throw;
        }
        finally { if (owned && File.Exists(temp)) File.Delete(temp); }
    }

    private static void AssertGone(string file) {
        Require(File.Exists(file), "The fixture did not record its process identity");
        using (Process child = OpenFixture(file)) {
            if (child == null) return;
            bool exited = child.WaitForExit(5000);
            if (!exited) {
                try { child.Kill(); child.WaitForExit(5000); } catch (InvalidOperationException) { }
            }
            Require(exited, "Owned fixture process survived cleanup: " + child.Id);
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, System.Text.StringBuilder name, ref int length);

    private static Process OpenFixture(string file) {
        string[] identity = File.ReadAllText(file).Split('|');
        int pid;
        long started;
        if (identity.Length != 3 || !int.TryParse(identity[0], out pid) || pid <= 0 ||
            !long.TryParse(identity[1], out started) || started <= 0 || !Path.IsPathRooted(identity[2]))
            throw new InvalidDataException("Invalid fixture process identity: " + file);
        Process child;
        try { child = Process.GetProcessById(pid); } catch (ArgumentException) { return null; }
        bool owned = false;
        try {
            // Cache a real handle before checking creation time or terminating.
            IntPtr handle = child.Handle;
            if (child.HasExited || child.StartTime.ToUniversalTime().Ticks != started) return null;
            var name = new System.Text.StringBuilder(32768);
            int length = name.Capacity;
            // Unlike MainModule, this does not read another process's memory
            // and works across x86/x64. An ambiguous identity is never killed.
            if (!QueryFullProcessImageName(handle, 0, name, ref length)) {
                int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                if (child.HasExited) return null;
                throw new Win32Exception(error);
            }
            if (!string.Equals(name.ToString(), identity[2], StringComparison.OrdinalIgnoreCase)) return null;
            owned = true;
            return child;
        }
        catch (InvalidOperationException) { return null; } // Exited before a handle was acquired.
        finally { if (!owned) child.Dispose(); }
    }

    private static void KillFixture(string file) {
        if (!File.Exists(file)) return;
        using (Process child = OpenFixture(file)) {
            if (child == null || child.HasExited) return;
            try { child.Kill(); }
            catch (InvalidOperationException) { }
            Require(child.WaitForExit(5000), "Owned fixture survived forced cleanup: " + file);
        }
    }

    private static void FixtureIdentityRejectsReusedPid() {
        string file = Path.Combine(Environment.CurrentDirectory, "identity-" + Guid.NewGuid().ToString("N") + ".pid");
        string stale = file + ".stale";
        using (Process sentinel = Process.Start(Fixture("hang", file))) {
            try {
                PumpUntil(() => File.Exists(file), 5000, "Identity sentinel never started");
                using (Process owned = OpenFixture(file)) {
                    Require(owned != null, "Genuine fixture identity was rejected");
                    Equal(sentinel.Id, owned.Id);
                }
                File.WriteAllText(stale, sentinel.Id + "|" + (sentinel.StartTime.ToUniversalTime().Ticks - 1) + "|" + Self);
                KillFixture(stale);
                Require(!sentinel.HasExited, "Same-image lifetime mismatch killed an unrelated process");
                using (Process unrelated = Process.Start(new ProcessStartInfo(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), "/d /q /c pause") {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
                    })) {
                    try {
                        File.WriteAllText(stale, unrelated.Id + "|" + unrelated.StartTime.ToUniversalTime().Ticks + "|" + Self);
                        KillFixture(stale);
                        Require(!unrelated.HasExited, "Different executable was killed by a fixture marker");
                    }
                    finally { StopHarnessProcess(unrelated); }
                }
                try {
                    AssertGone(file);
                    throw new Exception("A surviving owned process was accepted");
                }
                catch (Exception e) {
                    Require(e.Message.StartsWith("Owned fixture process survived cleanup:", StringComparison.Ordinal),
                        "Surviving-process oracle did not report the expected failure: " + e);
                }
                Require(sentinel.WaitForExit(5000), "Surviving fixture was not cleaned up");
            }
            finally {
                StopHarnessProcess(sentinel);
                File.Delete(file);
                File.Delete(stale);
            }
        }
    }

    private static void AbortProbe(bool ffprobe) {
        string file = Path.Combine(Environment.CurrentDirectory, ffprobe ? "probe-local.pid" : "probe-remote.pid");
        string media = Path.Combine(Environment.CurrentDirectory, "fixture.media");
        File.WriteAllText(media, "not a real media library");
        Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "hang");
        Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", file);
        Set(T("youtube_dl_gui.Verification"), null, "FFprobePath", Self);
        Exception fault = null;
        Thread worker = new Thread(() => {
            try {
                Type type = T(ffprobe ? "youtube_dl_gui.FfprobeData" : "youtube_dl_gui.YoutubeDlData");
                MethodInfo method = type.GetMethod("GenerateData", All, null, new[] { typeof(string), typeof(string).MakeByRefType() }, null);
                method.Invoke(null, new object[] { ffprobe ? media : "https://example.invalid/video", null });
            }
            catch (ThreadAbortException) { }
            catch (Exception e) { fault = e; }
        });
        worker.IsBackground = true;
        try {
            worker.Start();
            var clock = Stopwatch.StartNew();
            while (!File.Exists(file) && worker.IsAlive && clock.ElapsedMilliseconds < 10000) Thread.Sleep(20);
            Require(File.Exists(file), "Probe did not start: " + fault);
            worker.Abort();
            Require(worker.Join(12000), "Probe worker survived cancellation");
            AssertGone(file);
        }
        finally {
            if (worker.IsAlive) worker.Abort();
            KillFixture(file);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", null);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", null);
        }
    }
    private static void ProviderMetadataFailureIsControlled() {
        Type type = T("youtube_dl_gui.YoutubeDlData"), verification = T("youtube_dl_gui.Verification");
        object oldPath = verification.GetProperty("YoutubeDlPath", All).GetValue(null, null);
        string oldMode = Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE");
        string oldPid = Environment.GetEnvironmentVariable("YTDL_AUDIT_PID_FILE");
        string file = Path.Combine(Environment.CurrentDirectory, "metadata-" + Guid.NewGuid().ToString("N") + ".pid");
        string url = "https://example.invalid/video";
        try {
            Set(verification, null, "YoutubeDlPath", Self);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", file);
            foreach (string entrypoint in new[] { "GenerateData", "GeneratePlaylist" }) {
                foreach (string mode in new[] { "metadata-truncated", "metadata-plain", "metadata-trailing", "metadata-valid", "metadata-empty", "metadata-failed", "metadata-null-entry", "metadata-null-format" }) {
                    File.Delete(file);
                    Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", mode);
                    object[] args = { url, null, CancellationToken.None, null };
                    object data = Call(type, null, entrypoint, args);
                    AssertGone(file);
                    if (mode == "metadata-valid") {
                        Require(data != null, "Valid provider JSON was rejected");
                        Equal("fixture", Get(data, "Title"));
                        Equal(url, Get(data, "URL"));
                    } else {
                        Equal(null, data);
                        if (mode == "metadata-empty") Equal(null, args[3]);
                        else Require(!string.IsNullOrEmpty((string)args[3]), "Raw provider diagnostics were lost");
                    }
                }
                File.Delete(file);
                Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "hang");
                using (var cancellation = new CancellationTokenSource()) {
                    cancellation.CancelAfter(750);
                    Throws<OperationCanceledException>(() => Call(type, null, entrypoint, url, null, cancellation.Token, null));
                    AssertGone(file);
                }
            }
        }
        finally {
            KillFixture(file);
            File.Delete(file);
            Set(verification, null, "YoutubeDlPath", oldPath);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", oldMode);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", oldPid);
        }
    }

    private static void MetadataProxyAndFfprobeRespectBoundaries() {
        Type verification = T("youtube_dl_gui.Verification"), downloads = T("youtube_dl_gui.Downloads");
        Type provider = T("youtube_dl_gui.YoutubeDlData"), probe = T("youtube_dl_gui.FfprobeData");
        object oldProvider = verification.GetProperty("YoutubeDlPath", All).GetValue(null, null);
        object oldProbe = verification.GetProperty("FFprobePath", All).GetValue(null, null);
        FieldInfo[] fields = Array.ConvertAll(new[] { "fUseProxy", "fProxyType", "fProxyIP", "fProxyPort" },
            name => downloads.GetField(name, All));
        object[] prior = Array.ConvertAll(fields, field => field.GetValue(null));
        string oldMode = Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE");
        string oldPid = Environment.GetEnvironmentVariable("YTDL_AUDIT_PID_FILE");
        string marker = Path.Combine(Environment.CurrentDirectory, "metadata-boundary-" + Guid.NewGuid().ToString("N"));
        string media = marker + ".media";
        try {
            Set(verification, null, "YoutubeDlPath", Self);
            Set(verification, null, "FFprobePath", Self);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", marker);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "metadata-proxy");
            fields[0].SetValue(null, true);
            fields[1].SetValue(null, 1);
            fields[2].SetValue(null, "127.0.0.1 --");
            fields[3].SetValue(null, "8080");
            foreach (string entrypoint in new[] { "GenerateData", "GeneratePlaylist" }) {
                Equal(null, Call(provider, null, entrypoint, "https://example.invalid/video", null, CancellationToken.None, null));
                Require(!File.Exists(marker), "Invalid metadata proxy launched provider");
            }
            fields[2].SetValue(null, "[::1]");
            foreach (string entrypoint in new[] { "GenerateData", "GeneratePlaylist" }) {
                Require(Call(provider, null, entrypoint, "https://example.invalid/video", null, CancellationToken.None, null) != null,
                    "Valid IPv6 proxy failed metadata probe");
                AssertGone(marker);
                File.Delete(marker);
            }
            File.WriteAllText(media, "fixture");
            foreach (string mode in new[] { "probe-valid", "probe-failed", "probe-null", "metadata-trailing" }) {
                Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", mode);
                object[] args = { media, CancellationToken.None, null };
                object result = Call(probe, null, "GenerateData", args);
                AssertGone(marker);
                File.Delete(marker);
                Equal(mode == "probe-valid", result != null);
                Require(!string.IsNullOrEmpty((string)args[2]), "FFprobe raw diagnostic output was lost");
            }
        }
        finally {
            KillFixture(marker);
            File.Delete(marker);
            File.Delete(media);
            for (int i = 0; i < fields.Length; i++) fields[i].SetValue(null, prior[i]);
            Set(verification, null, "YoutubeDlPath", oldProvider);
            Set(verification, null, "FFprobePath", oldProbe);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", oldMode);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", oldPid);
        }
    }

    private static int RunRootExitFixture(string pidFile) {
        Thread.Sleep(250);
        using (Process child = Process.Start(new ProcessStartInfo(Self,
            "--fixture tree \"" + pidFile + ".child\"") {
                UseShellExecute = false, CreateNoWindow = true
            })) {
            Stopwatch clock = Stopwatch.StartNew();
            while (!File.Exists(pidFile + ".child.child") && clock.ElapsedMilliseconds < 4000)
                Thread.Sleep(25);
            return File.Exists(pidFile + ".child.child") ? 0 : 6;
        }
    }

    private static void RootExitedNoJobCleanup() {
        string file = Path.Combine(Environment.CurrentDirectory, "root-exit-" + Guid.NewGuid().ToString("N") + ".pid");
        string sentinelFile = file + ".sentinel";
        Type ownership = T("murrty.controls.ProcessOwnership");
        DateTime start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime end = start.AddSeconds(2), snapshot = end.AddSeconds(4);
        Equal(true, Call(ownership, null, "IsWithinParentLifetime", start.AddSeconds(1), start, end, snapshot));
        Equal(false, Call(ownership, null, "IsWithinParentLifetime", end.AddTicks(1), start, end, snapshot));
        Equal(false, Call(ownership, null, "IsWithinParentLifetime", start.AddTicks(-1), start, end, snapshot));
        Equal(false, Call(ownership, null, "IsWithinParentLifetime", snapshot.AddTicks(1), start, snapshot.AddSeconds(5), snapshot));
        using (Process sentinel = Process.Start(Fixture("hang", sentinelFile))) {
            try {
                PumpUntil(() => File.Exists(sentinelFile), 5000, "Unrelated sentinel did not start");
                Exception churnFault = null;
                Thread churn = new Thread(() => {
                    try {
                        Stopwatch clock = Stopwatch.StartNew();
                        while (!File.Exists(file + ".child.child") && clock.ElapsedMilliseconds < 5000) Thread.Sleep(20);
                        for (int i = 0; i < 40; i++) {
                            using (Process transient = Process.Start(new ProcessStartInfo(Self, "--fixture exit") {
                                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
                            })) {
                                Require(WaitForHarnessChild(transient, 3000), "Unrelated churn process hung");
                                Equal(7, transient.ExitCode);
                            }
                        }
                    }
                    catch (Exception ex) { churnFault = ex; }
                }) { IsBackground = true };
                churn.Start();
                try {
                    Throws<TimeoutException>(() => Call(T("murrty.controls.OwnedProcess"), null, "RunCore",
                        Fixture("root-exit", file), CancellationToken.None, 6000, 4096, false));
                }
                finally { Require(churn.Join(30000), "Unrelated PID churn did not finish"); }
                if (churnFault != null) throw churnFault;
                AssertGone(file);
                AssertGone(file + ".child");
                AssertGone(file + ".child.child");
                Require(!sentinel.HasExited, "No-job cleanup killed an unrelated process");
            }
            finally {
                KillFixture(file + ".child.child");
                KillFixture(file + ".child");
                KillFixture(file);
                KillFixture(sentinelFile);
                foreach (string suffix in new[] { "", ".child", ".child.child", ".sentinel" })
                    File.Delete(file + suffix);
            }
        }
    }

    static partial void RunProcessTests() {
        // This console harness has no WinForms message pump. Keep probe logging from
        // synchronously dispatching to the hidden global log form on the test thread.
        Call(T("murrty.logging.Log"), null, "DisableLogging");
        Test("METADATA.ProviderJsonFailureIsControlled", ProviderMetadataFailureIsControlled);
        Test("METADATA.ProxyAndFfprobeRespectBoundaries", MetadataProxyAndFfprobeRespectBoundaries);
        Test("D007.YoutubeProbeAbortStopsRoot", () => AbortProbe(false));
        Test("D007.FfprobeAbortStopsRoot", () => AbortProbe(true));
        Test("D007.OwnedRunnerClosesStdin", () => {
            object result = RunOwned(Fixture("stdin", "stdin.pid"), CancellationToken.None, 5000, 4096);
            Equal("EOF", Get(result, "StandardOutput"));
            Equal(0, Get(result, "ExitCode"));
        });
        Test("D007.OwnedRunnerPreservesExitAndError", () => {
            object result = RunOwned(Fixture("exit", "exit.pid"), CancellationToken.None, 5000, 4096);
            Equal(7, Get(result, "ExitCode")); Equal("fixture failure", Get(result, "StandardError"));
        });
        Test("D007.OwnedRunnerTimeoutStopsRoot", () => {
            string file = "timeout.pid";
            try { Throws<TimeoutException>(() => RunOwned(Fixture("hang", file), CancellationToken.None, 750, 4096)); AssertGone(file); }
            finally { KillFixture(file); }
        });
        Test("D007.OwnedRunnerCancellationStopsRoot", () => {
            string file = "cancel.pid";
            try {
                using (var cancellation = new CancellationTokenSource()) {
                    cancellation.CancelAfter(750);
                    Throws<OperationCanceledException>(() => RunOwned(Fixture("hang", file), cancellation.Token, 10000, 4096));
                }
                AssertGone(file);
            }
            finally { KillFixture(file); }
        });
        Test("D007.PreCancelledProbeNeverStarts", () => {
            string file = "pre-cancel.pid";
            using (var cancellation = new CancellationTokenSource()) {
                cancellation.Cancel();
                Throws<OperationCanceledException>(() => RunOwned(Fixture("hang", file), cancellation.Token, 10000, 4096));
            }
            Require(!File.Exists(file), "Pre-cancelled operation started its child");
        });
        Test("D007.NoJobRootExitPreservesUnrelatedProcesses", RootExitedNoJobCleanup);
        Test("HARNESS.FixtureIdentityRejectsReusedPid", FixtureIdentityRejectsReusedPid);
        Test("D006.OwnedRunnerStopsDescendants", () => {
            string file = "tree.pid";
            try {
                Throws<TimeoutException>(() => RunOwned(Fixture("tree", file), CancellationToken.None, 2000, 4096));
                AssertGone(file); AssertGone(file + ".child");
            }
            finally { KillFixture(file); KillFixture(file + ".child"); }
        });
        Test("R006.MetadataOutputIsBounded", () => {
            string file = "large.pid";
            try { Throws<InvalidDataException>(() => RunOwned(Fixture("large", file), CancellationToken.None, 5000, 4096)); AssertGone(file); }
            finally { KillFixture(file); }
        });
        Test("D006.StartFailurePreservesOriginalError", () => {
            Throws<Win32Exception>(() => RunOwned(new ProcessStartInfo(Path.Combine(Environment.CurrentDirectory, "not-installed.exe")), CancellationToken.None, 5000, 4096));
        });
    }
}
