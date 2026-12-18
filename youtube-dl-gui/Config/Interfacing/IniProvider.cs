#nullable enable
namespace youtube_dl_gui;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Text;

[SuppressMessage("Roslynator", "RCS1163:Unused parameter", Justification = "<Pending>")]
[SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "<Pending>")]
internal static class IniProvider {
    private const string EmptyString = "${empty_key_value}$";
    private const int MaxReadCapacity = 1024 * 1024;
    public static readonly string IniPath = Environment.CurrentDirectory + "\\youtube-dl-gui.ini";

    private static bool InternalKeyExists(string Key, [NotNullWhen(true)] out string? Value, string? Section = null) {
        int capacity = 1024;
        while (true) {
            StringBuilder readValue = new(capacity);
            int count = NativeMethods.GetPrivateProfileString(Section ?? Language.ApplicationName, Key, EmptyString, readValue, capacity, IniPath);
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
    private static string InternalWriteString(string Key, string Value, string? Section = null) {
        if (Value.Length >= MaxReadCapacity - 1)
            throw new System.IO.IOException($"INI key {Key} exceeds the supported value length.");
        if (NativeMethods.WritePrivateProfileString(Section ?? Language.ApplicationName, Key, Value, IniPath) == 0) {
            throw new System.IO.IOException($"Unable to write INI key {Key} to {IniPath}.");
        }
        return Value;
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