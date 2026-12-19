#nullable enable
namespace youtube_dl_gui_shared;

using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

// The local kernel identifies the connected process; a caller-supplied PID
// or window handle alone never grants command or update authority.
internal static class LocalPipe {
    internal const int MaximumUpdateBytes = 4096;
    internal const int UpdateTimeoutMilliseconds = 20000;
    private const string UpdatePrefix = "ytdl-updater-";

    internal static string NewUpdateName() => UpdatePrefix + Guid.NewGuid().ToString("N");

    internal static bool IsUpdateName(string? name) =>
        name is not null && name.StartsWith(UpdatePrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name.Substring(UpdatePrefix.Length), "N", out _);

    internal static NamedPipeServerStream CreateServer(string name) {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        PipeSecurity security = new();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        return new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
    }

    internal static bool IsExpectedPeer(PipeStream pipe, Process expected, bool server) {
        // The caller retains this process handle through the entire exchange.
        // A recycled numeric PID must not substitute for the original process.
        _ = expected.Handle;
        if (expected.HasExited) return false;
        uint actual;
        bool queried = server ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out actual)
            : GetNamedPipeServerProcessId(pipe.SafePipeHandle, out actual);
        return queried && actual == (uint)expected.Id && !expected.HasExited;
    }

    internal static async Task ReadExactlyAsync(Stream stream, byte[] bytes, CancellationToken cancellation) {
        int offset = 0;
        while (offset < bytes.Length) {
            int count = await stream.ReadAsync(bytes, offset, bytes.Length - offset, cancellation).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
    }

    internal static async Task WriteUpdateAsync(Stream stream, UpdateData data, CancellationToken token) {
        byte[] packet = CopyData.GetUpdateBytes(data);
        if (packet.Length < 69 || packet.Length > MaximumUpdateBytes)
            throw new InvalidDataException("Invalid updater frame size.");
        byte[] header = BitConverter.GetBytes(packet.Length);
        await stream.WriteAsync(header, 0, header.Length, token).ConfigureAwait(false);
        await stream.WriteAsync(packet, 0, packet.Length, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    internal static async Task<UpdateData> ReadUpdateAsync(Stream stream, CancellationToken token) {
        byte[] header = new byte[4];
        await ReadExactlyAsync(stream, header, token).ConfigureAwait(false);
        int length = BitConverter.ToInt32(header, 0);
        if (length < 69 || length > MaximumUpdateBytes)
            throw new InvalidDataException("Invalid updater frame size.");
        byte[] packet = new byte[length];
        await ReadExactlyAsync(stream, packet, token).ConfigureAwait(false);
        return CopyData.GetUpdateData(packet);
    }

    internal static async Task WriteByteAsync(Stream stream, byte value, CancellationToken token) {
        await stream.WriteAsync(new[] { value }, 0, 1, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    internal static async Task<byte> ReadByteAsync(Stream stream, CancellationToken token) {
        byte[] reply = new byte[1];
        await ReadExactlyAsync(stream, reply, token).ConfigureAwait(false);
        return reply[0];
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
