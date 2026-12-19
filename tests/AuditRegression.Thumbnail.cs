using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static object ThumbnailData(Uri uri) {
        object data = New("youtube_dl_gui.YoutubeDlData");
        Set(data.GetType(), data, "ThumbnailLink", uri.AbsoluteUri);
        Set(data.GetType(), data, "ThumbnailFetcher", (Func<Uri, CancellationToken, int, Task<byte[]>>)FetchLoopbackThumbnail);
        return data;
    }
    private static async Task<byte[]> FetchLoopbackThumbnail(Uri uri, CancellationToken token, int max) {
        object http = HttpClient();
        try {
            return await ((Task<byte[]>)Call(http.GetType(), http, "DownloadBytesTaskAsync", uri, token, max)).ConfigureAwait(false);
        }
        finally { ((IDisposable)http).Dispose(); }
    }
    private static MethodInfo CancelableThumbnail() {
        MethodInfo method = T("youtube_dl_gui.YoutubeDlData").GetMethod("GetThumbnail", All, null, new[] { typeof(CancellationToken) }, null);
        Require(method != null, "Thumbnail retrieval has no cancellation boundary");
        return method;
    }
    private static object InvokeThumbnail(MethodInfo method, object data, CancellationToken token) {
        try { return method.Invoke(data, new object[] { token }); }
        catch (TargetInvocationException e) { throw e.InnerException; }
    }
    private sealed class ThumbnailNormalizerScope : IDisposable {
        private readonly object PreviousFfmpeg;
        private readonly string PreviousMode;
        private readonly string PreviousPid;
        private readonly string PreviousInput;
        private readonly string Pid;
        private readonly string InputRecord;

        internal ThumbnailNormalizerScope() {
            PreviousFfmpeg = T("youtube_dl_gui.Verification").GetProperty("FFmpegPath", All).GetValue(null, null);
            PreviousMode = Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE");
            PreviousPid = Environment.GetEnvironmentVariable("YTDL_AUDIT_PID_FILE");
            PreviousInput = Environment.GetEnvironmentVariable("YTDL_AUDIT_THUMB_INPUT");
            Pid = Path.Combine(Environment.CurrentDirectory, "thumbnail-normalize-" + Guid.NewGuid().ToString("N") + ".pid");
            InputRecord = Pid + ".input";

            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "thumbnail-normalize");
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", Pid);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_THUMB_INPUT", InputRecord);
            Set(T("youtube_dl_gui.Verification"), null, "FFmpegPath", Path.Combine(Path.GetDirectoryName(Self), "ThumbnailFixture.exe"));
        }

        public void Dispose() {
            Set(T("youtube_dl_gui.Verification"), null, "FFmpegPath", PreviousFfmpeg);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", PreviousMode);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", PreviousPid);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_THUMB_INPUT", PreviousInput);
            try { File.Delete(Pid); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { File.Delete(InputRecord); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
    private static IDisposable UseThumbnailNormalizer() { return new ThumbnailNormalizerScope(); }

    static partial void RunThumbnailTests() {
        Test("SECURITY.ThumbnailTransportRejectsNonPublicDestinations", () => {
            Type transport = T("murrty.controls.ManagedHttpClient");
            foreach (string address in new[] { "0.0.0.0", "10.1.2.3", "100.64.0.1", "127.0.0.1", "169.254.169.254",
                "172.16.0.1", "192.168.1.1", "192.0.2.1", "198.18.0.1", "224.0.0.1", "::1",
                "::ffff:127.0.0.1", "fc00::1", "fe80::1", "ff02::1", "2001:db8::1", "2002::1" })
                Equal(false, Call(transport, null, "IsPublicThumbnailAddress", IPAddress.Parse(address)));
            Equal(true, Call(transport, null, "IsPublicThumbnailAddress", IPAddress.Parse("1.1.1.1")));
            Equal(true, Call(transport, null, "IsPublicThumbnailAddress", IPAddress.Parse("2606:4700:4700::1111")));
            using (LoopbackResponse server = new LoopbackResponse(200, new byte[] { 1 }, null, false, "/private")) {
                object data = New("youtube_dl_gui.YoutubeDlData");
                Set(data.GetType(), data, "ThumbnailLink", server.Uri.AbsoluteUri);
                Throws<InvalidDataException>(() => Call(data.GetType(), data, "GetThumbnail"));
                Require(!server.Sent.WaitOne(0), "Production thumbnail path contacted loopback.");
            }
            foreach (string url in new[] { "http://127.1/", "http://169.254.169.254/", "http://[::1]/", "http://10.1.2.3/",
                "http://localhost/", "http://a.local/", "http://user:password@example.com/", "file:///C:/Windows/test" }) {
                Throws<InvalidDataException>(() => ((Task<byte[]>)Call(transport, null, "DownloadPublicThumbnailAsync",
                    new Uri(url), CancellationToken.None, 1024)).GetAwaiter().GetResult());
            }
        });
        Test("SECURITY.ThumbnailTransportPinsDnsAndValidatesRedirects", () => {
            Type transport = T("murrty.controls.ManagedHttpClient");
            int resolutions = 0, sends = 0;
            Func<string, CancellationToken, Task<IPAddress[]>> resolver = (host, ct) => {
                Equal("cdn.example.invalid", host);
                resolutions++;
                return Task.FromResult(new[] { IPAddress.Parse("1.1.1.1") });
            };
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sender = (request, ct) => {
                sends++;
                Equal("1.1.1.1", request.RequestUri.Host);
                Equal("cdn.example.invalid", request.Headers.Host);
                Equal(true, request.Headers.ConnectionClose);
                HttpResponseMessage response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new Uri("https://127.0.0.1/private");
                return Task.FromResult(response);
            };
            Uri origin = new Uri("https://cdn.example.invalid/start");
            Throws<InvalidDataException>(() => ((Task<byte[]>)Call(transport, null, "DownloadPublicThumbnailCoreAsync",
                origin, CancellationToken.None, 1024, resolver, sender)).GetAwaiter().GetResult());
            Equal(1, sends);
            Equal(1, resolutions);
            sends = 0; resolutions = 0;
            sender = (request, ct) => {
                sends++;
                Equal("1.1.1.1", request.RequestUri.Host);
                Equal("cdn.example.invalid", request.Headers.Host);
                if (sends == 1) {
                    HttpResponseMessage redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                    redirect.Headers.Location = new Uri("/image", UriKind.Relative);
                    return Task.FromResult(redirect);
                }
                Equal("/image", request.RequestUri.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 7, 8 }) });
            };
            byte[] result = ((Task<byte[]>)Call(transport, null, "DownloadPublicThumbnailCoreAsync",
                origin, CancellationToken.None, 1024, resolver, sender)).GetAwaiter().GetResult();
            Equal(2, sends);
            Equal(2, resolutions);
            Equal(2, result.Length);
            Equal((byte)7, result[0]);
            resolver = (host, ct) => Task.FromResult(new[] { IPAddress.Parse("1.1.1.1"), IPAddress.Loopback });
            sends = 0;
            Throws<InvalidDataException>(() => ((Task<byte[]>)Call(transport, null, "DownloadPublicThumbnailCoreAsync",
                origin, CancellationToken.None, 1024, resolver, sender)).GetAwaiter().GetResult());
            Equal(0, sends);
        });
        Test("N004.ThumbnailDownloadHonorsCancellation", () => {
            MethodInfo method = CancelableThumbnail();
            object http = HttpClient();
            ((IDisposable)http).Dispose();
            using (CancellationTokenSource cancel = new CancellationTokenSource()) {
                LoopbackResponse server = new LoopbackResponse(200, new byte[] { 1 }, null, true, "/preview.jpg");
                Task task = null;
                try {
                    object data = ThumbnailData(server.Uri);
                    task = Task.Run(() => InvokeThumbnail(method, data, cancel.Token));
                    PumpUntil(() => server.Sent.WaitOne(0), 5000, "Thumbnail response did not start");
                    cancel.Cancel();
                    PumpUntil(() => task.IsCompleted, 3000, "Thumbnail cancellation did not finish");
                    Throws<OperationCanceledException>(() => task.GetAwaiter().GetResult());
                }
                finally { server.Dispose(); ObserveHttp(task); }
            }
        });
        Test("N004.ThumbnailCloneSurvivesResponseDisposal", () => {
            byte[] png;
            using (Bitmap bitmap = new Bitmap(2, 3))
            using (MemoryStream memory = new MemoryStream()) {
                bitmap.Save(memory, ImageFormat.Png);
                png = memory.ToArray();
            }
            object http = HttpClient();
            ((IDisposable)http).Dispose();
            using (IDisposable decoder = UseThumbnailNormalizer())
            using (LoopbackResponse server = new LoopbackResponse(200, png, null, false, "/preview.png")) {
                using (Image image = (Image)Call(T("youtube_dl_gui.YoutubeDlData"), ThumbnailData(server.Uri), "GetThumbnail")) {
                    Equal(2, image.Width);
                    Equal(3, image.Height);
                    using (MemoryStream output = new MemoryStream()) image.Save(output, ImageFormat.Png);
                }
            }
        });
        Test("RESOURCE.ThumbnailPngHeaderIsBoundedBeforeGdiAllocation", () => {
            Type data = T("youtube_dl_gui.YoutubeDlData");
            byte[] valid = TinyPng(2, 3);
            Call(data, null, "ValidateNormalizedThumbnail", valid);
            byte[] huge = (byte[])valid.Clone();
            huge[16] = 0; huge[17] = 1; huge[18] = 0; huge[19] = 0;
            Throws<InvalidDataException>(() => Call(data, null, "ValidateNormalizedThumbnail", huge));
            Throws<InvalidDataException>(() => Call(data, null, "ValidateNormalizedThumbnail", new byte[] { 137, 80, 78, 71 }));
            using (IDisposable decoder = UseThumbnailNormalizer())
            using (LoopbackResponse server = new LoopbackResponse(200, valid, null, false, "/preview.png")) {
                Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "thumbnail-oversized-output");
                Throws<InvalidDataException>(() => Call(data, ThumbnailData(server.Uri), "GetThumbnail"));
            }
        });
        Test("N004.ThumbnailConversionCancellationCleansProcessAndFiles", () => {
            MethodInfo method = CancelableThumbnail();
            object http = HttpClient();
            ((IDisposable)http).Dispose();
            string pid = Path.Combine(Environment.CurrentDirectory, "thumbnail-" + Guid.NewGuid().ToString("N") + ".pid");
            string sourceRecord = pid + ".input";
            object previousFfmpeg = T("youtube_dl_gui.Verification").GetProperty("FFmpegPath", All).GetValue(null, null);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "thumbnail-hang");
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", pid);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_THUMB_INPUT", sourceRecord);
            Task task = null;
            using (CancellationTokenSource cancel = new CancellationTokenSource())
            using (LoopbackResponse server = new LoopbackResponse(200, TinyPng(2, 3), null, false, "/preview.WEBP?size=small")) {
                try {
                    Set(T("youtube_dl_gui.Verification"), null, "FFmpegPath", Path.Combine(Path.GetDirectoryName(Self), "ThumbnailFixture.exe"));
                    task = Task.Run(() => InvokeThumbnail(method, ThumbnailData(server.Uri), cancel.Token));
                    PumpUntil(() => File.Exists(pid), 8000, "Thumbnail converter fixture did not start");
                    cancel.Cancel();
                    PumpUntil(() => task.IsCompleted, 8000, "Thumbnail converter did not cancel");
                    Throws<OperationCanceledException>(() => task.GetAwaiter().GetResult());
                    AssertGone(pid);
                    string output = File.ReadAllText(sourceRecord);
                    Require(!File.Exists(output), "Thumbnail output was not removed");
                    Require(!Directory.Exists(Path.GetDirectoryName(output)), "Thumbnail temporary directory was not removed");
                }
                finally {
                    cancel.Cancel();
                    KillFixture(pid);
                    RestoreBeforeReportingCleanupFailure(
                        () => ObserveHttp(task),
                        () => {
                            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", null);
                            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", null);
                            Environment.SetEnvironmentVariable("YTDL_AUDIT_THUMB_INPUT", null);
                            Set(T("youtube_dl_gui.Verification"), null, "FFmpegPath", previousFfmpeg);
                        });
                }
            }
        });
    }
}