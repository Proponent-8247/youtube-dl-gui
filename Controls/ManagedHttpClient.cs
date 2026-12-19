#nullable enable
namespace murrty.controls;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
internal sealed class ManagedHttpClient : IDisposable {
    internal const long DefaultBuffer = 2048L; //81920L;
    internal const int ProgressReportTime = 25;
    internal const int EstimateReportTime = 1000 / ProgressReportTime;
    private static readonly TimeSpan ProgressThrottle = TimeSpan.FromMilliseconds(ProgressReportTime);
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultFileDuration = TimeSpan.FromHours(2);
    private const long DefaultFileMaximumBytes = 2L * 1024 * 1024 * 1024;

    private delegate void ProgressFinishedCallback();

    private readonly Timer ProgressReportTimer;
    private readonly ProgressFinishedCallback FinishedCallback;
    private readonly object ProgressSync = new();
    private static SynchronizationContext SyncThread;

    public event EventHandler<DownloadProgressChangedEventArgs>? ProgressChanged;
    public event EventHandler<DownloadFinishedEventArgs>? DownloadComplete;

    private long CurrentProgress;
    private long CurrentTotalSize;
    private long ByteEstimate;
    private long ByteEstimateBuffer;
    private int EstimateTime;

    public bool Disposed { get; private set; }
    public static HttpClient DownloadClientStatic { get; private set; }
    public static bool UseProxy { get; private set; }
    public HttpClient DownloadClient { get; private set; }

    static ManagedHttpClient() {
        SyncThread = SynchronizationContext.Current;
    }
    public ManagedHttpClient() {
        this.ProgressReportTimer = new(
            SyncThread is null ? OnProgressThrottleTicked_NoSyncContext : OnProgressThrottleTicked,
            null, Timeout.Infinite, Timeout.Infinite);

        FinishedCallback = SyncThread is null ? OnProgressFinished_NoSyncContext : OnProgressFinished;
        DownloadClient = DownloadClientStatic;
    }

    public void UpdateInstancedDownloadClient() {
        DownloadClient = DownloadClientStatic;
    }

    public static bool UpdateDownloadClient(string UserAgent) {
        HttpClientHandler handler = new() {
            UseCookies = true,
        };
        DownloadClientStatic = new(handler) {
            Timeout = DefaultTimeout,
        };

        DownloadClientStatic.DefaultRequestHeaders.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        DownloadClientStatic.DefaultRequestHeaders.AcceptEncoding.Add(new StringWithQualityHeaderValue("deflate"));
        //DownloadClientStatic.DefaultRequestHeaders.AcceptEncoding.Add(new StringWithQualityHeaderValue("br"));

        DownloadClientStatic.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue("*"));
        DownloadClientStatic.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        DownloadClientStatic.DefaultRequestHeaders.ConnectionClose = false;
        DownloadClientStatic.DefaultRequestHeaders.Add("Keep-Alive", "600");

