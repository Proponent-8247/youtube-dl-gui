using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

internal static partial class AuditRegression {

    [DllImport("user32.dll", EntryPoint = "EnumChildWindows")]
    private static extern bool ConversionEnumChildren(IntPtr parent, O010EnumWindow callback, IntPtr data);
    [DllImport("user32.dll", EntryPoint = "EnumWindows")]
    private static extern bool ConversionEnumWindows(O010EnumWindow callback, IntPtr data);
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint ConversionWindowProcess(IntPtr window, out uint process);
    [DllImport("user32.dll", EntryPoint = "IsWindowVisible")]
    private static extern bool ConversionWindowVisible(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool ConversionPostMessage(IntPtr window, uint message, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
    private static extern IntPtr ConversionReadText(IntPtr window, uint message, IntPtr wp,
        StringBuilder text, uint flags, uint timeout, out IntPtr result);

    // The native modal is deliberately driven from a different process. A broken
    // UI/message pump cannot hang the main regression harness or its other tests.
    private static void ExtendedConverterFormRejectsUnsupportedStreamsBeforeLaunch() {
        string root = Path.Combine(Path.GetTempPath(), "conversion-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Process child = null;
        try {
            child = Process.Start(new ProcessStartInfo(Self, "--conversion-guard-child " +
                Escape(App.Location) + " " + Escape(root)) {
                UseShellExecute = false, WorkingDirectory = root
            });
            Require(child != null, "Could not launch isolated conversion form probe");
            var elapsed = Stopwatch.StartNew();
            bool sawWarning = false;
            string unexpected = null;
            while (!child.HasExited && elapsed.ElapsedMilliseconds < 25000) {
                ConversionEnumWindows((window, state) => {
                    uint pid;
                    ConversionWindowProcess(window, out pid);
                    if (pid != (uint)child.Id || !ConversionWindowVisible(window)) return true;
                    var name = new StringBuilder(256);
                    O010GetClassName(window, name, name.Capacity);
                    if (name.ToString() != "#32770") return true;
                    var warning = new StringBuilder();
                    ConversionEnumChildren(window, (control, unused) => {
                        var body = new StringBuilder(4096);
                        IntPtr result;
                        if (ConversionReadText(control, 0x000D, new IntPtr(body.Capacity), body,
                            0x0002, 200, out result) != IntPtr.Zero)
                            warning.AppendLine(body.ToString());
                        return true;
                    }, IntPtr.Zero);
                    if (warning.ToString().Contains("extraction is not implemented")) sawWarning = true;
                    else unexpected = warning.ToString();
                    // WM_COMMAND/IDOK, posted rather than synchronously sent.
                    ConversionPostMessage(window, 0x0111, new IntPtr((int)DialogResult.OK),
                        O010GetDlgItem(window, (int)DialogResult.OK));
                    return true;
                }, IntPtr.Zero);
                child.WaitForExit(100);
            }
            string phase = File.Exists(Path.Combine(root, "phase.txt"))
                ? File.ReadAllText(Path.Combine(root, "phase.txt")) : "<not started>";
            string error = File.Exists(Path.Combine(root, "error.txt"))
                ? File.ReadAllText(Path.Combine(root, "error.txt")) : "";
            Require(child.HasExited, "Isolated converter probe timed out: " + phase);
            Require(child.ExitCode == 0, "Converter probe failed at " + phase + ": " + error);
            Require(sawWarning, "Actual conversion form warning was not observed");
            Require(unexpected == null, "Unexpected modal dialog: " + unexpected);
            Require(!File.Exists(Path.Combine(root, "negative-launch.txt")),
                "Unsupported conversion launched the process fixture");
            string arguments = File.ReadAllText(Path.Combine(root, "positive-launch.txt"));
            Require(arguments.Contains("-map\n0:0") && !arguments.Contains("-map\n0:1"),
                "Valid conversion launched with incorrect stream mapping: " + arguments);
        }
        finally {
            StopHarnessProcess(child);
            if (child != null) child.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static int RunExtendedConverterGuardChild(string application, string root) {
        string phase = Path.Combine(root, "phase.txt");
        try {
            File.WriteAllText(phase, "initializing");
            Environment.CurrentDirectory = root;
            File.WriteAllText(Path.Combine(root, "youtube-dl-gui.ini"),
                "[youtube-dl-gui]\r\nfirstTime=False\r\nCheckForUpdatesOnLaunch=False\r\nAutoUpdateYoutubeDl=False\r\n");
            App = Assembly.LoadFrom(application);
            Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
            Set(T("youtube_dl_gui.Verification"), null, "FFmpegPath",
                Path.Combine(Path.GetDirectoryName(Self), "ThumbnailFixture.exe"));
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "conversion-launch-probe");
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", Path.Combine(root, "negative-launch.txt"));
            File.WriteAllText(phase, "creating form");
            using (Form form = (Form)New("youtube_dl_gui.frmExtendedConverter")) {
                string input = Path.Combine(root, "input.mkv"), output = Path.Combine(root, "output.mp4");
                File.WriteAllText(input, "fixture");
                object details = New("youtube_dl_gui.ExtendedConversionDetails", input);
                Type type = details.GetType();
                Set(type, details, "OutputFilePath", output);
                Set(type, details, "InfoRetrieved", true);
                object video = New("youtube_dl_gui.FfprobeSubdata+Stream");
                Set(video.GetType(), video, "index", 0);
                ((IList)Get(details, "VideoStreams")).Add(video);
                ((IList)Get(details, "VideoItems")).Add(new ListViewItem("video") { Checked = true, Tag = video });
                object subtitle = New("youtube_dl_gui.FfprobeSubdata+Stream");
                Set(subtitle.GetType(), subtitle, "index", 1);
                ((IList)Get(details, "Subtitles")).Add(subtitle);
                ListViewItem selection = new ListViewItem("subtitle") { Checked = true, Tag = subtitle };
                ((IList)Get(details, "SubtitleItems")).Add(selection);
                Field(form, "SelectedConversion", details);
                ((Control)Field(form, "txtInput")).Text = input;
                ((Control)Field(form, "txtOutput")).Text = output;
                Set(type, details, "Arguments", "stale-command");
                form.Show();
                Application.DoEvents();
                File.WriteAllText(phase, "negative click");
                Call(form.GetType(), form, "btnConvert_Click", form, EventArgs.Empty);
                Equal(null, Get(details, "Arguments"));
                Require(!File.Exists(Path.Combine(root, "negative-launch.txt")),
                    "Unsupported conversion launched the fixture");
                selection.Checked = false;
                string positive = Path.Combine(root, "positive-launch.txt");
                Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", positive);
                File.WriteAllText(phase, "positive click");
                Call(form.GetType(), form, "btnConvert_Click", form, EventArgs.Empty);
                PumpUntil(() => File.Exists(positive), 5000, "Valid conversion did not launch the fixture");
            }
            File.WriteAllText(phase, "complete");
            return 0;
        }
        catch (Exception ex) {
            File.WriteAllText(Path.Combine(root, "error.txt"), ex.ToString());
            return 1;
        }
    }

    static partial void RunConversionOptionTests() {
        Test("CONVERSION.ExtendedConverterFormRejectsUnsupportedStreamsBeforeLaunch", ExtendedConverterFormRejectsUnsupportedStreamsBeforeLaunch);
        Test("N001.ConverterPresetDropdownMatchesEnum", () => {
            using (Form form = (Form)New("youtube_dl_gui.frmExtendedConverter")) {
                object details = New("youtube_dl_gui.ExtendedConversionDetails", "input.mkv");
                Field(form, "SelectedConversion", details);
                ((CheckBox)Field(form, "chkVideoSetPreset")).Checked = true;
                ComboBox combo = (ComboBox)Field(form, "cbVideoPreset");
                for (int index = 0; index < combo.Items.Count; index++) {
                    combo.SelectedIndex = index;
                    Call(form.GetType(), form, "SaveMediaOptions");
                    Equal(index + 1, Convert.ToInt32(Get(details, "VideoPreset")));
                }
                combo.SelectedIndex = -1;
                Call(form.GetType(), form, "SaveMediaOptions");
                Equal(0, Convert.ToInt32(Get(details, "VideoPreset")));
            }
        });
        Test("N001.ConverterProfileDropdownMatchesEnum", () => {
            using (Form form = (Form)New("youtube_dl_gui.frmExtendedConverter")) {
                object details = New("youtube_dl_gui.ExtendedConversionDetails", "input.mkv");
                Field(form, "SelectedConversion", details);
                ((CheckBox)Field(form, "chkVideoSetProfile")).Checked = true;
                ComboBox combo = (ComboBox)Field(form, "cbVideoProfile");
                for (int index = 0; index < combo.Items.Count; index++) {
                    combo.SelectedIndex = index;
                    Call(form.GetType(), form, "SaveMediaOptions");
                    Equal(index + 1, Convert.ToInt32(Get(details, "VideoProfile")));
                }
                combo.SelectedIndex = -1;
                Call(form.GetType(), form, "SaveMediaOptions");
                Equal(0, Convert.ToInt32(Get(details, "VideoProfile")));
            }
        });
        Test("N001.ConverterOptionsRoundTrip", () => {
            using (Form form = (Form)New("youtube_dl_gui.frmExtendedConverter")) {
                object details = New("youtube_dl_gui.ExtendedConversionDetails", "input.mkv");
                Field(form, "SelectedConversion", details);
                Set(details.GetType(), details, "VideoPreset", Enum.ToObject(T("youtube_dl_gui.VideoPresets"), 9));
                Set(details.GetType(), details, "VideoProfile", Enum.ToObject(T("youtube_dl_gui.VideoProfiles"), 6));
                Set(details.GetType(), details, "AudioSampleRate", Enum.ToObject(T("youtube_dl_gui.AudioSampleRates"), 5));
                Call(form.GetType(), form, "LoadMediaOptions");
                Equal(8, ((ComboBox)Field(form, "cbVideoPreset")).SelectedIndex);
                Equal(5, ((ComboBox)Field(form, "cbVideoProfile")).SelectedIndex);
                Equal(5, ((ComboBox)Field(form, "cbAudioSampleRate")).SelectedIndex);
                Equal(true, ((CheckBox)Field(form, "chkVideoSetPreset")).Checked);
                Equal(true, ((CheckBox)Field(form, "chkVideoSetProfile")).Checked);
                Equal(true, ((CheckBox)Field(form, "chkAudioSampleRate")).Checked);
                Call(form.GetType(), form, "SaveMediaOptions");
                Equal(9, Convert.ToInt32(Get(details, "VideoPreset")));
                Equal(6, Convert.ToInt32(Get(details, "VideoProfile")));
                Equal(5, Convert.ToInt32(Get(details, "AudioSampleRate")));
            }
        });
        Test("CONVERSION.NegativeMapUsesGlobalStreamIndex", () => {
            object details = New("youtube_dl_gui.ExtendedConversionDetails", "input.mkv");
            Type type = details.GetType();
            Set(type, details, "OutputFilePath", "output.mkv");
            Set(type, details, "CopyCodecs", true);
            string[] itemLists = { "VideoItems", "AudioItems", "SubtitleItems", "AttachmentItems", "DataFileItems" };
            string[] streamTypes = { "v", "a", "s", "t", "d" };
            // Interleave the global stream indices across five stream classes.
            // Each class has two members, one enabled and one disabled.
            for (int i = 0; i < itemLists.Length; i++) {
                IList items = (IList)Get(details, itemLists[i]);
                object disabled = New("youtube_dl_gui.FfprobeSubdata+Stream");
                Set(disabled.GetType(), disabled, "index", i + 5);
                object enabled = New("youtube_dl_gui.FfprobeSubdata+Stream");
                Set(enabled.GetType(), enabled, "index", i);
                items.Add(new ListViewItem("enabled") { Checked = true, Tag = enabled });
                items.Add(new ListViewItem("disabled") { Checked = false, Tag = disabled });
            }
            Require((bool)Call(type, details, "GenerateArgumentsTest"), "No conversion test arguments");
            string args = (string)Get(details, "Arguments");
            for (int i = 0; i < itemLists.Length; i++) {
                Require(args.Contains("-map -0:" + (i + 5) + " "),
                    "Wrong global disabled stream selector: " + args);
                Require(!args.Contains("-map -0:" + streamTypes[i] + ":"),
                    "Global index was emitted as a type-relative selector: " + args);
                Require(!args.Contains("-map -0:" + i + " "),
                    "Enabled stream was incorrectly removed: " + args);
            }
            // Disabling a whole class should retain the existing type-wide selector.
            ((ListViewItem)((IList)Get(details, "AudioItems"))[0]).Checked = false;
            Require((bool)Call(type, details, "GenerateArgumentsTest"), "No all-disabled class arguments");
            args = (string)Get(details, "Arguments");
            Require(args.Contains("-map -0:a "), "All-disabled audio class was not removed: " + args);
            Require(!args.Contains("-map -0:6 "), "Unexpected partial audio selector: " + args);
        });
        Test("CONVERSION.RejectsUnimplementedSubstreamExtractionBeforeLaunch", () => {
            string[] itemNames = { "SubtitleItems", "AttachmentItems", "DataFileItems" };
            string[] streamNames = { "Subtitles", "Attachments", "DataFiles" };
            // All seven nonempty subsets: no selected stream class may be lost.
            for (int mask = 0; mask < 8; mask++) {
                object details = New("youtube_dl_gui.ExtendedConversionDetails", "input.mkv");
                Type type = details.GetType();
                Set(type, details, "OutputFilePath", "output.mp4");
                Set(type, details, "InfoRetrieved", true);
                object video = New("youtube_dl_gui.FfprobeSubdata+Stream");
                Set(video.GetType(), video, "index", 0);
                ((IList)Get(details, "VideoStreams")).Add(video);
                ((IList)Get(details, "VideoItems")).Add(new ListViewItem("video") { Checked = true, Tag = video });
                for (int i = 0; i < itemNames.Length; i++) {
                    object stream = New("youtube_dl_gui.FfprobeSubdata+Stream");
                    Set(stream.GetType(), stream, "index", i + 1);
                    ((IList)Get(details, streamNames[i])).Add(stream);
                    ((IList)Get(details, itemNames[i])).Add(new ListViewItem(itemNames[i]) {
                        Checked = (mask & (1 << i)) != 0, Tag = stream
                    });
                }
                Set(type, details, "Arguments", "stale-command");
                bool generated = (bool)Call(type, details, "GenerateArguments");
                Equal(mask == 0, generated);
                Equal(mask != 0, Get(details, "ExtractSubstreams"));
                if (mask != 0) {
                    Equal(null, Get(details, "Arguments"));
                    string reason = (string)Get(details, "ArgumentGenerationError");
                    Require(!string.IsNullOrWhiteSpace(reason) && reason.Contains("extraction is not implemented"),
                        "Unsupported extraction has no actionable validation message");
                    Throws<NotSupportedException>(() => Call(type, details, "GenerateExtractionArguments"));
                }
                else {
                    string args = (string)Get(details, "Arguments");
                    Require(args.Contains("-map 0:0 "), "Ordinary MP4 video conversion was rejected");
                    for (int i = 1; i <= 3; i++)
                        Require(!args.Contains("-map 0:" + i + " "), "Deselected substream was mapped");
                }
                // Preserve existing container mapping behavior, including after
                // an earlier failed attempt; this is not a codec compatibility test.
                foreach (string extension in new[] { "mkv", "webm" }) {
                    Set(type, details, "OutputFilePath", "output." + extension);
                    Require((bool)Call(type, details, "GenerateArguments"),
                        "Existing container mapping path was rejected");
                    Equal(false, Get(details, "ExtractSubstreams"));
                    Equal(null, Get(details, "ArgumentGenerationError"));
                    string args = (string)Get(details, "Arguments");
                    for (int i = 0; i < itemNames.Length; i++)
                        Equal((mask & (1 << i)) != 0, args.Contains("-map 0:" + (i + 1) + " "));
                }
            }
        });
        Test("N002.ConverterSlowPresetIsValid", () => {
            object details = New("youtube_dl_gui.ExtendedConversionDetails", "input.mkv");
            Set(details.GetType(), details, "OutputFilePath", "output.mkv");
            Set(details.GetType(), details, "InfoRetrieved", true);
            Set(details.GetType(), details, "VideoPreset", Enum.ToObject(T("youtube_dl_gui.VideoPresets"), 7));
            object stream = New("youtube_dl_gui.FfprobeSubdata+Stream");
            ((IList)Get(details, "VideoStreams")).Add(stream);
            ((IList)Get(details, "VideoItems")).Add(new ListViewItem("video") { Checked = true, Tag = stream });
            Require((bool)Call(details.GetType(), details, "GenerateArguments"), "Conversion arguments were not generated");
            string args = (string)Get(details, "Arguments");
            Require(args.Contains("-preset slow "), "The slow preset is not emitted correctly: " + args);
        });
    }
}
