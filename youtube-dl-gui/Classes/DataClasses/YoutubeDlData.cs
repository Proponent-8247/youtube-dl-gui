#nullable enable
namespace youtube_dl_gui;

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using murrty.controls;

/// <summary>
/// Class used for information relating to the video.
/// </summary>
[DataContract]
internal sealed class YoutubeDlData {
    // Tested on yt-dlp

    public static YoutubeDlData? GenerateData(string URL, out string? RetrievedData) {
        return Generate(URL, "-j --no-playlist", null, out RetrievedData);
    }
    public static YoutubeDlData? GenerateData(string URL, AuthenticationDetails? Auth, out string? RetrievedData) {
        return Generate(URL, "-j --no-playlist", Auth, out RetrievedData);
    }
    public static YoutubeDlData? GeneratePlaylist(string URL, out string? RetrievedData) {
        return Generate(URL, "-J", null, out RetrievedData);
    }
    public static YoutubeDlData? GeneratePlaylist(string URL, AuthenticationDetails? Auth, out string? RetrievedData) {
        return Generate(URL, "-J", Auth, out RetrievedData);
    }

    public static YoutubeDlData? GenerateData(string URL, AuthenticationDetails? Auth, CancellationToken Cancellation, out string? RetrievedData) {
        return Generate(URL, "-j --no-playlist", Auth, out RetrievedData, Cancellation);
    }
    public static YoutubeDlData? GeneratePlaylist(string URL, AuthenticationDetails? Auth, CancellationToken Cancellation, out string? RetrievedData) {
        return Generate(URL, "-J", Auth, out RetrievedData, Cancellation);
    }

    private static YoutubeDlData? Generate(string URL, string? GenerateCommand, AuthenticationDetails? Auth, out string? RetrievedData, CancellationToken Cancellation = default) {
        RetrievedData = null;

        if (URL.IsNullEmptyWhitespace()) {
            return null;
        }

        Log.Write($"Gathering data for \"{Log.RedactDiagnosticValue(URL)}\".");
        if (!Verification.YoutubeDlAvailable) {
            Verification.RefreshYoutubeDlLocation();
            if (!Verification.YoutubeDlAvailable) {
                return null;
            }
        }

        ArgumentList Arguments = [];

        if (!GenerateCommand.IsNullEmptyWhitespace()) {
            Arguments.Add(GenerateCommand);
        }

        if (Downloads.RetryAttempts != 10 && Downloads.RetryAttempts >= 0) {
            Arguments.Add("--retries " + Downloads.RetryAttempts);
        }

        if (Downloads.ForceIPv4) {
            Arguments.Add("--force-ipv4");
        }
        else if (Downloads.ForceIPv6) {
            Arguments.Add("--force-ipv6");
        }

        if (!DownloadHelper.TryBuildProxyArgument(out string proxyArgument, out string proxyError)) {
            Log.Write(proxyError);
            return null;
        }
        if (proxyArgument.Length != 0) Arguments.Add(proxyArgument);

        using ProviderAuthenticationConfig? AuthenticationConfig = Auth is null ? null : ProviderAuthenticationConfig.Create(Auth);
        if (AuthenticationConfig is not null) Arguments.Add("--config-location " + ArgumentList.EscapeArgument(AuthenticationConfig.FilePath));

        Arguments.Add("-- " + ArgumentList.EscapeArgument(URL));

        ProcessStartInfo StartInfo = new(Verification.YoutubeDlPath) {
            Arguments = $"--simulate --no-warnings --no-cache-dir {Arguments}",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        Arguments.Clear();
        OwnedProcess.Result Result = OwnedProcess.Run(StartInfo, Cancellation);
        StartInfo.Arguments = string.Empty;

        if (!Result.StandardError.IsNullEmptyWhitespace()) {
            Log.Write($"Downloading info for \"{Log.RedactDiagnosticValue(URL)}\" output some errors.");
            Log.Write(Log.RawProviderDiagnosticWarning);
            Log.Write(Result.StandardError);
        }
        RetrievedData = Result.StandardOutput.Length > 0 ? Result.StandardOutput : null;
        Cancellation.ThrowIfCancellationRequested();
        // Failed metadata probes cannot authorize a download or populate selection state.
        if (Result.ExitCode != 0) {
            Log.Write($"Provider metadata probe exited with code {Result.ExitCode}.");
            return null;
        }

        if (!RetrievedData.IsNullEmptyWhitespace()) {
            Log.Write($"Finished downloading info for \"{Log.RedactDiagnosticValue(URL)}\", deserializing the data.");
            Cancellation.ThrowIfCancellationRequested();
            try {
                // Consume the entire provider document, not just its first value.
                using var reader = System.Runtime.Serialization.Json.JsonReaderWriterFactory.CreateJsonReader(
                    System.Text.Encoding.UTF8.GetBytes(RetrievedData),
                    System.Xml.XmlDictionaryReaderQuotas.Max);
                var serializer = new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(YoutubeDlData),
                    new System.Runtime.Serialization.Json.DataContractJsonSerializerSettings {
                        UseSimpleDictionaryFormat = true,
                        SerializeReadOnlyTypes = false
                    });
                YoutubeDlData? Data = (YoutubeDlData?)serializer.ReadObject(reader);
                if (reader.MoveToContent() != System.Xml.XmlNodeType.None)
                    throw new SerializationException("Unexpected trailing provider metadata.");
                Cancellation.ThrowIfCancellationRequested();
                if (Data is null) return null;
                // Validate nested playlist entries before exposing them to UI callers.
                Stack<YoutubeDlData> pending = new();
                pending.Push(Data);
                while (pending.Count != 0) {
                    Cancellation.ThrowIfCancellationRequested();
                    YoutubeDlData entry = pending.Pop();
                    if (entry.AvailableFormats?.Any(format => format is null) == true)
                        throw new SerializationException("Null provider format.");
                    if (entry.PlaylistVideos is not null)
                        foreach (YoutubeDlData video in entry.PlaylistVideos) {
                            if (video is null) throw new SerializationException("Null playlist entry.");
                            pending.Push(video);
                        }
                }
                Data.URL = URL;
                return Data;
            }
            catch (SerializationException) {
                Cancellation.ThrowIfCancellationRequested();
                Log.Write("Provider returned invalid metadata JSON.");
                return null;
            }
            catch (System.Xml.XmlException) {
                Cancellation.ThrowIfCancellationRequested();
                Log.Write("Provider returned invalid metadata JSON.");
                return null;
            }
        }

        return null;
    }

