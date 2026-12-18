#nullable enable
namespace youtube_dl_gui;

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
public static class DownloadHelper {
    public static readonly string[] ProxyProtocols = [
        "https://",
        "http://",
        "socks4://",
        "socks5://"
    ];


    // Proxy data must never be allowed to introduce argv option boundaries.
    // Keep host/port validation at command generation as persisted settings and
    // clipboard/programmatic writes bypass the Settings UI's KeyPress filters.
    public static bool TryBuildProxyArgument(out string argument, out string error) {
        argument = string.Empty;
        error = string.Empty;
        if (!Downloads.UseProxy) return true;
        if (Downloads.ProxyType < 0 || Downloads.ProxyType >= ProxyProtocols.Length) {
            error = "Invalid proxy protocol selection.";
            return false;
        }

        string host = (Downloads.ProxyIP ?? string.Empty).Trim();
        string port = (Downloads.ProxyPort ?? string.Empty).Trim();
        if (host.Length == 0 || host.Length > 253 || host.StartsWith("-", StringComparison.Ordinal) ||
            host.Any(char.IsWhiteSpace) || host.Any(char.IsControl) ||
            host.IndexOfAny(new[] { '\\', '/', '@', '?', '#', '"', '\'', '%' }) >= 0 ||
            Uri.CheckHostName(host) == UriHostNameType.Unknown) {
            error = "Invalid proxy host. Enter one DNS name, IP address or bracketed IPv6 address.";
            return false;
        }

        if (!ushort.TryParse(port, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out ushort number) || number == 0) {
            error = "Invalid proxy port. Enter an integer from 1 through 65535.";
            return false;
        }

        string url = ProxyProtocols[Downloads.ProxyType] + host + ":" + number + "/";
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) ||
            parsed.Host.Length == 0 || parsed.UserInfo.Length > 0 ||
            parsed.Query.Length > 0 || parsed.Fragment.Length > 0) {
            error = "Invalid proxy endpoint.";
            return false;
        }
        argument = "--proxy " + ArgumentList.EscapeArgument(url);
        return true;
    }


    // This INI-backed value is a selector, not arbitrary provider command text.
    // Prevent whitespace, option delimiters and shell-looking expressions from
    // becoming additional argv tokens (or a dangling option operand).
    public static bool TryBuildSubtitleFormatArgument(out string argument, out string error) {
        argument = string.Empty;
        error = string.Empty;
        if (!Downloads.SaveSubtitles || string.IsNullOrEmpty(Downloads.SubtitleFormat)) return true;
        string format = Downloads.SubtitleFormat;
        if (format.Length > 128 || !Regex.IsMatch(format,
            @"\A[A-Za-z0-9][A-Za-z0-9._+*/-]*\z", RegexOptions.CultureInvariant)) {
            error = "Invalid subtitle format. Use format names or slash-separated preferences only.";
            return false;
        }
        argument = "--sub-format " + ArgumentList.EscapeArgument(format);
        return true;
    }

    // Playlist/date fields are app-generated provider options, NOT custom arguments.
    // Validate again at the command boundary because KeyPress restrictions do not
    // cover clipboard paste, automation or persisted/programmatic values.
    public static bool TryBuildSelectionArgument(PlaylistSelectionType kind, string? value,
        out string argument, out string error) {
        argument = string.Empty;
        error = string.Empty;
        switch (kind) {
            case PlaylistSelectionType.None:
            case PlaylistSelectionType.PlaylistStartPlaylistEnd:
                return true;
            case PlaylistSelectionType.PlaylistItems:
                // yt-dlp supports comma-separated indices and simple START:END[:STEP]
                // or START-END ranges. This grammar cannot introduce a second argv.
                if (string.IsNullOrEmpty(value) || value.Length > 512 ||
                    !Regex.IsMatch(value,
                        @"\A[0-9]+(?:(?::|-)[0-9]*)?(?::[0-9]+)?(?:,[0-9]+(?:(?::|-)[0-9]*)?(?::[0-9]+)?)*\z",
                        RegexOptions.CultureInvariant)) {
                    error = "Invalid playlist items. Use comma-separated numbers or numeric ranges only.";
                    return false;
                }
                argument = "--playlist-items " + ArgumentList.EscapeArgument(value);
                return true;
            case PlaylistSelectionType.DateBefore:
            case PlaylistSelectionType.DateDuring:
            case PlaylistSelectionType.DateAfter:
                if (string.IsNullOrEmpty(value) || !DateTime.TryParseExact(
                    value, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _)) {
                    error = "Invalid video date. Enter a real calendar date as YYYYMMDD.";
                    return false;
                }
                string option = kind switch {
                    PlaylistSelectionType.DateBefore => "--datebefore",
                    PlaylistSelectionType.DateDuring => "--date",
                    _ => "--dateafter"
                };
                argument = option + " " + ArgumentList.EscapeArgument(value);
                return true;
            default:
                error = "Invalid playlist or date selection mode.";
                return false;
        }
    }

    // lang=regex The prefix for the initial regex, encompasing the connection protocol.
    private const string RegexPrefix = @"^(http(s)?:\/\/)?";

    // From most important ... least important
    public static Regex[] CompiledRegex = [
        // lang=regex YouTube
        new(RegexPrefix + @"((www|m)\.)?(youtube\.com\/watch\?(.*?)?v=|(youtu\.be\/))[a-zA-Z0-9_-]{1,}", RegexOptions.Compiled),

        // lang=regex PornHub
        new(RegexPrefix + @"((www|m)\.)?pornhub\.com\/view_video\.php(\?viewkey=|.*?&viewkey=)ph[a-zA-Z0-9]{1,}", RegexOptions.Compiled),

        // lang=regex Reddit
        new(RegexPrefix + @"([a-zA-Z]{1,}\.)?reddit\.com\/r\/[a-zA-Z0-9-_]{1,}\/(comments\/)?[a-zA-Z0-9]{1,}|(i\.|v\.)?redd\.it\/[a-zA-Z0-9]{1,}", RegexOptions.Compiled | RegexOptions.IgnoreCase),

        // lang=regex Twitter
        new(RegexPrefix + @"(t\.co\/[a-zA-Z0-9]{1,})|(((m|mobile)\.)?twitter\.com\/(i|[a-zA-Z0-9]{1,})\/status\/[0-9]{1,})", RegexOptions.Compiled),

        // lang=regex Twitch
        new(RegexPrefix + @"(((www|m)\.)?twitch\.tv\/((videos\/[0-9]{1,})|[a-zA-Z0-9_-]{1,}\/clip\/[a-zA-Z0-9_-]{1,})|clips\.twitch\.tv\/(clips\/)?[^clip_missing][a-zA-Z0-9_-]{1,})", RegexOptions.Compiled),
        //((www\.|m\.)?twitch.tv\/((videos\/[0-9]{1,})|[a-zA-Z0-9_-]{1,}\/clip\/[a-zA-Z0-9_-]{1,})|clips.twitch.tv\/(clips\/)?[a-zA-Z0-9_-]{1,})

        // lang=regex SoundCloud
        new(RegexPrefix + @"((www|m)\.)?soundcloud\.com\/[a-zA-Z0-9_-]{1,}\/[a-zA-Z0-9_-]{1,}", RegexOptions.Compiled),

        // lang=regex Imgur
        new(RegexPrefix + @"((www|m|i)\.)?imgur\.com(\/(a|gallery))?\/[a-zA-Z0-9]{1,}", RegexOptions.Compiled),

        // Base
        //new(RegexPrefix + "", RegexOptions.Compiled),
    ];


    public static bool IsReddit(string Url) => CompiledRegex[2].IsMatch(Url);

    public static string GetUrlBase(string Url, bool OverrideSubdomain = false) {
        if (Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) {
            if (Url.StartsWith("https://www.", StringComparison.OrdinalIgnoreCase))
                Url = Url[12..];
            else
                Url = Url[8..];
        }
        else if (Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) {
            if (Url.StartsWith("http://www.", StringComparison.OrdinalIgnoreCase))
                Url = Url[11..];
            else
                Url = Url[7..];
        }
        else {
            if (Url.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                Url = Url[4..];
        }

        Url = Url.Split('/')[0];

        if (!OverrideSubdomain && !Downloads.SubdomainFolderNames) {
            if (Url.IndexOf('.') != Url.LastIndexOf('.')) {
                Url = Url[(Url.IndexOf('.') + 1)..];
            }
        }

        char[] InvalidFileNameChars = System.IO.Path.GetInvalidFileNameChars();
        Url = new string(Url.Select(c => InvalidFileNameChars.Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        return Url.Length > 0 ? Url : "_";
    }

    // Automatic clipboard verification is intentionally narrower than manual input:
    // accept one explicit HTTP(S) URL, not arbitrary provider expressions or filenames.
    public static bool SupportedDownloadLink(string Url) =>
        !string.IsNullOrEmpty(Url) && Url.Length <= 32768 &&
        (Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
         Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
        !Url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\') &&
        Uri.TryCreate(Url, UriKind.Absolute, out Uri? uri) &&
        uri.IsWellFormedOriginalString() &&
        uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

    public static string GetTransferData(string[] LineParts, ref float Percentage, ref string Eta) {
        Eta = "Unknown";
        if (LineParts is null || LineParts.Length < 2 || LineParts[1].IsNullEmptyWhitespace()) {
            return "Could not parse line";
        }

        int PercentIndex = LineParts[1].IndexOf('%');
        if (PercentIndex <= 0 || !float.TryParse(
            LineParts[1][..PercentIndex],
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out float ParsedPercentage)
            || float.IsNaN(ParsedPercentage)
            || float.IsInfinity(ParsedPercentage)) {
            return "Could not parse line";
        }
        // A completed transfer may omit size, elapsed time, or speed. An
        // elapsed duration is not an ETA, and completion is not postprocessing success.
        if (ParsedPercentage == 100f && !LineParts.Contains("ETA")) {
            int cursor = 2;
            string description = LineParts[1];
            foreach (string label in new[] { "of", "in", "at" }) {
                if (cursor < LineParts.Length && LineParts[cursor] == label) {
                    if (++cursor >= LineParts.Length || string.IsNullOrWhiteSpace(LineParts[cursor]) ||
                        LineParts[cursor] == "of" || LineParts[cursor] == "in" || LineParts[cursor] == "at") {
                        return "Could not parse line";
                    }
                    description += $" {label} {LineParts[cursor++]}";
                }
            }
            if (cursor != LineParts.Length) return "Could not parse line";
            Percentage = 100f;
            Eta = string.Empty;
            return description;
        }

        ParsedPercentage = Math.Max(0f, Math.Min(100f, ParsedPercentage));

        if (LineParts.Length > 3 && LineParts[3] == "~") {
            if (LineParts.Length <= 8 || LineParts[2] != "of" || LineParts[5] != "at" || LineParts[7] != "ETA") {
                return "Could not parse line";
            }

            Percentage = ParsedPercentage;
            Eta = LineParts[8];
            return $"{LineParts[1]} of ~{LineParts[4]} @ {LineParts[6]}";
        }

        if (LineParts.Length <= 7 || LineParts[2] != "of" || LineParts[4] != "at" || LineParts[6] != "ETA") {
            return "Could not parse line";
        }

        Percentage = ParsedPercentage;
        Eta = LineParts[7];
        return $"{LineParts[1]} of {LineParts[3]} @ {LineParts[5]}";
    }

    public static bool IsYoutubeKey([NotNullWhen(true)] string? key) =>
        key is not null && Regex.IsMatch(key, @"\A[a-zA-Z0-9_-]{11}\z");

    public static bool IsYoutubeLink(string url) => GetYoutubeVideoKey(url) is not null;

    // Every archive entry point uses the same validator/extractor. Never
    // truncate arbitrary input to eleven characters or trust a host prefix.
    internal const string ArchivedYoutubeProviderError =
        "Archived YouTube downloads require yt-dlp or yt-dlp nightly. Change the download provider in Settings before continuing.";

    internal static bool SupportsArchivedYoutube(int provider) =>
        provider == (int)GitID.YtDlp || provider == (int)GitID.YtDlpNightly;

    public static string? GetYoutubeVideoKey(string URL) {
        if (IsYoutubeKey(URL)) return URL;
        if (string.IsNullOrWhiteSpace(URL) || URL.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            URL.Contains('\\')) return null;
        string input = URL.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            URL.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? URL : "https://" + URL;
        if (!Uri.TryCreate(input, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;

        string host = uri.IdnHost.ToLowerInvariant();
        string[] segments = uri.AbsolutePath.Split('/');
        string? key = null;
        if (host is "youtu.be" or "www.youtu.be" or "m.youtu.be") {
            if (segments.Length == 2) key = segments[1];
        }
        else if (host is "youtube.com" or "www.youtube.com" or "m.youtube.com") {
            if (uri.AbsolutePath == "/watch") {
                foreach (string pair in uri.Query.TrimStart('?').Split('&')) {
                    int equals = pair.IndexOf('=');
                    string name = equals < 0 ? pair : pair[..equals];
                    if (Uri.UnescapeDataString(name) != "v") continue;
                    // A repeated v parameter is ambiguous, even if identical.
                    if (key is not null || equals < 0) return null;
                    key = Uri.UnescapeDataString(pair[(equals + 1)..]);
                }
            }
            else if (segments.Length == 3 && segments[1] is "shorts" or "live" or "embed") {
                key = segments[2];
            }
        }
        return IsYoutubeKey(key) ? key : null;
    }
}
