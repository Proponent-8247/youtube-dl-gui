#nullable enable
namespace youtube_dl_gui;
using System.IO;
internal static class ConvertHelper {
    /// <summary>
    /// Gets a preset name in the built-in presets
    /// </summary>
    /// <param name="index">Index of the preset that was requested</param>
    /// <returns>The preset string</returns>
    public static string GetVideoPreset(int index) {
        return index switch {
            0 => "ultrafast",
            1 => "superfast",
            2 => "veryfast",
            3 => "faster",
            4 => "fast",
            6 => "slow",
            7 => "slower",
            8 => "veryslow",
            _ => "medium",
        };
    }

    /// <summary>
    /// Gets a profile name in the built-in profiles
    /// </summary>
    /// <param name="index">Index of the profile that was requested</param>
    /// <returns>The profile string</returns>
    public static string GetVideoProfile(int index) {
        return index switch {
            0 => "baseline",
            2 => "high",
            3 => "high10",
            4 => "high422",
            5 => "high444",
            _ => "main",
        };
    }

    /// <summary>
    /// Detects the file-type of the file
    /// </summary>
    /// <param name="InputFile">The file to test</param>
    /// <returns>An int of the file type; video, audio, and default</returns>
    public static ConversionType GetFiletype(string InputFile) {
        string Format = System.IO.Path.GetExtension(InputFile).TrimStart('.');
        if (Format.Length > 0) {
            string Pattern = "*." + Format;
            if (Formats.AllKnownVideoFormats.Split(';').Any(x => x.Equals(Pattern, StringComparison.OrdinalIgnoreCase))) {
                return ConversionType.Video;
            }
            if (Formats.AllKnownAudioFormats.Split(';').Any(x => x.Equals(Pattern, StringComparison.OrdinalIgnoreCase))) {
                return ConversionType.Audio;
            }
        }
        return ConversionType.FfmpegDefault;
    }
}

// Ordinary conversions write a sibling staging file, not the selected output.
// Pin the input against writes/deletion and inspect identity, including aliases.
internal sealed class ConversionOutput : IDisposable {
    private readonly string Destination;
    private readonly string Stage;
    private readonly FileStream InputGuard;
    private FileStream? ExistingGuard;
    private NativeMethods.NativeFileInfo ExistingIdentity;
    private bool OwnStage;

    internal ConversionOutput(string input, string destination, string stage) {
        Destination = destination;
        Stage = stage;
        if (input.Equals(destination, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The conversion output cannot be its input.");

        InputGuard = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read);
        try {
            NativeMethods.NativeFileInfo inputIdentity = NativeMethods.GetFileIdentity(InputGuard);
            if (File.Exists(destination)) {
                if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Conversion refuses a reparse-point output.");
                ExistingGuard = new FileStream(destination, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
                ExistingIdentity = NativeMethods.GetFileIdentity(ExistingGuard);
                if (NativeMethods.SamePhysicalFile(inputIdentity, ExistingIdentity))
                    throw new IOException("The conversion output aliases its input.");
                if (ExistingIdentity.LinkCount != 1)
                    throw new IOException("Conversion refuses a multiply linked output file.");
            }
            using (new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                OwnStage = true;
            }
        }
        catch {
            Dispose();
            throw;
        }
    }

    internal void Publish() {
        if (!OwnStage || !File.Exists(Stage) || new FileInfo(Stage).Length == 0)
            throw new IOException("Conversion did not produce a nonempty output.");
        if (ExistingGuard is null) {
            // A destination created during the conversion must not be overwritten.
            File.Move(Stage, Destination);
            OwnStage = false;
            return;
        }

        // Recheck the destination while the original remains protected from writes.
        // A concurrent rename is possible; retain the actual displaced file until
        // its identity is proved, even if replacement itself throws.
        using (FileStream current = new FileStream(Destination, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete)) {
            if (!NativeMethods.SamePhysicalFile(NativeMethods.GetFileIdentity(current), ExistingIdentity))
                throw new IOException("The conversion destination changed while the conversion ran.");
        }
        string backup = Path.Combine(Path.GetDirectoryName(Destination)!, Guid.NewGuid().ToString("N") + ".preserved");
        if (File.Exists(backup) || Directory.Exists(backup))
            throw new IOException("Conversion backup filename is already occupied.");
        try {
            File.Replace(Stage, Destination, backup);
            OwnStage = false;
            using (FileStream displaced = new FileStream(backup, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete)) {
                if (!NativeMethods.SamePhysicalFile(NativeMethods.GetFileIdentity(displaced), ExistingIdentity))
                    throw new IOException("The destination changed during publication. Its displaced bytes are preserved at " + backup);
            }
            File.Delete(backup);
        }
        catch {
            if (File.Exists(backup)) Log.Write("Previous conversion output retained at: " + backup);
            throw;
        }
    }

    public void Dispose() {
        try {
            if (OwnStage) File.Delete(Stage);
        }
        catch (Exception ex) { Log.Write("Could not remove conversion staging file: " + ex.Message); }
        finally {
            ExistingGuard?.Dispose();
            InputGuard.Dispose();
        }
    }
}