    private const int MaximumThumbnailPixels = 16 * 1024 * 1024;
    private const int MaximumThumbnailBytes = 16 * 1024 * 1024;
    private const uint MaximumDecoderMemoryBytes = 256 * 1024 * 1024;

    // Validate the normalized PNG header before asking GDI+ to allocate.
    // Limit individual dimensions as well as the product to exclude
    // pathological one-pixel-wide images.
    internal static void ValidateNormalizedThumbnail(byte[] data) {
        if (data.Length < 33 || data[0] != 137 || data[1] != 80 || data[2] != 78 || data[3] != 71 ||
            data[4] != 13 || data[5] != 10 || data[6] != 26 || data[7] != 10 ||
            ReadBigEndian32(data, 8) != 13 || data[12] != (byte)'I' || data[13] != (byte)'H' ||
            data[14] != (byte)'D' || data[15] != (byte)'R')
            throw new InvalidDataException("The normalized thumbnail is not a PNG with a valid header.");
        uint width = ReadBigEndian32(data, 16);
        uint height = ReadBigEndian32(data, 20);
        if (width == 0 || height == 0 || width > 16384 || height > 16384 ||
            (ulong)width * height > MaximumThumbnailPixels)
            throw new InvalidDataException("The thumbnail dimensions exceed the permitted preview size.");
    }

    private static uint ReadBigEndian32(byte[] data, int index) =>
        ((uint)data[index] << 24) | ((uint)data[index + 1] << 16) | ((uint)data[index + 2] << 8) | data[index + 3];

    // Non-serialized per-instance seam for deterministic transport fixtures.
    internal Func<Uri, CancellationToken, int, Task<byte[]>>? ThumbnailFetcher { get; set; }

    public Image? GetThumbnail() => GetThumbnail(CancellationToken.None);

