#nullable enable
namespace youtube_dl_gui;
using System.Windows.Forms;
using System.Diagnostics;
public partial class MessageHandler : Form {
    public bool AcceptMessages { get; private set;} = false;
    public bool AwaitingExit { get; private set; } = false;
    private int pendingInstanceCommands;

    internal bool TryPostInstanceCommand(ArgumentType kind, string data) {
        if (IsDisposed || Disposing) return false;
        if (System.Threading.Interlocked.Increment(ref pendingInstanceCommands) > 64) {
            System.Threading.Interlocked.Decrement(ref pendingInstanceCommands);
            return false;
        }
        try {
            BeginInvoke((Action)(() => {
                try {
                    if (IsDisposed || Disposing || !AcceptMessages) return;
                    if (kind == ArgumentType.NoArguments) ShowActiveForm();
                    else Program.DispatchForwardedArgument(data, kind, null);
                }
                finally { System.Threading.Interlocked.Decrement(ref pendingInstanceCommands); }
            }));
            return true;
        }
        catch (InvalidOperationException) {
            System.Threading.Interlocked.Decrement(ref pendingInstanceCommands);
            return false;
        }
    }

    public MessageHandler() {
        this.AutoScaleMode = AutoScaleMode.Font;
        this.ClientSize = new(1, 1);
        this.ControlBox = false;
        this.Font = new("Segoe UI", 8.25F, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Point, 0);
        this.FormBorderStyle = FormBorderStyle.None;
        this.Icon = Properties.Resources.ProgramIcon;
        this.Location = new(-31999, -31999);
        this.MaximumSize = new(1, 1);
        this.Name = Program.ProgramGUID;
        this.Opacity = 0D;
        this.ShowIcon = false;
        this.ShowInTaskbar = false;
        this.Text = Program.ProgramGUID;
        this.WindowState = FormWindowState.Minimized;

        this.Load += (s, e) => {
            AcceptMessages = true;
            Log.Write("Message queue handler loaded.");
            //Log.Write($"Handle: {Handle} (0x{(int)Handle:X})");
            //Log.Write($"ProcID: {Process.GetCurrentProcess().Id}");
        };
        this.Shown +=(s, e) => this.Hide();
    }
    public void AwaitExit() {
        AwaitingExit = true;
        // Last action may have completed before we armed this gate; there
        // will be no later completion callback to wake an empty hidden loop.
        CheckExit();
    }

    public void CheckExit() {
        if (this.IsDisposed) {
            return;
        }
        if (this.InvokeRequired) {
            try {
                this.BeginInvoke((Action)CheckExit);
            }
            catch (InvalidOperationException) { }
            return;
        }
        if (!AwaitingExit || Program.HasRunningActions)
            return;
        AcceptMessages = false;
        AwaitingExit = false;
        this.Dispose();
    }

    private static void ShowActiveForm() {
        Form? target = Program.MainForm;
        bool processing = target is null;
        if (processing && !Program.RunningActions.TryPeek(out target)) return;
        if (target is null) return;
        // Running forms can belong to a dedicated batch STA. Do not create
        // handles or inspect visibility on the message-handler thread.
        try {
            target.BeginInvoke((Action)(() => {
                if (target.IsDisposed || target.Disposing) return;
                if (processing && !Program.RunningActions.ContainsItem(target)) return;
                if (!processing && !ReferenceEquals(Program.MainForm, target)) return;
                if (!target.Visible) target.Show();
                target.Activate();
            }));
        }
        catch (InvalidOperationException) {
            // The selected form can close between peek and BeginInvoke.
        }
    }

    [DebuggerStepThrough]
    protected override void WndProc(ref Message m) {
        switch (m.Msg) {
            // Window-message metadata cannot authenticate the sender.
            // Both secondary-instance and updater requests use local pipes.
            case CopyData.WM_COPYDATA:
            case CopyData.WM_SHOWFORM:
            case CopyData.WM_UPDATEDATAREQUEST:
            case CopyData.WM_UPDATERREADY:
                m.Result = IntPtr.Zero;
                break;

            default: {
                base.WndProc(ref m);
            } break;
        }
    }
}