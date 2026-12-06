using System;
using System.Reflection;
using System.Net;
using System.Net.Http;
using System.IO;
using System.Threading.Tasks;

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
}