    public Image? GetThumbnail(CancellationToken Cancellation) {
        Cancellation.ThrowIfCancellationRequested();
        if (this.ThumbnailLink.IsNullEmptyWhitespace()) {
            Log.Write("Cannot download thumbnail, thumb url is null/empty/whitespace.");
            return null;
        }

        Uri ThumbnailUri = new(this.ThumbnailLink);
        Log.Write($"Downloading the thumbnail for \"{Log.RedactDiagnosticValue(URL ?? ThumbnailLink)}\".");
        Func<Uri, CancellationToken, int, Task<byte[]>> fetch = ThumbnailFetcher ?? ManagedHttpClient.DownloadPublicThumbnailAsync;
        byte[] ThumbBytes = fetch(ThumbnailUri, Cancellation, MaximumThumbnailBytes).GetAwaiter().GetResult();

        // Remote image bytes are untrusted. Always normalize them in an owned external
        // decoder process before passing the normalized output to GDI+.
        if (!Verification.FfmpegAvailable) {
            Verification.RefreshFFmpegLocation();
            if (!Verification.FfmpegAvailable) return null;
        }

        string DirectoryPath = Path.Combine(Path.GetTempPath(), "youtube-dl-gui-thumb-" + Guid.NewGuid().ToString("N"));
        string OutputPath = Path.Combine(DirectoryPath, "thumbnail.png");
        Directory.CreateDirectory(DirectoryPath);
        try {
            Cancellation.ThrowIfCancellationRequested();
            OwnedProcess.Result Result = OwnedProcess.RunLimitedInput(new ProcessStartInfo(Verification.FFmpegPath) {
                // Only piped image/container input, never arbitrary URLs or
                // locally referenced media. The decoder rejects oversized
                // dimensions before full-frame allocation; the Windows job
                // also limits aggregate committed memory for the helper.
                Arguments = "-nostdin -nostats -hide_banner -y -max_alloc 67108864 -max_pixels 16777216 -threads 1"
                    + " -protocol_whitelist pipe -format_whitelist png_pipe,jpeg_pipe,webp_pipe,gif,gif_pipe,bmp_pipe,tiff_pipe,mov"
                    + " -i pipe:0 -frames:v 1 -threads 1 -c:v png -fs 16777216 " + ArgumentList.EscapeArgument(OutputPath),
                WindowStyle = ProcessWindowStyle.Hidden,
            }, ThumbBytes, Cancellation, 60_000, 1024 * 1024, MaximumDecoderMemoryBytes);
            if (Result.ExitCode != 0 || !File.Exists(OutputPath)) return null;
            if (new FileInfo(OutputPath).Length > MaximumThumbnailBytes) {
                throw new InvalidDataException("The normalized thumbnail exceeds the permitted size.");
            }
            ThumbBytes = File.ReadAllBytes(OutputPath);
        }
        finally {
            try {
                if (File.Exists(OutputPath)) File.Delete(OutputPath);
                Directory.Delete(DirectoryPath);
            }
            catch (IOException ex) { Log.Write($"Could not remove temporary thumbnail files: {ex.Message}"); }
            catch (UnauthorizedAccessException ex) { Log.Write($"Could not remove temporary thumbnail files: {ex.Message}"); }
        }

        Cancellation.ThrowIfCancellationRequested();
        ValidateNormalizedThumbnail(ThumbBytes);
        using MemoryStream Stream = new(ThumbBytes);
        using Image Thumbnail = Image.FromStream(Stream);
        if ((long)Thumbnail.Width * Thumbnail.Height > MaximumThumbnailPixels) {
            throw new InvalidDataException("The thumbnail dimensions exceed the permitted preview size.");
        }
        Cancellation.ThrowIfCancellationRequested();
        return new Bitmap(Thumbnail);
    }

    public string GetApproximateVideoSize(YoutubeDlSubdata.Format Video) {
        if (DurationTime is null || Video.VideoBitrate is null) {
            return "null";
        }
        try {
            return "~" + (DurationTime.Value * (Video.VideoBitrate.Value / 8) * 1024).SizeToString();
        }
        catch (OverflowException) {
            return "null";
        }
    }
    public string GetApproximateAudioSize(YoutubeDlSubdata.Format Audio) {
        if (DurationTime is null || Audio.AudioBitrate is null) {
            return "null";
        }
        try {
            return "~" + (((DurationTime.Value * Audio.AudioBitrate.Value) / 8) * 1024).SizeToString();
        }
        catch (OverflowException) {
            return "null";
        }
    }

