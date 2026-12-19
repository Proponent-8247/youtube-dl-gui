using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading.Tasks;
using System.Threading;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static object CopyHeader(long kind, int bytes, IntPtr pointer) {
        object header = New("youtube_dl_gui_shared.CopyDataStruct");
        Field(header, "dwData", new IntPtr(kind));
        Field(header, "cbData", bytes);
        Field(header, "lpData", pointer);
        return header;
    }
    private static bool HeaderAccepted(long kind, int bytes, IntPtr pointer) {
        return (bool)Call(T("youtube_dl_gui.Program"), null, "IsValidDownloadCopyData", CopyHeader(kind, bytes, pointer));
    }
    private static object ReadUpdatePacket(Type parameter, object data) {
        MethodInfo method = T("youtube_dl_gui_shared.CopyData").GetMethod("GetUpdateData", All, null, new[] { parameter }, null);
        try { return method.Invoke(null, new[] { data }); }
        catch (TargetInvocationException e) { throw e.InnerException; }
    }
    private static object UpdatePacket(string name, string hash) {
        object version = New("murrty.updater.Version", (byte)3, (byte)3, (byte)0, (byte)2);
        return New("youtube_dl_gui_shared.UpdateData", name, version, hash);
    }
    private static void UpdatePacketRoundTrip(string name) {
        object original = UpdatePacket(name, new string('a', 64));
        byte[] bytes = (byte[])Call(T("youtube_dl_gui_shared.CopyData"), null, "GetUpdateBytes", original);
        IntPtr data = Marshal.AllocHGlobal(bytes.Length);
        IntPtr header = IntPtr.Zero;
        try {
            Marshal.Copy(bytes, 0, data, bytes.Length);
            object value = CopyHeader(1, bytes.Length, data);
            header = Marshal.AllocHGlobal(Marshal.SizeOf(value));
            Marshal.StructureToPtr(value, header, false);
            object roundTrip = ReadUpdatePacket(typeof(IntPtr), header);
            Equal(name, Get(roundTrip, "FileName"));
            Equal(Get(original, "UpdateHash"), Get(roundTrip, "UpdateHash"));
            Equal(Get(original, "NewVersion"), Get(roundTrip, "NewVersion"));
        }
        finally { if (header != IntPtr.Zero) Marshal.FreeHGlobal(header); Marshal.FreeHGlobal(data); }
    }
    private static int RunInstancePipeChild(string app, string name, string expectedImage) {
        App = Assembly.LoadFrom(app);
        return (bool)Call(T("youtube_dl_gui.SingleInstancePipe"), null, "TryForward",
            name, expectedImage, Enum.Parse(T("youtube_dl_gui.ArgumentType"), "DownloadVideo"),
            "https://example.invalid/forwarded") ? 0 : 1;
    }

    static partial void RunIpcTests() {
        Test("SECURITY.InstancePipeAuthenticatesActualProcesses", () => {
            Type pipeType = T("youtube_dl_gui.SingleInstancePipe");
            Type kindType = T("youtube_dl_gui.ArgumentType");
            string name = "ytdl-audit-" + Guid.NewGuid().ToString("N");
            int admitted = 0;
            string received = null;
            // The application assembly's enum cannot be used as a compile-time
            // harness type. Construct its exact delegate with an expression.
            var kind = System.Linq.Expressions.Expression.Parameter(kindType, "kind");
            var data = System.Linq.Expressions.Expression.Parameter(typeof(string), "data");
            Func<int, string, bool> callback = (k, value) => {
                Equal(1, k);
                received = value;
                Interlocked.Increment(ref admitted);
                return true;
            };
            Type delegateType = typeof(Func<,,>).MakeGenericType(kindType, typeof(string), typeof(bool));
            Delegate dispatch = System.Linq.Expressions.Expression.Lambda(delegateType,
                System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(callback),
                    System.Linq.Expressions.Expression.Convert(kind, typeof(int)), data), kind, data).Compile();
            using (IDisposable server = (IDisposable)New(pipeType.FullName, name, Self, dispatch)) {
                using (Process child = Process.Start(new ProcessStartInfo(Self, "--instance-pipe-child "
                    + Escape(App.Location) + " " + Escape(name) + " " + Escape(Self)) { UseShellExecute = false, CreateNoWindow = true })) {
                    Require(WaitForHarnessChild(child, 10000), "Authenticated forwarding child hung.");
                    Equal(0, child.ExitCode);
                }
                Equal(1, admitted);
                Equal("https://example.invalid/forwarded", received);
            }

            // A kernel-reported peer whose image is not the expected app is
            // denied, even if it knows the pipe name and sends a valid request.
            name = "ytdl-audit-" + Guid.NewGuid().ToString("N");
            using (IDisposable server = (IDisposable)New(pipeType.FullName, name, App.Location, dispatch)) {
                using (Process child = Process.Start(new ProcessStartInfo(Self, "--instance-pipe-child "
                    + Escape(App.Location) + " " + Escape(name) + " " + Escape(Self)) { UseShellExecute = false, CreateNoWindow = true })) {
                    Require(WaitForHarnessChild(child, 10000), "Rejected forwarding child hung.");
                    Equal(1, child.ExitCode);
                }
                Equal(1, admitted);
            }
            Equal(true, Call(pipeType, null, "IsValidHeader", 0, 0));
            Equal(true, Call(pipeType, null, "IsValidHeader", 1, 1024 * 1024));
            foreach (int size in new[] { -1, 0, 1, 3, 1024 * 1024 + 2 })
                Equal(false, Call(pipeType, null, "IsValidHeader", 1, size));
            Equal(false, Call(pipeType, null, "IsValidHeader", 11, 2));
            Equal(false, Call(pipeType, null, "IsValidHeader", 0, 2));
        });
        Test("SECURITY.LegacyInstanceWindowCommandsCannotDispatch", () => {
            using (Form handler = (Form)New("youtube_dl_gui.MessageHandler")) {
                Set(handler.GetType(), handler, "AcceptMessages", true);
                int before = Application.OpenForms.Count;
                byte[] bytes = System.Text.Encoding.Unicode.GetBytes("https://example.invalid/untrusted");
                IntPtr payload = Marshal.AllocHGlobal(bytes.Length);
                IntPtr header = IntPtr.Zero;
                try {
                    Marshal.Copy(bytes, 0, payload, bytes.Length);
                    object packet = CopyHeader(1, bytes.Length, payload);
                    header = Marshal.AllocHGlobal(Marshal.SizeOf(packet));
                    Marshal.StructureToPtr(packet, header, false);
                    Equal(IntPtr.Zero, SendMessage(handler.Handle, 0x004A, new IntPtr(1), header));
                    Equal(IntPtr.Zero, SendMessage(handler.Handle, 0x1000, IntPtr.Zero, IntPtr.Zero));
                    Equal(before, Application.OpenForms.Count);
                    Equal(0, Field(handler, "pendingInstanceCommands"));
                }
                finally {
                    if (header != IntPtr.Zero) Marshal.FreeHGlobal(header);
                    Marshal.FreeHGlobal(payload);
                }
            }
        });
        // Header checks never dereference this sentinel. No foreign process or unsafe read is used.
        Test("N006.DownloadIpcAcceptsSupportedUtf16Packets", () => {
            for (long kind = 1; kind <= 10; kind++) {
                Require(HeaderAccepted(kind, 2, new IntPtr(1)), "Supported IPC kind was rejected");
                Require(HeaderAccepted(kind, 1024 * 1024, new IntPtr(1)), "Boundary-sized IPC packet was rejected");
            }
        });
        Test("N006.DownloadIpcRejectsMalformedHeadersBeforeAllocation", () => {
            foreach (int length in new[] { -1, 0, 1, 3, 1024 * 1024 + 2, int.MaxValue })
                Require(!HeaderAccepted(1, length, new IntPtr(1)), "Malformed length accepted: " + length);
            Require(!HeaderAccepted(1, 2, IntPtr.Zero), "Null data pointer accepted");
            foreach (long kind in new long[] { -1, 0, 11, 12, int.MaxValue })
                Require(!HeaderAccepted(kind, 2, new IntPtr(1)), "Unsupported IPC kind accepted");
            if (IntPtr.Size == 8) Require(!HeaderAccepted(0x100000001L, 2, new IntPtr(1)), "Oversized IPC kind was truncated");
        });
        Test("N007.UpdatePacketPreservesLastFilenameByte", () => UpdatePacketRoundTrip("custom-name.exe"));
        Test("N007.UpdatePacketPreservesFinalUnicodeCharacter", () => UpdatePacketRoundTrip("custom-name-\u03bb"));
        Test("N007.UpdatePacketRejectsTruncatedLayout", () => {
            Throws<ArgumentException>(() => ReadUpdatePacket(typeof(byte[]), new byte[67]));
            Throws<ArgumentNullException>(() => ReadUpdatePacket(typeof(byte[]), null));
        });
        Test("N007.UpdatePacketWriterRequiresFixedHashWidth", () => {
            foreach (int length in new[] { 0, 63, 65 }) {
                object data = UpdatePacket("custom.exe", new string('a', length));
                Throws<ArgumentException>(() => Call(T("youtube_dl_gui_shared.CopyData"), null, "GetUpdateBytes", data));
            }
        });
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    private static IntPtr SendLegacyUpdatePacket(IntPtr target, IntPtr spoofedParent, object packet) {
        IntPtr data = IntPtr.Zero, header = IntPtr.Zero;
        try {
            int size = Marshal.SizeOf(packet);
            data = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(packet, data, false);
            object value = CopyHeader(1, size, data);
            header = Marshal.AllocHGlobal(Marshal.SizeOf(value));
            Marshal.StructureToPtr(value, header, false);
            object[] args = { target, 0x004A, spoofedParent, header, (uint)2000, IntPtr.Zero };
            Equal(true, Call(T("youtube_dl_gui_shared.CopyData"), null, "TrySendMessageReentrantWithResult", args));
            return (IntPtr)args[5];
        }
        finally {
            if (header != IntPtr.Zero) Marshal.FreeHGlobal(header);
            if (data != IntPtr.Zero) {
                Marshal.DestroyStructure(data, packet.GetType());
                Marshal.FreeHGlobal(data);
            }
        }
    }

    static partial void RunUpdaterHandshakeTests() {
        Test("SECURITY.UpdaterPipeAuthenticatesKernelReportedPeers", () => {
            Type type = T("youtube_dl_gui_shared.LocalPipe");
            string name = (string)Call(type, null, "NewUpdateName");
            Equal(true, Call(type, null, "IsUpdateName", name));
            Equal(false, Call(type, null, "IsUpdateName", @"\\remote\pipe\anything"));
            Equal(false, Call(type, null, "IsUpdateName", "ytdl-updater-bogus"));
            string pidFile = Path.Combine(Environment.CurrentDirectory, "updater-peer-" + Guid.NewGuid().ToString("N") + ".pid");
            Process foreign = null;
            try {
                foreign = Process.Start(Fixture("hang", pidFile));
                PumpUntil(() => File.Exists(pidFile), 5000, "Wrong-peer process did not start");
                using (Process current = Process.GetCurrentProcess())
                using (NamedPipeServerStream server = (NamedPipeServerStream)Call(type, null, "CreateServer", name))
                using (NamedPipeClientStream client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous)) {
                    Task connected = server.WaitForConnectionAsync();
                    client.Connect(2000);
                    Require(connected.Wait(2000), "Updater pipe did not connect");
                    Equal(true, Call(type, null, "IsExpectedPeer", server, current, true));
                    Equal(true, Call(type, null, "IsExpectedPeer", client, current, false));
                    Equal(false, Call(type, null, "IsExpectedPeer", server, foreign, true));
                    Equal(false, Call(type, null, "IsExpectedPeer", client, foreign, false));
                }
            }
            finally {
                KillFixture(pidFile);
                if (foreign != null) foreign.Dispose();
                File.Delete(pidFile);
            }
        });
        Test("SECURITY.UpdaterPipeFramesAreBoundedAndExact", () => {
            Type type = T("youtube_dl_gui_shared.LocalPipe");
            object packet = UpdatePacket("unicode-\u03bb.exe", new string('a', 64));
            using (MemoryStream stream = new MemoryStream()) {
                ((Task)Call(type, null, "WriteUpdateAsync", stream, packet, CancellationToken.None)).GetAwaiter().GetResult();
                stream.Position = 0;
                Task read = (Task)Call(type, null, "ReadUpdateAsync", stream, CancellationToken.None);
                read.GetAwaiter().GetResult();
                object actual = Get(read, "Result");
                Equal(Get(packet, "FileName"), Get(actual, "FileName"));
                Equal(Get(packet, "NewVersion"), Get(actual, "NewVersion"));
                Equal(Get(packet, "UpdateHash"), Get(actual, "UpdateHash"));
                Equal(stream.Length, stream.Position);
            }
            foreach (int size in new[] { -1, 0, 68, 4097, int.MaxValue }) {
                using (MemoryStream stream = new MemoryStream(BitConverter.GetBytes(size))) {
                    Throws<InvalidDataException>(() => ((Task)Call(type, null, "ReadUpdateAsync", stream,
                        CancellationToken.None)).GetAwaiter().GetResult());
                    Equal(4L, stream.Position);
                }
            }
            using (MemoryStream stream = new MemoryStream(BitConverter.GetBytes(69)))
                Throws<EndOfStreamException>(() => ((Task)Call(type, null, "ReadUpdateAsync", stream,
                    CancellationToken.None)).GetAwaiter().GetResult());
        });
        Test("SECURITY.UpdaterWindowMessagesNeverAuthorizeShutdown", () => {
            object previous = T("youtube_dl_gui.Program").GetProperty("MainForm", All).GetValue(null, null);
            using (Form main = (Form)New("youtube_dl_gui.frmMain"))
            using (Form handler = (Form)New("youtube_dl_gui.MessageHandler")) {
                try {
                    Set(T("youtube_dl_gui.Program"), null, "MainForm", main);
                    Equal(IntPtr.Zero, SendMessage(handler.Handle, 0x1001, main.Handle, IntPtr.Zero));
                    Equal(IntPtr.Zero, SendMessage(handler.Handle, 0x1002, main.Handle, IntPtr.Zero));
                    Require(!main.IsDisposed, "Forged window READY terminated the application");
                    Require(!handler.IsDisposed, "Forged window request terminated the message handler");
                }
                finally { Set(T("youtube_dl_gui.Program"), null, "MainForm", previous); }
            }
        });
        Test("SECURITY.UpdaterIgnoresValidLegacyPacketFromExpectedParentWindow", () => {
            Assembly updater = LoadUpdaterAssembly();
            Type formType = updater.GetType("youtube_dl_gui_updater.frmUpdater", true);
            Type handlesType = updater.GetType("youtube_dl_gui_shared.ApplicationHandles", true);
            using (Process current = Process.GetCurrentProcess())
            using (Form parent = new Form())
            using (Form form = (Form)Activator.CreateInstance(formType, true)) {
                string name = (string)Call(T("youtube_dl_gui_shared.LocalPipe"), null, "NewUpdateName");
                object handles = Activator.CreateInstance(handlesType, All, null,
                    new object[] { name, current.Id }, System.Globalization.CultureInfo.InvariantCulture);
                Field(form, "ApplicationData", handles);
                Field(form, "ProgramProcess", current);
                Equal(IntPtr.Zero, SendLegacyUpdatePacket(form.Handle, parent.Handle,
                    UpdatePacket("valid.exe", new string('a', 64))));
                Equal(false, Field(form, "UpdateDataAccepted"));
                Equal(false, Field(form, "UpdateReadyAcknowledged"));
            }
        });
    }
}