        DownloadClientStatic.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return true;
    }
    public static bool UpdateSyncContext(SynchronizationContext Context) {
        if (SyncThread is null || SyncThread != Context) {
            SyncThread = Context;
            return true;
        }
        return false;
    }
    private static async Task<HttpException> GetException(HttpResponseMessage Response, Uri uri, CancellationToken Token) {
        byte[] Content = await ReadResponseBytes(Response, Token, 64 * 1024, Truncate: true).ConfigureAwait(false);
        return new HttpException(Response.StatusCode, Content, uri);
    }

    // Metadata and diagnostics are bounded after decompression. Disposing the response
    // on cancellation also interrupts Framework streams that ignore ReadAsync's token.
    private static async Task<byte[]> ReadResponseBytes(HttpResponseMessage Response, CancellationToken Token,
        int MaximumBytes, bool Truncate = false, Action<int>? ReportProgress = null) {
        if (MaximumBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaximumBytes));
        Token.ThrowIfCancellationRequested();
        using CancellationTokenSource Deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Deadline.CancelAfter(DefaultTimeout);
        using CancellationTokenRegistration Registration = Deadline.Token.Register(() => Response.Dispose());
        try {
            using Stream Content = await Response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using Stream Decoded = Response.Content.Headers.ContentEncoding.FirstOrDefault()?.ToLowerInvariant() switch {
                "gzip" => new GZipStream(Content, CompressionMode.Decompress),
                "deflate" => new DeflateStream(Content, CompressionMode.Decompress),
                _ => Content,
            };
            using MemoryStream Bytes = new();
            byte[] Buffer = new byte[8192];
            while (true) {
                Deadline.Token.ThrowIfCancellationRequested();
                int Count = await Decoded.ReadAsync(Buffer, 0, Buffer.Length, Deadline.Token).ConfigureAwait(false);
                if (Count == 0) break;
                if (Count > MaximumBytes - Bytes.Length) {
                    if (!Truncate) throw new InvalidDataException("The HTTP response exceeded the permitted decompressed size.");
                    byte[] Notice = Encoding.UTF8.GetBytes("\n[response truncated]");
                    int Limit = Math.Max(0, MaximumBytes - Notice.Length);
                    if (Bytes.Length > Limit) Bytes.SetLength(Limit);
                    else Bytes.Write(Buffer, 0, Math.Min(Count, Limit - (int)Bytes.Length));
                    Bytes.Position = Bytes.Length;
                    Bytes.Write(Notice, 0, Math.Min(Notice.Length, MaximumBytes - (int)Bytes.Length));
                    return Bytes.ToArray();
                }
                Bytes.Write(Buffer, 0, Count);
                ReportProgress?.Invoke(Count);
            }
            Deadline.Token.ThrowIfCancellationRequested();
            return Bytes.ToArray();
        }
        catch (Exception ex) when (Deadline.IsCancellationRequested) {
            Token.ThrowIfCancellationRequested();
            throw new TimeoutException("The HTTP response body did not complete within the permitted time.", ex);
        }
    }

    internal async Task<byte[]> DownloadBytesTaskAsync(Uri uri, CancellationToken Token, int MaximumBytes) {
        using HttpResponseMessage Response = await DownloadClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, Token).ConfigureAwait(false);
        if (!Response.IsSuccessStatusCode) throw await GetException(Response, uri, Token).ConfigureAwait(false);
        return await ReadResponseBytes(Response, Token, MaximumBytes).ConfigureAwait(false);
    }

    // Thumbnail URLs come from untrusted provider metadata. Use a separate,
    // credential-free transport; never give DNS another chance to change the
    // address between validation and connecting.
    internal static async Task<byte[]> DownloadPublicThumbnailAsync(Uri uri, CancellationToken token, int maximumBytes) {
        using HttpClientHandler handler = new() {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            UseDefaultCredentials = false,
            AutomaticDecompression = DecompressionMethods.None,
        };
        using HttpClient client = new(handler) { Timeout = DefaultTimeout };
        return await DownloadPublicThumbnailCoreAsync(uri, token, maximumBytes, ResolveThumbnailAddressesAsync,
            (request, cancellation) => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)).ConfigureAwait(false);
    }

    private static async Task<IPAddress[]> ResolveThumbnailAddressesAsync(string host, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        Task<IPAddress[]> resolution = Dns.GetHostAddressesAsync(host + ".");
        TaskCompletionSource<bool> cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = token.Register(() => cancelled.TrySetResult(true));
        if (await Task.WhenAny(resolution, cancelled.Task).ConfigureAwait(false) != resolution) {
            // The Framework resolver has no cancellation API. Observe late failures.
            _ = resolution.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            token.ThrowIfCancellationRequested();
        }
        return await resolution.ConfigureAwait(false);
    }

    internal static bool IsPublicThumbnailAddress(IPAddress address) {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        byte[] b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork) {
            return b[0] != 0 && b[0] != 10 && b[0] != 127 && b[0] < 224
                && !(b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                && !(b[0] == 169 && b[1] == 254)
                && !(b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                && !(b[0] == 192 && (b[1] == 168
                    || (b[1] == 0 && (b[2] == 0 || b[2] == 2))
                    || (b[1] == 88 && b[2] == 99)))
                && !(b[0] == 198 && (b[1] == 18 || b[1] == 19 || (b[1] == 51 && b[2] == 100)))
                && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
        // Global unicast only. Exclude transition, special-purpose and documentation ranges.
        return address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0
            && (b[0] & 0xe0) == 0x20
            && !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || (b[2] == 0x0d && b[3] == 0xb8)))
            && !(b[0] == 0x20 && b[1] == 0x02)
            && !(b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0);
    }

    internal static async Task<byte[]> DownloadPublicThumbnailCoreAsync(Uri uri, CancellationToken token, int maximumBytes,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) {
        if (maximumBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(DefaultTimeout);
        try {
            for (int hop = 0; hop <= 5; hop++) {
                deadline.Token.ThrowIfCancellationRequested();
                if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                    || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
                    throw new InvalidDataException("Thumbnail URLs must use HTTP(S) on its standard port without credentials.");

                string host = uri.IdnHost.TrimEnd('.');
                IPAddress[] addresses;
                if (IPAddress.TryParse(uri.DnsSafeHost.Trim('[', ']'), out IPAddress literal)) {
                    addresses = new[] { literal };
                }
                else {
                    if (uri.HostNameType != UriHostNameType.Dns || !host.Contains(".")
                        || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
                        || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
                        || host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Thumbnail hostname is not public.");
                    addresses = await resolve(host, deadline.Token).ConfigureAwait(false);
                }
                if (addresses.Length == 0 || addresses.Any(a => !IsPublicThumbnailAddress(a)))
                    throw new InvalidDataException("Thumbnail destination resolves to a non-public address.");

                // Prefer IPv4 when available, otherwise allow a validated global IPv6 address.
                IPAddress address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
                if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
                Uri pinned = new UriBuilder(uri) { Host = address.ToString(), Fragment = "" }.Uri;
                using HttpRequestMessage request = new(HttpMethod.Get, pinned);
                // Framework HttpWebRequest uses the custom Host for TLS SNI and
                // certificate hostname checking; keep standard TLS validation intact.
                request.Headers.Host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : host;
                request.Headers.ConnectionClose = true;
                request.Headers.Accept.ParseAdd("image/*");
                request.Headers.AcceptEncoding.ParseAdd("gzip");
                request.Headers.AcceptEncoding.ParseAdd("deflate");
                request.Headers.UserAgent.ParseAdd("youtube-dl-gui");
                using HttpResponseMessage response = await send(request, deadline.Token).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308) {
                    if (hop == 5 || response.Headers.Location is null)
                        throw new InvalidDataException("Thumbnail redirect limit exceeded or redirect has no destination.");
                    Uri next = new(uri, response.Headers.Location);
                    if (uri.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                        throw new InvalidDataException("Thumbnail HTTPS downgrade refused.");
                    uri = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException("Thumbnail server returned HTTP " + status + ".");
                return await ReadResponseBytes(response, deadline.Token, maximumBytes).ConfigureAwait(false);
            }
            throw new InvalidDataException("Thumbnail redirect limit exceeded.");
        }
        catch (Exception ex) when (deadline.IsCancellationRequested) {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("Thumbnail request did not complete within the permitted time.", ex);
        }
    }

    private DownloadProgressChangedEventArgs GetProgressEventArgs() {
        lock (ProgressSync) {
            if (EstimateTime == EstimateReportTime) {
                EstimateTime = 0;
                ByteEstimate = ByteEstimateBuffer;
                ByteEstimateBuffer = 0;
            }
            else {
                EstimateTime++;
            }

            return new(CurrentProgress, CurrentTotalSize, ByteEstimate);
        }
    }
    private DownloadFinishedEventArgs GetFinishedEventArgs() {
        lock (ProgressSync) {
            return new(CurrentProgress);
        }
    }
    private void ResetProgress() {
        lock (ProgressSync) {
            CurrentProgress = 0L;
            CurrentTotalSize = 0L;
            EstimateTime = 0;
            ByteEstimate = 0;
            ByteEstimateBuffer = 0;
        }
    }
    private void OnProgressThrottleTicked(object state) {
        EventHandler<DownloadProgressChangedEventArgs>? Handler = ProgressChanged;
        if (Handler is null) {
            return;
        }

        DownloadProgressChangedEventArgs EventArgs = GetProgressEventArgs();
        SyncThread.Post(_ => Handler.Invoke(this, EventArgs), null);
    }
    private void OnProgressThrottleTicked_NoSyncContext(object state) {
        EventHandler<DownloadProgressChangedEventArgs>? Handler = ProgressChanged;
        if (Handler is null) {
            return;
        }

        DownloadProgressChangedEventArgs EventArgs = GetProgressEventArgs();
        Handler.Invoke(this, EventArgs);
    }

    private void OnProgressFinished() {
        EventHandler<DownloadFinishedEventArgs>? Handler = DownloadComplete;
        if (Handler is null) {
            return;
        }

        DownloadFinishedEventArgs EventArgs = GetFinishedEventArgs();
        SyncThread.Post(_ => Handler.Invoke(this, EventArgs), null);
    }
    private void OnProgressFinished_NoSyncContext() {
        EventHandler<DownloadFinishedEventArgs>? Handler = DownloadComplete;
        if (Handler is null) {
            return;
        }

        DownloadFinishedEventArgs EventArgs = GetFinishedEventArgs();
        Handler.Invoke(this, EventArgs);
    }

    public Task DownloadFileTaskAsync(Uri uri, string destination, CancellationToken Token) =>
        DownloadFileTaskAsync(uri, destination, DefaultFileMaximumBytes, DefaultFileDuration, Token);

    public async Task DownloadFileTaskAsync(Uri uri, string destination, long MaximumBytes, TimeSpan MaximumDuration, CancellationToken Token) {
        if (MaximumBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaximumBytes));
        if (MaximumDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(MaximumDuration));

        using CancellationTokenSource Deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Deadline.CancelAfter(MaximumDuration);
        try {
            using HttpResponseMessage Response = await DownloadClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, Deadline.Token).ConfigureAwait(false);

            if (!Response.IsSuccessStatusCode)
                throw await GetException(Response, uri, Deadline.Token).ConfigureAwait(false);

            string? ContentEncoding = Response.Content.Headers.ContentEncoding.FirstOrDefault()?.ToLowerInvariant();
            long ContentLength = Response.Content.Headers.ContentLength ?? 0;
            if (ContentEncoding is not ("gzip" or "deflate") && ContentLength > MaximumBytes) {
                throw new InvalidDataException("The download exceeds the permitted file size.");
            }
            lock (ProgressSync) {
                CurrentTotalSize = ContentEncoding is "gzip" or "deflate" ? 0 : ContentLength;
            }

            using FileStream Destination = new(
                path: destination,
                mode: FileMode.Create,
                access: FileAccess.ReadWrite,
                share: FileShare.Read);
            using Stream ContentStream = await Response.Content.ReadAsStreamAsync().ConfigureAwait(false);

            switch (ContentEncoding) {
                case "gzip": {
                    using GZipStream DecompressedStream = new(ContentStream, CompressionMode.Decompress);
                    await WriteStream(DecompressedStream, Destination, Deadline.Token, MaximumBytes).ConfigureAwait(false);
                } break;
                case "deflate": {
                    using DeflateStream DecompressedStream = new(ContentStream, CompressionMode.Decompress);
                    await WriteStream(DecompressedStream, Destination, Deadline.Token, MaximumBytes).ConfigureAwait(false);
                } break;
                default:
                    await WriteStream(ContentStream, Destination, Deadline.Token, MaximumBytes).ConfigureAwait(false);
                    break;
            }
            await Destination.FlushAsync(Deadline.Token).ConfigureAwait(false);
            FinishedCallback();
        }
        catch (Exception ex) when (Deadline.IsCancellationRequested) {
            TryDeletePartialDownload(destination);
            Token.ThrowIfCancellationRequested();
            throw new TimeoutException("The file download did not complete within the permitted time.", ex);
        }
        catch {
            TryDeletePartialDownload(destination);
            throw;
        }
        finally {
            ProgressReportTimer.Change(Timeout.Infinite, Timeout.Infinite);
            ResetProgress();
        }
    }

    private static void TryDeletePartialDownload(string destination) {
        try {
            if (File.Exists(destination)) File.Delete(destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    public async Task<string> DownloadStringTaskAsync(Uri uri, CancellationToken Token) {
        try {
            using HttpResponseMessage Response = await DownloadClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, Token);

            if (!Response.IsSuccessStatusCode)
                throw await GetException(Response, uri, Token);

            lock (ProgressSync) {
                CurrentTotalSize = Response.Content.Headers.ContentEncoding.Any() ? 0 : Response.Content.Headers.ContentLength ?? 0;
            }

            ProgressReportTimer.Change(ProgressThrottle, ProgressThrottle);
            byte[] Bytes = await ReadResponseBytes(Response, Token, 32 * 1024 * 1024, ReportProgress: Count => {
                lock (ProgressSync) {
                    CurrentProgress += Count;
                    ByteEstimateBuffer += Count;
                }
            });
            FinishedCallback();

            return (Response.Content.Headers.ContentType?.CharSet ?? "utf-8").ToLowerInvariant() switch {
                "ascii" => Encoding.ASCII.GetString(Bytes),
                "utf-7" => Encoding.UTF7.GetString(Bytes),
                "utf-32" => Encoding.UTF32.GetString(Bytes),
                "utf-16" or "unicode" => Encoding.Unicode.GetString(Bytes),
                "utf-16-be" or "utf-16be" or "unicode-be" or "unicodebe" => Encoding.BigEndianUnicode.GetString(Bytes),
                _ => Encoding.UTF8.GetString(Bytes),
            };
        }
        finally {
            ProgressReportTimer.Change(Timeout.Infinite, Timeout.Infinite);
            ResetProgress();
        }
    }

    private async Task WriteStream(Stream Source, Stream Writer, CancellationToken Token, long MaximumBytes) {
        byte[] buffer = new byte[DefaultBuffer];
        int bytesRead;
        long Written = 0;
        lock (ProgressSync) {
            EstimateTime = 35;
        }

        using CancellationTokenSource ReadTimeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using CancellationTokenRegistration ReadCancellation = ReadTimeout.Token.Register(() => Source.Dispose());
        ProgressReportTimer.Change(ProgressThrottle, ProgressThrottle);
        while (true) {
            ReadTimeout.CancelAfter(DefaultTimeout);
            try {
                bytesRead = await Source.ReadAsync(buffer, 0, buffer.Length, ReadTimeout.Token).ConfigureAwait(false);
                ReadTimeout.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (ReadTimeout.IsCancellationRequested) {
                Token.ThrowIfCancellationRequested();
                throw new TimeoutException("The download response stopped providing data.", ex);
            }
            ReadTimeout.CancelAfter(Timeout.Infinite);
            if (bytesRead <= 0) {
                break;
            }
            if (bytesRead > MaximumBytes - Written) {
                throw new InvalidDataException("The download exceeded the permitted file size.");
            }

            await Writer.WriteAsync(buffer, 0, bytesRead, Token).ConfigureAwait(false);
            Written += bytesRead;
            lock (ProgressSync) {
                CurrentProgress += bytesRead;
                ByteEstimateBuffer += bytesRead;
            }
        }
        ProgressReportTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    public void Dispose() {
        Dispose(true);
    }
    private void Dispose(bool disposing) {
        if (disposing && !Disposed) {
            ProgressReportTimer.Change(Timeout.Infinite, Timeout.Infinite);
            ProgressReportTimer.Dispose();
            Disposed = true;
        }
    }
}