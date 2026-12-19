#nullable enable
namespace youtube_dl_gui;

using System.Diagnostics.CodeAnalysis;
using System.IO;
internal static class Verification {
    public static string? YoutubeDlPath { get; private set; }
    public static string? YoutubeDlVersion { get; private set; }
    public static string? FFmpegPath { get; private set; }
    public static string? FFprobePath { get; private set; }
    public static string? MediaInfoPath { get; private set; }

    [MemberNotNullWhen(true, nameof(YoutubeDlPath))]
    public static bool YoutubeDlAvailable => !YoutubeDlPath.IsNullEmptyWhitespace() && File.Exists(YoutubeDlPath)
        && (!General.UseStaticYtdl || IsConfiguredUpdateTarget(General.ytdlPath, YoutubeDlPath!));
    [MemberNotNullWhen(true, nameof(FFmpegPath))]
    public static bool FfmpegAvailable => !FFmpegPath.IsNullEmptyWhitespace() && File.Exists(FFmpegPath)
        && (!General.UseStaticFFmpeg || IsConfiguredUpdateTarget(General.ffmpegPath, FFmpegPath!));
    [MemberNotNullWhen(true, nameof(FFprobePath))]
    public static bool FfprobeAvailable => !FFprobePath.IsNullEmptyWhitespace() && File.Exists(FFprobePath)
        && (!General.UseStaticFFmpeg || (FfmpegAvailable &&
            string.Equals(Path.GetDirectoryName(FFmpegPath), Path.GetDirectoryName(FFprobePath), StringComparison.OrdinalIgnoreCase)));
    [MemberNotNullWhen(true, nameof(MediaInfoPath))]
    public static bool MediaInfoAvailable => !MediaInfoPath.IsNullEmptyWhitespace() && File.Exists(MediaInfoPath);

    /// <summary>
    /// Returns whether downloading will most likely not produce any progress (affects Windows 7).
    /// </summary>
    public static bool YtDlpProgressProblem {
        get {
            return Downloads.LimitDownloads
                && (Downloads.YtdlType == (int) GitID.YtDlp || Downloads.YtdlType == (int) GitID.YtDlpNightly)
                && Environment.OSVersion.Version.Major <= 6
                && Environment.OSVersion.Version.Minor <= 1;
        }
    }

    static Verification() => Refresh();

    public static string GetYoutubeDlProvider(bool IncludeExe) =>
        GetYoutubeDlProvider(Downloads.YtdlType, IncludeExe);

    internal static string GetYoutubeDlProvider(int Type, bool IncludeExe) {
        return Type switch {
            (int)GitID.YtDlpNightly => "yt-dlp-nightly" + (IncludeExe ? ".exe" : ""),
            (int)GitID.YoutubeDl => "youtube-dl" + (IncludeExe ? ".exe" : ""),
            (int)GitID.YoutubeDlNightly => "youtube-dl-nightly" + (IncludeExe ? ".exe" : ""),

            _ => "yt-dlp" + (IncludeExe ? ".exe" : "")
        };
    }
    public static int GetYoutubeDlType() {
        return GetYoutubeDlType(null);
    }
    /// <summary>
    /// Gets a fixed ID for a youtube-dl type. If a valid value is given, the valid type will be returned, but if an invalid id is given yt-dlp will be returned by default.
    /// </summary>
    /// <param name="CheckType">The ID of the type to verify.</param>
    /// <returns>A valid ID, if <paramref name="CheckType"/> is valid then it will be the value returned.</returns>
    public static int GetYoutubeDlType(int? CheckType) =>
        Downloads.NormalizeYtdlType(CheckType ?? Downloads.YtdlType);

    public static void Refresh() {
        RefreshYoutubeDlLocation();
        RefreshFFmpegLocation();
    }

