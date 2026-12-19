#nullable enable
namespace youtube_dl_gui;

using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class NativeMethods {
    // Win32 BY_HANDLE_FILE_INFORMATION identifies the underlying file across
    // NTFS hard links, 8.3 names and alternate directory junction aliases.
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeFileTime {
        internal uint Low;
        internal uint High;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeFileInfo {
        internal uint Attributes;
        internal NativeFileTime Creation;
        internal NativeFileTime LastAccess;
        internal NativeFileTime LastWrite;
        internal uint VolumeSerial;
        internal uint SizeHigh;
        internal uint SizeLow;
        internal uint LinkCount;
        internal uint IndexHigh;
        internal uint IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, out NativeFileInfo info);

    internal static bool SamePhysicalFile(NativeFileInfo left, NativeFileInfo right) =>
        left.VolumeSerial == right.VolumeSerial && left.IndexHigh == right.IndexHigh &&
        left.IndexLow == right.IndexLow;

    internal static NativeFileInfo GetFileIdentity(System.IO.FileStream stream) {
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out NativeFileInfo info))
            throw new System.IO.IOException("Could not verify Windows file identity (Win32 error " +
                Marshal.GetLastWin32Error() + ").");
        return info;
    }

    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(
        ref Guid rfid,
        uint dwFlags,
        nint hToken,
        out nint ppszPath);

    internal static string GetDownloadsFolderPath() {
        nint pathPointer = 0;
        try {
            Guid folderId = DownloadsFolderId;
            if (SHGetKnownFolderPath(ref folderId, 0, 0, out pathPointer) == 0 && pathPointer != 0) {
                string? path = Marshal.PtrToStringUni(pathPointer);
                if (!string.IsNullOrWhiteSpace(path)) {
                    return path;
                }
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        finally {
            if (pathPointer != 0) {
                Marshal.FreeCoTaskMem(pathPointer);
            }
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\Downloads";
    }

    #region Ini
    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    public static extern int WritePrivateProfileString(string lpAppName,
        string lpKeyName,
        string lpString,
        string lpFileName);
    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    public static extern int GetPrivateProfileString(string lpAppName,
        string lpKeyName,
        string lpDefault,
        StringBuilder lpReturnedString,
        int nSize,
        string lpFileName);
    #endregion

    #region System Hand Cursor for LinkLabelHand and Other Controls
    public static nint HAND = 32_649;
    public static readonly Cursor SystemHandCursor = new(LoadCursor(0, HAND));
    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    public static extern nint LoadCursor(nint hInstance, nint lpCursorName);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern nint SetCursor(nint hCursor);
    #endregion

    #region SplitButton, ExtendedTextBox, ExtendedRichTextBox

    #region TextBox Text Margins
    public const int EM_SETMARGINS = 0xd3;
    public const int EC_RIGHTMARGIN = 2;
    public const int EC_LEFTMARGIN = 1;
    #endregion

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    internal static extern nint SendMessage(nint hWnd, int wMsg, nint wParam, nint lParam);
    #endregion

    #region Clipboard scanner for batch downloader
    internal const int WM_CLIPBOARDUPDATE = 0x031D;
    internal const int WM_DESTROYCLIPBOARD = 0x0307;
    [DllImport("user32.dll", SetLastError = true, EntryPoint = "AddClipboardFormatListener")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AddClipboardFormatListener(
        [In] nint hwnd
    );
    [DllImport("user32.dll", SetLastError = true, EntryPoint = "RemoveClipboardFormatListener")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RemoveClipboardFormatListener(
        [In] nint hwnd
    );
    #endregion
}