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
                Equal(true, Get(console, "RetainRecentTransferOutput"));
                Require(console.TextLength <= 1024 * 1024, "Live transfer output exceeded retention limit");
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
    private static void ShowProcessingFormOnOwnerThread() {
        Type program = T("youtube_dl_gui.Program");
        Type handlerType = T("youtube_dl_gui.MessageHandler");
        object oldMain = program.GetProperty("MainForm", All).GetValue(null, null);
        object oldHandler = program.GetProperty("QueueHandler", All).GetValue(null, null);
        bool oldChecks = Control.CheckForIllegalCrossThreadCalls;
        Form processing = null;
        Exception workerFailure = null;
        int ownerThread = 0, shownThread = 0;
        using (var ready = new ManualResetEvent(false))
        using (var visible = new ManualResetEvent(false))
        using (Form handler = (Form)New("youtube_dl_gui.MessageHandler")) {
            Set(program, null, "MainForm", null);
            Set(program, null, "QueueHandler", handler);
            Control.CheckForIllegalCrossThreadCalls = true;
            Thread worker = new Thread(() => {
                try {
                    ownerThread = Thread.CurrentThread.ManagedThreadId;
                    using (Form form = new Form()) {
                        processing = form;
                        form.VisibleChanged += (sender, args) => {
                            if (form.Visible) {
                                shownThread = Thread.CurrentThread.ManagedThreadId;
                                visible.Set();
                            }
                        };
                        form.Shown += (sender, args) => {
                            visible.Reset();
                            form.Hide();
                            Call(program, null, "AddProcessingForm", form);
                            ready.Set();
                        };
                        try { Application.Run(form); }
                        finally { Call(program, null, "RemoveProcessingForm", form); }
                    }
                }
                catch (Exception ex) { workerFailure = ex; ready.Set(); }
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.STA);
            try {
                worker.Start();
                PumpUntil(() => ready.WaitOne(0), 5000, "Processing STA did not initialize");
                if (workerFailure != null) throw workerFailure;
                Call(handlerType, null, "ShowActiveForm");
                PumpUntil(() => visible.WaitOne(0), 5000, "Processing form was not shown");
                Equal(ownerThread, shownThread);
                Require(ownerThread != Thread.CurrentThread.ManagedThreadId, "Test did not use another STA");
                processing.BeginInvoke((Action)(() => processing.Close()));
                PumpUntil(() => !worker.IsAlive, 5000, "Processing STA did not close");
                if (workerFailure != null) throw workerFailure;
                // An activation after removal must not recreate a form handle.
                Call(handlerType, null, "ShowActiveForm");
                Require(processing.IsDisposed, "Disposed processing form was revived");
            }
            finally {
                try {
                    if (processing != null && !processing.IsDisposed)
                        processing.BeginInvoke((Action)(() => processing.Close()));
                    PumpUntil(() => !worker.IsAlive, 5000, "Processing STA leaked");
                }
                finally {
                    Control.CheckForIllegalCrossThreadCalls = oldChecks;
                    Set(program, null, "MainForm", oldMain);
                    Set(program, null, "QueueHandler", oldHandler);
                }
            }
        }
    }

    private static void BatchCancellationBeforeChildStarts() {
        foreach (string kind in new[] { "Downloader", "Converter" }) {
            using (Form batch = (Form)New("youtube_dl_gui.frmBatch" + kind)) {
                Call(batch.GetType(), batch, "RequestBatchStop");
                Equal(true, Field(batch, kind == "Downloader" ? "AbortDownload" : "AbortConversions"));
            }
            object info = kind == "Downloader" ? Download("https://example.invalid/batch") : New("youtube_dl_gui.ConvertInfo", "--simulate");
            Set(info.GetType(), info, kind == "Downloader" ? "BatchDownload" : "BatchConversion", true);
            using (Form child = (Form)New("youtube_dl_gui.frm" + kind, info)) {
                Set(child.GetType(), child, "BatchCancellationRequested", (Func<bool>)(() => true));
                // Calling the actual start entry with a cancelled batch must never start a worker.
                Call(child.GetType(), child, kind == "Downloader" ? "BeginDownload" : "BeginConversion");
                Equal("Aborted", Get(info, "Status").ToString());
                Require(Field(child, kind == "Downloader" ? "DownloadThread" : "ConverterThread") == null,
                    "A child was started after the batch was cancelled");
            }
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
        Test("RESOURCE.TransferConsoleRetainsNewestBoundedOutput", () => {
            const int cap = 1024 * 1024;
            using (RichTextBox console = (RichTextBox)New("murrty.controls.ExtendedRichTextBox")) {
                Equal(false, Get(console, "RetainRecentTransferOutput"));
                Set(console.GetType(), console, "RetainRecentTransferOutput", true);
                Call(console.GetType(), console, "AppendLine", "oldest-marker");
                for (int i = 0; i < 12; i++) {
                    Call(console.GetType(), console, "AppendLine", new string('x', cap / 4) + "record-" + i);
                    Require(console.TextLength <= cap, "Repeated output exceeded retention limit");
                }
                Require(console.Text.Contains("VISIBLE LOG TRUNCATED") &&
                    console.Text.Contains("record-11") && !console.Text.Contains("oldest-marker"),
                    "Rotation did not retain the newest output and explicit notice");
                Call(console.GetType(), console, "AppendText", new string('z', cap * 2) + "final-marker", false);
                Require(console.TextLength <= cap && console.Text.Contains("final-marker") &&
                    console.Text.Contains("VISIBLE LOG TRUNCATED"), "Oversized line bypassed retention");
                console.Clear();
                Call(console.GetType(), console, "AppendLine", "new-session");
                Equal("new-session", console.Text);
            }
        });
        Test("PAR_03_005.ShowProcessingFormOnOwnerThread", ShowProcessingFormOnOwnerThread);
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
        Test("BATCH.StopBeforeChildHandleExistsPreventsWorker", BatchCancellationBeforeChildStarts);
        RunConversionOptionTests();
    }
}
