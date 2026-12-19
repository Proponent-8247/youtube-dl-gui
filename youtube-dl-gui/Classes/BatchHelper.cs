#nullable enable
namespace youtube_dl_gui;
using System.IO;
/// <summary>
/// Contains batch-process helpers
/// </summary>
public static class BatchHelper {
    /// <summary>
    /// Gets the current date and time in "yyyy_MM_dd-HH_mm_ss" format.
    /// </summary>
    /// <returns>The current date and time formatted.</returns>
    public static string CurrentTime {
        get => $"{DateTime.Now:yyyy_MM_dd-HH_mm_ss}";
    }

    /// <summary>
    /// Allocates a readable identifier that remains unique for independent batches started in the same second.
    /// </summary>
    public static string CreateBatchId() => $"{CurrentTime}-{Guid.NewGuid():N}";

    internal const int DefaultImportMaxBytes = 2 * 1024 * 1024;
    internal const int DefaultImportMaxLines = 2000;
    internal const int DefaultImportMaxLineCharacters = 8192;
    internal const int DefaultArgumentImportMaxBytes = 64 * 1024;
    internal const int DefaultArgumentImportMaxCharacters = 16384;

    // Independent of the per-import limits: repeated imports and clipboard
    // events share a finite admission budget for each open queue.
    internal const int QueueMaxItems = 2000;
    internal const int QueueMaxInputCharacters = 2 * 1024 * 1024;
    internal const int QueueMaxLinkCharacters = 32768;
    internal const int QueueMaxArgumentCharacters = 32768;

    internal static string? QueueAdmissionError(int count, int existingCharacters, string link, string arguments) {
        if (link.Length > QueueMaxLinkCharacters || arguments.Length > QueueMaxArgumentCharacters)
            return "Queue input exceeds the per-item character limit.";
        if (count >= QueueMaxItems || (long)existingCharacters + link.Length + arguments.Length > QueueMaxInputCharacters)
            return "Queue capacity reached. Remove completed entries or start a separate batch.";
        return null;
    }

    private static int ReadImportLimit(string key, int fallback, int minimum, int maximum) {
        int configured = IniProvider.Read(0, fallback, "Batch", key);
        return configured >= minimum && configured <= maximum ? configured : fallback;
    }

    // Check the opened file, not a separate FileInfo snapshot. FileShare.Read
    // excludes concurrent writers on Windows; the loop enforces the same byte
    // limit even if the source changes or reports an inaccurate length.
    internal static string ReadBoundedImportText(string fileName, int maxBytes) =>
        ReadBoundedImportText(fileName, maxBytes, out _);

