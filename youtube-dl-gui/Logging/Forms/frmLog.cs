#nullable enable
namespace murrty.logging;
using System.Windows.Forms;
using youtube_dl_gui;
internal partial class frmLog : Form, ILocalizedForm {
    public bool IsShown {
        get; private set;
    } = false;

    internal const int DefaultVisibleLogMaxCharacters = 1024 * 1024;
    internal const int MinimumVisibleLogMaxCharacters = 16 * 1024;
    internal const int MaximumVisibleLogMaxCharacters = 4 * 1024 * 1024;
    private const string VisibleLogTruncationNotice =
        "[VISIBLE LOG TRUNCATED: older entries omitted; bounded session export remains available.]\r\n";
    private int VisibleLogMaxCharacters;

    public frmLog() {
        InitializeComponent();
        // Read the optional INI setting without triggering Errors/Log static
        // initialization recursively. Invalid or unbounded values use the default.
        VisibleLogMaxCharacters = ValidateVisibleLogLimit(
            IniProvider.Read(0, DefaultVisibleLogMaxCharacters, "Errors", "VisibleLogMaxCharacters"));

        if (!Program.DebugMode)
            btnTestLine.Enabled = btnTestLine.Visible = false;

        // The icon for the exception form.
        this.Icon = global::youtube_dl_gui.Properties.Resources.ProgramIcon;

        lbLines.Dispose();
        rtbLog.ContextMenu = cmLog;
        cmLog.MenuItems.Add("-");
        MenuItem ExportSessionHistory = new("Export session history...");
        ExportSessionHistory.Click += mExportSessionHistory_Click;
        cmLog.MenuItems.Add(ExportSessionHistory);

        Language.RegisterForm(this);
    }
    private void frmLog_Load(object sender, EventArgs e) {
        if (Saved.LogLocation.Valid) {
            this.StartPosition = FormStartPosition.Manual;
            this.Location = Saved.LogLocation;
        }

        if (Saved.LogSize.Valid)
            this.Size = Saved.LogSize;
    }
    private void frmLog_FormClosing(object sender, FormClosingEventArgs e) {
        e.Cancel = true;
        this.Hide();
        IsShown = false;

    }

    public void LoadLanguage() {
        this.Text = Language.frmLog;
        tpMainLog.Text = Language.frmLog;
        tpExceptions.Text = Language.frmLogExceptions;
        lbExceptionDetails.Text = Language.lbLogPastExceptions;
        btnRemoveException.Text = Language.GenericRemove;
        btnClear.Text = Language.frmLogClear;
        btnClose.Text = Language.GenericClose;
    }
    public string GetFormName() => this.Name;

