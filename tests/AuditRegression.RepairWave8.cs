using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using System.Threading;
using System.Threading.Tasks;

internal static partial class AuditRegression {
    private static void FailedConfigWriteDoesNotPoisonCache() {
        Type general = T("youtube_dl_gui.General");
        PropertyInfo property = general.GetProperty("UseStaticYtdl", All);
        Type ini = T("youtube_dl_gui.IniProvider");
        string iniPath = (string)ini.GetField("IniPath", All).GetValue(null);
        bool original = (bool)property.GetValue(null, null);
        bool requested = !original;
        try {
            bool failed = false;
            using (FileStream locked = new FileStream(iniPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) {
                try { property.SetValue(null, requested, null); }
                catch (TargetInvocationException ex) {
                    if (ex.InnerException is IOException) failed = true;
                    else throw;
                }
            }
            Require(failed, "The locked INI fixture did not make the configuration write fail");
            Equal(original, property.GetValue(null, null));

            property.SetValue(null, requested, null);
            Equal(requested, property.GetValue(null, null));
            string saved = File.ReadAllText(iniPath);
            Require(saved.IndexOf("UseStaticYtdl=" + (requested ? "True" : "False"), StringComparison.OrdinalIgnoreCase) >= 0,
                "Retrying the same setting value did not persist it after the write failure was removed");
        }
        finally {
            try { property.SetValue(null, original, null); } catch { }
        }
    }

    private static object ParsedArgumentType(string[] args, out string data) {
        IList parsed = (IList)Call(T("youtube_dl_gui.Arguments"), null, "RetrieveArguments", (object)args);
        Require(parsed.Count == 1, "Expected exactly one parsed argument; got " + parsed.Count);
        object item = parsed[0];
        data = (string)item.GetType().GetField("Item2").GetValue(item);
        return item.GetType().GetField("Item1").GetValue(item);
    }

    private static void DocumentedArchiveAliasesAreParsed() {
        Type argumentType = T("youtube_dl_gui.ArgumentType");
        object video = Enum.Parse(argumentType, "DownloadArchived");
        object audio = Enum.Parse(argumentType, "DownloadArchivedNoSound");
        string operand = "archive-id";
        string[] videoAliases = { "var", "varchive", "videoarchive" };
        string[] audioAliases = { "aar", "aarchive", "audioarchive" };

        foreach (string alias in videoAliases) {
            foreach (string command in new[] { alias, "-" + alias }) {
                string data;
                Equal(video, ParsedArgumentType(new[] { command, operand }, out data));
                Equal(operand, data);
            }
            string protocolData;
            Equal(video, ParsedArgumentType(new[] { "ytdlgui:" + alias + "%20%22" + operand + "%22" }, out protocolData));
            Equal(operand, protocolData);
        }
        foreach (string alias in audioAliases) {
            foreach (string command in new[] { alias, "-" + alias }) {
                string data;
                Equal(audio, ParsedArgumentType(new[] { command, operand }, out data));
                Equal(operand, data);
            }
            string protocolData;
            Equal(audio, ParsedArgumentType(new[] { "ytdlgui:" + alias + "%20%22" + operand + "%22" }, out protocolData));
            Equal(operand, protocolData);
        }

        string compatibilityData;
        Equal(video, ParsedArgumentType(new[] { "ar", operand }, out compatibilityData));
        Equal(operand, compatibilityData);
    }

    private static void ArchiveDispatchUsesOneValidatedRequest() {
        Type program = T("youtube_dl_gui.Program");
        Type downloads = T("youtube_dl_gui.Downloads");
        Type parser = T("youtube_dl_gui.Arguments");
        int originalProvider = StaticInt(downloads, "YtdlType");
        bool originalExtended = (bool)downloads.GetProperty("ExtendedDownloaderPreferExtendedForm", All).GetValue(null, null);
        const string id = "aB1_cD2-eF3";
        int presented = 0, errors = 0;
        bool expectedNoSound = false, expectedExtended = false;
        Action<Form> present = form => {
            using (form) {
                presented++;
                if (expectedExtended && !expectedNoSound) {
                    Equal("frmExtendedDownloader", form.GetType().Name);
                    object media = Get(form, "MediaDetails");
                    Equal("ytarchive:" + id, Get(media, "URL"));
                    Equal(true, Get(media, "Archived"));
                }
                else {
                    Equal("frmDownloader", form.GetType().Name);
                    object request = Get(form, "CurrentDownload");
                    Equal("https://archived.youtube.com/watch?v=" + id, Get(request, "DownloadURL"));
                    Equal((expectedNoSound ? "-f bestvideo " : "") + "ytarchive:" + id, Get(request, "CustomArguments"));
                    Equal(true, Get(request, "MostlyCustomArguments"));
                    Equal(true, Get(request, "ArchivedSource"));
                    Equal(expectedNoSound, Get(request, "SkipAudioForVideos"));
                }
            }
        };
        string lastError = null;
        Action<string> report = message => { errors++; lastError = message; };
        Action<string[], bool> startup = (args, accepted) => {
            object parsed = Call(parser, null, "RetrieveArguments", (object)args);
            int before = presented, beforeErrors = errors;
            Require(accepted == (bool)Call(program, null, "CheckArgsCore", parsed, present, report),
                "Unexpected archive dispatch result for " + string.Join(" ", args) + ": " + lastError);
            Equal(before + (accepted ? 1 : 0), presented);
            Equal(beforeErrors + (accepted ? 0 : 1), errors);
        };
        Action<string, string, bool> ipc = (kind, input, accepted) => {
            object type = Enum.Parse(T("youtube_dl_gui.ArgumentType"), kind);
            long numeric = Convert.ToInt64(type);
            byte[] bytes = Encoding.Unicode.GetBytes(input);
            IntPtr data = Marshal.AllocHGlobal(bytes.Length);
            IntPtr header = IntPtr.Zero;
            try {
                Marshal.Copy(bytes, 0, data, bytes.Length);
                object value = CopyHeader(numeric, bytes.Length, data);
                header = Marshal.AllocHGlobal(Marshal.SizeOf(value));
                Marshal.StructureToPtr(value, header, false);
                Message message = Message.Create(IntPtr.Zero, 0x004A, IntPtr.Zero, header);
                int before = presented, beforeErrors = errors;
                Call(program, null, "ParseCopyDataCore", new object[] { message, "--format unexpected", present, report });
                Equal(before + (accepted ? 1 : 0), presented);
                Equal(beforeErrors + (accepted ? 0 : 1), errors);
                before = presented; beforeErrors = errors;
                Call(program, null, "ProcessCopyDataCore", input, type, "--format unexpected", present, report);
                Equal(before + (accepted ? 1 : 0), presented);
                Equal(beforeErrors + (accepted ? 0 : 1), errors);
            }
            finally {
                if (header != IntPtr.Zero) Marshal.FreeHGlobal(header);
                Marshal.FreeHGlobal(data);
            }
        };
        try {
            foreach (int provider in new[] { 0, 1, 2, 3 }) {
                Set(downloads, null, "YtdlType", provider);
                bool supported = provider < 2;
                foreach (bool extended in new[] { false, true }) {
                    expectedExtended = extended;
                    Set(downloads, null, "ExtendedDownloaderPreferExtendedForm", extended);
                    expectedNoSound = false;
                    string[] valid = { id, "https://www.youtube.com/watch?v=" + id,
                        "https://youtu.be/" + id, "https://youtube.com/shorts/" + id,
                        "https://www.youtube.com/live/" + id, "https://youtube.com/embed/" + id,
                        "https://youtube.com/watch?list=PLsample&v=" + id };
                    string[] invalid = { id.Substring(1), id + "0", "https://youtube.com/playlist?list=PLsample",
                        "https://youtube.com/channel/" + id, "https://youtube.com.example.invalid/watch?v=" + id };
                    using (Form gui = (Form)New("youtube_dl_gui.frmArchiveDownloader")) {
                        Control input = (Control)Field(gui, "txtArchiveDownloaderHint");
                        foreach (string url in valid) {
                            input.Text = url;
                            int before = presented, beforeErrors = errors;
                            Call(gui.GetType(), gui, "DownloadCore", extended, present, report);
                            Equal(before + (supported ? 1 : 0), presented);
                            Equal(beforeErrors + (supported ? 0 : 1), errors);
                            if (!supported) Require(lastError.Contains("require yt-dlp"), "No actionable provider diagnostic");
                            startup(new[] { "-ar", url }, supported);
                            startup(new[] { "ytdlgui:ar%20%22" + url + "%22" }, supported);
                            ipc("DownloadArchived", url, supported);
                        }
                        foreach (string url in invalid) {
                            input.Text = url;
                            int before = presented, beforeErrors = errors;
                            Call(gui.GetType(), gui, "DownloadCore", extended, present, report);
                            Equal(before, presented); Equal(beforeErrors + 1, errors);
                            startup(new[] { "-ar", url }, false);
                            ipc("DownloadArchived", url, false);
                        }
                    }
                    expectedNoSound = true;
                    foreach (string alias in new[] { "aar", "aarchive", "audioarchive" }) {
                        startup(new[] { "-" + alias, id }, supported);
                        startup(new[] { "ytdlgui:" + alias + "%20%22" + id + "%22" }, supported);
                    }
                    ipc("DownloadArchivedNoSound", id, supported);
                }
            }
            // Revalidate a previously constructed request after a provider
            // change. This exercises the actual generation guard without
            // relying on any network or installed provider executable.
            Set(downloads, null, "YtdlType", 0);
            object[] create = { id, false, true, null, null };
            Equal(true, Call(program, null, "TryCreateArchiveDownloadForm", create));
            using (Form form = (Form)create[3]) {
                object request = Get(form, "CurrentDownload");
                Set(downloads, null, "YtdlType", 2);
                string diagnostic = null;
                Equal(false, Call(request.GetType(), request, "GenerateArguments", (Action<string>)(s => diagnostic = s)));
                Require(diagnostic != null && diagnostic.Contains("require yt-dlp"), "Archive generator did not reject changed provider");
                Equal(null, Get(request, "Arguments"));
            }
        }
        finally {
            Set(downloads, null, "ExtendedDownloaderPreferExtendedForm", originalExtended);
            Set(downloads, null, "YtdlType", originalProvider);
        }
    }

    private static void IniValuesRoundTripWithoutTruncation() {
        Type ini = T("youtube_dl_gui.IniProvider");
        string section = "AuditLongValue";
        MethodInfo write = ini.GetMethods(All).Single(m => m.Name == "Write" && m.GetParameters()[0].ParameterType == typeof(string));
        MethodInfo read = ini.GetMethods(All).Single(m => m.Name == "Read" && m.GetParameters()[0].ParameterType == typeof(string));
        Action<string, string> put = (key, value) => {
            try { write.Invoke(null, new object[] { value, section, key }); }
            catch (TargetInvocationException e) { throw e.InnerException; }
        };
        Func<string, string> get = key => (string)read.Invoke(null, new object[] { "", "default", section, key });
        string large = string.Concat(Enumerable.Repeat("--match-title a|b ", 1500)) + "--final-option";
        put("Long", large);
        string restored = get("Long");
        Require(restored == large, "INI long value changed: expected " + large.Length + ", read " + restored.Length);
        put("Short", "ordinary");
        Equal("ordinary", get("Short"));
        put("Empty", "");
        Equal("default", get("Empty"));
        Equal("default", get("Missing"));
        put("DeleteMe", "present");
        put("DeleteMe", null);
        Equal("default", get("DeleteMe"));
        Throws<IOException>(() => put("Short", new string('x', 90014)));
        Equal("ordinary", get("Short"));

        // Exercise an actual old/manually-created oversized value, not only
        // the new write guard. The Windows profile API may wrap its length.
        string iniPath = (string)ini.GetField("IniPath", All).GetValue(null);
        byte[] previous = File.ReadAllBytes(iniPath);
        try {
            File.AppendAllText(iniPath, "\r\n[AuditOversizedLegacy]\r\nValue=" + new string('x', 90014) + "\r\n");
            try {
                read.Invoke(null, new object[] { "", "default", "AuditOversizedLegacy", "Value" });
                throw new Exception("Accepted an oversized legacy profile line");
            }
            catch (TargetInvocationException e) {
                Require(e.InnerException is IOException, "Oversized legacy input did not fail closed");
            }
        }
        finally { File.WriteAllBytes(iniPath, previous); }
        Equal("ordinary", get("Short"));
    }

    private static readonly string[] PresetHistoryValues = {
        "--first", "--match-title \"a|b\" --output \"caf\u00e9-\u03bb\"", "--third  "
    };

    private static int RunPresetHistoryChild(string assemblyPath, string mode) {
        if (mode.StartsWith("preserve-", StringComparison.Ordinal))
            return RunPresetPreservationChild(assemblyPath, mode);
        try {
            App = Assembly.LoadFrom(assemblyPath);
            Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
            Type custom = T("youtube_dl_gui.CustomArguments");
            Type saved = T("youtube_dl_gui.Saved");
            Func<string, string[]> entries = name => ((IEnumerable)custom.GetProperty(name, All).GetValue(null, null)).Cast<string>().ToArray();
            if (mode == "write") {
                Equal(2, entries("YtdlArguments").Length);
                Equal("--first", entries("YtdlArguments")[0]);
                Equal("--third", entries("YtdlArguments")[1]);
                // Start with legacy presets, then replace using actual history writers.
                ((IList)custom.GetProperty("YtdlArguments", All).GetValue(null, null)).Clear();
                ((IList)custom.GetProperty("FfmpegArguments", All).GetValue(null, null)).Clear();
                foreach (string preset in PresetHistoryValues) {
                    Call(custom, null, "AddYtdlArgument", preset, true);
                    Call(custom, null, "AddFfmpegArgument", preset, true);
                }
                Equal(true, Call(custom, null, "SaveYtdlHistory", 1));
                Set(saved, null, "ConvertCustomArgumentsIndex", 1);
                Set(saved, null, "downloadType", 2);
                object[] args = { new[] { PresetHistoryValues[0], "", PresetHistoryValues[0], PresetHistoryValues[1], PresetHistoryValues[2] }, null };
                Equal(true, Call(custom, null, "TryWriteArgsFile", args));
            }
            else {
                string[] download = entries("YtdlArguments");
                string[] conversion = entries("FfmpegArguments");
                Require(download.SequenceEqual(PresetHistoryValues), "Restored downloader presets changed");
                Require(conversion.SequenceEqual(PresetHistoryValues), "Restored converter presets changed");
                Equal(PresetHistoryValues[1], custom.GetProperty("LastUsedYtdlArgument", All).GetValue(null, null));
                Equal(PresetHistoryValues[1], custom.GetProperty("LastUsedFfmpegArgument", All).GetValue(null, null));
                Type main = T("youtube_dl_gui.frmMain");
                if (mode == "file") {
                    Equal(1, StaticInt(T("youtube_dl_gui.General"), "SaveCustomArgs"));
                    using (Form form = (Form)New("youtube_dl_gui.frmMain")) {
                        Call(main, form, "frmMain_Load", form, EventArgs.Empty);
                        ComboBox presets = (ComboBox)main.GetField("cbCustomArguments", All).GetValue(form);
                        Equal(1, presets.SelectedIndex);
                        Equal(PresetHistoryValues[1], presets.Text);
                    }
                }
                object[] request = { "https://example.invalid/video", null, null };
                Equal(true, Call(main, null, "TryCreateArgsFileDownload", request));
                Equal(PresetHistoryValues[1], Get(request[1], "CustomArguments"));
                Set(saved, null, "CustomArgumentsIndex", 99);
                Equal(false, Call(main, null, "TryCreateArgsFileDownload", request));
                Equal(null, request[1]);
                File.WriteAllLines(Path.Combine(Environment.CurrentDirectory, "args.txt"), new[] { "", "--sole", "--sole" });
                Equal(true, Call(main, null, "TryCreateArgsFileDownload", request));
                Equal("--sole", Get(request[1], "CustomArguments"));
                object[] corrupt = { "@ytdlgui-history-v1@|invalid base64!", null };
                Equal(false, Call(custom, null, "TryDecodeHistory", corrupt));
                Equal(0, ((string[])corrupt[1]).Length);
                // Restore the exact original file/index for the next fresh
                // process, now configured for file-backed presets.
                Set(saved, null, "CustomArgumentsIndex", 1);
                Set(T("youtube_dl_gui.General"), null, "SaveCustomArgs", 1);
                File.WriteAllLines("args.txt", new[] { PresetHistoryValues[0], "", PresetHistoryValues[0], PresetHistoryValues[1], PresetHistoryValues[2] }, new UTF8Encoding(false));
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 7; }
    }

    private static int RunPresetPreservationChild(string assemblyPath, string mode) {
        try {
            App = Assembly.LoadFrom(assemblyPath);
            Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
            Type custom = T("youtube_dl_gui.CustomArguments");
            IList entries;
            if (mode == "preserve-lock") {
                using (FileStream locked = new FileStream("args.txt", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    entries = (IList)custom.GetProperty("YtdlArguments", All).GetValue(null, null);
                Equal(0, entries.Count);
            }
            else entries = (IList)custom.GetProperty("YtdlArguments", All).GetValue(null, null);
            if (mode == "preserve-external") File.WriteAllText("args.txt", "--external edit", new UTF8Encoding(false));
            bool validEdit = mode == "preserve-valid";
            bool reset = mode == "preserve-reset";
            if (validEdit) Call(custom, null, "AddYtdlArgument", "--new", true);
            if (reset) entries.Clear();
            byte[] previous = File.ReadAllBytes("args.txt");
            string warning = null;
            using (Form form = (Form)New("youtube_dl_gui.frmMain")) {
                Call(form.GetType(), form, "frmMain_Load", form, EventArgs.Empty);
                var closing = new FormClosingEventArgs(CloseReason.UserClosing, false);
                Call(form.GetType(), form, "SaveBeforeClosing", closing, (Action<string>)(message => warning = message));
                Equal(false, closing.Cancel);
            }
            if (validEdit) {
                Require(File.ReadAllLines("args.txt").SequenceEqual(new[] { "--old", "--new" }), "Valid preset edits were not saved");
                Equal(null, warning);
            }
            else if (reset) {
                Equal(0L, new FileInfo("args.txt").Length);
                Equal(null, warning);
            }
            else {
                Require(File.ReadAllBytes("args.txt").SequenceEqual(previous), "Shutdown overwrote an unread or externally edited args.txt");
                Require(warning != null && warning.Contains("args.txt"), "Preset preservation was not reported");
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 9; }
    }

    private static void FailedOrChangedPresetFilesSurviveActualMainClose() {
        foreach (string mode in new[] { "bytes", "lines", "length", "encoding", "lock", "external", "valid", "reset" }) {
            string root = Path.Combine(Environment.CurrentDirectory, "preset-preserve-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try {
                File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"),
                    "[General]\r\nSaveCustomArgs=1\r\nDeleteUpdaterOnStartup=False\r\n[Batch]\r\nImportMaxBytes=4096\r\nImportMaxLines=3\r\nArgumentImportMaxCharacters=256\r\n[DownloadHistory]\r\nEnabled=False\r\nEverEnabled=False\r\n");
                byte[] bytes = mode == "encoding" ? new byte[] { 0xC3, 0x28 } : Encoding.UTF8.GetBytes(
                    mode == "bytes" ? new string('x', 4097) : mode == "lines" ? "a\nb\nc\nd" :
                    mode == "length" ? new string('x', 257) : "--old");
                File.WriteAllBytes(Path.Combine(root, "args.txt"), bytes);
                using (Process child = Process.Start(new ProcessStartInfo(Self,
                    "--preset-history-child " + Escape(App.Location) + " preserve-" + mode) {
                    WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true
                })) {
                    Require(WaitForHarnessChild(child, 15000), "Preset preservation child hung: " + mode);
                    Equal(0, child.ExitCode);
                }
            }
            finally { Directory.Delete(root, true); }
        }
    }

    private static void PresetHistorySurvivesRestartAndTraySelection() {
        string root = Path.Combine(Environment.CurrentDirectory, "preset-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"),
                "[General]\r\nSaveCustomArgs=2\r\nDeleteUpdaterOnStartup=False\r\n[Saved]\r\nDownloadCustomArguments=--first|--third\r\n" +
                "ConvertCustomArguments=--first|--third\r\nCustomArgumentsIndex=1\r\nConvertCustomArgumentsIndex=1\r\n");
            foreach (string mode in new[] { "write", "read", "file" }) {
                using (Process child = Process.Start(new ProcessStartInfo(Self,
                    "--preset-history-child " + Escape(App.Location) + " " + mode) {
                    WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true
                })) {
                    Require(WaitForHarnessChild(child, 15000), "Preset history child hung");
                    Equal(0, child.ExitCode);
                }
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static int RunPresetPrivacyChild(string assemblyPath) {
        try {
            App = Assembly.LoadFrom(assemblyPath);
            Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
            Type general = T("youtube_dl_gui.General");
            Type saved = T("youtube_dl_gui.Saved");
            Type custom = T("youtube_dl_gui.CustomArguments");
            Type batch = T("youtube_dl_gui.Batch");
            const string secret = "--password AUDIT-PRESET-SECRET-SENTINEL";
            string ini = Path.Combine(Environment.CurrentDirectory, "youtube-dl-gui.ini");
            string argsFile = Path.Combine(Environment.CurrentDirectory, "args.txt");
            Equal(0, StaticInt(general, "SaveCustomArgs"));
            Call(custom, null, "AddYtdlArgument", secret, true);
            Call(custom, null, "AddFfmpegArgument", secret, true);
            Set(saved, null, "convertCustom", secret);
            Set(batch, null, "CustomArguments", secret);
            Equal(secret, custom.GetProperty("LastUsedYtdlArgument", All).GetValue(null, null));
            Equal(secret, custom.GetProperty("LastUsedFfmpegArgument", All).GetValue(null, null));
            Equal(secret, saved.GetProperty("convertCustom", All).GetValue(null, null));
            Equal(secret, batch.GetProperty("CustomArguments", All).GetValue(null, null));
            Equal(true, Call(custom, null, "SaveYtdlHistory", 0));
            object[] fileSave = { 0, null };
            Equal(true, Call(custom, null, "TrySaveYtdlFileHistory", fileSave));
            Action verifyNoSecret = () => {
                Require(!File.ReadAllText(ini).Contains("AUDIT-PRESET-SECRET-SENTINEL"), "Secret persisted in INI");
                Equal("", saved.GetProperty("DownloadCustomArguments", All).GetValue(null, null));
                Equal("", saved.GetProperty("ConvertCustomArguments", All).GetValue(null, null));
                Require(!File.Exists(argsFile), "Secret or unsolicited history persisted to args.txt");
            };
            verifyNoSecret();

            // Exercise actual Settings Save event handlers and consent controls.
            // The native warning is the only substituted UI operation.
            DialogResult answer = DialogResult.No;
            int warnings = 0;
            Func<string, string, MessageBoxButtons, MessageBoxIcon, DialogResult> prompt = (message, title, buttons, icon) => {
                Require(title == "Custom argument persistence", "Unexpected prompt: " + title);
                Require(message.Contains("unencrypted") && message.Contains("passwords") && message.Contains("no automatic check"), "Persistence warning incomplete");
                Equal(MessageBoxButtons.YesNo, buttons);
                warnings++;
                return answer;
            };
            Func<Form, DialogResult> present = form => DialogResult.Cancel;
            Action<int, string> consent = (mode, field) => {
                int before = StaticInt(general, "SaveCustomArgs");
                using (Form form = (Form)New("youtube_dl_gui.frmSettings", prompt, present)) {
                    Type type = form.GetType();
                    Call(type, form, "frmSettings_Load", form, EventArgs.Empty);
                    ((RadioButton)type.GetField(field, All).GetValue(form)).Checked = true;
                    answer = DialogResult.No;
                    Call(type, form, "btnSettingsSave_Click", form, EventArgs.Empty);
                    Equal(before, StaticInt(general, "SaveCustomArgs"));
                    Require(!form.IsDisposed, "Declining persistence closed Settings");
                    answer = DialogResult.Yes;
                    Call(type, form, "btnSettingsSave_Click", form, EventArgs.Empty);
                    Equal(mode, StaticInt(general, "SaveCustomArgs"));
                }
            };
            consent(1, "rbSettingsGeneralCustomArgumentsSaveAsArgsText");
            Equal(false, Call(custom, null, "TrySaveYtdlFileHistory", fileSave));
            verifyNoSecret();
            consent(2, "rbSettingsGeneralCustomArgumentsSaveInSettings");
            Equal(4, warnings);
            Equal(false, Call(custom, null, "SaveYtdlHistory", 0));
            Call(custom, null, "AddFfmpegArgument", "--headers \"Authorization: Bearer AUDIT-PRESET-SECRET-SENTINEL\"", true);
            Set(saved, null, "convertCustom", "--headers \"Authorization: Bearer AUDIT-PRESET-SECRET-SENTINEL\"");
            Set(batch, null, "CustomArguments", "--add-header \"Authorization: Bearer AUDIT-PRESET-SECRET-SENTINEL\"");
            verifyNoSecret();

            foreach (string sensitive in new[] { "-p dummy", "--password=dummy", "--add-header \"Authorization: Bearer dummy\"", "--url https://user:pass@example.invalid/", "--url https://example.invalid/?token=dummy", "--cookies cookies.txt" })
                Equal(true, Call(custom, null, "MayContainCredentials", sensitive));
            ((IList)custom.GetProperty("YtdlArguments", All).GetValue(null, null)).Clear();
            ((IList)custom.GetProperty("FfmpegArguments", All).GetValue(null, null)).Clear();
            const string safe = "--match-title \"a|b\"";
            Call(custom, null, "AddYtdlArgument", safe, true);
            Call(custom, null, "AddFfmpegArgument", safe, true);
            Equal(true, Call(custom, null, "SaveYtdlHistory", 0));
            string encoded = (string)saved.GetProperty("DownloadCustomArguments", All).GetValue(null, null);
            Require(((string[])Call(custom, null, "ReadHistory", encoded)).SequenceEqual(new[] { safe }), "Explicit settings persistence broken");
            Set(general, null, "SaveCustomArgs", 1);
            Equal(true, Call(custom, null, "TrySaveYtdlFileHistory", fileSave));
            Require(File.ReadAllLines(argsFile).SequenceEqual(new[] { safe }), "Explicit file persistence broken");
            Require(!File.ReadAllText(ini).Contains("AUDIT-PRESET-SECRET-SENTINEL"), "Secret persisted after opting in");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 8; }
    }

    private static void CustomPresetPersistenceIsInformedAndSessionOnlyByDefault() {
        string root = Path.Combine(Environment.CurrentDirectory, "preset-privacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"), "[General]\r\n[DownloadHistory]\r\nEnabled=False\r\nEverEnabled=False\r\n");
            using (Process child = Process.Start(new ProcessStartInfo(Self, "--preset-privacy-child " + Escape(App.Location)) {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true
            })) {
                Require(WaitForHarnessChild(child, 20000), "Preset privacy child hung");
                Equal(0, child.ExitCode);
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static int RunVbrDispatchChild(string assemblyPath, int provider, int stored) {
        try {
            App = Assembly.LoadFrom(assemblyPath);
            Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
            Type downloads = T("youtube_dl_gui.Downloads");
            Type saved = T("youtube_dl_gui.Saved");
            Type program = T("youtube_dl_gui.Program");
            Type parser = T("youtube_dl_gui.Arguments");
            int expected = stored < 0 || stored > 10 ? 0 : stored;
            int effective = expected == 10 && provider >= 2 ? 9 : expected;
            Equal(expected, StaticInt(saved, "AudioVBRQuality"));
            Equal(provider, StaticInt(downloads, "YtdlType"));
            Require((bool)downloads.GetProperty("AudioDownloadAsVBR", All).GetValue(null, null), "VBR config not loaded");
            Set(T("youtube_dl_gui.Verification"), null, "YoutubeDlPath", Self);
            Set(T("youtube_dl_gui.Verification"), null, "FFmpegPath", Self);
            int presented = 0;
            Action<Form> present = form => {
                using (form) {
                    Equal("frmDownloader", form.GetType().Name);
                    object info = Get(form, "CurrentDownload");
                    Equal(true, Get(info, "UseVBR"));
                    Equal(expected, Convert.ToInt32(Get(info, "AudioVBRQuality")));
                    string args = Generate(info);
                    Require(args.Contains("--audio-quality " + effective + " "), "Unsafe or unexpected quality generated");
                    presented++;
                }
            };
            Action<string> report = message => { throw new Exception("Unexpected error: " + message); };
            const string source = "https://example.invalid/video";
            foreach (string[] args in new[] { new[] { "-a", source }, new[] { "ytdlgui:a%20%22" + source + "%22" } }) {
                object parsed = Call(parser, null, "RetrieveArguments", (object)args);
                Equal(true, Call(program, null, "CheckArgsCore", parsed, present, report));
            }
            object kind = Enum.Parse(T("youtube_dl_gui.ArgumentType"), "DownloadAudio");
            byte[] bytes = Encoding.Unicode.GetBytes(source);
            IntPtr data = Marshal.AllocHGlobal(bytes.Length), header = IntPtr.Zero;
            try {
                Marshal.Copy(bytes, 0, data, bytes.Length);
                object value = CopyHeader(Convert.ToInt64(kind), bytes.Length, data);
                header = Marshal.AllocHGlobal(Marshal.SizeOf(value));
                Marshal.StructureToPtr(value, header, false);
                Message message = Message.Create(IntPtr.Zero, 0x004A, IntPtr.Zero, header);
                Call(program, null, "ParseCopyDataCore", new object[] { message, "", present, report });
                Call(program, null, "ProcessCopyDataCore", source, kind, "", present, report);
            }
            finally {
                if (header != IntPtr.Zero) Marshal.FreeHGlobal(header);
                Marshal.FreeHGlobal(data);
            }
            Equal(4, presented);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 9; }
    }

    private static void PersistedVbrQualitySurvivesActualCliAndIpcDispatch() {
        string root = Path.Combine(Environment.CurrentDirectory, "vbr-dispatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            // Separate CLR process per value exercises static config loading,
            // rather than assigning the already-normalized in-memory property.
            foreach (int provider in new[] { 0, 2 }) {
                foreach (int quality in Enumerable.Range(0, 11).Concat(new[] { -1, 11, int.MaxValue })) {
                    File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"),
                        "[Downloads]\r\nYtdlType=" + provider + "\r\nAudioDownloadAsVBR=True\r\nExtendedDownloaderPreferExtendedForm=False\r\n" +
                        "[Saved]\r\nAudioVBRQuality=" + quality + "\r\n[DownloadHistory]\r\nEnabled=False\r\n");
                    using (Process child = Process.Start(new ProcessStartInfo(Self,
                        "--vbr-dispatch-child " + Escape(App.Location) + " " + provider + " " + quality) {
                        WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true
                    })) {
                        Require(WaitForHarnessChild(child, 15000), "VBR dispatch child hung");
                        Require(child.ExitCode == 0, "VBR dispatch failed for provider=" + provider + ", stored=" + quality);
                    }
                }
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static int RunProfileRoundtripChild(string assemblyPath, string mode) {
        try {
            App = Assembly.LoadFrom(assemblyPath);
            Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
            Type ini = T("youtube_dl_gui.IniProvider");
            if (mode == "conversion-invalid" || mode == "conversion-valid") {
                bool valid = mode == "conversion-valid";
                object conversion = New("youtube_dl_gui.ConvertInfo", "input.mkv", "output.mp4");
                Equal(valid ? 99999999 : 7500, Get(conversion, "VideoBitrate"));
                Equal(valid ? 99999999 : 256, Get(conversion, "AudioBitrate"));
                Equal(valid ? 51 : 8, Get(conversion, "VideoCRF"));
                Equal(valid ? 8 : 5, Get(conversion, "VideoPreset"));
                Equal(valid ? 5 : 1, Get(conversion, "VideoProfile"));
                return 0;
            }
            const string section = "AuditProfileRestart";
            string longArgument = string.Concat(Enumerable.Repeat("--match-title a|b ", 1200)) + "--end-argument";
            string longSchema = string.Concat(Enumerable.Repeat("%(id)s.%(ext)s|", 1200)) + "%(title)s.%(ext)s";
            // Bind the fixture to the actual compiled INI overloads rather than
            // assuming that every project uses the same Point/Size/Version aliases.
            Func<string, object[], object> typedValue = (name, constructorArgs) => {
                Type type = ini.GetMethods(All).Where(method => method.Name == "Write")
                    .Select(method => method.GetParameters()[0].ParameterType)
                    .Distinct().Single(candidate => candidate.Name == name);
                return Activator.CreateInstance(type, constructorArgs);
            };
            object[] values = { longArgument, longSchema, "normal", true, -12345,
                typedValue("Point", new object[] { -55, 77 }),
                typedValue("Size", new object[] { 321, 654 }),
                typedValue("Version", new object[] { (byte)2, (byte)3, (byte)4, (byte)5 }) };
            for (int i = 0; i < values.Length; i++) {
                object value = values[i];
                Type type = value.GetType();
                string key = "Value" + i;
                if (mode == "write") {
                    MethodInfo write = ini.GetMethod("Write", All, null, new[] { type, typeof(string), typeof(string) }, null);
                    write.Invoke(null, new[] { value, section, key });
                }
                else {
                    MethodInfo read = ini.GetMethod("Read", All, null, new[] { type, type, typeof(string), typeof(string) }, null);
                    object fallback = type == typeof(string) ? "" : Activator.CreateInstance(type);
                    object actual = read.Invoke(null, new[] { fallback, fallback, section, key });
                    Require(value.Equals(actual), "INI restart roundtrip failed for " + type.Name + "/" + key);
                }
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 10; }
    }

    private static void NativeProfileValuesSurviveFreshProcessAndAllTypes() {
        string root = Path.Combine(Environment.CurrentDirectory, "profile-restart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"), "[AuditProfileRestart]\r\n");
            foreach (string mode in new[] { "write", "read" }) {
                using (Process child = Process.Start(new ProcessStartInfo(Self,
                    "--profile-roundtrip-child " + Escape(App.Location) + " " + mode) {
                    WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true, RedirectStandardOutput = true
                })) {
                    Task<string> stderr = child.StandardError.ReadToEndAsync();
                    Task<string> stdout = child.StandardOutput.ReadToEndAsync();
                    Require(WaitForHarnessChild(child, 15000), "Native profile child hung");
                    Require(Task.WaitAll(new Task[] { stdout, stderr }, 2000), "Native profile child output did not close");
                    Require(child.ExitCode == 0, "Native profile " + mode + " failed: " + stderr.Result);
                }
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static int RunStaticToolChild(string assemblyPath) {
        try {
            App = Assembly.LoadFrom(assemblyPath);
            ConfigureMainLifecycleFixture();
            Type general = T("youtube_dl_gui.General");
            Type verification = T("youtube_dl_gui.Verification");
            Type downloads = T("youtube_dl_gui.Downloads");
            string root = Environment.CurrentDirectory;
            string alternate = Path.Combine(root, "alternate");
            string pinned = Path.Combine(root, "pinned");
            string replacement = Path.Combine(root, "replacement");
            foreach (string directory in new[] { alternate, pinned, replacement }) Directory.CreateDirectory(directory);
            foreach (string directory in new[] { alternate, pinned, replacement }) {
                foreach (string name in new[] { "yt-dlp.exe", "ffmpeg.exe", "ffprobe.exe" })
                    File.Copy(Self, Path.Combine(directory, name));
            }
            Environment.SetEnvironmentVariable("PATH", alternate + ";" + Environment.GetEnvironmentVariable("PATH"));
            string provider = Path.Combine(pinned, "yt-dlp.exe"), ffmpeg = Path.Combine(pinned, "ffmpeg.exe");
            string newProvider = Path.Combine(replacement, "yt-dlp.exe"), newFfmpeg = Path.Combine(replacement, "ffmpeg.exe");
            Set(downloads, null, "YtdlType", 0);
            Set(general, null, "UseStaticYtdl", true);
            Set(general, null, "UseStaticFFmpeg", true);
            Set(general, null, "ytdlPath", provider);
            Set(general, null, "ffmpegPath", ffmpeg);
            Call(verification, null, "Refresh");
            Equal(provider, verification.GetProperty("YoutubeDlPath", All).GetValue(null, null));
            Equal(ffmpeg, verification.GetProperty("FFmpegPath", All).GetValue(null, null));
            Equal(Path.Combine(pinned, "ffprobe.exe"), verification.GetProperty("FFprobePath", All).GetValue(null, null));
            File.Delete(provider);
            File.Delete(ffmpeg);
            Equal(false, Call(verification, null, "RefreshYoutubeDlLocation"));
            Equal(false, Call(verification, null, "RefreshFFmpegLocation"));
            foreach (string property in new[] { "YoutubeDlPath", "FFmpegPath", "FFprobePath" })
                Equal(null, verification.GetProperty(property, All).GetValue(null, null));
            foreach (string property in new[] { "YoutubeDlAvailable", "FfmpegAvailable", "FfprobeAvailable" })
                Equal(false, verification.GetProperty(property, All).GetValue(null, null));

            Func<string, string, MessageBoxButtons, MessageBoxIcon, DialogResult> prompt =
                (message, title, buttons, icon) => { throw new Exception("Unexpected settings prompt: " + title); };
            Func<Form, DialogResult> present = form => DialogResult.Cancel;
            using (Form form = (Form)New("youtube_dl_gui.frmSettings", prompt, present)) {
                Type type = form.GetType();
                Call(type, form, "frmSettings_Load", form, EventArgs.Empty);
                Equal(provider, ((Control)Field(form, "txtSettingsGeneralYoutubeDlPath")).Text);
                Equal(ffmpeg, ((Control)Field(form, "txtSettingsGeneralFFmpegPath")).Text);
                Call(type, form, "btnSettingsSave_Click", form, EventArgs.Empty);
            }
            Equal(provider, general.GetProperty("ytdlPath", All).GetValue(null, null));
            Equal(ffmpeg, general.GetProperty("ffmpegPath", All).GetValue(null, null));

            using (Form form = (Form)New("youtube_dl_gui.frmSettings", prompt, present)) {
                Type type = form.GetType();
                Call(type, form, "frmSettings_Load", form, EventArgs.Empty);
                Call(type, form, "BrowseStaticDownloader", (Func<OpenFileDialog, DialogResult>)(dialog => DialogResult.Cancel));
                Equal(provider, ((Control)Field(form, "txtSettingsGeneralYoutubeDlPath")).Text);
                Call(type, form, "BrowseStaticDownloader", (Func<OpenFileDialog, DialogResult>)(dialog => {
                    dialog.FileName = newProvider; return DialogResult.OK;
                }));
                Call(type, form, "BrowseStaticFfmpeg", (Func<OpenFileDialog, DialogResult>)(dialog => {
                    dialog.FileName = newFfmpeg; return DialogResult.OK;
                }));
                // Changing the provider dropdown must not discard an explicit, unsaved browse selection.
                ComboBox providers = (ComboBox)Field(form, "cbSettingsDownloadsUpdatingYtdlType");
                providers.SelectedIndex = 1;
                providers.SelectedIndex = 0;
                Equal(newProvider, ((Control)Field(form, "txtSettingsGeneralYoutubeDlPath")).Text);
                Call(type, form, "btnSettingsSave_Click", form, EventArgs.Empty);
            }
            Equal(newProvider, general.GetProperty("ytdlPath", All).GetValue(null, null));
            Equal(newFfmpeg, general.GetProperty("ffmpegPath", All).GetValue(null, null));
            Equal(newProvider, verification.GetProperty("YoutubeDlPath", All).GetValue(null, null));
            Equal(newFfmpeg, verification.GetProperty("FFmpegPath", All).GetValue(null, null));
            Equal(Path.Combine(replacement, "ffprobe.exe"), verification.GetProperty("FFprobePath", All).GetValue(null, null));

            Set(general, null, "UseStaticYtdl", false);
            Set(general, null, "UseStaticFFmpeg", false);
            Call(verification, null, "Refresh");
            Require((bool)verification.GetProperty("YoutubeDlAvailable", All).GetValue(null, null), "Non-static provider discovery failed");
            Require((bool)verification.GetProperty("FfmpegAvailable", All).GetValue(null, null), "Non-static FFmpeg discovery failed");
            Require(!string.Equals(newProvider, (string)verification.GetProperty("YoutubeDlPath", All).GetValue(null, null), StringComparison.OrdinalIgnoreCase), "Non-static provider remained pinned");
            Require(!string.Equals(newFfmpeg, (string)verification.GetProperty("FFmpegPath", All).GetValue(null, null), StringComparison.OrdinalIgnoreCase), "Non-static FFmpeg remained pinned");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 13; }
    }

    private static void StaticToolPathsDoNotFallbackOrRebind() {
        string root = Path.Combine(Environment.CurrentDirectory, "static-tools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"), "[General]\r\n[DownloadHistory]\r\nEnabled=False\r\n");
            using (Process child = Process.Start(new ProcessStartInfo(Self, "--static-tool-child " + Escape(App.Location)) {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            })) {
                Task<string> stderr = child.StandardError.ReadToEndAsync(), stdout = child.StandardOutput.ReadToEndAsync();
                Require(WaitForHarnessChild(child, 20000), "Static tool child hung");
                Require(Task.WaitAll(new Task[] { stdout, stderr }, 2000), "Static tool child output did not close");
                Require(child.ExitCode == 0, "Static tool child failed: " + stderr.Result);
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static void ConfigureMainLifecycleFixture() {
        Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
        Type general = T("youtube_dl_gui.General");
        Set(general, null, "CheckForUpdatesOnLaunch", false);
        Set(general, null, "AutoUpdateYoutubeDl", false);
        Set(general, null, "DeleteUpdaterOnStartup", false);
        Set(general, null, "ClearClipboardOnDownload", false);
        Type downloads = T("youtube_dl_gui.Downloads");
        Set(downloads, null, "ExtendedDownloaderPreferExtendedForm", false);
        Set(downloads, null, "downloadPath", Environment.CurrentDirectory);
        Set(downloads, null, "CloseDownloaderAfterFinish", true);
    }

    private static int RunMainPreferencesChild(string assemblyPath, string mode, int stored) {
        try {
            App = Assembly.LoadFrom(assemblyPath);
            ConfigureMainLifecycleFixture();
            Type main = T("youtube_dl_gui.frmMain");
            Type saved = T("youtube_dl_gui.Saved");
            string[] radioNames = { "rbConvertVideo", "rbConvertAudio", "rbConvertCustom", "rbConvertAuto", "rbConvertAutoFFmpeg" };
            int[] codes = { 0, 1, 2, -1, 6 };
            int index = Array.IndexOf(codes, stored);
            using (Form form = (Form)New("youtube_dl_gui.frmMain")) {
                if (mode == "read") {
                    Call(main, form, "frmMain_Load", form, EventArgs.Empty);
                    int selected = index < 0 ? 0 : index;
                    foreach (string name in radioNames)
                        Equal(name == radioNames[selected], ((RadioButton)Field(form, name)).Checked);
                    Equal(true, ((RadioButton)Field(form, "rbAudio")).Checked);
                }
                else {
                    form.Show();
                    Application.DoEvents();
                    if (mode == "failure") {
                        string path = Path.Combine(Environment.CurrentDirectory, "youtube-dl-gui.ini");
                        form.Size = new System.Drawing.Size(form.Width + 31, form.Height + 27);
                        string warning = null;
                        var closing = new FormClosingEventArgs(CloseReason.UserClosing, false);
                        using (FileStream locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                            Call(main, form, "SaveBeforeClosing", closing, (Action<string>)(message => warning = message));
                        Equal(true, closing.Cancel);
                        Require(form.Visible && !form.IsDisposed && form.Opacity == 1, "Failed close stranded the main form");
                        Require(warning != null && warning.Contains("remains open"), "Close failure was not reported");
                        Equal(true, ((NotifyIcon)Field(form, "trayIcon")).Visible);
                    }
                    else {
                        ((RadioButton)Field(form, radioNames[index])).Checked = true;
                        ((RadioButton)Field(form, "rbAudio")).Checked = true;
                    }
                    Call(main, form, "cmTrayExit_Click", form, EventArgs.Empty);
                    Require(!form.Visible && form.IsDisposed, "Ordinary tray Exit did not close the form");
                    if (mode != "failure") Equal(stored, StaticInt(saved, "convertType"));
                    File.WriteAllText("main-closed.marker", "closed");
                }
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 11; }
    }

    private static void MainPreferencesAndTrayExitSurviveRestartAndWriteFailure() {
        string root = Path.Combine(Environment.CurrentDirectory, "main-preferences-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            Action<string, int> run = (mode, code) => {
                string marker = Path.Combine(root, "main-closed.marker");
                File.Delete(marker);
                using (Process child = Process.Start(new ProcessStartInfo(Self,
                    "--main-preferences-child " + Escape(App.Location) + " " + mode + " " + code) {
                    WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true, RedirectStandardOutput = true
                })) {
                    Task<string> stderr = child.StandardError.ReadToEndAsync();
                    Task<string> stdout = child.StandardOutput.ReadToEndAsync();
                    Require(WaitForHarnessChild(child, 15000), "Main preferences child hung");
                    Require(Task.WaitAll(new Task[] { stdout, stderr }, 2000), "Main preferences child output did not close");
                    Require(child.ExitCode == 0, "Main preferences " + mode + "/" + code + ": " + stderr.Result);
                }
                if (mode != "read") Require(File.Exists(marker), "Tray exit bypassed the normal close continuation");
            };
            foreach (int code in new[] { 0, 1, 2, -1, 6 }) {
                File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"), "[Saved]\r\ndownloadType=1\r\n");
                run("write", code);
                run("read", code);
            }
            File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"), "[Saved]\r\ndownloadType=1\r\nconvertType=999\r\n");
            run("read", 999);
            run("failure", 0);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static int RunGracefulTrayChild(string assemblyPath) {
        try {
            App = Assembly.LoadFrom(assemblyPath);
            ConfigureMainLifecycleFixture();
            Type program = T("youtube_dl_gui.Program");
            Type verification = T("youtube_dl_gui.Verification");
            Set(verification, null, "YoutubeDlPath", Self);
            Set(verification, null, "FFmpegPath", Self);
            string pid = Path.Combine(Environment.CurrentDirectory, "provider.pid");
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "release");
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", pid);
            using (Form handler = (Form)New("youtube_dl_gui.MessageHandler"))
            using (Form main = (Form)New("youtube_dl_gui.frmMain"))
            using (System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 25 }) {
                Set(program, null, "QueueHandler", handler);
                Set(program, null, "MainForm", main);
                handler.Show();
                object request = null;
                Exception failure = null;
                main.Shown += (sender, e) => {
                    try {
                        ((RadioButton)Field(main, "rbCustom")).Checked = true;
                        ((ComboBox)Field(main, "cbCustomArguments")).Text = "--simulate --password AUDIT-PRESET-SECRET-SENTINEL";
                        ((Control)Field(main, "txtUrl")).Text = "https://example.invalid/fixture";
                        Call(main.GetType(), main, "DownloadDefaults", false);
                        Form transfer = Application.OpenForms.Cast<Form>().Single(form => form.GetType().Name == "frmDownloader");
                        request = Get(transfer, "CurrentDownload");
                        Equal("--simulate --password AUDIT-PRESET-SECRET-SENTINEL", Get(request, "CustomArguments"));
                        timer.Start();
                    }
                    catch (Exception ex) { failure = ex; main.Close(); }
                };
                timer.Tick += (sender, e) => {
                    if (!File.Exists(pid)) return;
                    timer.Stop();
                    try {
                        Equal(true, program.GetProperty("HasRunningActions", All).GetValue(null, null));
                        Call(main.GetType(), main, "cmTrayExit_Click", main, EventArgs.Empty);
                    }
                    catch (Exception ex) { failure = ex; main.Close(); }
                };
                main.ShowDialog();
                timer.Stop();
                if (failure != null) throw failure;
                Set(program, null, "MainForm", null);
                Equal(true, program.GetProperty("HasRunningActions", All).GetValue(null, null));
                // This is the actual post-ShowDialog shutdown boundary in Program.Main.
                File.WriteAllText("main-closed.marker", "awaiting-actions");
                Call(program, null, "AwaitActions");
                Equal(false, program.GetProperty("HasRunningActions", All).GetValue(null, null));
                Equal("Finished", Get(request, "Status").ToString());
                Require(!File.ReadAllText("youtube-dl-gui.ini").Contains("AUDIT-PRESET-SECRET-SENTINEL"), "Main download/close persisted a session secret");
                Require(!File.Exists("args.txt"), "Default mode persisted a custom argument file");
                File.WriteAllText("graceful-exit.marker", "finished");
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 12; }
    }

    private static void TrayExitWaitsForRealTransferAndSessionPresetIsNotSaved() {
        string root = Path.Combine(Environment.CurrentDirectory, "tray-graceful-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string pid = Path.Combine(root, "provider.pid");
        try {
            File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"), "[General]\r\n[DownloadHistory]\r\nEnabled=False\r\n");
            using (Process child = Process.Start(new ProcessStartInfo(Self,
                "--graceful-tray-child " + Escape(App.Location)) {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            })) {
                Task<string> stderr = child.StandardError.ReadToEndAsync();
                Task<string> stdout = child.StandardOutput.ReadToEndAsync();
                try {
                    PumpUntil(() => child.HasExited || File.Exists(Path.Combine(root, "main-closed.marker")), 12000, "Tray exit never reached the normal shutdown continuation");
                    Require(!child.HasExited, "Tray exit hard-terminated the application before the transfer finished");
                    Require(File.Exists(pid), "No real provider process was launched");
                    using (Process provider = OpenFixture(pid)) {
                        Require(provider != null && !provider.HasExited, "Provider ended before the release boundary");
                        Thread.Sleep(250);
                        Require(!child.HasExited && !provider.HasExited, "Tray exit interrupted a tracked transfer");
                    }
                    File.WriteAllText(pid + ".release", "complete");
                    Require(WaitForHarnessChild(child, 15000), "Graceful shutdown did not finish");
                    Require(Task.WaitAll(new Task[] { stdout, stderr }, 2000), "Graceful tray child output did not close");
                    Require(child.ExitCode == 0, "Graceful tray child failed: " + stderr.Result);
                    Require(File.Exists(Path.Combine(root, "graceful-exit.marker")), "Application did not reach its normal exit");
                    AssertGone(pid);
                }
                finally { if (!child.HasExited) StopHarnessProcess(child); }
            }
        }
        finally {
            KillFixture(pid);
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void UpdaterPartialPathsAreUnique() {
        Assembly updater = LoadUpdaterAssembly();
        Type formType = updater.GetType("youtube_dl_gui_updater.frmUpdater", true);
        string application = Path.Combine(Environment.CurrentDirectory, "youtube-dl-gui.exe");
        string first = (string)Call(formType, null, "CreateUpdateDestinationPath", application);
        string second = (string)Call(formType, null, "CreateUpdateDestinationPath", application);
        Require(!string.Equals(first, second, StringComparison.OrdinalIgnoreCase), "Updater reused the same partial path for independent operations");
        Equal(Path.GetFullPath(Environment.CurrentDirectory), Path.GetDirectoryName(Path.GetFullPath(first)));
        Equal(Path.GetFullPath(Environment.CurrentDirectory), Path.GetDirectoryName(Path.GetFullPath(second)));
        Require(!string.Equals(Path.GetFileName(first), "update.part", StringComparison.OrdinalIgnoreCase), "Updater still uses the shared deterministic update.part name");
        Require(first.EndsWith(".part", StringComparison.OrdinalIgnoreCase), "Updater partial path lost the .part suffix");
        Require(second.EndsWith(".part", StringComparison.OrdinalIgnoreCase), "Updater partial path lost the .part suffix");
    }

    private static int WaitForOwnedInstaller(Process process, int timeoutMilliseconds, CancellationToken cancellation) {
        Task<int> wait = (Task<int>)Call(T("youtube_dl_gui.frmSettings"), null, "WaitForOwnedInstallerAsync", process, timeoutMilliseconds, cancellation);
        return wait.GetAwaiter().GetResult();
    }

    private static void ProtocolInstallerWaitIsBounded() {
        string exitPid = Path.Combine(Environment.CurrentDirectory, "protocol-exit-" + Guid.NewGuid().ToString("N") + ".pid");
        using (Process child = Process.Start(Fixture("exit", exitPid))) {
            Require(child != null, "Could not start protocol exit fixture");
            Equal(7, WaitForOwnedInstaller(child, 5000, CancellationToken.None));
        }

        string hangPid = Path.Combine(Environment.CurrentDirectory, "protocol-hang-" + Guid.NewGuid().ToString("N") + ".pid");
        Process hanging = null;
        try {
            hanging = Process.Start(Fixture("hang", hangPid));
            Require(hanging != null, "Could not start protocol hang fixture");
            PumpUntil(() => File.Exists(hangPid), 5000, "Protocol hang fixture did not start");
            Throws<TimeoutException>(() => WaitForOwnedInstaller(hanging, 250, CancellationToken.None));
            Require(hanging.WaitForExit(5000), "Timed-out protocol helper survived owned-process cleanup");
        }
        finally {
            KillFixture(hangPid);
            if (hanging != null) hanging.Dispose();
        }

        string cancelPid = Path.Combine(Environment.CurrentDirectory, "protocol-cancel-" + Guid.NewGuid().ToString("N") + ".pid");
        Process cancelling = null;
        using (CancellationTokenSource cancellation = new CancellationTokenSource()) {
            try {
                cancelling = Process.Start(Fixture("hang", cancelPid));
                Require(cancelling != null, "Could not start protocol cancellation fixture");
                PumpUntil(() => File.Exists(cancelPid), 5000, "Protocol cancellation fixture did not start");
                cancellation.Cancel();
                Throws<OperationCanceledException>(() => WaitForOwnedInstaller(cancelling, 5000, cancellation.Token));
                Require(cancelling.WaitForExit(5000), "Cancelled protocol helper survived owned-process cleanup");
            }
            finally {
                KillFixture(cancelPid);
                if (cancelling != null) cancelling.Dispose();
            }
        }
    }

    private static int RunSettingsTransactionChild(string assembly, string mode) {
        try {
            App = Assembly.LoadFrom(assembly);
            Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
            Type general = T("youtube_dl_gui.General"), downloads = T("youtube_dl_gui.Downloads");
            Type errors = T("youtube_dl_gui.Errors");
            Require(downloads.GetProperty("deleteYtdlOnClose", All) == null, "Obsolete provider-deletion setting remains active");
            bool expected = mode == "read";
            Equal(expected, general.GetProperty("ClearURLOnDownload", All).GetValue(null, null));
            Equal(expected ? "127.0.0.1" : "old proxy", downloads.GetProperty("ProxyIP", All).GetValue(null, null));
            Equal(expected, errors.GetProperty("detailedErrors", All).GetValue(null, null));
            if (expected) return 0;

            byte[] before = File.ReadAllBytes("youtube-dl-gui.ini");
            string warning = null;
            Func<string, string, MessageBoxButtons, MessageBoxIcon, DialogResult> prompt = (message, title, buttons, icon) => {
                warning = title + ": " + message;
                return DialogResult.OK;
            };
            using (Form form = (Form)New("youtube_dl_gui.frmSettings", prompt, (Func<Form, DialogResult>)(x => DialogResult.Cancel))) {
                Type type = form.GetType();
                Call(type, form, "frmSettings_Load", form, EventArgs.Empty);
                ((CheckBox)Field(form, "chkSettingsGeneralClearUrlOnDownload")).Checked = true;
                ((CheckBox)Field(form, "chkSettingsErrorsShowDetailedErrors")).Checked = true;
                var proxy = (Control)Field(form, "txtSettingsDownloadsProxyIp");
                proxy.Text = new string('x', 32768);
                Call(type, form, "btnSettingsSave_Click", form, EventArgs.Empty);
                Require(!form.IsDisposed, "Failed transaction claimed success");
                Require(warning != null && warning.Contains("Settings not saved"), "Save failure not reported");
                Require(File.ReadAllBytes("youtube-dl-gui.ini").SequenceEqual(before), "Partial staged settings reached the real INI");
                Equal(false, general.GetProperty("ClearURLOnDownload", All).GetValue(null, null));
                Equal("old proxy", downloads.GetProperty("ProxyIP", All).GetValue(null, null));
                Equal(false, errors.GetProperty("detailedErrors", All).GetValue(null, null));
                Equal(0, Directory.GetFiles(Environment.CurrentDirectory, "*.settings.ini*").Length);

                proxy.Text = "127.0.0.1";
                warning = null;
                Type program = T("youtube_dl_gui.Program");
                Call(program, null, "BeginBackgroundAction");
                try {
                    Call(type, form, "btnSettingsSave_Click", form, EventArgs.Empty);
                    Require(!form.IsDisposed && warning != null && warning.Contains("background operations"), "Settings save allowed during a registered background action");
                    Require(File.ReadAllBytes("youtube-dl-gui.ini").SequenceEqual(before), "Busy Settings save touched the real profile");
                }
                finally { Call(program, null, "EndBackgroundAction"); }
                warning = null;
                Call(type, form, "btnSettingsSave_Click", form, EventArgs.Empty);
                Require(form.IsDisposed, "Valid Settings retry did not complete");
                Equal(null, warning);
                Equal(true, general.GetProperty("ClearURLOnDownload", All).GetValue(null, null));
                Equal("127.0.0.1", downloads.GetProperty("ProxyIP", All).GetValue(null, null));
                Equal(true, errors.GetProperty("detailedErrors", All).GetValue(null, null));
                Equal(0, Directory.GetFiles(Environment.CurrentDirectory, "*.settings.ini*").Length);
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 9; }
    }

    private static void SettingsSaveIsAtomicAcrossRestart() {
        string root = Path.Combine(Path.GetTempPath(), "settings-transaction-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"),
                "[General]\r\nClearURLOnDownload=False\r\nSaveCustomArgs=0\r\n[Downloads]\r\nProxyIP=old proxy\r\ndeleteYtdlOnClose=True\r\n[Errors]\r\ndetailedErrors=False\r\n[DownloadHistory]\r\nEnabled=False\r\nEverEnabled=False\r\n");
            foreach (string mode in new[] { "write", "read" }) {
                using (Process child = Process.Start(new ProcessStartInfo(Self,
                    "--settings-transaction-child " + Escape(App.Location) + " " + mode) {
                    WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true
                })) {
                    Require(WaitForHarnessChild(child, 15000), "Settings transaction child hung");
                    Equal(0, child.ExitCode);
                }
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static void RunRepairWave8Tests() {
        Test("CONFIG.SettingsSaveIsAtomicAcrossRestart", SettingsSaveIsAtomicAcrossRestart);
        Test("CURRENT_O016.ConfigWriteFailureCanRetry", FailedConfigWriteDoesNotPoisonCache);
        Test("CONFIG.PresetHistorySurvivesRestartAndTraySelection", PresetHistorySurvivesRestartAndTraySelection);
        Test("CONFIG.FailedOrChangedPresetFilesSurviveActualMainClose", FailedOrChangedPresetFilesSurviveActualMainClose);
        Test("CONFIG.PersistedVbrQualitySurvivesActualCliAndIpcDispatch", PersistedVbrQualitySurvivesActualCliAndIpcDispatch);
        Test("CONFIG.NativeProfileValuesSurviveFreshProcessAndAllTypes", NativeProfileValuesSurviveFreshProcessAndAllTypes);
        Test("SECURITY.CustomPresetPersistenceIsInformedAndSessionOnlyByDefault", CustomPresetPersistenceIsInformedAndSessionOnlyByDefault);
        Test("CONFIG.MainPreferencesAndTrayExitSurviveRestartAndWriteFailure", MainPreferencesAndTrayExitSurviveRestartAndWriteFailure);
        Test("LIFETIME.TrayExitWaitsForRealTransferAndSessionPresetIsNotSaved", TrayExitWaitsForRealTransferAndSessionPresetIsNotSaved);
        Test("SECURITY.StaticToolPathsDoNotFallbackOrRebind", StaticToolPathsDoNotFallbackOrRebind);
        Test("F_O023.DocumentedArchiveAliasesAreParsed", DocumentedArchiveAliasesAreParsed);
        Test("Archive.ActualDispatchPreservesInputProviderAndNoSound", ArchiveDispatchUsesOneValidatedRequest);
        Test("CURRENT_O008.UpdaterPartialPathsAreUnique", UpdaterPartialPathsAreUnique);
        Test("F_O017.ProtocolInstallerWaitIsBounded", ProtocolInstallerWaitIsBounded);
        RunRepairWave9Tests();
    }
}