    private static string ReadBoundedImportText(string fileName, int maxBytes, out string revision) {
        if (maxBytes < 1 || maxBytes > 8 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using FileStream input = new(fileName, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > maxBytes)
            throw new InvalidDataException($"Import exceeds the {maxBytes} byte limit.");
        using MemoryStream bounded = new();
        byte[] buffer = new byte[8192];
        int remaining = maxBytes;
        while (true) {
            int read = input.Read(buffer, 0, Math.Min(buffer.Length, remaining + 1));
            if (read == 0) break;
            if (read > remaining)
                throw new InvalidDataException($"Import exceeds the {maxBytes} byte limit.");
            bounded.Write(buffer, 0, read);
            remaining -= read;
        }
        byte[] bytes = bounded.ToArray();
        using (var sha = System.Security.Cryptography.SHA256.Create())
            revision = Convert.ToBase64String(sha.ComputeHash(bytes));
        // Detect the same BOMs as StreamReader, but reject malformed bytes
        // instead of silently replacing them (including in UTF-16/32).
        Encoding encoding = new UTF8Encoding(false, true);
        int offset = 0;
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0) {
            encoding = new UTF32Encoding(false, false, true);
            offset = 4;
        }
        else if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0xFE && bytes[3] == 0xFF) {
            encoding = new UTF32Encoding(true, false, true);
            offset = 4;
        }
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) offset = 3;
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) {
            encoding = new UnicodeEncoding(false, false, true);
            offset = 2;
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) {
            encoding = new UnicodeEncoding(true, false, true);
            offset = 2;
        }
        return encoding.GetString(bytes, offset, bytes.Length - offset);
    }

    internal static string[] ReadBoundedImportLines(string fileName, int maxBytes,
            int maxLines, int maxLineCharacters) =>
        ReadBoundedImportLines(fileName, maxBytes, maxLines, maxLineCharacters, out _);

    private static string[] ReadBoundedImportLines(string fileName, int maxBytes,
            int maxLines, int maxLineCharacters, out string revision) {
        if (maxLines < 1 || maxLines > 10000)
            throw new ArgumentOutOfRangeException(nameof(maxLines));
        if (maxLineCharacters < 1 || maxLineCharacters > 32768)
            throw new ArgumentOutOfRangeException(nameof(maxLineCharacters));
        return ParseBoundedLines(ReadBoundedImportText(fileName, maxBytes, out revision), maxLines, maxLineCharacters);
    }

    private static string[] ParseBoundedLines(string text, int maxLines, int maxLineCharacters) {
        List<string> lines = new();
        int start = 0;
        void AddLine(int end) {
            if (lines.Count >= maxLines)
                throw new InvalidDataException($"Import exceeds the {maxLines} line limit.");
            if (end - start > maxLineCharacters)
                throw new InvalidDataException($"Import line {lines.Count + 1} exceeds the {maxLineCharacters} character limit.");
            lines.Add(text.Substring(start, end - start));
        }
        for (int i = 0; i < text.Length; i++) {
            if (text[i] == '\r' || text[i] == '\n') {
                AddLine(i);
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                start = i + 1;
            }
            else if (i - start >= maxLineCharacters) {
                throw new InvalidDataException($"Import line {lines.Count + 1} exceeds the {maxLineCharacters} character limit.");
            }
        }
        if (start < text.Length) AddLine(text.Length);
        return lines.ToArray();
    }

    private static bool IsImportFailure(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException
           or System.Security.SecurityException or ArgumentException or NotSupportedException;

    internal static bool TryReadClipboardLinks(string text, out string[] lines, out string error) {
        lines = [];
        error = string.Empty;
        try {
            int maxBytes = ReadImportLimit("ImportMaxBytes", DefaultImportMaxBytes, 4096, 8 * 1024 * 1024);
            if (text.Length > maxBytes || new UTF8Encoding(false, true).GetByteCount(text) > maxBytes)
                throw new InvalidDataException($"Import exceeds the {maxBytes} byte limit.");
            lines = ParseBoundedLines(text,
                ReadImportLimit("ImportMaxLines", DefaultImportMaxLines, 1, 10000),
                ReadImportLimit("ImportMaxLineCharacters", DefaultImportMaxLineCharacters, 256, 32768));
            return true;
        }
        catch (Exception ex) when (IsImportFailure(ex)) {
            error = "Could not import clipboard links: " + ex.Message;
            return false;
        }
    }

    internal static bool TryReadImportLinks(string fileName, out string[] lines, out string error) {
        lines = [];
        error = string.Empty;
        try {
            lines = ReadBoundedImportLines(fileName,
                ReadImportLimit("ImportMaxBytes", DefaultImportMaxBytes, 4096, 8 * 1024 * 1024),
                ReadImportLimit("ImportMaxLines", DefaultImportMaxLines, 1, 10000),
                ReadImportLimit("ImportMaxLineCharacters", DefaultImportMaxLineCharacters, 256, 32768));
            return true;
        }
        catch (Exception ex) when (IsImportFailure(ex)) {
            error = "Could not import batch links: " + ex.Message;
            return false;
        }
    }

    internal static bool TryReadSavedArgumentLines(string fileName, out string[] lines, out string error) =>
        TryReadSavedArgumentLines(fileName, out lines, out error, out _);

    internal static bool TryReadSavedArgumentLines(string fileName, out string[] lines, out string error, out string revision) {
        lines = [];
        error = string.Empty;
        revision = string.Empty;
        try {
            lines = ReadBoundedImportLines(fileName,
                ReadImportLimit("ImportMaxBytes", DefaultImportMaxBytes, 4096, 8 * 1024 * 1024),
                ReadImportLimit("ImportMaxLines", DefaultImportMaxLines, 1, 10000),
                ReadImportLimit("ArgumentImportMaxCharacters", DefaultArgumentImportMaxCharacters, 256, 32768), out revision);
            return true;
        }
        catch (Exception ex) when (IsImportFailure(ex)) {
            revision = string.Empty;
            error = "Could not import saved arguments: " + ex.Message;
            return false;
        }
    }

    // Serialize with the same physical line, encoded byte and character
    // budgets as the reader. Do not publish a file that the next startup
    // cannot read; callers own a new staging file and preserve the old file.
    internal static void WriteBoundedSavedArgumentLines(Stream output, IEnumerable<string> arguments,
            int maxBytes, int maxLines, int maxLineCharacters) {
        if (maxBytes < 1 || maxBytes > 8 * 1024 * 1024
            || maxLines < 1 || maxLines > 10000
            || maxLineCharacters < 1 || maxLineCharacters > 32768)
            throw new ArgumentOutOfRangeException("Saved argument history limits");
        UTF8Encoding encoding = new(false, true);
        int remaining = maxBytes;
        int lines = 0;
        using StreamWriter writer = new(output, encoding, 1024, true);
        foreach (string argument in arguments) {
            string value = argument ?? string.Empty;
            if (++lines > maxLines)
                throw new InvalidDataException($"Saved argument history exceeds the {maxLines} line limit.");
            if (value.Length > maxLineCharacters)
                throw new InvalidDataException($"Saved argument history exceeds the {maxLineCharacters} character limit per line.");
            if (value.IndexOf('\r') >= 0 || value.IndexOf('\n') >= 0)
                throw new InvalidDataException("A saved argument contains a line break; use one argument entry per line.");
            int bytes = encoding.GetByteCount(value) + encoding.GetByteCount(writer.NewLine);
            if (bytes > remaining)
                throw new InvalidDataException($"Saved argument history exceeds the {maxBytes} byte limit.");
            writer.WriteLine(value);
            remaining -= bytes;
        }
    }

    internal static void WriteBoundedSavedArgumentLines(Stream output, IEnumerable<string> arguments) =>
        WriteBoundedSavedArgumentLines(output, arguments,
            ReadImportLimit("ImportMaxBytes", DefaultImportMaxBytes, 4096, 8 * 1024 * 1024),
            ReadImportLimit("ImportMaxLines", DefaultImportMaxLines, 1, 10000),
            ReadImportLimit("ArgumentImportMaxCharacters", DefaultArgumentImportMaxCharacters, 256, 32768));

    internal static bool TryReadImportArguments(string fileName, out string arguments, out string error) {
        arguments = string.Empty;
        error = string.Empty;
        try {
            string text = ReadBoundedImportText(fileName,
                ReadImportLimit("ArgumentImportMaxBytes", DefaultArgumentImportMaxBytes, 4096, 128 * 1024));
            int limit = ReadImportLimit("ArgumentImportMaxCharacters", DefaultArgumentImportMaxCharacters, 256, 32768);
            if (text.Length > limit)
                throw new InvalidDataException($"Argument import exceeds the {limit} character limit.");
            arguments = text.Trim(' ').Replace('\r', ' ').Replace('\n', ' ').Trim(' ');
            return true;
        }
        catch (Exception ex) when (IsImportFailure(ex)) {
            error = "Could not import arguments: " + ex.Message;
            return false;
        }
    }

}