    public static bool RefreshYoutubeDlLocation() {
        YoutubeDlPath = null;
        YoutubeDlVersion = null;
        string? TempPath;
        string YoutubeDlName = GetYoutubeDlProvider(true);

        if (General.UseStaticYtdl) {
            if (!File.Exists(General.ytdlPath)) {
                Log.Write("The configured static downloader is unavailable. Restore it or select a different executable in Settings: " + General.ytdlPath);
                return false;
            }
            TempPath = Path.GetFullPath(General.ytdlPath);
        }
        else if (ProgramInExecutingDirectory(YoutubeDlName, out TempPath) || ProgramInSystemPath(YoutubeDlName, out TempPath)) {
            TempPath += "\\" + YoutubeDlName;
        }
        else {
            return false;
        }

        if (!TempPath.IsNullEmptyWhitespace() && File.Exists(TempPath)) {
            YoutubeDlPath = TempPath;
            YoutubeDlVersion = GetProgramVersion(YoutubeDlPath);
            return true;
        }

        return false;
    }
    public static bool RefreshFFmpegLocation() {
        FFmpegPath = null;
        FFprobePath = null;
        string? TempPath;
        bool StaticFFmpeg = General.UseStaticFFmpeg;
        if (StaticFFmpeg) {
            if (!File.Exists(General.ffmpegPath)) {
                Log.Write("The configured static FFmpeg is unavailable. Restore it or select a different executable in Settings: " + General.ffmpegPath);
                return false;
            }
            TempPath = Path.GetDirectoryName(Path.GetFullPath(General.ffmpegPath));
        }
        else if (!ProgramInExecutingDirectory("ffmpeg.exe", out TempPath) && !ProgramInSystemPath("ffmpeg.exe", out TempPath)) {
            return false;
        }

        string? ffmpeg = StaticFFmpeg ? Path.GetFullPath(General.ffmpegPath) : $"{TempPath}\\ffmpeg.exe";
        if (!TempPath.IsNullEmptyWhitespace() && Directory.Exists(TempPath) && File.Exists(ffmpeg)) {
            FFmpegPath = ffmpeg;
            string ffprobe = $"{TempPath}\\ffprobe.exe";
            if (File.Exists(ffprobe)) {
                FFprobePath = ffprobe;
            }
            return true;
        }

        return false;
    }
    public static bool RefreshMediaInfoLocation() {
        MediaInfoPath = null;
        if (ProgramInExecutingDirectory("mediainfo.exe", out string? TempPath) || ProgramInSystemPath("mediainfo.exe", out TempPath)) {
            TempPath += "\\mediainfo.exe";
        }
        else {
            return false;
        }

        if (!TempPath.IsNullEmptyWhitespace() && File.Exists(TempPath)) {
            MediaInfoPath = TempPath;
            return true;
        }

        return false;
    }

    public static string GetExpectedYoutubeDlPath() {
        return General.UseStaticYtdl ? General.ytdlPath : Program.ProgramPath + "\\" + GetYoutubeDlProvider(true);
    }
    public static string GetExpectedFfmpegPath() {
        return General.UseStaticFFmpeg ? General.ffmpegPath : Program.ProgramPath + "\\ffmpeg.exe";
    }

    // Discovery is only authority to EXECUTE an existing executable; it never
    // authorizes overwriting tools installed by package managers or other apps.
    // Managed updates always target fixed filenames in this application's root.
    public static string GetManagedYoutubeDlUpdatePath() =>
        GetManagedYoutubeDlUpdatePath(Downloads.YtdlType);

    internal static string GetManagedYoutubeDlUpdatePath(int Type) =>
        Path.Combine(Program.ProgramPath, GetYoutubeDlProvider(Type, true));

    public static string GetManagedFfmpegUpdatePath() =>
        Path.Combine(Program.ProgramPath, "ffmpeg.exe");

