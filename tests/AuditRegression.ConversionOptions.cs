using System;
using System.Collections;
using System.IO;
using System.Windows.Forms;

internal static partial class AuditRegression {
    static partial void RunConversionOptionTests() {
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
