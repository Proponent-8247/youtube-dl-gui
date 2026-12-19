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
            // Preserve ordinary large libraries below both aggregate bounds.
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

    private static void NativeArchiveAggregateBoundsPreserveExistingLedgers() {
        Type history = T("youtube_dl_gui.DownloadHistory");
        int maxEntries = (int)history.GetField("MaximumNativeArchiveEntries", All).GetRawConstantValue();
        int maxBytes = (int)history.GetField("MaximumNativeArchiveBytes", All).GetRawConstantValue();
        string path = Path.Combine(Environment.CurrentDirectory, "aggregate-" + Guid.NewGuid().ToString("N") + ".txt");
        try {
            var untouched = new HashSet<string>(StringComparer.Ordinal) { "youtube sentinel" };
            using (FileStream file = File.Create(path)) file.SetLength(maxBytes + 1L);
            object[] oversized = { path, untouched, null };
            Equal(false, Call(history, null, "TryReadArchive", oversized));
            Require(((string)oversized[2]).Contains("aggregate"), "Missing aggregate byte limit");
            Equal(1, untouched.Count);
            using (StreamWriter writer = new StreamWriter(path, false, new UTF8Encoding(false)))
                for (int i = 0; i <= maxEntries; i++) writer.WriteLine("youtube item" + i);
            object[] tooMany = { path, untouched, null };
            Equal(false, Call(history, null, "TryReadArchive", tooMany));
            Require(((string)tooMany[2]).Contains("aggregate"), "Missing aggregate record limit");
            Equal(1, untouched.Count);
            int half = maxEntries / 2;
            using (StreamWriter writer = new StreamWriter(path, false, new UTF8Encoding(false)))
                for (int i = 0; i < half; i++) writer.WriteLine("youtube item" + i);
            for (int i = 0; i <= half; i++) untouched.Add("youtube other" + i);
            int originalCount = untouched.Count;
            object[] merged = { path, untouched, null };
            Equal(false, Call(history, null, "TryReadArchive", merged));
            Require(((string)merged[2]).Contains("aggregate"), "Merged archive bypassed resource limit");
            Equal(originalCount, untouched.Count);
            Require(!untouched.Contains("youtube item0"), "Rejected archive partially published entries");
            foreach (bool backup in new[] { false, true }) {
                using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
                    DownloadHistoryEnable(fixture, string.Empty);
                    File.WriteAllText(fixture.Archive, "youtube safe\n", new UTF8Encoding(false));
                    Call(history, null, "RefreshBackupAfterRun");
                    string rejected = fixture.Archive + (backup ? ".bak" : "");
                    using (FileStream file = File.Open(rejected, FileMode.Open)) file.SetLength(maxBytes + 1L);
                    string other = fixture.Archive + (backup ? "" : ".bak");
                    byte[] before = File.ReadAllBytes(other);
                    object report = Call(history, null, "ValidateArchiveForProtectedExecution");
                    Equal(false, Get(report, "CanReconcile"));
                    Require(((string)Get(report, "Message")).Contains("aggregate"), "Protected execution accepted an over-budget ledger");
                    Equal(maxBytes + 1L, new FileInfo(rejected).Length);
                    Require(System.Linq.Enumerable.SequenceEqual(before, File.ReadAllBytes(other)), "Other ledger was rewritten after budget failure");
                }
            }
        }
        finally { File.Delete(path); }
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
