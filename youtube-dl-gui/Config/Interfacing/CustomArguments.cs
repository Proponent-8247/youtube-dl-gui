#nullable enable
namespace youtube_dl_gui;
/// <summary>
/// Manages the custom arguments the user provides.
/// </summary>
internal static class CustomArguments {
    /// <summary>
    /// Represends a list of all used youtube-dl arguments.
    /// </summary>
    public static List<string> YtdlArguments { get; } = [];
    /// <summary>
    /// Represents the last used youtube-dl argument by the user.
    /// </summary>
    public static string LastUsedYtdlArgument { get; set; } = string.Empty;

    /// <summary>
    /// Represends a list of all used ffmpeg arguments.
    /// </summary>
    public static List<string> FfmpegArguments { get; } = [];
    /// <summary>
    /// Represents the last used ffmpeg argument by the user.
    /// </summary>
    public static string LastUsedFfmpegArgument { get; set; } = string.Empty;

    internal static string ArgsFilePath => System.IO.Path.Combine(Environment.CurrentDirectory, "args.txt");

    // Only the history actually loaded into this session may be replaced.
    private static string? LoadedArgsRevision;

    internal static bool TryReadArgsFile(out string[] Arguments, out string Error) =>
        TryReadArgsFile(out Arguments, out Error, out _);

    private static bool TryReadArgsFile(out string[] Arguments, out string Error, out string Revision) {
        Arguments = [];
        Error = string.Empty;
        Revision = string.Empty;
        try {
            if (!System.IO.File.Exists(ArgsFilePath)) {
                Error = $"args.txt does not exist: {ArgsFilePath}";
                return false;
            }
            return BatchHelper.TryReadSavedArgumentLines(ArgsFilePath, out Arguments, out Error, out Revision);
        }
        catch (Exception ex) when (ex is System.IO.IOException
                                or UnauthorizedAccessException
                                or System.Security.SecurityException
                                or ArgumentException
                                or NotSupportedException) {
            Error = $"Could not read args.txt at '{ArgsFilePath}': {ex.Message}";
            return false;
        }
    }

    internal static bool TryWriteArgsFile(IEnumerable<string> Arguments, out string Error) {
        Error = string.Empty;
        string TempPath = ArgsFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool OwnsTemp = false;
        string displaced = TempPath + ".preserved";
        try {
            using (System.IO.FileStream output = new(TempPath, System.IO.FileMode.CreateNew,
                    System.IO.FileAccess.Write, System.IO.FileShare.None)) {
                OwnsTemp = true;
                BatchHelper.WriteBoundedSavedArgumentLines(output, Arguments);
                output.Flush(true);
            }
            if (!BatchHelper.TryReadSavedArgumentLines(TempPath, out _, out string stagedError, out string stagedRevision))
                throw new System.IO.InvalidDataException(stagedError);
            if (LoadedArgsRevision is null) {
                // Never replace an existing file on the basis of an absent
                // or unsuccessful startup read (including a changed save mode).
                System.IO.File.Move(TempPath, ArgsFilePath);
            }
            else {
                if (!TryReadArgsFile(out _, out _, out string currentRevision) ||
                    !string.Equals(LoadedArgsRevision, currentRevision, StringComparison.Ordinal))
                    throw new System.IO.IOException("args.txt changed or could not be read. Restart after backing up or repairing it.");
                // Preserve the displaced bytes even if another writer replaces
                // the file between our revision check and the atomic replace.
                System.IO.File.Replace(TempPath, ArgsFilePath, displaced);
                if (!BatchHelper.TryReadSavedArgumentLines(displaced, out _, out _, out string displacedRevision) ||
                    !string.Equals(LoadedArgsRevision, displacedRevision, StringComparison.Ordinal))
                    throw new System.IO.IOException("args.txt changed during save. The displaced file was preserved at " + displaced);
                System.IO.File.Delete(displaced);
            }
            LoadedArgsRevision = stagedRevision;
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException
                                or UnauthorizedAccessException
                                or System.Security.SecurityException
                                or ArgumentException
                                or NotSupportedException) {
            Error = $"Could not safely save args.txt at '{ArgsFilePath}': {ex.Message}";
            if (System.IO.File.Exists(displaced))
                Error += " The previous file was preserved at " + displaced;
            try { if (OwnsTemp && System.IO.File.Exists(TempPath)) System.IO.File.Delete(TempPath); } catch { }
            return false;
        }
    }

