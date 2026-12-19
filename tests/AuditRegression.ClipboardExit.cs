using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static void ActualUpdaterClipboardShutdown() {
        string root = Path.Combine(Path.GetTempPath(), "clipboard-exit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Process child = null;
        try {
            child = Process.Start(new ProcessStartInfo(Self, "--clipboard-exit-child " + Escape(App.Location) + " " + Escape(root)) {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root
            });
            Require(child != null && child.WaitForExit(25000), "Actual updater clipboard shutdown timed out");
            string error = Path.Combine(root, "error.txt");
            Require(child.ExitCode == 0, File.Exists(error) ? File.ReadAllText(error) : "Clipboard shutdown child failed");
            Require(File.Exists(Path.Combine(root, "passed.txt")), "ApplicationExit was not observed");
        }
        finally {
            StopHarnessProcess(child);
            if (child != null) child.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static int RunActualClipboardExitChild(string assemblyPath, string root) {
        try {
            Environment.CurrentDirectory = root;
            File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"),
                "[General]\r\nClipboardAutoDownloadNoticeRead=True\r\nCheckForUpdatesOnLaunch=False\r\nAutoUpdateYoutubeDl=False\r\n");
            App = Assembly.LoadFrom(assemblyPath);
            Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
            Call(T("murrty.logging.Log"), null, "DisableLogging");
            Set(T("youtube_dl_gui.General"), null, "ClipboardAutoDownloadNoticeRead", true);
            FieldInfo key = typeof(Application).GetFields(All).Single(f =>
                f.IsStatic && f.Name.IndexOf("EVENT_APPLICATIONEXIT", StringComparison.OrdinalIgnoreCase) >= 0);
            FieldInfo list = typeof(Application).GetFields(All).Single(f =>
                f.IsStatic && f.FieldType == typeof(EventHandlerList));
            object eventKey = key.GetValue(null);
            using (Form main = (Form)New("youtube_dl_gui.frmMain"))
            using (Form loop = new Form()) {
                Type mainType = main.GetType();
                IntPtr handle = main.Handle;
                Func<int> subscriptions = () => {
                    EventHandlerList handlers = (EventHandlerList)list.GetValue(null);
                    Delegate callback = handlers == null ? null : handlers[eventKey];
                    return callback == null ? 0 : callback.GetInvocationList().Count(d => ReferenceEquals(d.Target, main) && d.Method.Name == "ApplicationExit");
                };
                int exits = 0;
                EventHandler onExit = (sender, args) => exits++;
                Application.ApplicationExit += onExit;
                Exception failure = null;
                loop.Shown += (sender, args) => {
                    try {
                        Call(mainType, main, "ToggleClipboardScanning");
                        Equal(true, Field(main, "ClipboardScannerActive"));
                        Equal(1, subscriptions());
                        Call(mainType, main, "ToggleClipboardScanning");
                        Equal(false, Field(main, "ClipboardScannerActive"));
                        Equal(0, subscriptions());
                        Call(mainType, main, "ToggleClipboardScanning");
                        Equal(true, Field(main, "ClipboardScannerActive"));
                        Equal(1, subscriptions());
                        Set(T("youtube_dl_gui.Program"), null, "MainForm", main);
                        Call(T("youtube_dl_gui.Program"), null, "KillForUpdate");
                        Require(main.IsDisposed && !main.IsHandleCreated, "Updater did not dispose its actual main form");
                        Equal(false, Field(main, "ClipboardScannerActive"));
                        Equal(0, subscriptions());
                        // A queued callback that survived the detach must be harmless too.
                        Call(mainType, main, "ApplicationExit", null, EventArgs.Empty);
                        Require(!main.IsHandleCreated, "A late exit callback recreated a disposed HWND");
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { Application.Exit(); }
                };
                Application.Run(loop);
                Application.ApplicationExit -= onExit;
                if (failure != null) throw failure;
                Equal(1, exits);
                Equal(0, subscriptions());
                Require(!main.IsHandleCreated, "ApplicationExit recreated the disposed main handle");
            }
            File.WriteAllText(Path.Combine(root, "passed.txt"), "ok");
            return 0;
        }
        catch (Exception ex) {
            File.WriteAllText(Path.Combine(root, "error.txt"), ex.ToString());
            return 5;
        }
    }

    private static void DisposedMainFormCannotRecreateClipboardListenerDuringExit() {
        ActualUpdaterClipboardShutdown();
        Type mainType = T("youtube_dl_gui.frmMain");
        Form main = (Form)Activator.CreateInstance(mainType, true);
        try {
            FieldInfo active = mainType.GetField("ClipboardScannerActive", All);
            Require(active != null, "Clipboard listener active field missing");
            active.SetValue(main, true);
            main.Dispose();
            Require(main.IsDisposed && !main.IsHandleCreated,
                "Test did not dispose the main form and its window handle");
            // Simulates an already queued shutdown event after updater-driven
            // MainForm.Dispose(); touching Handle here would recreate a dead HWND.
            Call(mainType, main, "ApplicationExit", null, EventArgs.Empty);
            Equal(false, active.GetValue(main));
            Require(!main.IsHandleCreated,
                "ApplicationExit created a new handle after the form was disposed");

            string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(App.Location), "..", "..", ".."));
            string source = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Forms", "frmMain.cs"));
            Require(source.Contains("this.Disposed +=") &&
                source.Contains("Application.ApplicationExit -= ApplicationExit"),
                "Main form does not detach its process-wide exit handler when disposed");
        }
        finally { if (!main.IsDisposed) main.Dispose(); }
    }
}
