using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

internal static partial class AuditRegression {

    [DllImport("user32.dll", EntryPoint = "EnumChildWindows")]
    private static extern bool ConversionEnumChildren(IntPtr parent, O010EnumWindow callback, IntPtr data);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int ConversionWindowText(IntPtr window, StringBuilder text, int capacity);

    private static void ExtendedConverterFormRejectsUnsupportedStreamsBeforeLaunch() {
        Type verification = T("youtube_dl_gui.Verification");
        PropertyInfo ffmpeg = verification.GetProperty("FFmpegPath", All);
        object previousPath = ffmpeg.GetValue(null, null);
        string oldMode = Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE");
        string oldMarker = Environment.GetEnvironmentVariable("YTDL_AUDIT_PID_FILE");
        string root = Path.Combine(Path.GetTempPath(), "conversion-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string marker = Path.Combine(root, "launched.txt");
        try {
            ffmpeg.SetValue(null, Path.Combine(Path.GetDirectoryName(Self), "ThumbnailFixture.exe"), null);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "conversion-launch-probe");
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", marker);
            using (Form form = (Form)New("youtube_dl_gui.frmExtendedConverter"))
            using (Timer timer = new Timer { Interval = 50 }) {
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
                IntPtr handle = form.Handle;
                bool sawWarning = false;
                string warning = "";
                uint thread = O010GetCurrentThreadId();
                timer.Tick += (s, e) => O010EnumThreadWindows(thread, (window, state) => {
                    StringBuilder name = new StringBuilder(256);
                    O010GetClassName(window, name, name.Capacity);
                    if (name.ToString() != "#32770") return true;
                    IntPtr ok = O010GetDlgItem(window, (int)DialogResult.OK);
                    if (ok == IntPtr.Zero) return true;
                    sawWarning = true;
                    ConversionEnumChildren(window, (child, unused) => {
                        StringBuilder body = new StringBuilder(4096);
                        ConversionWindowText(child, body, body.Capacity);
                        warning += body.ToString() + "\n";
                        return true;
                    }, IntPtr.Zero);
                    SendO010Button(ok, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                    return false;
                }, IntPtr.Zero);
                try {
                    timer.Start();
                    Call(form.GetType(), form, "btnConvert_Click", form, EventArgs.Empty);
                }
                finally { timer.Stop(); }
                Require(sawWarning && warning.Contains("extraction is not implemented"),
                    "Actual conversion form did not show the actionable unsupported-stream warning: " + warning);
                Equal(null, Get(details, "Arguments"));
                Require(!File.Exists(marker), "Unsupported conversion launched the process fixture");

                // Positive control: the same actual click path with the stream
                // deselected must launch and emit only the selected video map.
                selection.Checked = false;
                Call(form.GetType(), form, "btnConvert_Click", form, EventArgs.Empty);
                PumpUntil(() => File.Exists(marker), 5000, "Valid conversion did not launch the fixture");
                string arguments = File.ReadAllText(marker);
                Require(arguments.Contains("-map\n0:0") && !arguments.Contains("-map\n0:1"),
                    "Valid conversion launched with incorrect stream mapping: " + arguments);
            }
        }
        finally {
            ffmpeg.SetValue(null, previousPath, null);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", oldMode);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", oldMarker);
            try { Directory.Delete(root, true); } catch { }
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
