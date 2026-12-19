#nullable enable
namespace youtube_dl_gui;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Text;

[SuppressMessage("Roslynator", "RCS1163:Unused parameter", Justification = "<Pending>")]
[SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "<Pending>")]
internal static class IniProvider {
    private const string EmptyString = "${empty_key_value}$";
    // The native profile parser can wrap a length above 65535 instead of
    // reporting a full caller buffer. Keep every physical line below that limit.
    private const int MaxLineCharacters = 32767;
    private const int MaxReadCapacity = MaxLineCharacters + 2;
    public static readonly string IniPath = Environment.CurrentDirectory + "\\youtube-dl-gui.ini";

    private static readonly object ProfileSync = new();
    [ThreadStatic] private static string? SettingsStage;
    [ThreadStatic] private static Stack<Action>? SettingsUndo;
    [ThreadStatic] private static bool RollingBackSettings;
    internal static bool SettingsTransactionActive => SettingsStage is not null;

    internal static void SetSetting<T>(T previous, Action<T> assign, T value) {
        if (SettingsUndo is null) throw new InvalidOperationException("No active Settings transaction.");
        if (EqualityComparer<T>.Default.Equals(previous, value)) return;
        SettingsUndo.Push(() => assign(previous));
        assign(value);
    }

    internal static void CommitSettings(Action apply) {
        lock (ProfileSync) {
            if (SettingsTransactionActive) throw new InvalidOperationException("Nested Settings transaction.");
            string stage = Path.Combine(Path.GetDirectoryName(IniPath)!, Guid.NewGuid().ToString("N") + ".settings.ini");
            string backup = stage + ".preserved";
            bool ownsStage = false, published = false;
            using FileStream? original = File.Exists(IniPath) ?
                new FileStream(IniPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete) : null;
            NativeMethods.NativeFileInfo identity = default;
            if (original is not null) {
                identity = NativeMethods.GetFileIdentity(original);
                if (identity.LinkCount != 1 || (File.GetAttributes(IniPath) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Settings will not replace a linked INI file.");
            }
            try {
                // Copy the old profile only into a stage that already has its
                // access rules. Never briefly expose a less-restricted copy.
                using (FileStream output = original is null
                    ? new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                    : new FileStream(stage, FileMode.CreateNew, FileSystemRights.Write,
                        FileShare.None, 4096, FileOptions.None,
                        File.GetAccessControl(IniPath, AccessControlSections.Access))) {
                    ownsStage = true;
                    original?.CopyTo(output);
                    output.Flush(true);
                }
                SettingsStage = stage;
                SettingsUndo = new();
                apply();
                if (SettingsUndo.Count == 0) return;
                ValidateProfileLines(stage);
                using (FileStream output = new(stage, FileMode.Open, FileAccess.Write, FileShare.Read))
                    output.Flush(true);
                if (original is null) File.Move(stage, IniPath);
                else {
                    using (FileStream current = new(IniPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) {
                        if (!NativeMethods.SamePhysicalFile(NativeMethods.GetFileIdentity(current), identity))
                            throw new IOException("The INI was replaced during Settings save.");
                    }
                    if (File.Exists(backup) || Directory.Exists(backup))
                        throw new IOException("Settings preservation filename is occupied.");
                    File.Replace(stage, IniPath, backup);
                }
                published = true;
                ownsStage = false;
                // Keep the actual displaced file if another writer raced the
                // last identity check, rather than deleting unknown bytes.
                if (File.Exists(backup)) {
                    try {
                        bool same;
                        using (FileStream displaced = new(backup, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                            same = NativeMethods.SamePhysicalFile(NativeMethods.GetFileIdentity(displaced), identity);
                        if (same) File.Delete(backup);
                        else Log.Write("A concurrent INI replacement was preserved at " + backup);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                        Log.Write("Previous INI retained at " + backup);
                    }
                }
            }
            catch {
                if (!published) {
                    if (File.Exists(backup) && !File.Exists(IniPath)) {
                        try { File.Move(backup, IniPath); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                            Log.Write("Previous INI requires recovery from " + backup);
                        }
                    }
                    RollingBackSettings = true;
                    if (SettingsUndo is not null)
                        while (SettingsUndo.Count != 0) SettingsUndo.Pop()();
                }
                throw;
            }
            finally {
                RollingBackSettings = false;
                SettingsUndo = null;
                SettingsStage = null;
                if (ownsStage) {
                    try { File.Delete(stage); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                        Log.Write("Could not remove settings staging file: " + stage);
                    }
                }
            }
        }
    }

    private static void ValidateProfileLines(string path) {
        try {
            using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length <= MaxLineCharacters) return;
            using StreamReader reader = new(file, Encoding.Default, true);
            char[] buffer = new char[4096];
            int length = 0;
            int count;
            while ((count = reader.Read(buffer, 0, buffer.Length)) != 0) {
                for (int i = 0; i < count; i++) {
                    if (buffer[i] is '\r' or '\n') length = 0;
                    else if (++length > MaxLineCharacters)
                        throw new IOException($"INI file {IniPath} contains a line exceeding {MaxLineCharacters} characters. Back up and correct the oversized entry before retrying.");
                }
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static bool InternalKeyExists(string Key, [NotNullWhen(true)] out string? Value, string? Section = null) {
        lock (ProfileSync) {
            return ReadKeyLocked(Key, out Value, Section);
        }
    }

    private static bool ReadKeyLocked(string Key, [NotNullWhen(true)] out string? Value, string? Section) {
        string path = SettingsStage ?? IniPath;
        ValidateProfileLines(path);
        int capacity = 1024;
        while (true) {
            StringBuilder readValue = new(capacity);
            int count = NativeMethods.GetPrivateProfileString(Section ?? Language.ApplicationName, Key, EmptyString, readValue, capacity, path);
            if (count < capacity - 1) {
                Value = readValue.ToString();
                break;
            }
            if (capacity == MaxReadCapacity)
                throw new System.IO.IOException($"INI key {Key} exceeds the supported value length.");
            capacity = Math.Min(capacity * 2, MaxReadCapacity);
        }
        Value = Value != EmptyString && !Value.IsNullEmptyWhitespace() ? Value : null;
        return Value is not null;
    }
    private static void InternalWriteString(string Key, string? Value, string? Section = null) {
        lock (ProfileSync) {
            if (RollingBackSettings) return;
            if (Value is not null && Value.Length > MaxLineCharacters - Key.Length - 1)
                throw new IOException($"INI key {Key} exceeds the supported line length of {MaxLineCharacters} characters.");
            string path = SettingsStage ?? IniPath;
            if (NativeMethods.WritePrivateProfileString(Section ?? Language.ApplicationName, Key, Value, path) == 0)
                throw new IOException($"Unable to write INI key {Key} to {path}.");
        }
    }

    public static string Read(string Value, string Default, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        if (InternalKeyExists(Key, out string? Data, Section ?? Language.ApplicationName)) {
            return Data;
        }
        return Default;
    }
    public static bool Read(bool Value, bool Default, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        if (InternalKeyExists(Key, out string? Data, Section ?? Language.ApplicationName)) {
            return Data.Trim().ToLowerInvariant() switch {
                "true" or "on" or "1" => true,
                "false" or "off" or "0" => false,
                _ => Default
            };
        }

        return Default;
    }
    public static int Read(int Value, int Default, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        if (InternalKeyExists(Key, out string? Data, Section ?? Language.ApplicationName) && int.TryParse(Data, out int NewVal)) {
            return NewVal;
        }
        return Default;
    }
    public static Point Read(Point Value, Point Default, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        if (InternalKeyExists(Key, out string? Data, Section ?? Language.ApplicationName)) {
            string[] DataSplit = Data.ReplaceWhitespace().Split(',');
            if (DataSplit.Length >= 2 && int.TryParse(DataSplit[0], out int X) && int.TryParse(DataSplit[1], out int Y)) {
                return new(X, Y);
            }
        }
        return Default;
    }
    public static Size Read(Size Value, Size Default, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        if (InternalKeyExists(Key, out string? Data, Section ?? Language.ApplicationName)) {
            string[] DataSplit = Data.ReplaceWhitespace().Split(',');
            if (DataSplit.Length >= 2 && int.TryParse(DataSplit[0], out int W) && int.TryParse(DataSplit[1], out int H)) {
                return new(W, H);
            }
        }
        return Default;
    }
    public static Version Read(Version Value, Version Default, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        if (InternalKeyExists(Key, out string? Data, Section ?? Language.ApplicationName) && Version.TryParse(Data, out Version NewVers)) {
            return NewVers;
        }
        return Default;
    }

    public static string Write(string Value, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        InternalWriteString(Key, Value, Section ?? Language.ApplicationName);
        return Value;
    }
    public static bool Write(bool Value, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        InternalWriteString(Key, Value ? "True" : "False", Section ?? Language.ApplicationName);
        return Value;
    }
    public static int Write(int Value, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        InternalWriteString(Key, Value.ToString(), Section ?? Language.ApplicationName);
        return Value;
    }
    public static Point Write(Point Value, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        InternalWriteString(Key, $"{Value.X},{Value.Y}", Section ?? Language.ApplicationName);
        return Value;
    }
    public static Size Write(Size Value, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        InternalWriteString(Key, $"{Value.Width},{Value.Height}", Section ?? Language.ApplicationName);
        return Value;
    }
    public static Version Write(Version Value, string? Section = null, [CallerArgumentExpression(nameof(Value))] string Key = null!) {
        InternalWriteString(Key, Value.ToString(), Section ?? Language.ApplicationName);
        return Value;
    }
}