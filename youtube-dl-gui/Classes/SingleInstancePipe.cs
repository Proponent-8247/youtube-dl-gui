#nullable enable
namespace youtube_dl_gui;

using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

// Only the pipe's kernel-reported peer can submit a command. Window messages
// carry no authenticated sender identity, even when their wParam is an HWND.
internal sealed class SingleInstancePipe : IDisposable {
    private const int MaximumPayload = 1024 * 1024;
    private const int TimeoutMilliseconds = 2000;
    private static readonly UnicodeEncoding StrictUtf16 = new(false, false, true);
    private readonly string pipeName;
    private readonly string expectedImage;
    private readonly Func<ArgumentType, string, bool> dispatch;
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private int disposed;

    internal static string Name {
        get {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            using Process process = Process.GetCurrentProcess();
            return Program.ProgramGUID + "-" + process.SessionId + "-" + identity.User!.Value;
        }
    }

    internal SingleInstancePipe(string name, string image, Func<ArgumentType, string, bool> dispatch) {
        pipeName = name;
        expectedImage = Path.GetFullPath(image);
        this.dispatch = dispatch;
        worker = Task.Run(() => ListenAsync(stop.Token));
    }

    private static PipeSecurity CreateSecurity() {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        PipeSecurity security = new();
        security.SetAccessRuleProtection(true, false);
        // Refuse network-logon tokens even if the same account can authenticate
        // to a remote SMB named pipe. Local process IDs are the trust boundary.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    private async Task ListenAsync(CancellationToken cancellation) {
        while (!cancellation.IsCancellationRequested) {
            try {
                using NamedPipeServerStream pipe = new(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, CreateSecurity());
                using CancellationTokenRegistration shutdown = cancellation.Register(() => pipe.Dispose());
                await pipe.WaitForConnectionAsync(cancellation).ConfigureAwait(false);
                using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeoutMilliseconds);
                using CancellationTokenRegistration abort = deadline.Token.Register(() => pipe.Dispose());
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid)) continue;
                using Process? peer = OpenPeer(pid, expectedImage);
                if (peer is null) continue;

                byte[] header = new byte[8];
                await ReadExactlyAsync(pipe, header, deadline.Token).ConfigureAwait(false);
                int kind = BitConverter.ToInt32(header, 0);
                int length = BitConverter.ToInt32(header, 4);
                if (!IsValidHeader(kind, length)) continue;
                byte[] bytes = new byte[length];
                await ReadExactlyAsync(pipe, bytes, deadline.Token).ConfigureAwait(false);
                string data = StrictUtf16.GetString(bytes);
                if (kind != 0 && (string.IsNullOrWhiteSpace(data) || data.IndexOf('\0') >= 0)) continue;

