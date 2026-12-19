using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static void PumpUntil(Func<bool> condition, int milliseconds, string message) {
        Stopwatch clock = Stopwatch.StartNew();
        while (!condition() && clock.ElapsedMilliseconds < milliseconds) {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        Require(condition(), message);
    }
    private static void CloseLiveTransfer(string kind, bool flood = false, bool rootExited = false) {
        string pidFile = Path.Combine(Environment.CurrentDirectory, "ui-" + kind + "-" + Guid.NewGuid().ToString("N") + ".pid");
        Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", rootExited ? "root-exit" : flood ? "flood" : "hang");
        Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", pidFile);
        Type verification = T("youtube_dl_gui.Verification");
        object oldDownloader = verification.GetProperty("YoutubeDlPath", All).GetValue(null, null);
        object oldConverter = verification.GetProperty("FFmpegPath", All).GetValue(null, null);
        if (flood) {
            string fixture = Path.Combine(Path.GetDirectoryName(Self), "ThumbnailFixture.exe");
            Set(verification, null, "YoutubeDlPath", fixture);
            Set(verification, null, "FFmpegPath", fixture);
        }
        Type errors = T("youtube_dl_gui.Errors");
        object oldSuppression = errors.GetProperty("suppressErrors", All).GetValue(null, null);
        Form form = null;
        Thread worker = null;
        // Program.Main normally owns this handler. Closing a real processing form
        // must exercise the same lifecycle rather than dereference an absent fixture.
        Form handler = (Form)New("youtube_dl_gui.MessageHandler");
        Set(T("youtube_dl_gui.Program"), null, "QueueHandler", handler);
        try {
            if (rootExited) Set(errors, null, "suppressErrors", true);
            if (kind == "quick") {
                object info = Download("https://example.invalid/fixture");
                Set(info.GetType(), info, "Type", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
                Set(info.GetType(), info, "MostlyCustomArguments", true);
                Set(info.GetType(), info, "CustomArguments", "--simulate");
                form = rootExited ? (Form)New("youtube_dl_gui.frmDownloader", info, false) : (Form)New("youtube_dl_gui.frmDownloader", info);
            }
            else if (kind == "converter") {
                object info = New("youtube_dl_gui.ConvertInfo", "--simulate");
                form = (Form)New("youtube_dl_gui.frmConverter", info);
            }
            else {
                form = rootExited ? (Form)New("youtube_dl_gui.frmExtendedDownloader", true, false) : (Form)New("youtube_dl_gui.frmExtendedDownloader");
                ListView queue = (ListView)Field(form, "lvQueuedMedia");
                object media = New("youtube_dl_gui.ExtendedMediaDetails", "https://example.invalid/fixture");
                Set(media.GetType(), media, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
                Set(media.GetType(), media, "CustomArguments", "--simulate");
                Set(media.GetType(), media, "InfoRetrieved", true);
                Set(media.GetType(), media, "BatchDownloadItem", true);
                ListViewItem item = new ListViewItem("fixture");
                item.Tag = media;
                Set(media.GetType(), media, "QueueItem", item);
                queue.Items.Add(item);
            }
            form.Show();
            if (kind == "extended") Call(form.GetType(), form, "BeginDownload", false);
            PumpUntil(() => File.Exists(pidFile), 10000, "The " + kind + " transfer fixture did not start");
            worker = (Thread)(kind == "extended" ? Get(form, "ProcessingThread") : Field(form, kind == "quick" ? "DownloadThread" : "ConverterThread"));
            Require(worker != null && worker.IsAlive, "Transfer worker is not running");
            if (flood) {
                TextBoxBase console = (TextBoxBase)Field(form, kind == "converter" ? "rtbConsoleOutput" : "rtbVerbose");
                PumpUntil(() => console.Text.Contains("audit stress"), 5000, "No live output reached the transfer form");
            }
            if (rootExited) {
                PumpUntil(() => File.Exists(pidFile + ".child.child"), 6000, "Grandchild fixture did not start");
                AssertGone(pidFile);
                PumpUntil(() => !worker.IsAlive, 15000, "Root-exited no-job transfer did not finish");
                AssertGone(pidFile + ".child");
                AssertGone(pidFile + ".child.child");
                object status = kind == "quick" ? Get(Get(form, "CurrentDownload"), "Status") : Get(form, "Status");
                Equal("ProgramError", status.ToString());
            }
            form.Close();
            PumpUntil(() => !worker.IsAlive && form.IsDisposed, 12000, "Close did not complete after cancelling the " + kind + " transfer");
            AssertGone(pidFile);
        }
        finally {
            KillFixture(pidFile + ".child.child");
            KillFixture(pidFile + ".child");
            KillFixture(pidFile);
            Set(errors, null, "suppressErrors", oldSuppression);
            if (form != null && !form.IsDisposed) form.Dispose();
            RestoreBeforeReportingCleanupFailure(
                () => {
                    if (worker != null)
                        PumpUntil(() => !worker.IsAlive, 5000, "Transfer test left a worker running");
                },
                () => {
                    Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", null);
                    Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", null);
                    try {
                        Set(verification, null, "YoutubeDlPath", oldDownloader);
                        Set(verification, null, "FFmpegPath", oldConverter);
                    }
                    finally {
                        try { handler.Dispose(); }
                        finally { Set(T("youtube_dl_gui.Program"), null, "QueueHandler", null); }
                    }
                });
        }
    }
    static partial void RunConversionOptionTests();
    static partial void RunConverterTests() {
        Test("O043.LinkLabelPreservesConfiguredColorsAcrossHover", () => {
            Type type = T("murrty.controls.ExtendedLinkLabel");
            Control control = (Control)Activator.CreateInstance(type);
            try {
                BindingFlags declaredPublic = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
                BindingFlags declaredNonPublic = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                PropertyInfo linkColor = type.GetProperty("LinkColor", declaredPublic);
                PropertyInfo visitedLinkColor = type.GetProperty("VisitedLinkColor", declaredPublic);
                PropertyInfo baseLinkColor = typeof(LinkLabel).GetProperty("LinkColor", declaredPublic);
                PropertyInfo baseVisitedLinkColor = typeof(LinkLabel).GetProperty("VisitedLinkColor", declaredPublic);
                MethodInfo onMouseEnter = type.GetMethod("OnMouseEnter", declaredNonPublic);
                MethodInfo onMouseLeave = type.GetMethod("OnMouseLeave", declaredNonPublic);
                Require(linkColor != null && visitedLinkColor != null && baseLinkColor != null && baseVisitedLinkColor != null && onMouseEnter != null && onMouseLeave != null,
                    "ExtendedLinkLabel reflection targets were not found");

                Color normal = Color.FromArgb(12, 34, 56);
                Color visited = Color.FromArgb(65, 43, 21);
                Color changedWhileHovered = Color.FromArgb(90, 80, 70);
                linkColor.SetValue(control, normal, null);
                visitedLinkColor.SetValue(control, visited, null);

                onMouseEnter.Invoke(control, new object[] { EventArgs.Empty });
                Equal(normal, linkColor.GetValue(control, null));
                Equal(visited, visitedLinkColor.GetValue(control, null));
                Equal(Color.FromArgb(0x33, 0x99, 0xFF), baseLinkColor.GetValue(control, null));
                Equal(Color.FromArgb(0xA4, 0x00, 0xA4), baseVisitedLinkColor.GetValue(control, null));

                linkColor.SetValue(control, changedWhileHovered, null);
                onMouseLeave.Invoke(control, new object[] { EventArgs.Empty });
                Equal(changedWhileHovered, baseLinkColor.GetValue(control, null));
                Equal(visited, baseVisitedLinkColor.GetValue(control, null));

                onMouseEnter.Invoke(control, new object[] { EventArgs.Empty });
                onMouseLeave.Invoke(control, new object[] { EventArgs.Empty });
                Equal(changedWhileHovered, linkColor.GetValue(control, null));
                Equal(visited, visitedLinkColor.GetValue(control, null));
            }
            finally { control.Dispose(); }
        });
        Test("D006.QuickCloseCompletesAfterCleanup", () => CloseLiveTransfer("quick"));
        Test("D006.ConverterCloseCompletesAfterCleanup", () => CloseLiveTransfer("converter"));
        Test("D006.ExtendedCloseCompletesAfterCleanup", () => CloseLiveTransfer("extended"));
        Test("D006.QuickRootExitNoJobCleanup", () => CloseLiveTransfer("quick", false, true));
        Test("D006.ExtendedRootExitNoJobCleanup", () => CloseLiveTransfer("extended", false, true));
        foreach (string kind in new[] { "quick", "converter", "extended" }) {
            string captured = kind;
            Test("Stress." + captured + "CloseDuringConcurrentOutput", () => {
                for (int repeat = 0; repeat < 3; repeat++) CloseLiveTransfer(captured, true);
            });
        }
        RunConversionOptionTests();
    }
}
