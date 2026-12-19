using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static void VerifySingleLogWrite(bool updater) {
        string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
        string assembly = updater ? Path.Combine(root, "youtube-dl-gui-updater", "bin", "Release", "youtube-dl-gui-updater.exe") : App.Location;
        string scratch = Path.Combine(Environment.CurrentDirectory, "log-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        string fixture = Path.Combine(Path.GetDirectoryName(Self), "ThumbnailFixture.exe");
        object result = RunOwned(new ProcessStartInfo(fixture, "--log-probe " + Escape(assembly)) { WorkingDirectory = scratch }, CancellationToken.None, 10000, 65536);
        Equal(0, Get(result, "ExitCode"));
        Require(((string)Get(result, "StandardOutput")).EndsWith("written", StringComparison.Ordinal), "Log writer did not return after writing");
        string[] logs = Directory.GetFiles(scratch, "*.log");
        Equal(1, logs.Length);
        string content = File.ReadAllText(logs[0]);
        if (updater) {
            Require(content.Contains("audit-log-fixture"), "Updater exception log content was not preserved");
        }
        else {
            Equal("error.log", Path.GetFileName(logs[0]));
            Require(content.Contains("audit-log-latest") && !content.Contains("audit-log-fixture"),
                "Latest-only log replacement or disabled-write contract failed");
        }
        Equal(0, Directory.GetFiles(scratch, "*.error.tmp").Length);
    }
    private static object LanguageContent(Type type, string name) {
        object value = Activator.CreateInstance(type);
        Set(type, value, "name", name);
        Set(type, value, "download_url", "https://example.invalid/lang/" + Uri.EscapeDataString(name));
        Set(type, value, "size", 123L);
        return value;
    }
    private static void ExceptionDialogAndSuppressionPolicy() {
        Type errors = T("youtube_dl_gui.Errors");
        Type log = T("murrty.logging.Log");
        object oldDetailed = errors.GetProperty("detailedErrors", All).GetValue(null, null);
        object oldSuppress = errors.GetProperty("suppressErrors", All).GetValue(null, null);
        try {
            object info = New("murrty.logging.ExceptionInfo", new InvalidOperationException("private sentinel"));
            Set(info.GetType(), info, "SkipDwmComposition", true);
            foreach (string exceptionType in new[] { "Caught", "ThreadException", "Unhandled" }) {
                Set(info.GetType(), info, "ExceptionType", Enum.Parse(info.GetType().GetProperty("ExceptionType", All).PropertyType, exceptionType));
                Set(info.GetType(), info, "AllowRetry", false);
                Set(errors, null, "suppressErrors", true);
                Equal(exceptionType != "Unhandled", Call(log, null, "ShouldSuppressException", info));
                Set(info.GetType(), info, "AllowRetry", true);
                Equal(false, Call(log, null, "ShouldSuppressException", info));
                Set(errors, null, "suppressErrors", false);
                Equal(false, Call(log, null, "ShouldSuppressException", info));
                foreach (bool detailed in new[] { false, true }) {
                    Set(errors, null, "detailedErrors", detailed);
                    using (Form dialog = (Form)New("murrty.logging.frmException", info)) {
                        Call(dialog.GetType(), dialog, "frmException_Load", dialog, EventArgs.Empty);
                        string details = ((Control)Field(dialog, "rtbExceptionDetails")).Text;
                        Equal(detailed, details.Contains("private sentinel"));
                        Equal(detailed, details.Contains("Stacktrace:"));
                        Equal(detailed, details.Contains("OS  INFO"));
                    }
                }
            }
        }
        finally {
            Set(errors, null, "detailedErrors", oldDetailed);
            Set(errors, null, "suppressErrors", oldSuppress);
        }
    }
    private static void RunInputBoundaryTests() {
        Test("PAR_01_008_PAR_06_007.ExceptionDialogAndSuppressionPolicy", ExceptionDialogAndSuppressionPolicy);
        Test("N014.ApplicationLogWriteReturnsAfterSuccess", () => VerifySingleLogWrite(false));
        Test("N014.UpdaterLogWriteReturnsAfterSuccess", () => VerifySingleLogWrite(true));
        Test("N013.LongClipboardTextCompletesWithinDeadline", () => {
            string fixture = Path.Combine(Path.GetDirectoryName(Self), "ThumbnailFixture.exe");
            object result = RunOwned(new ProcessStartInfo(fixture, "--url-probe " + Escape(App.Location)), CancellationToken.None, 5000, 65536);
            Equal(0, Get(result, "ExitCode"));
            Equal("False", Get(result, "StandardOutput"));
        });
        // Preserve the reviewed regression identifier while correcting its defective contract (#83).
        Test("N013.ClipboardHeuristicPreservesAcceptedInputs", () => {
            foreach (string text in new[] {
                "https://www.youtube.com/watch?v=AbCdE_123-4",
                "https://example.invalid/playlist?a=1",
                "http://[2001:db8::1]:8080/video",
                "https://xn--bcher-kva.example/video",
                "https://example.invalid/a%20b"
            }) {
                Equal(true, Call(T("youtube_dl_gui.DownloadHelper"), null, "SupportedDownloadLink", text));
            }
            string[] rejected = { "", "a", ".", "a.", ".b", "a\n.b", "no dot here", "a.b", "a b.c d", "...",
                "version 1.2 released", "notes.txt", "youtube.com/watch?v=AbCdE_123-4",
                "before\na.b\nafter", "https://example.invalid/a b", "https://example.invalid/\nhttps://example.invalid/",
                "file:///C:/video.mp4", "ftp://example.invalid/video", "https://", "https://example.invalid/\\other",
                "https://example.invalid/" + new string('x', 32768) };
            foreach (string text in rejected) {
                Equal(false, Call(T("youtube_dl_gui.DownloadHelper"), null, "SupportedDownloadLink", text));
            }
            using (Form main = (Form)New("youtube_dl_gui.frmMain"))
            using (Form batch = (Form)New("youtube_dl_gui.frmBatchDownloader"))
            using (Form extended = (Form)New("youtube_dl_gui.frmExtendedDownloader")) {
                ((MenuItem)Field(main, "mClipboardAutoDownloadVerifyLinks")).Checked = true;
                ((CheckBox)Field(batch, "chkBatchDownloadClipboardScanVerifyLinks")).Checked = true;
                ((MenuItem)Field(extended, "mEnqueueClipboardScannerVerifyLinks")).Checked = true;
                Control url = (Control)Field(main, "txtUrl");
                url.Text = "unchanged";
                ListView batchQueue = (ListView)Field(batch, "lvBatchDownloadQueue");
                ListView extendedQueue = (ListView)Field(extended, "lvQueuedMedia");
                foreach (string text in rejected) {
                    Call(main.GetType(), main, "HandleClipboardText", text);
                    Call(batch.GetType(), batch, "HandleClipboardText", text);
                    Call(extended.GetType(), extended, "HandleClipboardText", text);
                    Equal("unchanged", url.Text);
                    Equal(0, batchQueue.Items.Count);
                    Equal(0, extendedQueue.Items.Count);
                }
                ((ComboBox)Field(batch, "cbBatchDownloadType")).SelectedIndex = 0;
                Call(batch.GetType(), batch, "HandleClipboardText", "https://example.invalid/video");
                Equal(1, batchQueue.Items.Count);
                // Disabling verification retains the intentional manual/extractor-input policy.
                ((CheckBox)Field(batch, "chkBatchDownloadClipboardScanVerifyLinks")).Checked = false;
                Call(batch.GetType(), batch, "HandleClipboardText", "example.invalid/video");
                Equal(2, batchQueue.Items.Count);
            }
        });
        Test("O041.RemoteLanguageNamesStayInsideLanguageDirectory", () => {
            Type contentType = T("murrty.updater.GithubRepoContent");
            string[] names = {
                "Spanish.ini",
                "日本語.ini",
                "..\\outside.ini",
                "nested/file.ini",
                "C:\\outside.ini",
                "CON.ini",
                "not-a-language.exe"
            };
            Array values = Array.CreateInstance(contentType, names.Length);
            for (int i = 0; i < names.Length; i++) values.SetValue(LanguageContent(contentType, names[i]), i);
            Type formType = T("youtube_dl_gui.frmDownloadLanguage");
            using (Form form = (Form)Activator.CreateInstance(formType, new object[] { values })) {
                Array accepted = (Array)Field(form, "EnumeratedLanguages");
                ListView list = (ListView)Field(form, "lvAvailableLanguages");
                Equal(2, accepted.Length);
                Equal(2, list.Items.Count);
                string displayed = list.Items[0].Text + "\n" + list.Items[1].Text;
                Require(displayed.Contains("Spanish") && displayed.Contains("日本語"), "Valid simple .ini language names were not retained");
                foreach (string rejected in new[] { "outside", "nested", "CON", "not-a-language" })
                    Require(!displayed.Contains(rejected), "Unsafe language metadata was offered in the UI: " + rejected);
            }
        });
        Test("CR_O001.TimePickerTimeSpanPreservesLongDurations", () => {
            using (Control picker = (Control)New("murrty.controls.TimePicker")) {
                Set(picker.GetType(), picker, "DateBasedTime", false);
                Set(picker.GetType(), picker, "TimeSpan", TimeSpan.FromHours(25));
                Equal(25d, ((TimeSpan)Get(picker, "TimeSpan")).TotalHours);
                Equal("25:00:00", ((TextBox)Field(picker, "TimeDisplay")).Text);
            }
        });
        Test("CR_O002.TimePickerSetValueUpdatesHourWidth", () => {
            using (Control picker = (Control)New("murrty.controls.TimePicker")) {
                Set(picker.GetType(), picker, "DateBasedTime", false);
                Call(picker.GetType(), picker, "SetValue", 100, 12, 34, 0);
                Equal(3, Get(picker, "HourToMinuteSeparator"));
                Equal("100:12:34", ((TextBox)Field(picker, "TimeDisplay")).Text);
            }
        });
        Test("CR_O003.TimePickerContainsMalformedAndOverflowEdits", () => {
            using (Control picker = (Control)New("murrty.controls.TimePicker")) {
                Set(picker.GetType(), picker, "DateBasedTime", false);
                Call(picker.GetType(), picker, "SetValue", 5, 6, 7, 0);
                TextBox display = (TextBox)Field(picker, "TimeDisplay");
                display.Text = "1";
                Call(picker.GetType(), picker, "UpdateControl");
                Equal("05:06:07", display.Text);
                Set(picker.GetType(), picker, "ShowMilliseconds", true);
                Call(picker.GetType(), picker, "SetValue", 5, 6, 7, 123);
                display.Text = "99:42:08";
                Call(picker.GetType(), picker, "UpdateControl");
                Equal("05:06:07.123", display.Text);
                Equal(5, Get(picker, "Hours"));
                Equal(6, Get(picker, "Minutes"));
                Set(picker.GetType(), picker, "ShowMilliseconds", false);

                object maximum = New("murrty.controls.Time", int.MaxValue, 0, 0, 0);
                Set(picker.GetType(), picker, "Value", maximum);
                Call(picker.GetType(), picker, "SelectHourPosition");
                Call(picker.GetType(), picker, "TimeDisplay_KeyDown", display, new KeyEventArgs(Keys.Up));
                Equal(int.MaxValue, picker.GetType().GetProperty("Hours", All).GetValue(picker, null));
            }
        });
        Test("CR_O003.TimePickerEditCommitsOnlyCompleteValidValue", () => {
            using (Control picker = (Control)New("murrty.controls.TimePicker")) {
                Set(picker.GetType(), picker, "DateBasedTime", false);
                Set(picker.GetType(), picker, "ShowMilliseconds", true);
                Call(picker.GetType(), picker, "SetValue", 5, 6, 7, 8);
                int changes = 0;
                EventHandler changed = (sender, args) => changes++;
                picker.GetType().GetEvent("OnValueChanged", All).AddEventHandler(picker, changed);
                TextBox display = (TextBox)Field(picker, "TimeDisplay");
                foreach (string invalid in new[] { "12:34:56", "12:bad:56.321", "2147483648:34:56.321", "12:34:56." }) {
                    Call(picker.GetType(), picker, "TimeDisplay_KeyDown", display, new KeyEventArgs(Keys.D1));
                    display.Text = invalid;
                    Call(picker.GetType(), picker, "TimeDisplay_LostFocus", display, EventArgs.Empty);
                    Equal("05:06:07.008", display.Text);
                    Equal(TimeSpan.FromMilliseconds(18367008), Get(picker, "TimeSpan"));
                    Equal(0, changes);
                }
                Call(picker.GetType(), picker, "TimeDisplay_KeyDown", display, new KeyEventArgs(Keys.D1));
                display.Text = "12:34:56.321";
                Call(picker.GetType(), picker, "TimeDisplay_LostFocus", display, EventArgs.Empty);
                Equal("12:34:56.321", display.Text);
                Equal(new TimeSpan(0, 12, 34, 56, 321), Get(picker, "TimeSpan"));
                Equal(1, changes);
            }
        });
        Test("RESOURCE.BatchImportsBoundBytesLinesAndCharactersBeforeQueueMutation", () => {
            Type helper = T("youtube_dl_gui.BatchHelper");
            string file = Path.Combine(Path.GetTempPath(), "batch-import-" + Guid.NewGuid().ToString("N") + ".txt");
            try {
                File.WriteAllText(file, "a\r\nb\nc\rd\r\n", new System.Text.UTF8Encoding(false));
                string[] normal = (string[])Call(helper, null, "ReadBoundedImportLines", file, 64, 4, 1);
                Equal("a|b|c|d", string.Join("|", normal));
                File.WriteAllText(file, "one\r\ntwo", System.Text.Encoding.Unicode);
                string[] unicode = (string[])Call(helper, null, "ReadBoundedImportLines", file, 64, 2, 3);
                Equal("one|two", string.Join("|", unicode));

                File.WriteAllText(file, "abcd", new System.Text.UTF8Encoding(false));
                Equal("abcd", ((string[])Call(helper, null, "ReadBoundedImportLines", file, 4, 1, 4))[0]);
                Throws<InvalidDataException>(() => Call(helper, null, "ReadBoundedImportLines", file, 3, 1, 4));
                Throws<InvalidDataException>(() => Call(helper, null, "ReadBoundedImportLines", file, 4, 1, 3));
                File.WriteAllText(file, "a\nb\nc");
                Throws<InvalidDataException>(() => Call(helper, null, "ReadBoundedImportLines", file, 64, 2, 3));
                File.WriteAllText(file, "a\n\n");
                Equal(2, ((string[])Call(helper, null, "ReadBoundedImportLines", file, 64, 2, 1)).Length);

                // The actual legacy queue import must reject the entire file,
                // including a valid first line, before touching parallel lists.
                using (Form form = (Form)New("youtube_dl_gui.frmBatchDownloader")) {
                    ((ComboBox)Field(form, "cbBatchDownloadType")).SelectedIndex = 0;
                    Call(form.GetType(), form, "AddItemToList", "https://example.invalid/prior");
                    ListView queue = (ListView)Field(form, "lvBatchDownloadQueue");
                    File.WriteAllText(file, "https://example.invalid/new\n" + new string('x', 32769));
                    object[] rejected = { file, null };
                    Equal(false, Call(form.GetType(), form, "TryImportLinksFromFile", rejected));
                    Require(((string)rejected[1]).Contains("limit"), "Missing bounded-import notice");
                    Equal(1, queue.Items.Count);
                    foreach (string name in new[] { "DownloadUrls", "DownloadTypes", "DownloadArgs", "DownloadQuality",
                                                     "DownloadFormat", "DownloadSoundVBR" })
                        Equal(1, ((System.Collections.IList)Field(form, name)).Count);
                    File.WriteAllText(file, "https://example.invalid/valid");
                    object[] accepted = { file, null };
                    Equal(true, Call(form.GetType(), form, "TryImportLinksFromFile", accepted));
                    Equal(2, queue.Items.Count);
                }

                // Explicit argument-file import must preserve flattening and
                // leave the result empty after an oversized rejection.
                File.WriteAllText(file, " --simulate\r\n--verbose ");
                object[] arguments = { file, null, null };
                Equal(true, Call(helper, null, "TryReadImportArguments", arguments));
                Equal("--simulate  --verbose", arguments[1]);
                File.WriteAllText(file, new string('a', 131073), new System.Text.UTF8Encoding(false));
                arguments = new object[] { file, null, null };
                Equal(false, Call(helper, null, "TryReadImportArguments", arguments));
                Equal(string.Empty, arguments[1]);
            }
            finally { try { File.Delete(file); } catch { } }
        });
        Test("RESOURCE.RepeatedQueueAdmissionsAndClipboardShareBoundedInputs", () => {
            Type helper = T("youtube_dl_gui.BatchHelper");
            object[] clipboard = { "one\r\ntwo\rthree\n", null, null };
            Equal(true, Call(helper, null, "TryReadClipboardLinks", clipboard));
            Equal("one|two|three", string.Join("|", (string[])clipboard[1]));
            clipboard = new object[] { "valid\n" + new string('x', 32769), null, null };
            Equal(false, Call(helper, null, "TryReadClipboardLinks", clipboard));
            Equal(0, ((string[])clipboard[1]).Length);
            clipboard = new object[] { new string('x', 8 * 1024 * 1024 + 1), null, null };
            Equal(false, Call(helper, null, "TryReadClipboardLinks", clipboard));
            Equal(0, ((string[])clipboard[1]).Length);

            Equal(null, Call(helper, null, "QueueAdmissionError", 1999, 2097151, "x", ""));
            Require(Call(helper, null, "QueueAdmissionError", 2000, 0, "x", "") != null, "Item cap absent");
            Require(Call(helper, null, "QueueAdmissionError", 0, 2097152, "x", "") != null, "Aggregate cap absent");
            Require(Call(helper, null, "QueueAdmissionError", 0, 0, "x", new string('a', 32769)) != null, "Argument cap absent");

            using (Form form = (Form)New("youtube_dl_gui.frmBatchDownloader")) {
                ((ComboBox)Field(form, "cbBatchDownloadType")).SelectedIndex = 0;
                const string prior = "https://example.invalid/prior";
                Equal(true, Call(form.GetType(), form, "AddItemToList", prior));
                Equal(false, Call(form.GetType(), form, "AddItemToList", prior));
                object[] rejected = { new[] { "https://example.invalid/new", new string('x', 32769) }, null };
                Equal(false, Call(form.GetType(), form, "TryImportQueueLinks", rejected));
                Equal(1, ((ListView)Field(form, "lvBatchDownloadQueue")).Items.Count);
                Equal(1, ((System.Collections.IList)Field(form, "DownloadUrls")).Count);
                Equal(false, Call(form.GetType(), form, "AddItemToList", new string('x', 32769)));
            }
            using (Form form = (Form)New("youtube_dl_gui.frmExtendedDownloader")) {
                Call(form.GetType(), form, "QueueNewItem", new string('x', 32769), false, false, false, null);
                Equal(0, ((ListView)Field(form, "lvQueuedMedia")).Items.Count);
            }
        });
        Test("RESOURCE.SavedArgumentWriterMatchesReaderLimits", () => {
            Type helper = T("youtube_dl_gui.BatchHelper");
            string file = Path.Combine(Path.GetTempPath(), "args-roundtrip-" + Guid.NewGuid().ToString("N") + ".txt");
            try {
                string[] wanted = { "--simulate", "--output \"%(title)s.%(ext)s\"", "\u00e9" };
                int limit = System.Text.Encoding.UTF8.GetByteCount(string.Join(Environment.NewLine, wanted) + Environment.NewLine);
                using (FileStream output = File.Create(file))
                    Call(helper, null, "WriteBoundedSavedArgumentLines", output, wanted, limit, wanted.Length, 64);
                Equal((long)limit, new FileInfo(file).Length);
                string[] actual = (string[])Call(helper, null, "ReadBoundedImportLines", file, limit, wanted.Length, 64);
                Equal(string.Join("|", wanted), string.Join("|", actual));
                using (MemoryStream output = new MemoryStream())
                    Throws<InvalidDataException>(() => Call(helper, null, "WriteBoundedSavedArgumentLines",
                        output, wanted, limit - 1, wanted.Length, 64));
                using (MemoryStream output = new MemoryStream())
                    Throws<InvalidDataException>(() => Call(helper, null, "WriteBoundedSavedArgumentLines",
                        output, wanted, limit, wanted.Length - 1, 64));
                using (MemoryStream output = new MemoryStream())
                    Throws<InvalidDataException>(() => Call(helper, null, "WriteBoundedSavedArgumentLines",
                        output, new[] { "abcd" }, 64, 1, 3));
                using (MemoryStream output = new MemoryStream())
                    Throws<InvalidDataException>(() => Call(helper, null, "WriteBoundedSavedArgumentLines",
                        output, new[] { "line1\nline2" }, 64, 2, 16));
            }
            finally { try { File.Delete(file); } catch { } }
        });
        Test("CR_O010.BatchRejectsQuoteOnlySources", () => {
            using (Form form = (Form)New("youtube_dl_gui.frmBatchDownloader")) {
                ((ComboBox)Field(form, "cbBatchDownloadType")).SelectedIndex = 0;
                Call(form.GetType(), form, "AddItemToList", "\"\"");
                Equal(0, ((ListView)Field(form, "lvBatchDownloadQueue")).Items.Count);
                Call(form.GetType(), form, "AddItemToList", "https://example.invalid/video");
                Equal(1, ((ListView)Field(form, "lvBatchDownloadQueue")).Items.Count);
            }
        });
        Test("CR_O011.ExtendedSchemaKeepsConfiguredDefault", () => {
            Type downloads = T("youtube_dl_gui.Downloads");
            string previous = (string)downloads.GetProperty("fileNameSchema", All).GetValue(null, null);
            const string wanted = "AUDIT_%(id)s.%(ext)s";
            try {
                Set(downloads, null, "fileNameSchema", wanted);
                using (Form form = (Form)New("youtube_dl_gui.frmExtendedDownloader", "https://example.invalid/fixture", false)) {
                    object media = Get(form, "MediaDetails");
                    Equal(wanted, Get(media, "FileNameSchema"));
                    Set(media.GetType(), media, "InfoRetrieved", true);
                    Call(form.GetType(), form, "SelectedMediaChanged", media);
                    Equal(wanted, ((ComboBox)Field(form, "cbSchema")).Text);
                }
            }
            finally { Set(downloads, null, "fileNameSchema", previous); }
        });
        Test("CR_O012.FormatSelectorsAreSingleArguments", () => {
            object media = New("youtube_dl_gui.ExtendedMediaDetails", "https://example.invalid/fixture");
            object format = New("youtube_dl_gui.YoutubeDlSubdata+Format");
            Set(format.GetType(), format, "Identifier", "fixture --print AUDIT_BOUNDARY");
            ListViewItem item = new ListViewItem("fixture");
            item.Tag = format;
            Set(media.GetType(), media, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Video"));
            Set(media.GetType(), media, "SelectedVideoItem", item);
            Set(media.GetType(), media, "VideoDownloadAudio", false);
            Require((bool)Call(media.GetType(), media, "GenerateArguments"), "Extended argument generation failed");
            string command = (string)Get(media, "Arguments");
            int selectorStart = command.IndexOf("-f \"fixture --print AUDIT_BOUNDARY/", StringComparison.Ordinal);
            Require(selectorStart >= 0, "Format selector did not begin as one quoted operand: " + command);
            int selectorEnd = command.IndexOf("\" --ffmpeg-location", selectorStart, StringComparison.Ordinal);
            Require(selectorEnd > selectorStart, "Format selector was not escaped as one operand: " + command);
        });
        Test("E2E_O014.ExtendedRelativeWindowsRootResolvesFromProgramPath", () => {
            Type downloads = T("youtube_dl_gui.Downloads");
            string previous = (string)downloads.GetProperty("downloadPath", All).GetValue(null, null);
            try {
                Set(downloads, null, "downloadPath", ".\\audit-relative");
                object media = New("youtube_dl_gui.ExtendedMediaDetails", "https://example.invalid/fixture");
                Set(media.GetType(), media, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
                Set(media.GetType(), media, "CustomArguments", "--simulate");
                Require((bool)Call(media.GetType(), media, "GenerateArguments"), "Extended argument generation failed");
                string command = (string)Get(media, "Arguments");
                string programPath = (string)T("youtube_dl_gui.Program").GetProperty("ProgramPath", All).GetValue(null, null);
                Require(command.Contains("-o \"" + programPath + "\\audit-relative\\"), "Windows relative root was not resolved from ProgramPath: " + command);
            }
            finally { Set(downloads, null, "downloadPath", previous); }
        });
        Test("CR_O015_E2E_O018.DurationFormattingRoundsAndScales", () => {
            object data = New("youtube_dl_gui.YoutubeDlData");
            Set(data.GetType(), data, "DurationTime", 59.9m);
            Equal("1:00", Get(data, "Duration"));
            Set(data.GetType(), data, "DurationTime", 1000000000m);
            Stopwatch watch = Stopwatch.StartNew();
            string duration = (string)Get(data, "Duration");
            watch.Stop();
            Require(!string.IsNullOrWhiteSpace(duration), "Large duration did not format");
            Require(watch.ElapsedMilliseconds < 250, "Duration formatting remained value-proportional: " + watch.ElapsedMilliseconds + " ms");
        });
        Test("E2E_O019.MediaSizeOverflowIsContained", () => {
            object data = New("youtube_dl_gui.YoutubeDlData");
            object format = New("youtube_dl_gui.YoutubeDlSubdata+Format");
            Set(data.GetType(), data, "DurationTime", decimal.MaxValue);
            Set(format.GetType(), format, "VideoBitrate", decimal.MaxValue);
            Equal("null", Call(data.GetType(), data, "GetApproximateVideoSize", format));
        });
        Test("CR_O019.ExtendedTextBoxNavigationDoesNotPoisonNextDigit", () => {
            using (Control box = (Control)New("murrty.controls.ExtendedTextBox")) {
                Set(box.GetType(), box, "TextType", Enum.Parse(T("murrty.controls.AllowedCharacters"), "NumericOnly"));
                Call(box.GetType(), box, "OnKeyDown", new KeyEventArgs(Keys.Left));
                Call(box.GetType(), box, "OnKeyDown", new KeyEventArgs(Keys.D1));
                KeyPressEventArgs press = new KeyPressEventArgs('1');
                Call(box.GetType(), box, "OnKeyPress", press);
                Require(!press.Handled, "A valid digit was suppressed after navigation");
            }
        });
        Test("CR_O020.VersionParserRejectsMalformedSeparators", () => {
            Type version = T("murrty.updater.Version");
            System.Reflection.MethodInfo parse = version.GetMethods(All).Single(m => m.Name == "TryParse" && m.GetParameters().Length == 2);
            foreach (string valid in new[] { "1", "1.2", "1.2.3", "1.2.3-4" }) {
                object[] args = { valid, Activator.CreateInstance(version) };
                Require((bool)parse.Invoke(null, args), "Valid version rejected: " + valid);
            }
            foreach (string invalid in new[] { "1-2-3", "1a2", "1/2", "1.2-3-4" }) {
                object[] args = { invalid, Activator.CreateInstance(version) };
                Require(!(bool)parse.Invoke(null, args), "Malformed version accepted: " + invalid);
            }
        });
        Test("E2E_O020.InvalidBooleanIniUsesCallerDefault", () => {
            Type iniType = T("youtube_dl_gui.IniProvider");
            System.Reflection.MethodInfo read = iniType.GetMethods(All).Single(m => m.Name == "Read" && m.GetParameters().Length == 4 && m.GetParameters()[0].ParameterType == typeof(bool));
            string ini = (string)iniType.GetField("IniPath", All).GetValue(null);
            string previous = File.ReadAllText(ini);
            try {
                File.WriteAllText(ini, "[youtube-dl-gui]\r\nAuditBool=not-a-bool\r\n");
                Equal(true, read.Invoke(null, new object[] { false, true, null, "AuditBool" }));
                File.WriteAllText(ini, "[youtube-dl-gui]\r\nAuditBool= off \r\n");
                Equal(false, read.Invoke(null, new object[] { true, true, null, "AuditBool" }));
                File.WriteAllText(ini, "[youtube-dl-gui]\r\nAuditBool= on \r\n");
                Equal(true, read.Invoke(null, new object[] { false, false, null, "AuditBool" }));
            }
            finally { File.WriteAllText(ini, previous); }
        });
        Test("E2E_O032.ProgressPercentageIsSafeForUiRange", () => {
            object[] high = { new[] { "[download]", "101%", "of", "10MiB", "at", "1MiB/s", "ETA", "00:10" }, 0f, "" };
            Call(T("youtube_dl_gui.DownloadHelper"), null, "GetTransferData", high);
            Equal(100f, high[1]);
            object[] low = { new[] { "[download]", "-5%", "of", "10MiB", "at", "1MiB/s", "ETA", "00:10" }, 0f, "" };
            Call(T("youtube_dl_gui.DownloadHelper"), null, "GetTransferData", low);
            Equal(0f, low[1]);
            object[] nan = { new[] { "[download]", "NaN%", "of", "10MiB", "at", "1MiB/s", "ETA", "00:10" }, 42f, "" };
            Equal("Could not parse line", Call(T("youtube_dl_gui.DownloadHelper"), null, "GetTransferData", nan));
            Equal(42f, nan[1]);
        });
        Test("E2E_O044.BatchIdsAreUniqueAndReadable", () => {
            Type helper = T("youtube_dl_gui.BatchHelper");
            string first = (string)Call(helper, null, "CreateBatchId");
            string second = (string)Call(helper, null, "CreateBatchId");
            Require(first != second, "Independent batches received the same identifier");
            Require(first.Length > 19 && first[4] == '_' && first[10] == '-', "Batch identifier lost its readable timestamp prefix: " + first);
        });
        Test("Batch.UniqueIdsPropagateToBothOutputBuilders", () => {
            Type downloads = T("youtube_dl_gui.Downloads");
            Type helper = T("youtube_dl_gui.BatchHelper");
            bool oldSeparate = (bool)downloads.GetProperty("SeparateBatchDownloads", All).GetValue(null, null);
            bool oldDate = (bool)downloads.GetProperty("AddDateToBatchDownloadFolders", All).GetValue(null, null);
            try {
                Set(downloads, null, "SeparateBatchDownloads", true);
                Set(downloads, null, "AddDateToBatchDownloadFolders", true);
                string[] ids = Enumerable.Range(0, 6).Select(i => (string)Call(helper, null, "CreateBatchId")).ToArray();
                Equal(ids.Length, ids.Distinct().Count());
                for (int i = 0; i < ids.Length; i++) {
                    if (i % 2 == 0) {
                        using (IDisposable standard = (IDisposable)Download("https://example.invalid/video")) {
                            Set(standard.GetType(), standard, "BatchDownload", true);
                            Set(standard.GetType(), standard, "BatchTime", ids[i]);
                            string command = Generate(standard);
                            Require(command.Contains(ids[i]), "Standard output lost its batch ID: " + command);
                            Require(!ids.Where(x => x != ids[i]).Any(x => command.Contains(x)), "Standard output used another batch ID");
                        }
                    }
                    else {
                        using (IDisposable extended = (IDisposable)New("youtube_dl_gui.ExtendedMediaDetails", "https://example.invalid/video")) {
                            Set(extended.GetType(), extended, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
                            Set(extended.GetType(), extended, "CustomArguments", "--skip-download");
                            Set(extended.GetType(), extended, "BatchDownloadItem", true);
                            Set(extended.GetType(), extended, "BatchDownloadTime", ids[i]);
                            Require((bool)Call(extended.GetType(), extended, "GenerateArguments"), "Extended batch command generation failed");
                            string command = (string)Get(extended, "Arguments");
                            Require(command.Contains(ids[i]), "Extended output lost its batch ID: " + command);
                            Require(!ids.Where(x => x != ids[i]).Any(x => command.Contains(x)), "Extended output used another batch ID");
                        }
                    }
                }
            }
            finally {
                Set(downloads, null, "AddDateToBatchDownloadFolders", oldDate);
                Set(downloads, null, "SeparateBatchDownloads", oldSeparate);
            }
            foreach (string file in new[] { "frmMain.cs", "frmExtendedDownloader.cs", "frmBatchDownloader.cs" }) {
                string source = File.ReadAllText(Path.Combine(RepositoryRoot(), "youtube-dl-gui", "Forms", file));
                Require(source.Contains("string BatchTime = BatchHelper.CreateBatchId();") &&
                    !source.Contains("string BatchTime = BatchHelper.CurrentTime;"), file + " bypasses the shared batch ID generator");
            }
        });
        Test("P001.ApplicationUpdateUrlsUseForkReleases", () => {
            Type links = T("youtube_dl_gui.GithubLinks");
            Equal("https://api.github.com/repos/Proponent-8247/youtube-dl-gui/releases", Call(links, null, "GetApplicationReleaseMetadataUrl", false));
            Equal("https://api.github.com/repos/Proponent-8247/youtube-dl-gui/releases", Call(links, null, "GetApplicationReleaseMetadataUrl", true));
            Equal("https://github.com/Proponent-8247/youtube-dl-gui/releases", links.GetField("ApplicationReleasesUrl", All).GetValue(null));
        });
        Test("ProviderFormats.AudioQualityAndRemuxRespectProvider", () => {
            Type formats = T("youtube_dl_gui.Formats");
            Type saved = T("youtube_dl_gui.Saved");
            Type audioQuality = T("youtube_dl_gui.AudioVBRQualityType");
            Type downloadType = T("youtube_dl_gui.DownloadType");
            int originalQuality = StaticInt(saved, "AudioVBRQuality");
            try {
                using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
                    foreach (int provider in new[] { 0, 1, 2, 3 }) {
                        Set(fixture.Downloads, null, "YtdlType", provider);
                        foreach (int q in Enumerable.Range(0, 11).Concat(new[] { -1, -42, 11, int.MaxValue })) {
                            int expected = q < 0 || q > 10 ? 0 : q == 10 && provider >= 2 ? 9 : q;
                            Set(saved, null, "AudioVBRQuality", q);
                            Equal(q >= 0 && q <= 10 ? q : 0, StaticInt(saved, "AudioVBRQuality"));
                            foreach (bool batch in new[] { false, true }) {
                                using (IDisposable standard = (IDisposable)NewProviderBoundaryDownloader(false)) {
                                    Type type = standard.GetType();
                                    Set(type, standard, "Type", Enum.Parse(downloadType, "Audio"));
                                    Set(type, standard, "UseVBR", true);
                                    Set(type, standard, "AudioVBRQuality", Enum.ToObject(audioQuality, q));
                                    Set(type, standard, "BatchDownload", batch);
                                    Set(type, standard, "BatchTime", "test-batch");
                                    Require(Generate(standard).Contains("--audio-quality " + expected + " "), "Invalid standard VBR: " + provider + "/" + q);
                                }
                                using (IDisposable extended = (IDisposable)NewProviderBoundaryDownloader(true)) {
                                    Type type = extended.GetType();
                                    Set(type, extended, "SelectedType", Enum.Parse(downloadType, "Audio"));
                                    object format = New("youtube_dl_gui.YoutubeDlSubdata+Format");
                                    Set(format.GetType(), format, "Identifier", "140");
                                    Set(format.GetType(), format, "Extension", "m4a");
                                    Set(type, extended, "SelectedAudioItem", new ListViewItem { Tag = format });
                                    Set(type, extended, "AudioEncoderIndex", 1);
                                    Set(type, extended, "AudioVBR", true);
                                    Set(type, extended, "VBRIndex", q);
                                    Set(type, extended, "BatchDownloadItem", batch);
                                    Set(type, extended, "BatchDownloadTime", "test-batch");
                                    Require(ProviderBoundaryGenerate(extended, true), "Extended VBR generation failed");
                                    Require(((string)Get(extended, "Arguments")).Contains("--audio-quality " + expected + " "), "Invalid extended VBR: " + provider + "/" + q);
                                }
                            }
                        }
                        using (Form form = (Form)New("youtube_dl_gui.frmExtendedDownloader")) {
                            RadioButton video = (RadioButton)Field(form, "rbVideo");
                            video.Checked = true;
                            Call(form.GetType(), form, "UpdateRemuxAvailability");
                            // A non-shown form has inherited Enabled=false; the label and
                            // capability check verify the actual control configuration.
                            Label label = (Label)Field(form, "lbVideoRemux");
                            Equal(provider >= 2, label.Text.Contains("yt-dlp only"));
                        }
                        string[] remuxTargets = (string[])formats.GetProperty("ExtendedVideoFormats", All).GetValue(null, null);
                        foreach (bool batch in new[] { false, true }) {
                            for (int index = 0; index <= remuxTargets.Length; index++) {
                                using (IDisposable request = (IDisposable)NewProviderBoundaryDownloader(true)) {
                                    Type type = request.GetType();
                                    Set(type, request, "VideoRemuxIndex", index);
                                    Set(type, request, "BatchDownloadItem", batch);
                                    Set(type, request, "BatchDownloadTime", "test-batch");
                                    bool allowed = index == 0 || provider < 2;
                                    Equal(allowed, ProviderBoundaryGenerate(request, true));
                                    if (allowed) {
                                        string args = (string)Get(request, "Arguments");
                                        Equal(index > 0, args.Contains("--remux-video "));
                                        if (index > 0) Require(args.Contains("--remux-video " + remuxTargets[index - 1]), "Wrong remux target");
                                    }
                                    else Equal(null, Get(request, "Arguments"));
                                }
                            }
                        }
                    }
                }
            }
            finally { Set(saved, null, "AudioVBRQuality", originalQuality); }
        });
        Test("Config.ConversionValuesAreBoundedBeforeSettingsOpens", () => {
            string root = Path.Combine(Environment.CurrentDirectory, "convert-config-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try {
                foreach (string mode in new[] { "conversion-invalid", "conversion-valid" }) {
                    bool valid = mode == "conversion-valid";
                    File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"),
                        "[Converts]\r\nvideoBitrate=" + (valid ? "99999999" : "-5") +
                        "\r\naudioBitrate=" + (valid ? "99999999" : "2147483647") +
                        "\r\nvideoCRF=" + (valid ? "51" : "52") +
                        "\r\nvideoPreset=" + (valid ? "8" : "-1") +
                        "\r\nvideoProfile=" + (valid ? "5" : "2147483647") + "\r\n");
                    using (Process child = Process.Start(new ProcessStartInfo(Self,
                        "--profile-roundtrip-child " + Escape(App.Location) + " " + mode) {
                        WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true
                    })) {
                        Require(WaitForHarnessChild(child, 15000), "Conversion config fixture timed out");
                        Equal(0, child.ExitCode);
                    }
                }
            }
            finally { Directory.Delete(root, true); }
        });
        Test("ProviderPaths.HostFoldersExcludeCredentialsAndRespectPublicSuffix", () => {
            Type helper = T("youtube_dl_gui.DownloadHelper");
            using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
                Type downloads = fixture.Downloads;
                object oldSite = downloads.GetProperty("separateIntoWebsiteURL", All).GetValue(null, null);
                object oldSubdomains = downloads.GetProperty("SubdomainFolderNames", All).GetValue(null, null);
                try {
                    Set(downloads, null, "separateIntoWebsiteURL", true);
                    Set(downloads, null, "SubdomainFolderNames", false);
                    string[,] cases = {
                        { "https://alice:s3cr3t@example.com/video", "example.com" },
                        { "https://alice:s3cr3t@video.example.com:8443/?v=secret", "example.com" },
                        { "https://www.example.com/path", "example.com" },
                        { "https://bbc.co.uk/a", "bbc.co.uk" },
                        { "https://gov.co.uk/b", "gov.co.uk" },
                        { "https://www.a.com.au/a", "a.com.au" },
                        { "https://www.b.com.au/a", "b.com.au" },
                        { "https://x.first.github.io", "first.github.io" },
                        { "https://x.second.github.io", "second.github.io" },
                        { "https://a.b.ck", "a.b.ck" },
                        { "https://a.www.ck", "www.ck" },
                        { "http://localhost:1234/?x=y", "localhost" },
                        { "http://127.0.0.1:1234/", "127.0.0.1" },
                        { "https://b\u00fccher.example/path", "xn--bcher-kva.example" },
                        { "https://x.unknown-suffix.invalid", "x.unknown-suffix.invalid" }
                    };
                    for (int i = 0; i < cases.GetLength(0); i++) {
                        Equal(cases[i, 1], Call(helper, null, "GetUrlBase", cases[i, 0], false));
                        using (IDisposable item = (IDisposable)Download(cases[i, 0])) {
                            string args = Generate(item);
                            int start = args.IndexOf("-o \"", StringComparison.Ordinal);
                            Require(start >= 0, "No output template");
                            int end = args.IndexOf('"', start + 4);
                            Require(end > start, "Output template did not terminate");
                            string output = args.Substring(start, end - start);
                            Require(output.Contains("\\" + cases[i, 1] + "\\"), "Wrong output folder: " + output);
                            Require(!output.Contains("alice") && !output.Contains("s3cr3t"), "Credentials persisted in output folder");
                        }
                    }
                    string ipv6 = (string)Call(helper, null, "GetUrlBase", "http://user:password@[::1]:8080/", false);
                    Require(ipv6.Length > 0 && !ipv6.Contains("user") && !ipv6.Contains("password") &&
                        ipv6.IndexOfAny(Path.GetInvalidFileNameChars()) < 0, "Unsafe IPv6 folder name");
                    Equal("video.example.com", Call(helper, null, "GetUrlBase", "https://video.example.com", true));
                    Set(downloads, null, "SubdomainFolderNames", true);
                    Equal("video.example.com", Call(helper, null, "GetUrlBase", "https://video.example.com", false));
                }
                finally {
                    Set(downloads, null, "separateIntoWebsiteURL", oldSite);
                    Set(downloads, null, "SubdomainFolderNames", oldSubdomains);
                }
            }
        });
        Test("ProviderFormats.LegacyContainersApplyWithoutMerge", () => {
            Type format = T("youtube_dl_gui.VideoFormatType");
            using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
                foreach (int provider in new[] { 0, 1, 2, 3 }) {
                    Set(fixture.Downloads, null, "YtdlType", provider);
                    foreach (string container in new[] { "mkv", "webm" }) {
                        using (IDisposable request = (IDisposable)NewProviderBoundaryDownloader(false)) {
                            Set(request.GetType(), request, "VideoFormat", Enum.Parse(format, container));
                            string args = Generate(request);
                            string expected = provider < 2 ? "--remux-video " + container :
                                "--merge-output-format " + container + " --recode-video " + container;
                            Require(args.Contains(expected), "Missing container postprocessing for " + provider + "/" + container);
                            Equal(provider < 2, args.Contains("--remux-video"));
                        }
                    }
                }
            }
        });
        Test("ProviderFormats.CappedPresetsCannotFallBackAboveRequestedResolution", () => {
            Type formats = T("youtube_dl_gui.Formats");
            Type quality = T("youtube_dl_gui.VideoQualityType");
            foreach (string name in Enum.GetNames(quality).Where(x => x.StartsWith("q", StringComparison.Ordinal))) {
                string digits = new string(name.Skip(1).TakeWhile(char.IsDigit).ToArray());
                string cap = "[height<=" + digits + "]";
                string fps = name.EndsWith("p60", StringComparison.Ordinal) ? "[fps>=48]" :
                    (int.Parse(digits, CultureInfo.InvariantCulture) >= 720 ? "[fps<=32]" : "");
                string normal = (string)Call(formats, null, "GetVideoQualityArgs", Enum.Parse(quality, name));
                string muted = (string)Call(formats, null, "GetVideoQualityArgsNoSound", Enum.Parse(quality, name));
                Equal("-f \"bestvideo" + cap + fps + "+bestaudio/best" + cap + fps + "\"", normal);
                Equal("-f \"bestvideo" + cap + fps + "\"", muted);
                using (IDisposable request = (IDisposable)Download("https://example.invalid/video")) {
                    Set(request.GetType(), request, "VideoQuality", Enum.Parse(quality, name));
                    Set(request.GetType(), request, "SkipAudioForVideos", false);
                    Require(Generate(request).Contains(normal), "Standard arguments lost capped selector " + name);
                    Set(request.GetType(), request, "SkipAudioForVideos", true);
                    Require(Generate(request).Contains(muted), "Standard no-sound arguments lost capped selector " + name);
                }
            }
            Equal("-f \"bestvideo+bestaudio/best\"", Call(formats, null, "GetVideoQualityArgs", Enum.Parse(quality, "best")));
            Equal("-f \"bestvideo\"", Call(formats, null, "GetVideoQualityArgsNoSound", Enum.Parse(quality, "best")));
        });
        Test("Archive.YouTubeVideoExtractionSharesValidation", () => {
            Type helper = T("youtube_dl_gui.DownloadHelper");
            const string id = "AbCdE_123-4";
            foreach (string url in new[] {
                id, "youtube.com/watch?v=" + id, "https://www.youtube.com/watch?v=" + id + "&t=25",
                "https://m.youtube.com/watch?list=example&v=" + id + "#fragment",
                "https://youtu.be/" + id + "?si=example", "http://www.youtu.be/" + id,
                "https://www.youtube.com/shorts/" + id, "https://youtube.com/live/" + id,
                "https://youtube.com/embed/" + id
            }) {
                Equal(true, Call(helper, null, "IsYoutubeLink", url));
                Equal(id, Call(helper, null, "GetYoutubeVideoKey", url));
            }
            foreach (string url in new[] {
                "", id + "x", id.Substring(1), id + "\n",
                "https://youtube.com/watch?list=example",
                "https://youtube.com/channel/" + id,
                "https://youtube.com/watch?v=" + id + "x",
                "https://youtube.com/watch?v=" + id + "&v=ZYXWVUTSRQP",
                "https://youtube.com/watch?v=" + id + "&%76=" + id,
                "https://youtu.be/" + id + "/extra",
                "https://youtube.com.example.invalid/watch?v=" + id,
                "https://youtube.com@example.invalid/watch?v=" + id,
                "https://user@youtube.com/watch?v=" + id,
                "https://youtube.com:1234/watch?v=" + id,
                "ftp://youtube.com/watch?v=" + id
            }) {
                Equal(false, Call(helper, null, "IsYoutubeLink", url));
                Equal(null, Call(helper, null, "GetYoutubeVideoKey", url));
            }
        });
        Test("Progress.CompletionHasNoEta", () => {
            Type helper = T("youtube_dl_gui.DownloadHelper");
            foreach (string progress in new[] {
                "100% of 10MiB in 00:09", "100.0% of 10MiB in 00:09 at 1MiB/s",
                "100%", "100% of 10MiB", "100% in 00:09",
                "100% at 1MiB/s", "100% of 10MiB at 1MiB/s"
            }) {
                object[] args = { ("[download] " + progress).Split(' '), 12f, "stale" };
                Equal(progress, Call(helper, null, "GetTransferData", args));
                Equal(100f, args[1]);
                Equal("", args[2]);
            }
            object[] estimate = { "[download] 20% of ~ 10MiB at 1MiB/s ETA 00:08".Split(' '), 0f, "" };
            Equal("20% of ~10MiB @ 1MiB/s", Call(helper, null, "GetTransferData", estimate));
            Equal(20f, estimate[1]);
            Equal("00:08", estimate[2]);
            object[] active = { "[download] 100% of 10MiB at 1MiB/s ETA 00:00".Split(' '), 0f, "" };
            Equal("100% of 10MiB @ 1MiB/s", Call(helper, null, "GetTransferData", active));
            Equal("00:00", active[2]);
            object[] malformed = { "[download] 100% of".Split(' '), 27f, "" };
            Equal("Could not parse line", Call(helper, null, "GetTransferData", malformed));
            Equal(27f, malformed[1]);
        });
        Test("Progress.MalformedRowsCannotThrow", () => {
            foreach (string percent in new[] { null, "", "%", "NaN%", "Infinity%", "1.0%", "12345678900000%", "0,5%" }) {
                for (int length = 0; length <= 12; length++) {
                    string[] parts = new string[length];
                    for (int i = 0; i < length; i++) parts[i] = "x";
                    if (length > 0) parts[0] = "[download]";
                    if (length > 1) parts[1] = percent;
                    if (length > 3) parts[3] = "~";
                    object[] args = { parts, 0f, "" };
                    Call(T("youtube_dl_gui.DownloadHelper"), null, "GetTransferData", args);
                }
            }
            object[] empty = { null, 0f, "" };
            Call(T("youtube_dl_gui.DownloadHelper"), null, "GetTransferData", empty);
        });
        Test("Progress.PercentageUsesInvariantCulture", () => {
            CultureInfo saved = Thread.CurrentThread.CurrentCulture;
            try {
                Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                object[] args = { new[] { "[download]", "12.5%", "of", "10MiB", "at", "1MiB/s", "ETA", "00:10" }, 0f, "" };
                Call(T("youtube_dl_gui.DownloadHelper"), null, "GetTransferData", args);
                Equal(12.5f, args[1]);
                Equal("00:10", args[2]);
            }
            finally { Thread.CurrentThread.CurrentCulture = saved; }
        });
    }
}