                // Hold the process handle through receipt and recheck that the
                // original peer is still alive before admitting its request.
                deadline.Token.ThrowIfCancellationRequested();
                if (peer.HasExited || !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint actual) || actual != pid) continue;
                bool accepted = dispatch((ArgumentType)kind, data);
                await pipe.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, 0, 1, deadline.Token).ConfigureAwait(false);
                await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException
                || ex is InvalidOperationException || ex is OperationCanceledException || ex is DecoderFallbackException
                || ex is System.ComponentModel.Win32Exception || ex is System.Security.SecurityException) {
                if (cancellation.IsCancellationRequested) break;
                // Avoid a spin if another process has occupied the pipe name.
                try { await Task.Delay(100, cancellation).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    internal static bool IsValidHeader(int kind, int length) =>
        kind == (int)ArgumentType.NoArguments ? length == 0 :
        kind >= (int)ArgumentType.DownloadVideo && kind <= (int)ArgumentType.DownloadArchivedNoSound
        && length > 0 && length <= MaximumPayload && (length & 1) == 0;

    internal static bool TryForward(string name, string image, ArgumentType kind, string data) {
        if (data.Length > MaximumPayload / 2) return false;
        try {
            byte[] bytes = StrictUtf16.GetBytes(data);
            if (!IsValidHeader((int)kind, bytes.Length)) return false;
            using NamedPipeClientStream pipe = new(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            pipe.Connect(TimeoutMilliseconds);
            using CancellationTokenSource deadline = new(TimeoutMilliseconds);
            using CancellationTokenRegistration abort = deadline.Token.Register(() => pipe.Dispose());
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid)) return false;
            using Process? peer = OpenPeer(pid, Path.GetFullPath(image));
            if (peer is null) return false;
            byte[] header = new byte[8];
            Buffer.BlockCopy(BitConverter.GetBytes((int)kind), 0, header, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(bytes.Length), 0, header, 4, 4);
            pipe.WriteAsync(header, 0, header.Length, deadline.Token).GetAwaiter().GetResult();
            pipe.WriteAsync(bytes, 0, bytes.Length, deadline.Token).GetAwaiter().GetResult();
            pipe.FlushAsync(deadline.Token).GetAwaiter().GetResult();
            byte[] reply = new byte[1];
            ReadExactlyAsync(pipe, reply, deadline.Token).GetAwaiter().GetResult();
            return reply[0] == 1;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException
            || ex is InvalidOperationException || ex is OperationCanceledException || ex is TimeoutException
            || ex is EncoderFallbackException || ex is System.ComponentModel.Win32Exception || ex is System.Security.SecurityException) {
            return false;
        }
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] bytes, CancellationToken cancellation) {
        int offset = 0;
        while (offset < bytes.Length) {
            int count = await stream.ReadAsync(bytes, offset, bytes.Length - offset, cancellation).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
    }

    private static Process? OpenPeer(uint pid, string expectedImage) {
        if (pid == 0 || pid > int.MaxValue) return null;
        Process? peer = null;
        try {
            peer = Process.GetProcessById((int)pid);
            // Acquiring Handle pins this process object across the checks.
            IntPtr handle = peer.Handle;
            using Process current = Process.GetCurrentProcess();
            if (peer.HasExited || peer.SessionId != current.SessionId) return null;
            StringBuilder image = new(32768);
            int size = image.Capacity;
            if (!QueryFullProcessImageName(handle, 0, image, ref size)
                || !string.Equals(Path.GetFullPath(image.ToString()), expectedImage, StringComparison.OrdinalIgnoreCase))
                return null;
            if (!OpenProcessToken(handle, 8, out SafeAccessTokenHandle peerToken)) return null;
            using (peerToken) {
                if (!OpenProcessToken(current.Handle, 8, out SafeAccessTokenHandle currentToken)) return null;
                using (currentToken)
                using (WindowsIdentity peerIdentity = new(peerToken.DangerousGetHandle()))
                using (WindowsIdentity currentIdentity = new(currentToken.DangerousGetHandle())) {
                    if (peerIdentity.User is null || !peerIdentity.User.Equals(currentIdentity.User)
                        || !ReadIntegrity(peerToken).Equals(ReadIntegrity(currentToken))) return null;
                }
            }
            if (peer.HasExited) return null;
            Process result = peer;
            peer = null;
            return result;
        }
        catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException
            || ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception || ex is System.Security.SecurityException) {
            return null;
        }
        finally { peer?.Dispose(); }
    }

    private static SecurityIdentifier ReadIntegrity(SafeAccessTokenHandle token) {
        const int TokenIntegrityLevel = 25;
        GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int length);
        if (length <= 0 || length > 4096) throw new IOException("Could not query process integrity.");
        IntPtr buffer = Marshal.AllocHGlobal(length);
        try {
            if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out _))
                throw new IOException("Could not query process integrity.");
            return new SecurityIdentifier(Marshal.ReadIntPtr(buffer));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose() {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel();
        // Never leave an unobserved task or dispose its token source while
        // the listener may still be registering cancellation.
        _ = worker.ContinueWith(t => {
            _ = t.Exception;
            stop.Dispose();
        }, TaskScheduler.Default);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder image, ref int size);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr data, int length, out int returned);
}