    private void mCopyText_Click(object sender, EventArgs e) {
        if (tcMain.SelectedTab == tpMainLog) {
            if (rtbLog.SelectionLength > 0) {
                rtbLog.Copy();
            }
        }
        else if (tcMain.SelectedTab == tpExceptions) {
            if (tcExceptions.SelectedTab != null) {
                Control[] ex = tcExceptions.SelectedTab.Controls.Find("TextBox", false);
                if (ex.Length > 0 && ex[0] is TextBox txt) {
                    if (txt.SelectionLength > 0) {
                        txt.Copy();
                    }
                }
            }
        }
    }
    private void btnClear_Click(object sender, EventArgs e) {
        rtbLog.Clear();
        Append("Log has been cleared; bounded session history remains available for export.");
    }
    private void mExportSessionHistory_Click(object? sender, EventArgs e) {
        using SaveFileDialog Dialog = new() {
            AddExtension = true,
            DefaultExt = "log",
            Filter = "Log files (*.log)|*.log|Text files (*.txt)|*.txt|All files (*.*)|*.*",
            FileName = $"youtube-dl-gui-session-{DateTime.Now:yyyyMMdd-HHmmss}.log",
            Title = "Export session history"
        };
        if (Dialog.ShowDialog(this) != DialogResult.OK) return;
        if (!Log.ExportSessionHistory(Dialog.FileName)) {
            Log.MessageBox("The session history could not be exported to the selected path.", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
    private void btnRemoveException_Click(object sender, EventArgs e) {
        if (tcExceptions.SelectedTab is not null) {
            Control[] ex = tcExceptions.SelectedTab.Controls.Find("TextBox", false);
            if (ex.Length > 0 && ex[0] is TextBox txt)
                txt.Dispose();

            int Index = tcExceptions.SelectedIndex;
            if (tcExceptions.TabCount > 1) {
                tcExceptions.SelectTab(
                    tcExceptions.TabCount > 0 ? Index + 1 < tcExceptions.TabCount ?
                    Index + 1 : Index - 1 : 0);
            }

            tcExceptions.TabPages[Index].Dispose();
            btnRemoveException.Enabled = tcExceptions.TabCount > 0;
        }
    }
    private void btnClose_Click(object sender, EventArgs e) {
        this.Hide();
        IsShown = false;
    }

    /// <summary>
    /// Displays the log.
    /// </summary>
    [System.Diagnostics.DebuggerStepThrough]
    public void ShowLog() {
        if (!IsShown) {
            // A log form registered before its handle exists may have missed
            // Language.LocalizationChanged. Replay the entire presentation
            // contract before the first show (and every subsequent re-show).
            LoadLanguage();
            this.Show();
            IsShown = true;
        }
        else {
            this.Activate();
        }
    }

    /// <summary>
    /// Hides the log.
    /// </summary>
    [System.Diagnostics.DebuggerStepThrough]
    public void HideLog() {
        if (IsShown) {
            this.Hide();
            IsShown = false;
        }
    }

    /// <summary>
    /// Appends text to the log.
    /// </summary>
    /// <param name="message">The message to append.</param>
    //[System.Diagnostics.DebuggerStepThrough]
    public void Append(string message) {
        AppendVisibleLog($"[{DateTime.Now:yyyy/MM/dd HH:mm:ss.fff}] {message}");
    }

    /// <summary>
    /// Appends text to the log, not including date/time of the message.
    /// </summary>
    /// <param name="message">The message to append.</param>
    [System.Diagnostics.DebuggerStepThrough]
    public void AppendNoDate(string message) => AppendVisibleLog(message);

    internal static int ValidateVisibleLogLimit(int value) =>
        value >= MinimumVisibleLogMaxCharacters && value <= MaximumVisibleLogMaxCharacters
            ? value : DefaultVisibleLogMaxCharacters;

    private static string TailWithinCharacters(string value, int limit) {
        if (limit <= 0) return string.Empty;
        if (value.Length <= limit) return value;
        int start = value.Length - limit;
        // Avoid leaving half of a UTF-16 surrogate pair after a truncation.
        if (char.IsLowSurrogate(value[start]) && char.IsHighSurrogate(value[start - 1]))
            start++;
        return value.Substring(start);
    }

    internal static string BuildVisibleLogWindow(string existing, string incoming, int maxCharacters) {
        maxCharacters = ValidateVisibleLogLimit(maxCharacters);
        string separator = Environment.NewLine;
        if ((long)existing.Length + incoming.Length + (existing.Length == 0 ? 0 : separator.Length) <= maxCharacters)
            return existing.Length == 0 ? incoming : existing + separator + incoming;

        int budget = maxCharacters - VisibleLogTruncationNotice.Length;
        // A single very large message must never cause a transient oversized
        // RichTextBox append. Keep the most recent part of that message.
        if (incoming.Length >= budget)
            return VisibleLogTruncationNotice + TailWithinCharacters(incoming, budget);

        // Rotate to a recent half-window, leaving headroom for subsequent lines.
        int keep = Math.Min(maxCharacters / 2, budget - incoming.Length - separator.Length);
        string recent = TailWithinCharacters(existing, keep);
        return VisibleLogTruncationNotice + recent +
            (recent.Length == 0 ? string.Empty : separator) + incoming;
    }

    private void AppendVisibleLog(string message) {
        if (string.IsNullOrEmpty(message)) return;
        if (rtbLog.InvokeRequired) {
            rtbLog.Invoke(() => AppendVisibleLog(message));
            return;
        }
        // Measure the actual control text; keep the fast append path until the
        // configured finite budget would be exceeded. Overflow is rotated
        // before assigning new text, not after allocating an unbounded control.
        int length = rtbLog.TextLength;
        int separatorLength = length == 0 ? 0 : Environment.NewLine.Length;
        if ((long)length + message.Length + separatorLength <= VisibleLogMaxCharacters) {
            rtbLog.AppendText(message, true);
        }
        else {
            rtbLog.Text = BuildVisibleLogWindow(rtbLog.Text, message, VisibleLogMaxCharacters);
            rtbLog.SelectionStart = rtbLog.TextLength;
            rtbLog.SelectionLength = 0;
            rtbLog.ScrollToCaret();
        }
    }

    /// <summary>
    /// Adds a new exception to the log.
    /// </summary>
    /// <param name="Exception">The inner exception details.</param>
    [System.Diagnostics.DebuggerStepThrough]
    public void AddException(ExceptionInfo Exception) {
        if (this.InvokeRequired) {
            this.Invoke(() => AddException(Exception));
            return;
        }

        TabPage ExceptionPage = new($"{Exception.Exception.GetType().Name} @ {Exception.ExceptionTime:yyyy/MM/dd HH:mm:ss.fff}");
        TextBox ExceptionDetails = new() {
            Multiline = true,
            ReadOnly = true,
            Name = "TextBox"
        };
        ExceptionPage.Controls.Add(ExceptionDetails);
        ExceptionDetails.Dock = DockStyle.Fill;
        ExceptionDetails.Text = $$"""
            A {{Exception.ExceptionType switch {
                ExceptionType.Caught => "caught ",
                ExceptionType.Unhandled => "unhandled ",
                ExceptionType.ThreadException => "thread-exception ",
                _ => ""
            }}}{{Exception.Exception.GetType().Name}} occurred.

            {{Exception.Exception.GetType().FullName}} -> {{Exception.Exception.Source}}
            {{Exception.Exception.StackTrace}}
            """;
        ExceptionDetails.ContextMenu = cmLog;
        ExceptionDetails.Font = rtbLog.Font;
        tcExceptions.TabPages.Add(ExceptionPage);
        tcExceptions.SelectedTab = ExceptionPage;
        btnRemoveException.Enabled = tcExceptions.TabCount > 0;
    }

    private void btnTestLine_Click(object sender, EventArgs e) {
        AppendNoDate("Hello!");
    }
}