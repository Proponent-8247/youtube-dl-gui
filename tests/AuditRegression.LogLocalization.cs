using System;
using System.Reflection;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static void HiddenLogAppliesCurrentLanguageBeforeFirstDisplay() {
        Type language = T("youtube_dl_gui.Language");
        string[] keys = { "frmLog", "frmLogExceptions", "lbLogPastExceptions",
            "GenericRemove", "frmLogClear", "GenericClose" };
        string[] originals = new string[keys.Length];
        for (int i = 0; i < keys.Length; i++) {
            PropertyInfo property = language.GetProperty(keys[i], All);
            Require(property != null, "Missing language contract property " + keys[i]);
            originals[i] = (string)property.GetValue(null, null);
        }

        Form form = null;
        try {
            form = (Form)New("murrty.logging.frmLog");
            Require(!form.IsHandleCreated,
                "Hidden log localization fixture unexpectedly created a form handle");
            for (int i = 0; i < keys.Length; i++)
                Set(language, null, keys[i], "translated-" + keys[i]);

            // The original Language.LocalizationChanged skipped a form that had
            // no handle. ShowLog must always replay the complete live contract.
            Call(form.GetType(), form, "ShowLog");
            Require(form.IsHandleCreated && form.Visible, "Log did not show");
            Equal("translated-frmLog", form.Text);
            string[,] checks = {
                { "tpMainLog", "frmLog" },
                { "tpExceptions", "frmLogExceptions" },
                { "lbExceptionDetails", "lbLogPastExceptions" },
                { "btnRemoveException", "GenericRemove" },
                { "btnClear", "frmLogClear" },
                { "btnClose", "GenericClose" }
            };
            for (int i = 0; i < checks.GetLength(0); i++) {
                Control control = (Control)Field(form, checks[i, 0]);
                Require(control != null, "Log control missing " + checks[i, 0]);
                Equal("translated-" + checks[i, 1], control.Text);
            }
        }
        finally {
            if (form != null) form.Dispose();
            for (int i = 0; i < keys.Length; i++)
                Set(language, null, keys[i], originals[i]);
        }
    }

    private static void VisibleLogRetentionIsBoundedAndPreservesNewestDiagnostics() {
        Type type = T("murrty.logging.frmLog");
        const int cap = 16384;
        Equal(1048576, Call(type, null, "ValidateVisibleLogLimit", 0));
        Equal(1048576, Call(type, null, "ValidateVisibleLogLimit", int.MaxValue));
        Equal(cap, Call(type, null, "ValidateVisibleLogLimit", cap));
        Equal("ordinary", Call(type, null, "BuildVisibleLogWindow", "", "ordinary", cap));
        string small = (string)Call(type, null, "BuildVisibleLogWindow", "first", "second", cap);
        Equal("first" + Environment.NewLine + "second", small);

        string huge = (string)Call(type, null, "BuildVisibleLogWindow", "old-marker",
            new string('x', cap * 4) + "newest-marker", cap);
        Require(huge.Length <= cap && huge.Contains("VISIBLE LOG TRUNCATED") &&
            huge.EndsWith("newest-marker", StringComparison.Ordinal) && !huge.Contains("old-marker"),
            "Oversized individual message was not bounded with an explicit notice");

        // Exercise the actual WinForms consumer, not just the string helper.
        using (Form form = (Form)New("murrty.logging.frmLog")) {
            Field(form, "VisibleLogMaxCharacters", cap);
            RichTextBox log = (RichTextBox)Field(form, "rtbLog");
            Call(type, form, "AppendNoDate", "oldest-marker");
            for (int i = 0; i < 96; i++) {
                Call(type, form, "AppendNoDate", "record-" + i.ToString("D3") + ":" + new string('y', 700));
                Require(log.TextLength <= cap, "Visible WinForms log exceeded its configured bound");
            }
            Require(log.Text.Contains("VISIBLE LOG TRUNCATED") &&
                log.Text.Contains("record-095") && !log.Text.Contains("oldest-marker"),
                "Visible log rotation lost notice/newest records or retained stale records");
            Call(type, form, "AppendNoDate", new string('z', cap * 4) + "final-record");
            Require(log.TextLength <= cap && log.Text.Contains("final-record") &&
                log.Text.Contains("VISIBLE LOG TRUNCATED"),
                "Oversized append bypassed the actual WinForms retention cap");
        }
    }

}
