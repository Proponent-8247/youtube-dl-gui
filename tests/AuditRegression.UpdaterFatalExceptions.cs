using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static int RunUpdaterFatalChild(string updaterPath, string kind, string evidence) {
        Assembly updater = Assembly.LoadFrom(updaterPath);
        Type log = updater.GetType("murrty.logging.Log", true);
        Type program = updater.GetType("youtube_dl_gui_updater.Program", true);
        bool installed = (bool)Call(log, null, "InstallProductionExceptionHandlers");
        if (kind == "debug") {
            File.WriteAllText(evidence, "installed=" + installed);
            return installed ? 2 : 0;
        }
        if (!installed) return 3;
        Application.EnableVisualStyles();
        Call(updater.GetType("youtube_dl_gui_updater.Language", true), null, "LoadInternalEnglish");
        Action armDialogObserver = () => {
            var monitor = new System.Windows.Forms.Timer { Interval = 100 };
            monitor.Tick += (sender, args) => {
                foreach (Form form in Application.OpenForms.Cast<Form>().ToArray()) {
                    if (form.GetType().FullName != "murrty.logging.frmException") continue;
                    string text = string.Join("\n", DiagnosticText(form));
                    if (!text.Contains("audit-fatal-" + kind)) continue;
                    var token = (CancellationTokenSource)program.GetProperty("CancelToken", All).GetValue(null, null);
                    File.WriteAllText(evidence,
                        "cancelled=" + token.IsCancellationRequested + "\nexit=" +
                        program.GetProperty("ExitCode", All).GetValue(null, null) + "\n" + text);
                    monitor.Stop();
                    monitor.Dispose();
                    form.DialogResult = DialogResult.OK;
                    form.Close();
                    break;
                }
            };
            monitor.Start();
        };
        if (kind == "thread") {
            armDialogObserver();
            using (Form surface = new Form()) {
                surface.Shown += (sender, args) => surface.BeginInvoke((Action)(() => {
                    throw new InvalidOperationException("audit-fatal-thread");
                }));
                Application.Run(surface);
            }
            return 4; // Fatal UI handler must not allow execution to resume.
        }
        if (kind == "domain") {
            Thread worker = new Thread(() => {
                armDialogObserver();
                throw new InvalidOperationException("audit-fatal-domain");
            });
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            worker.Join();
            return 5;
        }
        return 6;
    }

    private static void ReleaseUpdaterHandlesUncaughtExceptions() {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(App.Location), "..", "..", ".."));
        string programSource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui-updater", "Program.cs"));
        Require(programSource.IndexOf("Log.InstallProductionExceptionHandlers();", StringComparison.Ordinal) >= 0 &&
            programSource.IndexOf("Log.InstallProductionExceptionHandlers();", StringComparison.Ordinal) <
            programSource.IndexOf("Application.EnableVisualStyles();", StringComparison.Ordinal),
            "Updater entry point no longer registers fatal handlers before WinForms startup");
        string fixture = Path.Combine(Path.GetTempPath(), "updater-fatal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        try {
            foreach (string kind in new[] { "debug", "thread", "domain" }) {
                string configuration = kind == "debug" ? "Debug" : "Release";
                string updaterPath = Path.Combine(root, "youtube-dl-gui-updater", "bin", configuration, "youtube-dl-gui-updater.exe");
                Require(File.Exists(updaterPath), "Compiled updater unavailable: " + configuration);
                string evidence = Path.Combine(fixture, kind + ".txt");
                Process child = null;
                try {
                    child = Process.Start(new ProcessStartInfo(Self, "--updater-fatal-child " +
                        Escape(updaterPath) + " " + kind + " " + Escape(evidence)) {
                        UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = fixture
                    });
                    Require(child != null && WaitForHarnessChild(child, 20000), "Fatal exception child did not exit: " + kind);
                    Equal(kind == "debug" ? 0 : 1, child.ExitCode);
                    Require(File.Exists(evidence), "Structured exception dialog not observed: " + kind);
                    string detail = File.ReadAllText(evidence);
                    if (kind == "debug") Equal("installed=False", detail);
                    else {
                        Require(detail.Contains("cancelled=True") && detail.Contains("exit=1"), "Fatal handler did not cancel/fail the updater");
                        Require(detail.Contains("audit-fatal-" + kind), "Structured dialog omitted the original exception");
                        Require(detail.Contains(kind == "thread" ? "An uncaught" : "An unrecoverable"),
                            "Wrong structured exception classification: " + detail);
                    }
                }
                finally {
                    StopHarnessProcess(child);
                    if (child != null) child.Dispose();
                }
            }
        }
        finally { try { Directory.Delete(fixture, true); } catch { } }
    }
}