    [IgnoreDataMember]
    public string Duration {
        get {
            decimal totalSeconds = 0;

            try {
                if (DurationTime is not null) {
                    totalSeconds = DurationTime.Value;
                }
                else if (IsPlaylist) {
                    for (int i = 0; i < PlaylistVideos.Length; i++) {
                        if (PlaylistVideos[i].DurationTime is not null) {
                            totalSeconds = checked(totalSeconds + PlaylistVideos[i].DurationTime!.Value);
                        }
                    }
                }
            }
            catch (OverflowException) {
                return DurationString.IsNullEmptyWhitespace() ? "?:??" : DurationString;
            }

            if (totalSeconds > 0) {
                decimal roundedSeconds = Math.Round(totalSeconds, 0, MidpointRounding.ToEven);
                decimal hours = decimal.Floor(roundedSeconds / 3600m);
                decimal minutes = decimal.Floor((roundedSeconds % 3600m) / 60m);
                decimal seconds = roundedSeconds % 60m;
                return $"{(hours > 0 ? $"{hours:N0}:{minutes:00}" : $"{minutes:0}")}:{seconds:00}";
            }

            return DurationString.IsNullEmptyWhitespace() ? "?:??" : DurationString;
        }
    }

    [IgnoreDataMember]
    public string? URL { get; private set; }

    [IgnoreDataMember]
    [MemberNotNullWhen(true, nameof(PlaylistVideos))]
    public bool IsPlaylist => PlaylistVideos?.Length > 0;

    [DataMember(Name = "entries")]
    public YoutubeDlData[]? PlaylistVideos { get; set; }

    [DataMember(Name = "title")]
    public string? Title { get; set; }

    [DataMember(Name = "formats")]
    public YoutubeDlSubdata.Format[]? AvailableFormats { get; set; }

    [DataMember(Name = "thumbnail")]
    public string? ThumbnailLink { get; set; }

    [DataMember(Name = "description")]
    public string? Description { get; set; }

    [DataMember(Name = "uploader")]
    public string? Uploader { get; set; }

    [DataMember(Name = "view_count")]
    public long? Views { get; set; }

    [DataMember(Name = "duration_string")]
    public string? DurationString { get; set; }

    [DataMember(Name = "duration")]
    public decimal? DurationTime { get; set; }

    [DataMember(Name = "upload_date")]
    public string? UploadedOn { get; set; }
}

internal sealed class YoutubeDlSubdata {
    /// <summary>
    /// Represents a format of a downloadable media source.
    /// </summary>
    [DataContract(Name = "formats")]
    public sealed class Format {
        /// <summary>
        /// Gets whether this format is a known invalid formats.
        /// </summary>
        [IgnoreDataMember]
        private bool ExtensionValidGeneric =>
            Extension?.ToLowerInvariant() switch {
                "mhtml" or "none" => false,
                _ => true
            };

        /// <summary>
        /// Gets whether this format is a valid video format.
        /// </summary>
        [IgnoreDataMember]
        public bool ValidVideoFormat {
            get {
                if (Extension is null || !ExtensionValidGeneric)
                    return false;

                if (!VideoResolution.IsNullEmptyWhitespace() && VideoResolution.Equals("audio only", StringComparison.InvariantCultureIgnoreCase))
                    return false;

                return
                    !VideoCodec.IsNullEmptyWhitespace() && !VideoCodec.Equals("none", StringComparison.InvariantCultureIgnoreCase)
                    && ((VideoWidth is not null && VideoWidth > 0)
                    || (VideoHeight is not null && VideoHeight > 0)
                    || (VideoFps is not null && VideoFps > 0)
                    || (VideoBitrate is not null && VideoBitrate > 0)

                    // Fixes #176
                    || Identifier?.StartsWith("video-", StringComparison.InvariantCultureIgnoreCase) == true);
            }
        }

        /// <summary>
        /// Gets whether this format is a valid audio format.
        /// </summary>
        [IgnoreDataMember]
        public bool ValidAudioFormat {
            get {
                if (Extension is null || !ExtensionValidGeneric)
                    return false;

                // Fixes soundcloud issues where high-quality WAV files were filed under "Unknown".
                if (Extension is not null) {
                    if (Extension.Equals("wav", StringComparison.InvariantCultureIgnoreCase))
                        return true;
                }

                return
                    (!AudioCodec.IsNullEmptyWhitespace() && !AudioCodec.Equals("none", StringComparison.InvariantCultureIgnoreCase))
                    || (AudioSampleRate is not null && AudioSampleRate > 0)
                    || (AudioBitrate is not null && AudioBitrate > 0)
                    || (AudioChannels is not null && AudioChannels > 0)

                    // Fixes #176
                    || Identifier?.StartsWith("audio-", StringComparison.InvariantCultureIgnoreCase) == true;
            }
        }