    private static bool IsConfiguredUpdateTarget(string? configured, string managed) {
        try {
            return !configured.IsNullEmptyWhitespace() &&
                string.Equals(Path.GetFullPath(configured!), Path.GetFullPath(managed),
                    StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // A user-selectable STATIC executable can still be used for execution, but
    // must not silently confer update ownership outside the app-owned location.
    public static bool CanManageConfiguredYoutubeDlPath() =>
        CanManageConfiguredYoutubeDlPath(General.UseStaticYtdl, General.ytdlPath, GetManagedYoutubeDlUpdatePath());

    internal static bool CanManageConfiguredYoutubeDlPath(bool IsStatic, string? Configured, string Managed) =>
        !IsStatic || IsConfiguredUpdateTarget(Configured, Managed);

    public static bool CanManageConfiguredFfmpegPath() =>
        !General.UseStaticFFmpeg || IsConfiguredUpdateTarget(General.ffmpegPath, GetManagedFfmpegUpdatePath());

    // Only first-run UI consent may provision a user-selected missing custom tool.
    // Ordinary updates never treat discovery or an external static path as ownership.
    private static string? GetUnoccupiedFirstRunTarget(bool isStatic, string? configured,
        string expectedFileName, bool ffmpegPair) {
        if (!isStatic || configured.IsNullEmptyWhitespace() || !Path.IsPathRooted(configured)) return null;
        try {
            string full = Path.GetFullPath(configured);
            string? directory = Path.GetDirectoryName(full);
            if (directory.IsNullEmptyWhitespace() || !Directory.Exists(directory) ||
                !Path.GetFileName(full).Equals(expectedFileName, StringComparison.OrdinalIgnoreCase)) return null;
            string[] entries = ffmpegPair
                ? [full, full + ".update", full + ".bck",
                    Path.Combine(directory, "ffprobe.exe"),
                    Path.Combine(directory, "ffprobe.exe.update"),
                    Path.Combine(directory, "ffprobe.exe.bck")]
                : [full, full + ".tmp", full + ".bck"];
            foreach (string entry in entries) {
                if (File.Exists(entry) || Directory.Exists(entry)) return null;
            }
            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException) {
            return null;
        }
    }

    public static string? GetExplicitFirstRunYoutubeDlInstallPath() =>
        GetExplicitFirstRunYoutubeDlInstallPath(Downloads.YtdlType, General.UseStaticYtdl, General.ytdlPath);

    internal static string? GetExplicitFirstRunYoutubeDlInstallPath(int Type, bool IsStatic, string? Configured) =>
        GetUnoccupiedFirstRunTarget(IsStatic, Configured, GetYoutubeDlProvider(Type, true), false);

    public static string? GetExplicitFirstRunFfmpegInstallPath() =>
        GetUnoccupiedFirstRunTarget(General.UseStaticFFmpeg, General.ffmpegPath, "ffmpeg.exe", true);

    private static string? GetProgramVersion(string ProgramPath) {
        try {
            return File.Exists(ProgramPath) ?
                System.Diagnostics.FileVersionInfo.GetVersionInfo(ProgramPath).FileVersion : null;
            //return System.Diagnostics.FileVersionInfo.GetVersionInfo(ProgramPath).ProductVersion;
        }
        catch (Exception ex) {
            Log.ReportException(ex);
            return null;
        }
    }
    private static bool ProgramInExecutingDirectory(string ProgramName, [NotNullWhen(true)] out string? OutputDir) {
        if (File.Exists($"{Program.ProgramPath}\\{ProgramName}")) {
            OutputDir = Program.ProgramPath;
            return true;
        }

        if (File.Exists($"{Program.ProgramPath}\\bin\\{ProgramName}")) {
            OutputDir = $"{Program.ProgramPath}\\bin";
            return true;
        }

        OutputDir = null;
        return false;
    }
    private static bool ProgramInSystemPath(string ProgramName, [NotNullWhen(true)] out string? OutputDir) {
        string? SystemPath = Environment.GetEnvironmentVariable("PATH");
        if (SystemPath.IsNullEmptyWhitespace()) {
            OutputDir = null;
            return false;
        }

        string[] PathLocations = SystemPath.Split(';');
        for (int i = 0; i < PathLocations.Length; i++) {
            if (File.Exists($"{PathLocations[i]}\\{ProgramName}")) {
                OutputDir = PathLocations[i];
                return true;
            }
        }

        OutputDir = null;
        return false;
    }
}