    // Versioned ASCII storage preserves separators, whitespace and Unicode
    // even when Windows uses an ANSI profile file. This is not encryption.
    private const string HistoryPrefix = "@ytdlgui-history-v1@|";
    private static readonly UTF8Encoding HistoryEncoding = new(false, true);

    internal static string[] NormalizeHistory(IEnumerable<string> values) =>
        values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();

    internal static string EncodeHistory(IEnumerable<string> values) =>
        HistoryPrefix + string.Join("|", NormalizeHistory(values)
            .Select(value => Convert.ToBase64String(HistoryEncoding.GetBytes(value))));

    internal static bool TryDecodeHistory(string stored, out string[] values) {
        values = [];
        if (string.IsNullOrWhiteSpace(stored)) return true;
        if (!stored.StartsWith(HistoryPrefix, StringComparison.Ordinal)) {
            values = NormalizeHistory(stored.Trim('|', ' ').Split('|'));
            return true;
        }
        string payload = stored.Substring(HistoryPrefix.Length);
        if (payload.Length == 0) return true;
        try {
            string[] decoded = payload.Split('|')
                .Select(value => HistoryEncoding.GetString(Convert.FromBase64String(value))).ToArray();
            if (decoded.Any(string.IsNullOrWhiteSpace)) return false;
            values = NormalizeHistory(decoded);
            return true;
        }
        catch (FormatException) { return false; }
        catch (DecoderFallbackException) { return false; }
    }

    internal static string[] ReadHistory(string stored) {
        if (TryDecodeHistory(stored, out string[] values)) return values;
        Log.Write("Invalid encoded custom argument history; no saved arguments were loaded.");
        return [];
    }