        /// <summary>
        /// Gets the size string of this format.
        /// </summary>
        [IgnoreDataMember]
        public string? Size {
            get {
                if (FileSize is not null) {
                    return FileSize.Value.SizeToString();
                }
                if (ApproximateFileSize is not null) {
                    return ApproximateFileSize.Value.SizeToString();
                }
                return null;
            }
        }

        /// <summary>
        /// Gets whether this format can support thumbnail embedding, if it is a video format.
        /// </summary>
        [IgnoreDataMember]
        public bool VideoThumbnailEmbedding => Extension?.ToLowerInvariant() switch {
            "mp4" or "mkv" => true,
            _ => false,
        };

        /// <summary>
        /// Gets whether this format can support thumbnail embedding, if it is an audio format.
        /// </summary>
        [IgnoreDataMember]
        public bool AudioThumbnailEmbedding => Extension?.ToLowerInvariant() switch {
            "mp3" or "m4a" => true,
            _ => false
        };

        [IgnoreDataMember]
        public bool Best { get; set; }

        /// <summary>
        /// Get ListViewItem associated with this format.
        /// </summary>
        [IgnoreDataMember]
        public System.Windows.Forms.ListViewItem? ListViewItem { get; set; }

        /// <summary>
        /// Gets the identifier of this format.
        /// </summary>
        [DataMember(Name = "format_id")]
        public string? Identifier { get; set; }

        /// <summary>
        /// Gets the quality name of this format.
        /// </summary>
        [DataMember(Name = "format_note")]
        public string? QualityName { get; set; }

        /// <summary>
        /// Gets the extension used for this format.
        /// </summary>
        [DataMember(Name = "ext")]
        public string? Extension { get; set; }

        /// <summary>
        /// Gets the audio codec of this format.
        /// </summary>
        [DataMember(Name = "acodec")]
        public string? AudioCodec { get; set; }

        /// <summary>
        /// Gets the video codec of this format.
        /// </summary>
        [DataMember(Name = "vcodec")]
        public string? VideoCodec { get; set; }

        /// <summary>
        /// Gets the video width of this format.
        /// </summary>
        [DataMember(Name = "width")]
        public int? VideoWidth { get; set; }

        /// <summary>
        /// Gets the video height of this format.
        /// </summary>
        [DataMember(Name = "height")]
        public int? VideoHeight { get; set; }

        /// <summary>
        /// Gets the video frames per second (fps) of this format.
        /// </summary>
        [DataMember(Name = "fps")]
        public float? VideoFps { get; set; }

        /// <summary>
        /// Gets the audio sample rate of this format.
        /// </summary>
        [DataMember(Name = "asr")]
        public int? AudioSampleRate { get; set; }

        /// <summary>
        /// Gets the byte-size of this format.
        /// </summary>
        [DataMember(Name = "filesize")]
        public long? FileSize { get; set; }

        /// <summary>
        /// Gets the video bitrate for this format.
        /// </summary>
        [DataMember(Name = "tbr")]
        public decimal? VideoBitrate { get; set; }

        /// <summary>
        /// Gets the audio bitrate for this format.
        /// </summary>
        [DataMember(Name = "abr")]
        public decimal? AudioBitrate { get; set; }

        /// <summary>
        /// Gets the approximate file size which for this format.
        /// </summary>
        [DataMember(Name = "filesize_approx")]
        public long? ApproximateFileSize { get; set; }

        /// <summary>
        /// Gets the video resolution for this format.
        /// </summary>
        [DataMember(Name = "resolution")]
        public string? VideoResolution { get; set; }

        /// <summary>
        /// Gets the amount of audio channels for this format.
        /// </summary>
        [DataMember(Name = "audio_channels")]
        public byte? AudioChannels { get; set; }

        /// <inheritdoc/>
        public override string ToString() {
            StringBuilder ts = new("{ ");
            if (ValidVideoFormat) {
                ts.Append("Video");
            }
            else if (ValidAudioFormat) {
                ts.Append("Audio");
            }
            else {
                ts.Append("Unknown");
            }

            return ts.Append(" -> ").Append(Identifier).Append(" }").ToString();
        }
    }
}