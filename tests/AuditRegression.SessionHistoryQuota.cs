using System;
using System.Diagnostics;
using System.Threading;
using System.IO;
using System.Text;

internal static partial class AuditRegression {
    private static void ActualSessionHistoryQuotaAndFailure() {
        string root = Path.Combine(Path.GetTempPath(), "session-history-quota-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Process child = null;
        try {
            child = Process.Start(new ProcessStartInfo(Self, "--session-quota-child " + Escape(App.Location) + " " + Escape(root)) {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root
            });
            Require(child != null && child.WaitForExit(90000), "Session-history quota child timed out");
            string error = Path.Combine(root, "error.txt");
            Require(child.ExitCode == 0, File.Exists(error) ? File.ReadAllText(error) : "Session-history quota child failed");
            string session = File.ReadAllText(Path.Combine(root, "session-path.txt"));
            Require(!File.Exists(session), "Normal application process exit left the session history file");
        }
        finally {
            StopHarnessProcess(child);
            if (child != null) child.Dispose();
            foreach (string pid in new[] { "flood.pid", "locked.pid" }) KillFixture(Path.Combine(root, pid));
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static int RunSessionQuotaChild(string assemblyPath, string root) {
        try {
            Environment.CurrentDirectory = root;
            App = System.Reflection.Assembly.LoadFrom(assemblyPath);
            Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
            Type log = T("murrty.logging.Log");
            Call(log, null, "DisableLogging");
            string session = (string)log.GetProperty("SessionHistoryPath", All).GetValue(null, null);
            File.WriteAllText(Path.Combine(root, "session-path.txt"), session);
            const long max = 16 * 1024 * 1024;
            Action<string, string> run = (mode, pid) => {
                using (Process process = new Process()) {
                    process.StartInfo = Fixture(mode, pid);
                    process.StartInfo.RedirectStandardOutput = true;
                    process.StartInfo.RedirectStandardError = true;
                    using (IDisposable ownership = (IDisposable)New("murrty.controls.ProcessOwnership", process))
                    using (IDisposable output = (IDisposable)New("murrty.controls.BoundedProcessOutput", process, 65536)) {
                        process.Start();
                        Call(ownership.GetType(), ownership, "Attach");
                        Call(output.GetType(), output, "Start");
                        Stopwatch clock = Stopwatch.StartNew();
                        while (!process.WaitForExit(25)) {
                            Require(clock.ElapsedMilliseconds < 60000, "Provider blocked while draining stdout/stderr");
                            Call(output.GetType(), output, "ThrowIfFaulted");
                            Require(new FileInfo(session).Length <= max, "Live session history exceeded quota");
                        }
                        Call(output.GetType(), output, "Drain", 15000);
                        Equal(0, process.ExitCode);
                        Require(new FileInfo(session).Length <= max, "Drained session history exceeded quota");
                    }
                }
                AssertGone(pid);
            };
            // Two concurrent 12 MiB streams exceed the real configured 16 MiB quota.
            run("session-flood", Path.Combine(root, "flood.pid"));
            string history = File.ReadAllText(session, Encoding.UTF8);
            Require(history.Contains("older session history discarded"), "Real provider output did not rotate session history");
            Require(history.Contains("AUDIT-QUOTA-OUT-END") && history.Contains("AUDIT-QUOTA-ERR-END"),
                "Session history lost recent stdout/stderr markers");
            string export = Path.Combine(root, "export.log");
            Equal(true, Call(log, null, "ExportSessionHistory", export));
            Equal(history, File.ReadAllText(export, Encoding.UTF8));
            Require(new FileInfo(export).Length <= max, "Export exceeded quota");
            // Force actual append failure (Windows sharing violation) throughout
            // simultaneous provider output. The pipes still have to drain and exit.
            using (FileStream locked = new FileStream(session, FileMode.Open, FileAccess.Read, FileShare.None)) {
                run("session-locked", Path.Combine(root, "locked.pid"));
            }
            Equal(history, File.ReadAllText(session, Encoding.UTF8));
            Call(log, null, "WriteRawProviderHistory", true, "AUDIT-QUOTA-RECOVERED");
            Require(File.ReadAllText(session, Encoding.UTF8).Contains("AUDIT-QUOTA-RECOVERED"), "Append did not recover");
            return 0;
        }
        catch (Exception ex) {
            File.WriteAllText(Path.Combine(root, "error.txt"), ex.ToString());
            return 5;
        }
    }

    private static void RawProviderSessionHistoryHasBoundedRecentWindow() {
        ActualSessionHistoryQuotaAndFailure();
        Type log = T("murrty.logging.Log");
        const int quota = 32768, retain = 16384;
        // Exercise the real session writer as well as the parameterized small
        // quota algorithm: provider stdout and stderr must still be accepted.
        string session = (string)log.GetProperty("SessionHistoryPath", All).GetValue(null, null);
        string sourceMarker = "AUDIT_RAW_PROVIDER_QUOTA_" + Guid.NewGuid().ToString("N");
        Call(log, null, "WriteRawProviderHistory", true, sourceMarker + "_out");
        Call(log, null, "WriteRawProviderHistory", false, sourceMarker + "_err");
        string live = File.ReadAllText(session, Encoding.UTF8);
        Require(live.Contains("[RAW-PROVIDER-STDOUT] " + sourceMarker + "_out") &&
            live.Contains("[RAW-PROVIDER-STDERR] " + sourceMarker + "_err"),
            "Provider stdout/stderr bypassed the bounded session history writer");
        Require(new FileInfo(session).Length <= 16 * 1024 * 1024,
            "Real session history exceeded its configured maximum");
        string path = Path.Combine(Environment.CurrentDirectory,
            "session-quota-" + Guid.NewGuid().ToString("N") + ".log");
        try {
            for (int i = 0; i < 140; i++) {
                string channel = (i % 2 == 0) ? "RAW-PROVIDER-STDOUT" : "RAW-PROVIDER-STDERR";
                string input = "[" + channel + "] record-" + i.ToString("D3") +
                    " " + new string((char)('A' + i % 20), 700) + "\n";
                Call(log, null, "AppendBoundedSessionHistory", path, input, quota, retain);
                Require(new FileInfo(path).Length <= quota,
                    "Session-history quota was exceeded after provider output chunk " + i);
            }
            string output = File.ReadAllText(path, Encoding.UTF8);
            Require(output.Contains("older session history discarded"),
                "Rotated raw-provider history omitted its truncation notice");
            Require(output.Contains("record-139"),
                "Bounded session history did not preserve the newest provider diagnostics");
            Require(!output.Contains("record-000"),
                "Bounded session history retained stale diagnostics despite quota trimming");
            Require(output.Contains("RAW-PROVIDER-STDOUT") &&
                output.Contains("RAW-PROVIDER-STDERR"),
                "Quota rotation lost the stdout/stderr channel distinctions");
            Require(new FileInfo(path).Length > retain,
                "Synthetic quota fixture did not retain its recent diagnostic window");

            // A path with extremely large individual input must still be bounded.
            Call(log, null, "AppendBoundedSessionHistory", path, new string('z', quota * 3),
                quota, retain);
            Require(new FileInfo(path).Length <= quota,
                "One oversized diagnostic chunk bypassed the session-history quota");
        }
        finally { try { File.Delete(path); } catch { } }
    }
}