    // Custom argument syntax is intentionally open ended. This conservative
    // heuristic refuses entire likely credential-bearing presets, never
    // rewrites the arguments used to execute a download or conversion.
    internal static bool MayContainCredentials(string value) {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (string marker in new[] {
            "--username", "--password", "--video-password", "--ap-username",
            "--ap-password", "--twofactor", "--cookies", "--netrc",
            "--add-header", "--http-headers", "--proxy", "--extractor-args",
            "--downloader-args", "--client-certificate", "-headers", "-cookies",
            "-http_proxy", "authorization:", "cookie:", "x-api-key:",
            "access_token=", "access-token=", "api_key=", "apikey=",
            "token=", "signature=", "sig=", "password=", "secret="
        }) {
            if (value.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        try {
            TimeSpan timeout = TimeSpan.FromMilliseconds(100);
            if (System.Text.RegularExpressions.Regex.IsMatch(value, @"(?:^|\s|[""'])-(?:u|p|2)(?:$|\s|=|[""'])",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant, timeout)) return true;
            return System.Text.RegularExpressions.Regex.IsMatch(value, @"://[^\s/]+@",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant, timeout);
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return true; }
    }

    internal static bool CanPersistCustomValue(string value) {
        if (General.SaveCustomArgs is not (1 or 2)) return false;
        if (!MayContainCredentials(value)) return true;
        Log.Write("A custom argument preset may contain credentials. It was kept for this session and not saved to disk.");
        return false;
    }

    private static bool CanPersistHistory(IEnumerable<string> values) =>
        General.SaveCustomArgs is 1 or 2 && values.All(CanPersistCustomValue);

    internal static bool TrySaveYtdlFileHistory(int index, out string error) {
        error = string.Empty;
        if (General.SaveCustomArgs != 1) return true;
        string[] values = NormalizeHistory(YtdlArguments);
        if (!CanPersistHistory(values)) {
            error = "Custom argument history may contain credentials and was not saved. Existing args.txt was preserved.";
            return false;
        }
        string? selected = index >= 0 && index < YtdlArguments.Count ? YtdlArguments[index] : null;
        if (!TryWriteArgsFile(values, out error)) return false;
        Saved.CustomArgumentsIndex = selected is null ? -1 : Array.IndexOf(values, selected);
        return true;
    }

    internal static bool SaveYtdlHistory(int index) {
        if (General.SaveCustomArgs != 2) return true;
        if (!TryDecodeHistory(Saved.DownloadCustomArguments, out _)) {
            Log.Write("Invalid encoded custom argument history was preserved; back up and repair the saved value before saving.");
            return false;
        }
        string[] values = NormalizeHistory(YtdlArguments);
        if (!CanPersistHistory(values)) return false;
        string? selected = index >= 0 && index < YtdlArguments.Count ? YtdlArguments[index] : null;
        Saved.DownloadCustomArguments = EncodeHistory(values);
        Saved.CustomArgumentsIndex = selected is null ? -1 : Array.IndexOf(values, selected);
        return true;
    }

    static CustomArguments() {
        string[] YtdlArgs = [];
        switch (General.SaveCustomArgs) {
            case 1 when System.IO.File.Exists(ArgsFilePath):
                if (!TryReadArgsFile(out YtdlArgs, out string Error, out string revision)) {
                    Log.Write(Error);
                }
                else LoadedArgsRevision = revision;
                break;
            case 2 when !Saved.DownloadCustomArguments.IsNullEmptyWhitespace():
                YtdlArgs = ReadHistory(Saved.DownloadCustomArguments);
                break;
        }
        if (YtdlArgs.Length > 0) {
            YtdlArguments.AddRange(NormalizeHistory(YtdlArgs));

            int Index = Saved.CustomArgumentsIndex;
            if (Index > -1 && Index < YtdlArguments.Count)
                LastUsedYtdlArgument = YtdlArguments[Index];
        }

        if (!Saved.ConvertCustomArguments.IsNullEmptyWhitespace()) {
            FfmpegArguments.AddRange(ReadHistory(Saved.ConvertCustomArguments));

            int Index = Saved.ConvertCustomArgumentsIndex;
            if (Index > -1 && Index < FfmpegArguments.Count)
                LastUsedFfmpegArgument = FfmpegArguments[Index];
        }
    }

    /// <summary>
    ///     Adds a custom argument to the youtube-dl argument list.
    /// </summary>
    /// <param name="Arg">
    ///     The argument to add to the argument list.
    /// </param>
    /// <param name="SetAsLastUsed">
    ///     Whether the last used argument should be set to the <paramref name="Arg"/> value.
    /// </param>
    public static void AddYtdlArgument(string Arg, bool SetAsLastUsed) {
        if (!YtdlArguments.Contains(Arg)) {
            YtdlArguments.Add(Arg);
        }

        if (SetAsLastUsed)
            LastUsedYtdlArgument = Arg;
    }

    /// <summary>
    ///     Adds a custom argument to the ffmpeg argument list.
    /// </summary>
    /// <param name="Arg">
    ///     The argument to add to the argument list.
    /// </param>
    /// <param name="SetAsLastUsed">
    ///     Whether the last used argument should be set to the <paramref name="Arg"/> value.
    /// </param>
    public static void AddFfmpegArgument(string Arg, bool SetAsLastUsed) {
        if (!FfmpegArguments.Contains(Arg)) {
            if (General.SaveCustomArgs is 1 or 2) {
                if (!TryDecodeHistory(Saved.ConvertCustomArguments, out _))
                    Log.Write("Invalid encoded converter history was preserved; back up and repair the saved value before saving.");
                else if (CanPersistHistory(FfmpegArguments.Concat(new[] { Arg })))
                    Saved.ConvertCustomArguments = EncodeHistory(FfmpegArguments.Concat(new[] { Arg }));
            }
            FfmpegArguments.Add(Arg);
        }

        if (SetAsLastUsed)
            LastUsedFfmpegArgument = Arg;
    }
}