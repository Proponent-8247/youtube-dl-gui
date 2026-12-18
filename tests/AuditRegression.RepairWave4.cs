using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private sealed class SlowMessageForm : Form {
        internal const int SlowMessage = 0x5A11;
        protected override void WndProc(ref Message m) {
            if (m.Msg == SlowMessage) Thread.Sleep(1500);
            base.WndProc(ref m);
        }
    }

    private static void WebLaunchTargetsAreRestricted() {
        Type program = T("youtube_dl_gui.Program");
        foreach (string value in new[] { "https://example.invalid/path?q=1", "http://example.invalid/" })
            Equal(true, Call(program, null, "IsWebUrl", value));
        foreach (string value in new[] { "file:///C:/Windows/System32/calc.exe", "C:\\Windows\\notepad.exe", "\\\\server\\share\\file.txt", "javascript:alert(1)", "custom:payload", "ytsearch:a.b", "not a uri", "" })
            Equal(false, Call(program, null, "IsWebUrl", value));
    }

    private static void SecondInstanceMessageSendIsBounded() {
        SlowMessageForm form = null;
        Exception threadFailure = null;
        using (ManualResetEvent ready = new ManualResetEvent(false)) {
            Thread thread = new Thread(delegate() {
                try {
                    form = new SlowMessageForm();
                    IntPtr handle = form.Handle;
                    ready.Set();
                    Application.Run(form);
                }
                catch (Exception ex) {
                    threadFailure = ex;
                    ready.Set();
                }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Require(ready.WaitOne(3000), "Slow IPC window did not initialize");
            Require(threadFailure == null && form != null, "Slow IPC fixture failed to initialize");
            try {
                Stopwatch watch = Stopwatch.StartNew();
                object result = Call(T("youtube_dl_gui_shared.CopyData"), null, "TrySendMessage", form.Handle, SlowMessageForm.SlowMessage, IntPtr.Zero, IntPtr.Zero, 100u);
                watch.Stop();
                Equal(false, result);
                Require(watch.ElapsedMilliseconds < 1000, "Message timeout remained unbounded: " + watch.ElapsedMilliseconds + " ms");
            }
            finally {
                if (form != null && form.IsHandleCreated && !form.IsDisposed) {
                    try { form.BeginInvoke((Action)delegate { form.Close(); }); } catch { }
                }
                Require(thread.Join(4000), "Slow IPC fixture did not terminate");
                if (form != null) form.Dispose();
            }
        }
    }

    private static void ArgsFileIoIsContained() {
        string path = Path.Combine(Environment.CurrentDirectory, "args.txt");
        File.WriteAllLines(path, new[] { "--one", "--two value" });
        Type custom = T("youtube_dl_gui.CustomArguments");
        using (FileStream locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            object[] read = { null, null };
            Equal(false, Call(custom, null, "TryReadArgsFile", read));
            Require(((string)read[1]).IndexOf("args.txt", StringComparison.OrdinalIgnoreCase) >= 0, "Read failure did not identify args.txt");
            object[] write = { new[] { "--replacement" }, null };
            Equal(false, Call(custom, null, "TryWriteArgsFile", write));
            Require(((string)write[1]).IndexOf("args.txt", StringComparison.OrdinalIgnoreCase) >= 0, "Write failure did not identify args.txt");
        }
        object[] normalRead = { null, null };
        Equal(true, Call(custom, null, "TryReadArgsFile", normalRead));
        string[] values = (string[])normalRead[0];
        Equal(2, values.Length);
        Equal("--one", values[0]);
        Equal("--two value", values[1]);
    }

    private static void CookieHelpLinkHasAction() {
        MethodInfo handler = T("youtube_dl_gui.frmAuthentication").GetMethod("llCookiesFromBrowserHint_LinkClicked", All);
        Require(handler != null, "Cookies-from-browser help handler is missing");
        byte[] il = handler.GetMethodBody().GetILAsByteArray();
        Require(il != null && il.Length > 1, "Cookies-from-browser help handler is still empty");
    }

    private static void CookieFileBrowseAndValidationPreserveIntent() {
        string root = Path.Combine(Environment.CurrentDirectory, "cookie-browse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string selected = Path.Combine(root, "selected cookies.txt");
        string manual = Path.Combine(root, "manual cookies.txt");
        File.WriteAllText(selected, "# Netscape HTTP Cookie File");
        File.WriteAllText(manual, "# Netscape HTTP Cookie File");
        int pickerCalls = 0;
        bool cancel = true;
        string warning = null;
        Func<OpenFileDialog, DialogResult> picker = dialog => {
            pickerCalls++;
            Require(dialog.CheckFileExists && dialog.CheckPathExists && dialog.ValidateNames &&
                !dialog.Multiselect && dialog.RestoreDirectory, "Cookie picker does not enforce a single existing file");
            Require(dialog.Filter.Contains("*.txt") && dialog.Filter.Contains("*.*"), "Cookie picker has no usable file filter");
            if (cancel) return DialogResult.Cancel;
            dialog.FileName = selected;
            return DialogResult.OK;
        };
        Action<string> warn = message => warning = message;
        try {
            using (Form form = (Form)New("youtube_dl_gui.frmAuthentication", picker, warn)) {
                var text = (Control)Field(form, "txtCookiesFile");
                var inset = (Button)text.GetType().GetField("InsetButton", All).GetValue(text);
                text.Text = "unchanged on cancellation";
                Call(inset.GetType(), inset, "OnClick", EventArgs.Empty);
                Equal(1, pickerCalls);
                Equal("unchanged on cancellation", text.Text);
                cancel = false;
                Call(inset.GetType(), inset, "OnClick", EventArgs.Empty);
                Equal(2, pickerCalls);
                Equal(selected, text.Text);
                Call(form.GetType(), form, "btnAuthBeginDownload_Click", form, EventArgs.Empty);
                Equal(DialogResult.OK, form.DialogResult);
                object auth = Get(form, "Authentication");
                Equal(selected, Get(auth, "CookiesFile"));
                using (IDisposable config = (IDisposable)Call(T("youtube_dl_gui.ProviderAuthenticationConfig"), null, "Create", auth)) {
                    string configText = File.ReadAllText((string)Get(config, "FilePath"));
                    Require(configText.Contains("--cookies '" + selected + "'"), "Valid selection did not reach provider configuration");
                }
            }
            using (Form form = (Form)New("youtube_dl_gui.frmAuthentication", picker, warn)) {
                var text = (Control)Field(form, "txtCookiesFile");
                var username = (Control)Field(form, "txtUsername");
                username.Text = "sentinel";
                string missing = Path.Combine(root, "does not exist.txt");
                text.Text = missing;
                Call(form.GetType(), form, "btnAuthBeginDownload_Click", form, EventArgs.Empty);
                Equal(DialogResult.None, form.DialogResult);
                Equal(missing, text.Text);
                Equal("sentinel", username.Text);
                Equal(null, Get(form, "Authentication"));
                Require(warning != null && warning.Contains("cannot be read"), "Invalid requested cookie file was silently omitted");
                warning = null;
                text.Text = manual;
                using (FileStream locked = new FileStream(manual, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                    Call(form.GetType(), form, "btnAuthBeginDownload_Click", form, EventArgs.Empty);
                    Equal(DialogResult.None, form.DialogResult);
                    Equal(manual, text.Text);
                    Equal("sentinel", username.Text);
                    Require(warning != null, "Unreadable cookie file was silently omitted");
                }
                Call(form.GetType(), form, "btnAuthBeginDownload_Click", form, EventArgs.Empty);
                Equal(DialogResult.OK, form.DialogResult);
                Equal(manual, Get(Get(form, "Authentication"), "CookiesFile"));
            }
            using (Form form = (Form)New("youtube_dl_gui.frmAuthentication", picker, warn)) {
                warning = null;
                Call(form.GetType(), form, "btnAuthBeginDownload_Click", form, EventArgs.Empty);
                Equal(DialogResult.OK, form.DialogResult);
                Equal(null, Get(Get(form, "Authentication"), "CookiesFile"));
                Equal(null, warning);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static void ArbitraryFileImportIsAtomic() {
        string path = Path.Combine(Environment.CurrentDirectory, "batch-import.txt");
        File.WriteAllText(path, "https://example.invalid/one\r\nhttps://example.invalid/two\r\n");
        using (Form form = (Form)New("youtube_dl_gui.frmBatchDownloader")) {
            ListView queue = (ListView)Field(form, "lvBatchDownloadQueue");
            ((ComboBox)Field(form, "cbBatchDownloadType")).SelectedIndex = 0;
            using (FileStream locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                object[] blocked = { path, null };
                Equal(false, Call(form.GetType(), form, "TryImportLinksFromFile", blocked));
                Equal(0, queue.Items.Count);
                Require(((string)blocked[1]).IndexOf(path, StringComparison.OrdinalIgnoreCase) >= 0, "Import failure did not identify the selected file");
            }
            object[] normal = { path, null };
            Equal(true, Call(form.GetType(), form, "TryImportLinksFromFile", normal));
            Equal(2, queue.Items.Count);
        }
    }

    private static void ProtocolPreservesNestedUrlEncoding() {
        string encodedUrl = "https://example.invalid/a%2Fb?q=one%25two&quoted=%22value%22&space=one%20two";
        string[] args = { "ytdlgui:v%20%22" + encodedUrl + "%22" };
        IList parsed = (IList)Call(T("youtube_dl_gui.Arguments"), null, "RetrieveArguments", (object)args);
        Equal(1, parsed.Count);
        object item = parsed[0];
        object type = item.GetType().GetField("Item1").GetValue(item);
        string data = (string)item.GetType().GetField("Item2").GetValue(item);
        Equal(Enum.Parse(T("youtube_dl_gui.ArgumentType"), "DownloadVideo"), type);
        Equal(encodedUrl, data);
    }

    static partial void RunRepairWave4Tests() {
        Test("E2E_O012_O042.WebLaunchTargetsAreRestricted", WebLaunchTargetsAreRestricted);
        Test("E2E_O013.SecondInstanceMessageSendIsBounded", SecondInstanceMessageSendIsBounded);
        Test("E2E_O025.ArgsFileIoIsContained", ArgsFileIoIsContained);
        Test("E2E_O028.CookieHelpLinkHasAction", CookieHelpLinkHasAction);
        Test("AUTH.CookieFileBrowseAndValidationPreserveIntent", CookieFileBrowseAndValidationPreserveIntent);
        Test("E2E_O033.ArbitraryFileImportIsAtomic", ArbitraryFileImportIsAtomic);
        Test("CURRENT_O036.ProtocolPreservesNestedUrlEncoding", ProtocolPreservesNestedUrlEncoding);
        RunRepairWave5Tests();
        RunRepairWave6Tests();
        RunRepairWave7Tests();
    }
}
