using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

internal static partial class AuditRegression {
    private static void NativeArchiveRejectsOversizedLineBeforeAllocatingWholeEntry() {
        Type history = T("youtube_dl_gui.DownloadHistory");
        string path = Path.Combine(Environment.CurrentDirectory,
            "oversized-native-archive-" + Guid.NewGuid().ToString("N") + ".txt");
        try {
            string valid = "youtube abc123\n";
            File.WriteAllText(path, valid, new UTF8Encoding(false));
            HashSet<string> entries = new HashSet<string>(StringComparer.Ordinal);
            object[] accepted = { path, entries, null };
            Equal(true, Call(history, null, "TryReadArchive", accepted));
            Require(entries.Contains("youtube abc123"), "Small valid archive line was rejected");

            string huge = "youtube " + new string('x', 2 * 1024 * 1024);
            using (FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false))) {
                writer.Write(valid);
                writer.Write(huge); // Intentionally no terminating newline.
            }
            HashSet<string> untouched = new HashSet<string>(StringComparer.Ordinal) { "retain-me" };
            object[] rejected = { path, untouched, null };
            Equal(false, Call(history, null, "TryReadArchive", rejected));
            string error = (string)rejected[2];
            Require(error != null && error.IndexOf("exceeds", StringComparison.OrdinalIgnoreCase) >= 0 &&
                error.Length < 240,
                "Overlong archive line did not fail closed with a bounded non-echoing message");
            Require(!error.Contains(new string('x', 64)),
                "Oversized archive input was echoed into a diagnostic");
            Equal(1, untouched.Count);
            Require(untouched.Contains("retain-me"),
                "Invalid input partially published its parsed identities");
        }
        finally { try { File.Delete(path); } catch { } }
    }

    private static void NativeArchiveLineBoundIsIndependentOfLineEndingAndPreservesStreaming() {
        Type history = T("youtube_dl_gui.DownloadHistory");
        string path = Path.Combine(Path.GetTempPath(), "archive-boundary-" + Guid.NewGuid().ToString("N") + ".txt");
        const int limit = 8192;
        string boundary = "youtube " + new string('x', limit - "youtube ".Length);
        try {
            foreach (string terminator in new[] { "", "\n", "\r\n", "\r" }) {
                File.WriteAllText(path, boundary + terminator, new UTF8Encoding(false));
                HashSet<string> entries = new HashSet<string>(StringComparer.Ordinal);
                object[] accepted = { path, entries, null };
                Equal(true, Call(history, null, "TryReadArchive", accepted));
                Equal(1, entries.Count);
                Require(entries.Contains(boundary), "Maximum-length native identity was lost");
                File.WriteAllText(path, boundary + "x" + terminator, new UTF8Encoding(false));
                object[] rejected = { path, new HashSet<string>(), null };
                Equal(false, Call(history, null, "TryReadArchive", rejected));
                Require(((string)rejected[2]).Contains("exceeds"), "Overlong line was not rejected");
            }
            // A large normal archive is supported: the bound is per identity,
            // not an arbitrary total-file or entry-count cap.
            using (StreamWriter writer = new StreamWriter(path, false, new UTF8Encoding(false)))
                for (int i = 0; i < 100000; i++) writer.WriteLine("youtube entry" + i.ToString("D6"));
            HashSet<string> many = new HashSet<string>(StringComparer.Ordinal);
            object[] streamed = { path, many, null };
            Equal(true, Call(history, null, "TryReadArchive", streamed));
            Equal(100000, many.Count);
            Require(many.Contains("youtube entry099999"), "Large archive did not reach its final record");
            using (FileStream output = File.Create(path)) {
                byte[] prefix = Encoding.ASCII.GetBytes("youtube valid\n");
                output.Write(prefix, 0, prefix.Length);
                output.WriteByte(0xC3);
                output.WriteByte(0x28);
                byte[] oversized = Encoding.ASCII.GetBytes(new string('x', limit + 1));
                output.Write(oversized, 0, oversized.Length);
            }
            HashSet<string> unchanged = new HashSet<string> { "sentinel" };
            object[] malformed = { path, unchanged, null };
            Equal(false, Call(history, null, "TryReadArchive", malformed));
            Equal(1, unchanged.Count);
            Require(unchanged.Contains("sentinel"), "Invalid UTF-8 partially committed parsed identities");
        }
        finally { try { File.Delete(path); } catch { } }
    }

    private static void NativeArchiveOversizedPrimaryOrBackupBlocksPreparedExecution() {
        foreach (bool corruptBackup in new[] { false, true }) {
            using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
                DownloadHistoryEnable(fixture, string.Empty);
                File.WriteAllText(fixture.Archive, "youtube safeEntry\n", new UTF8Encoding(false));
                Call(fixture.History, null, "RefreshBackupAfterRun");
                Require(File.Exists(fixture.Archive + ".bak"), "Backup fixture was not created");
                string arguments, error;
                object execution;
                Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    null, out arguments, out error, out execution));
                string corrupt = fixture.Archive + (corruptBackup ? ".bak" : "");
                string oversized = "youtube " + new string('z', 8193) + "\r\n";
                File.WriteAllText(corrupt, oversized, new UTF8Encoding(false));
                // Exercise the actual compiled process launch boundary, not
                // merely a source-text ordering assertion or lease call.
                string marker = Path.Combine(fixture.Root, "provider.pid");
                Throws<InvalidOperationException>(() => {
                    using (IDisposable launch = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch",
                        execution, (Func<bool>)(() => false)))
                    using (var process = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                        Call(launch.GetType(), launch, "TryStart", process);
                    }
                });
                Require(!File.Exists(marker), "Oversized authoritative archive started a provider");
                Equal(oversized, File.ReadAllText(corrupt, Encoding.UTF8));
                File.WriteAllText(corrupt, "youtube safeEntry\n", new UTF8Encoding(false));
                fixture.History.GetField("PreparedKey", All).SetValue(null, null);
                fixture.History.GetField("fNeedsReconciliation", All).SetValue(null, false);
                Require(DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    null, out arguments, out error, out execution), error);
                using (IDisposable launch = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch",
                    execution, (Func<bool>)(() => false)))
                using (var process = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                    Equal(true, Call(launch.GetType(), launch, "TryStart", process));
                    Require(WaitForHarnessChild(process, 5000), "Repaired archive launch did not finish");
                    Equal(7, process.ExitCode);
                    Require(File.Exists(marker), "Positive control failed to launch the provider");
                }
            }
        }
    }

}
