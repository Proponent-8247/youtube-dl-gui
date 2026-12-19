#nullable enable
namespace youtube_dl_gui;
using System.Windows.Forms;
using System.Diagnostics;
using System.Runtime.InteropServices;
public partial class MessageHandler : Form {
    public bool AcceptMessages { get; private set;} = false;
    public bool AwaitingExit { get; private set; } = false;
    private bool CanUpdate { get; set; } = false;
    private nint ExpectedUpdaterWindow { get; set; } = 0;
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
                    if (IsDisposed || Disposing || !AcceptMessages || AwaitingExit) return;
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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint WindowHandle, out uint ProcessId);

    private static bool IsExpectedUpdaterWindow(nint WindowHandle) {
        if (WindowHandle == 0 || GetWindowThreadProcessId(WindowHandle, out uint ProcessId) == 0
        || ProcessId == 0 || ProcessId > int.MaxValue) {
            return false;
        }
        return Updater.IsExpectedUpdaterProcess((int)ProcessId);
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
            // Sender-provided HWNDs and sentinel values cannot authenticate a
            // window message. Single-instance requests now use the named pipe.
            case CopyData.WM_COPYDATA:
            case CopyData.WM_SHOWFORM:
                m.Result = IntPtr.Zero;
                break;

            // WM_UPDATEDATAREQUEST is a custom message.
            // Only allowed when the updater is launched from youtube-dl-gui.
            case CopyData.WM_UPDATEDATAREQUEST: {
                if (!IsExpectedUpdaterWindow(m.WParam)) {
#if DEBUG
                    if (Program.AuditUpdaterIpcMode) {
                        System.Threading.Interlocked.Increment(ref Program.AuditUpdaterRejectedRequests);
                        Program.WriteAuditUpdaterIpcResult("early-rejected=1");
                    }
#endif
                    m.Result = IntPtr.Zero;
                    break;
                }
                if (Updater.LastChecked is null) {
                    Updater.ClearExpectedUpdaterProcess();
                    Log.MessageBox("LastChecked is null.");
                    m.Result = IntPtr.Zero;
                    break;
                }
                UpdateData Data = new() {
                    FileName = AppDomain.CurrentDomain.FriendlyName,
                    NewVersion = Updater.LastChecked.Version,
                    UpdateHash = Updater.LastChecked.ExecutableHash ?? new string('0', 64)
                };
                CopyDataStruct DataStruct = new();
                nint CopyDataBuffer = 0;
                nint DataBuffer = 0;
                ExpectedUpdaterWindow = m.WParam;
                try {
                    DataBuffer = CopyData.NintAlloc(Data);
                    DataStruct.cbData = Marshal.SizeOf(Data);
                    DataStruct.dwData = 1;
                    DataStruct.lpData = DataBuffer;
                    CopyDataBuffer = CopyData.NintAlloc(DataStruct);
#if DEBUG
                    if (Program.AuditUpdaterIpcMode) {
                        CopyDataStruct Malformed = DataStruct;
                        Malformed.cbData = Math.Max(1, DataStruct.cbData - 1);
                        nint MalformedBuffer = CopyData.NintAlloc(Malformed);
                        try {
                            CopyData.SendMessage(m.WParam, CopyData.WM_COPYDATA, Handle, MalformedBuffer);
                            Program.WriteAuditUpdaterIpcResult("malformed-sent=1");
                        }
                        finally { CopyData.NintFree(ref MalformedBuffer); }
                    }
#endif
                    // SendMessage is synchronous: the updater can acknowledge inside this call.
                    CanUpdate = true;
                    CopyData.SendMessage(m.WParam, CopyData.WM_COPYDATA, Handle, CopyDataBuffer);
                }
                finally {
                    CanUpdate = false;
                    ExpectedUpdaterWindow = 0;
                    Updater.ClearExpectedUpdaterProcess();
                    CopyData.NintFree(ref CopyDataBuffer);
                    CopyData.NintFree(ref DataBuffer);
                }
                m.Result = IntPtr.Zero;
            } break;

            // WM_UPDATERREADY is a custom message.
            // Only ran when WM_UPDATEDATAREQUEST has been called at least once.
            // Other cases, this is not a valid request.
            case CopyData.WM_UPDATERREADY: {
                // LRESULT=1 is an explicit authenticated parent ACK. A delivered
                // message with an unsolicited/incorrect updater HWND stays zero.
                nint accepted = 0;
                if (CanUpdate && m.WParam == ExpectedUpdaterWindow) {
                    CanUpdate = false;
                    Updater.ClearExpectedUpdaterProcess();
                    Program.KillForUpdate();
                    accepted = 1;
                }
                m.Result = accepted;
            } break;

            default: {
                base.WndProc(ref m);
            } break;
        }
    }
}