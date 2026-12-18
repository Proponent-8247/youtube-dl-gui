using System;
using System.Reflection;
using System.Net;
using System.Net.Http;
using System.IO;
using System.Threading.Tasks;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static void ProviderChecksAndInstallShareOneGate() {
        Type updater = T("youtube_dl_gui.Updater");
        FieldInfo gate = updater.GetField("ProviderOperationRunning", All);
        Require(gate != null && gate.IsStatic, "Provider check/install gate is unavailable");
        int previous = (int)gate.GetValue(null);
        Require(previous == 0, "Another regression left the provider transaction gate occupied");
        try {
            gate.SetValue(null, 1); // Simulates an already-running metadata check or modal update.

            Task<bool> concurrentCheck = (Task<bool>)Call(updater, null,
                "CheckForYoutubeDlUpdate", true);
            Require(concurrentCheck.IsCompleted,
                "Second provider check blocked the UI instead of reporting busy");
            Equal(false, concurrentCheck.GetAwaiter().GetResult());
            Equal(false, Call(updater, null, "UpdateYoutubeDl", false, null));
            Task busy = (Task)Call(updater, null, "RunProviderUpdateAsync", true, false, null, false);
            Require(busy.IsCompleted, "Combined operation did not report busy immediately");
            busy.GetAwaiter().GetResult();
            Equal("Busy", Get(busy, "Result").ToString());
            Equal(1, gate.GetValue(null));
        }
        finally { gate.SetValue(null, previous); }

        ProviderCombinedOperationRejectsChangedSelectionDuringRealLookup();
        ProviderCombinedOperationOwnsRealModalInstall(false);
        ProviderCombinedOperationOwnsRealModalInstall(true);

        // Rejection of unsupported self-update must release the same gate.
        Equal(false, Call(updater, null, "UpdateYoutubeDl", true, null));
        Equal(0, gate.GetValue(null));

        // A provider operation should never mutate shared release metadata while
        // another owns the lease; the real Download/Check entry points were used,
        // not just the gate primitive.
    }

    private static void ProviderCombinedOperationRejectsChangedSelectionDuringRealLookup() {
        Type updater = T("youtube_dl_gui.Updater"), downloads = T("youtube_dl_gui.Downloads"),
            general = T("youtube_dl_gui.General"), program = T("youtube_dl_gui.Program"),
            http = T("murrty.controls.ManagedHttpClient");
        FieldInfo gate = updater.GetField("ProviderOperationRunning", All);
        FieldInfo cacheType = updater.GetField("LatestYoutubeDlType", All);
        object oldType = downloads.GetProperty("YtdlType", All).GetValue(null, null);
        object oldStaticConfig = general.GetProperty("UseStaticYtdl", All).GetValue(null, null);
        object oldRelease = updater.GetProperty("LatestYoutubeDl", All).GetValue(null, null);
        object oldCacheType = cacheType.GetValue(null);
        object oldClient = program.GetProperty("HttpClient", All).GetValue(null, null);
        object oldHttp = http.GetProperty("DownloadClientStatic", All).GetValue(null, null);
        object client = null;
        using (DeferredRelease deferred = new DeferredRelease())
        using (HttpClient transport = new HttpClient(deferred)) {
            try {
                Set(general, null, "UseStaticYtdl", false);
                Set(downloads, null, "YtdlType", 0);
                Set(updater, null, "LatestYoutubeDl", null);
                cacheType.SetValue(null, -1);
                Set(http, null, "DownloadClientStatic", transport);
                client = Activator.CreateInstance(http, true);
                Set(program, null, "HttpClient", client);
                Task operation = (Task)Call(updater, null, "RunProviderUpdateAsync", true, false, null, false);
                Require(deferred.Requested != null && !operation.IsCompleted, "Actual provider release request did not block");
                Require(deferred.Requested.AbsolutePath.Contains("/yt-dlp/yt-dlp/"), "Wrong initial provider release URI");
                Equal(1, gate.GetValue(null));
                Task concurrent = (Task)Call(updater, null, "RunProviderUpdateAsync", true, false, null, false);
                Require(concurrent.IsCompleted, "Second combined operation queued a competing check");
                concurrent.GetAwaiter().GetResult();
                Equal("Busy", Get(concurrent, "Result").ToString());
                Set(downloads, null, "YtdlType", 2);
                string json = "{\"tag_name\":\"2099.01.01\",\"assets\":[{\"name\":\"yt-dlp.exe\",\"browser_download_url\":\"https://audit.invalid/yt-dlp.exe\",\"digest\":\"sha256:" +
                    FileSha256(Self) + "\",\"size\":" + new FileInfo(Self).Length + "}]}";
                deferred.Response.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
                PumpUntil(() => operation.IsCompleted, 5000, "Provider operation did not finish after selection change");
                operation.GetAwaiter().GetResult();
                Equal("SelectionChanged", Get(operation, "Result").ToString());
                Equal(0, gate.GetValue(null));
                Equal(null, updater.GetProperty("LatestYoutubeDl", All).GetValue(null, null));
                Equal(-1, cacheType.GetValue(null));
            }
            finally {
                deferred.Response.TrySetCanceled();
                Set(program, null, "HttpClient", oldClient);
                Set(http, null, "DownloadClientStatic", oldHttp);
                Set(general, null, "UseStaticYtdl", oldStaticConfig);
                Set(downloads, null, "YtdlType", oldType);
                Set(updater, null, "LatestYoutubeDl", oldRelease);
                cacheType.SetValue(null, oldCacheType);
                if (client != null) ((IDisposable)client).Dispose();
            }
        }
    }

    private sealed class DeferredProviderTransaction : HttpMessageHandler {
        internal readonly TaskCompletionSource<HttpResponseMessage> Release = new TaskCompletionSource<HttpResponseMessage>();
        internal readonly TaskCompletionSource<HttpResponseMessage> Asset = new TaskCompletionSource<HttpResponseMessage>();
        internal volatile bool ReleaseRequested;
        internal volatile bool AssetRequested;
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
            Interlocked.Increment(ref Requests);
            if (request.RequestUri.AbsolutePath.Contains("/yt-dlp/yt-dlp/") &&
                request.RequestUri.Host == "api.github.com") {
                ReleaseRequested = true;
                token.Register(() => Release.TrySetCanceled());
                return Release.Task;
            }
            if (request.RequestUri.AbsoluteUri == "https://audit.invalid/yt-dlp.exe") {
                AssetRequested = true;
                token.Register(() => Asset.TrySetCanceled());
                return Asset.Task;
            }
            throw new InvalidOperationException("Unexpected provider transaction HTTP request: " + request.RequestUri);
        }
    }

    private static void ProviderCombinedOperationOwnsRealModalInstall(bool cancelInstall) {
        Type updater = T("youtube_dl_gui.Updater"), downloads = T("youtube_dl_gui.Downloads"),
            general = T("youtube_dl_gui.General"), program = T("youtube_dl_gui.Program"),
            http = T("murrty.controls.ManagedHttpClient"), verification = T("youtube_dl_gui.Verification");
        FieldInfo gate = updater.GetField("ProviderOperationRunning", All);
        FieldInfo cacheType = updater.GetField("LatestYoutubeDlType", All);
        object oldType = downloads.GetProperty("YtdlType", All).GetValue(null, null);
        object oldStaticConfig = general.GetProperty("UseStaticYtdl", All).GetValue(null, null);
        object oldRelease = updater.GetProperty("LatestYoutubeDl", All).GetValue(null, null);
        object oldCacheType = cacheType.GetValue(null);
        object oldClient = program.GetProperty("HttpClient", All).GetValue(null, null);
        object oldHttp = http.GetProperty("DownloadClientStatic", All).GetValue(null, null);
        string fixtureRoot = Path.GetDirectoryName(Self);
        string destination = Path.Combine(fixtureRoot, "yt-dlp.exe");
        string other = Path.Combine(fixtureRoot, "youtube-dl.exe");
        // Program.ProgramPath is the isolated regression harness directory.
        // Refuse to adopt or remove an unexpectedly pre-existing executable.
        Equal(fixtureRoot, program.GetProperty("ProgramPath", All).GetValue(null, null));
        Require(!File.Exists(destination) && !Directory.Exists(destination) && !File.Exists(other) && !Directory.Exists(other),
            "Provider install fixture would touch pre-existing managed files");
        byte[] original = File.ReadAllBytes(Path.Combine(fixtureRoot, "ThumbnailFixture.exe"));
        byte[] payload = File.ReadAllBytes(Self);
        object client = null;
        Task operation = null;
        bool ownedDestination = false, ownedOther = false, acted = false;
        Exception timerFailure = null;
        using (DeferredProviderTransaction deferred = new DeferredProviderTransaction())
        using (HttpClient transport = new HttpClient(deferred))
        using (var timer = new System.Windows.Forms.Timer { Interval = 50 }) {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            try {
                File.WriteAllBytes(destination, original); ownedDestination = true;
                File.WriteAllBytes(other, original); ownedOther = true;
                Set(general, null, "UseStaticYtdl", false);
                Set(downloads, null, "YtdlType", 0);
                Call(verification, null, "RefreshYoutubeDlLocation");
                Set(updater, null, "LatestYoutubeDl", null);
                cacheType.SetValue(null, -1);
                Set(http, null, "DownloadClientStatic", transport);
                client = Activator.CreateInstance(http, true);
                Set(program, null, "HttpClient", client);

                operation = (Task)Call(updater, null, "RunProviderUpdateAsync", true, false, null, false);
                Require(deferred.ReleaseRequested && !operation.IsCompleted, "Release lookup did not actually block");
                Task second = (Task)Call(updater, null, "RunProviderUpdateAsync", true, false, null, false);
                Require(second.IsCompleted, "Concurrent forced check queued instead of reporting busy");
                Equal("Busy", Get(second, "Result").ToString());

                timer.Tick += delegate {
                    try {
                        Form[] dialogs = Application.OpenForms.Cast<Form>()
                            .Where(form => form.GetType().FullName == "youtube_dl_gui.frmGenericDownloadProgress").ToArray();
                        if (deadline.ElapsedMilliseconds > 10000) throw new TimeoutException("Provider modal transaction exceeded fixture deadline");
                        if (acted || !deferred.AssetRequested || dialogs.Length == 0) return;
                        Equal(1, dialogs.Length);
                        Require(dialogs[0].Modal, "Executable update is not using the real modal replacement dialog");
                        Equal(1, gate.GetValue(null));
                        Task overlap = (Task)Call(updater, null, "RunProviderUpdateAsync", true, false, null, false);
                        Require(overlap.IsCompleted, "Concurrent operation entered nested install instead of reporting busy");
                        Equal("Busy", Get(overlap, "Result").ToString());
                        Equal(false, Call(updater, null, "UpdateYoutubeDl", false, null));
                        // Even a provider switch in the nested loop cannot
                        // redirect the destination or replace the verified hash.
                        Set(downloads, null, "YtdlType", 2);
                        acted = true;
                        if (cancelInstall) dialogs[0].Close();
                        else deferred.Asset.TrySetResult(new HttpResponseMessage(HttpStatusCode.OK) {
                            Content = new ByteArrayContent(payload)
                        });
                    }
                    catch (Exception ex) {
                        timerFailure = ex;
                        timer.Stop();
                        deferred.Release.TrySetCanceled();
                        deferred.Asset.TrySetCanceled();
                        foreach (Form form in Application.OpenForms.Cast<Form>().ToArray())
                            if (form.GetType().FullName == "youtube_dl_gui.frmGenericDownloadProgress") form.Close();
                    }
                };
                timer.Start();
                string json = "{\"tag_name\":\"2099.01.01\",\"assets\":[{\"name\":\"yt-dlp.exe\",\"browser_download_url\":\"https://audit.invalid/yt-dlp.exe\",\"digest\":\"sha256:" +
                    FileSha256(Self) + "\",\"size\":" + payload.Length + "}]}";
                deferred.Release.TrySetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
                PumpUntil(() => operation.IsCompleted, 15000, "Combined provider transaction did not finish");
                operation.GetAwaiter().GetResult();
                if (timerFailure != null) throw timerFailure;
                Require(acted, "No competing operation was exercised during modal installation");
                Equal(cancelInstall ? "Refused" : "Installed", Get(operation, "Result").ToString());
                Equal(0, gate.GetValue(null));
                Equal(2, deferred.Requests);
                Require(File.ReadAllBytes(destination).SequenceEqual(cancelInstall ? original : payload),
                    "The selected destination did not preserve the expected verified transaction outcome");
                Require(File.ReadAllBytes(other).SequenceEqual(original), "Provider switch overwrote the other executable");
                Equal(0, Directory.GetFiles(fixtureRoot, "yt-dlp.exe.ytdlgui.*").Length);
                Equal(0, Directory.GetFiles(fixtureRoot, "youtube-dl.exe.ytdlgui.*").Length);
            }
            finally {
                timer.Stop();
                deferred.Release.TrySetCanceled();
                deferred.Asset.TrySetCanceled();
                if (operation != null && !operation.IsCompleted) {
                    foreach (Form form in Application.OpenForms.Cast<Form>().ToArray())
                        if (form.GetType().FullName == "youtube_dl_gui.frmGenericDownloadProgress") form.Close();
                    PumpUntil(() => operation.IsCompleted, 5000, "Provider fixture could not drain cancelled transaction");
                }
                Set(program, null, "HttpClient", oldClient);
                Set(http, null, "DownloadClientStatic", oldHttp);
                Set(general, null, "UseStaticYtdl", oldStaticConfig);
                if (ownedDestination) File.Delete(destination);
                if (ownedOther) File.Delete(other);
                Set(downloads, null, "YtdlType", oldType);
                Call(verification, null, "RefreshYoutubeDlLocation");
                Set(updater, null, "LatestYoutubeDl", oldRelease);
                cacheType.SetValue(null, oldCacheType);
                if (client != null) ((IDisposable)client).Dispose();
            }
        }
    }
}
