using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private sealed class DeferredRelease : HttpMessageHandler {
        internal readonly TaskCompletionSource<HttpResponseMessage> Response = new TaskCompletionSource<HttpResponseMessage>();
        internal Uri Requested;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
            Requested = request.RequestUri;
            token.Register(() => Response.TrySetCanceled());
            return Response.Task;
        }
    }
    private static string ApplicationReleaseJson(string tag, bool prerelease) {
        return "{\"name\":\"audit\",\"tag_name\":\"" + tag + "\",\"body\":\"exe sha256: " + new string('a', 64) +
            "\",\"prerelease\":" + (prerelease ? "true" : "false") + ",\"assets\":[]}";
    }
    private static void UpdateChannelSnapshot(bool beta) {
        Type updater = T("youtube_dl_gui.Updater"), general = T("youtube_dl_gui.General"), program = T("youtube_dl_gui.Program"), http = T("murrty.controls.ManagedHttpClient");
        object oldBeta = general.GetProperty("DownloadBetaVersions", All).GetValue(null, null);
        object oldHttp = program.GetProperty("HttpClient", All).GetValue(null, null);
        object oldStatic = http.GetProperty("DownloadClientStatic", All).GetValue(null, null);
        string[] caches = { "LastChecked", "LastCheckedLatestRelease", "LastCheckedAllRelease" };
        object[] saved = caches.Select(name => updater.GetProperty(name, All).GetValue(null, null)).ToArray();
        object client = null;
        using (DeferredRelease deferred = new DeferredRelease())
        using (HttpClient transport = new HttpClient(deferred)) {
            try {
                Set(http, null, "DownloadClientStatic", transport);
                client = Activator.CreateInstance(T("murrty.controls.ManagedHttpClient"), true);
                Set(program, null, "HttpClient", client);
                Set(general, null, "DownloadBetaVersions", beta);
                foreach (string name in caches) Set(updater, null, name, null);
                Task task = (Task)Call(updater, null, "CheckForUpdate", true);
                Require(deferred.Requested != null, "The release request did not start");
                Require(deferred.Requested.AbsolutePath.EndsWith("/releases", StringComparison.Ordinal), "Application updates did not enumerate the fork release feed");
                Set(general, null, "DownloadBetaVersions", !beta);
                string stable = ApplicationReleaseJson("98.0.0", false);
                string prerelease = ApplicationReleaseJson("99.0.0", true);
                deferred.Response.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[" + prerelease + "," + stable + "]") });
                PumpUntil(() => task.IsCompleted, 5000, "Release check did not complete after channel change");
                task.GetAwaiter().GetResult();
                object selected = updater.GetProperty("LastChecked", All).GetValue(null, null);
                object cached = updater.GetProperty(beta ? "LastCheckedAllRelease" : "LastCheckedLatestRelease", All).GetValue(null, null);
                Require(selected != null && ReferenceEquals(selected, cached), "The release response was assigned to the wrong channel");
                Equal(beta ? "99.0.0" : "98.0.0", Get(selected, "VersionTag"));
                Equal(null, updater.GetProperty(beta ? "LastCheckedLatestRelease" : "LastCheckedAllRelease", All).GetValue(null, null));
            }
            finally {
                Set(general, null, "DownloadBetaVersions", oldBeta);
                Set(program, null, "HttpClient", oldHttp);
                Set(http, null, "DownloadClientStatic", oldStatic);
                for (int i = 0; i < caches.Length; i++) Set(updater, null, caches[i], saved[i]);
                if (client != null) ((IDisposable)client).Dispose();
            }
        }
    }
    private static void EmptyApplicationReleaseFeedIsNoUpdate(bool beta, string responseJson) {
        Type updater = T("youtube_dl_gui.Updater"), general = T("youtube_dl_gui.General"), program = T("youtube_dl_gui.Program"), http = T("murrty.controls.ManagedHttpClient");
        object oldBeta = general.GetProperty("DownloadBetaVersions", All).GetValue(null, null);
        object oldHttp = program.GetProperty("HttpClient", All).GetValue(null, null);
        object oldStatic = http.GetProperty("DownloadClientStatic", All).GetValue(null, null);
        string[] caches = { "LastChecked", "LastCheckedLatestRelease", "LastCheckedAllRelease" };
        object[] saved = caches.Select(name => updater.GetProperty(name, All).GetValue(null, null)).ToArray();
        object client = null;
        using (DeferredRelease deferred = new DeferredRelease())
        using (HttpClient transport = new HttpClient(deferred)) {
            try {
                Set(http, null, "DownloadClientStatic", transport);
                client = Activator.CreateInstance(T("murrty.controls.ManagedHttpClient"), true);
                Set(program, null, "HttpClient", client);
                Set(general, null, "DownloadBetaVersions", beta);
                foreach (string name in caches) Set(updater, null, name, null);
                Task<bool?> task = (Task<bool?>)Call(updater, null, "CheckForUpdate", true);
                Require(deferred.Requested != null && deferred.Requested.AbsolutePath.EndsWith("/releases", StringComparison.Ordinal),
                    "Empty-feed update check did not use the fork release collection");
                deferred.Response.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(responseJson) });
                PumpUntil(() => task.IsCompleted, 5000, "Empty release feed check did not complete");
                Equal(false, task.GetAwaiter().GetResult());
                Equal(null, updater.GetProperty("LastChecked", All).GetValue(null, null));
                Equal(null, updater.GetProperty(beta ? "LastCheckedAllRelease" : "LastCheckedLatestRelease", All).GetValue(null, null));
            }
            finally {
                Set(general, null, "DownloadBetaVersions", oldBeta);
                Set(program, null, "HttpClient", oldHttp);
                Set(http, null, "DownloadClientStatic", oldStatic);
                for (int i = 0; i < caches.Length; i++) Set(updater, null, caches[i], saved[i]);
                if (client != null) ((IDisposable)client).Dispose();
            }
        }
    }
    private static void ForkProjectIdentityIsConsistent() {
        Type links = T("youtube_dl_gui.GithubLinks");
        Type program = T("youtube_dl_gui.Program");
        const string fork = "https://github.com/Proponent-8247/youtube-dl-gui";
        Equal(fork, links.GetField("ApplicationRepositoryUrl", All).GetRawConstantValue());
        Equal(fork + "/releases", links.GetField("ApplicationReleasesUrl", All).GetRawConstantValue());
        Equal(fork + "/issues", links.GetField("ApplicationIssuesUrl", All).GetRawConstantValue());
        Equal("https://api.github.com/repos/Proponent-8247/youtube-dl-gui/contents/Languages", links.GetField("ApplicationLanguagesApiUrl", All).GetRawConstantValue());
        Equal("https://api.github.com/repos/Proponent-8247/youtube-dl-gui/releases", Call(links, null, "GetApplicationReleaseMetadataUrl", false));
        Equal("https://api.github.com/repos/Proponent-8247/youtube-dl-gui/releases", Call(links, null, "GetApplicationReleaseMetadataUrl", true));
        Equal(fork, Call(program, null, "NormalizeApplicationProjectUrl", "https://github.com/murrty/youtube-dl-gui"));
        Equal(fork + "/issues", Call(program, null, "NormalizeApplicationProjectUrl", "https://github.com/murrty/youtube-dl-gui/issues"));
        Equal("https://example.invalid/help", Call(program, null, "NormalizeApplicationProjectUrl", "https://example.invalid/help"));
    }
    private static void StaleProviderMetadataIsRejected() {
        Type updater = T("youtube_dl_gui.Updater"), downloads = T("youtube_dl_gui.Downloads"), http = T("murrty.controls.ManagedHttpClient");
        object oldType = downloads.GetProperty("YtdlType", All).GetValue(null, null);
        object oldRelease = updater.GetProperty("LatestYoutubeDl", All).GetValue(null, null);
        object oldCacheType = updater.GetField("LatestYoutubeDlType", All).GetValue(null);
        object oldHttp = http.GetProperty("DownloadClientStatic", All).GetValue(null, null);
        using (DeferredRelease deferred = new DeferredRelease())
        using (HttpClient transport = new HttpClient(deferred))
        using (System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 50 }) {
            int dialogs = 0;
            timer.Tick += (sender, args) => {
                foreach (Form form in Application.OpenForms.Cast<Form>().ToArray()) {
                    if (form.GetType().FullName != "youtube_dl_gui.frmGenericDownloadProgress") continue;
                    dialogs++;
                    form.Close();
                }
            };
            try {
                object release = New("murrty.updater.GithubData");
                Set(release.GetType(), release, "VersionTag", "99.0.0");
                Set(release.GetType(), release, "IsNewerVersion", true);
                Set(updater, null, "LatestYoutubeDl", release);
                updater.GetField("LatestYoutubeDlType", All).SetValue(null, 0);
                Set(downloads, null, "YtdlType", 1);
                Set(http, null, "DownloadClientStatic", transport);
                timer.Start();
                Equal(false, Call(updater, null, "UpdateYoutubeDl", false, null));
                Require(dialogs == 0 && deferred.Requested == null, "Metadata for another provider started an update download");
            }
            finally {
                timer.Stop();
                Set(downloads, null, "YtdlType", oldType);
                Set(updater, null, "LatestYoutubeDl", oldRelease);
                updater.GetField("LatestYoutubeDlType", All).SetValue(null, oldCacheType);
                Set(http, null, "DownloadClientStatic", oldHttp);
            }
        }
    }
    private static void ProcessingFormDisposal() {
        Type program = T("youtube_dl_gui.Program");
        object oldHandler = program.GetProperty("QueueHandler", All).GetValue(null, null);
        IList running = (IList)program.GetProperty("RunningActions", All).GetValue(null, null);
        using (Form handler = (Form)New("youtube_dl_gui.MessageHandler"))
        using (Form form = (Form)New("youtube_dl_gui.LocalizedProcessingForm")) {
            Set(program, null, "QueueHandler", handler);
            try {
                form.Show();
                PumpUntil(() => running.Contains(form), 2000, "Shown processing form was not registered");
                form.Dispose();
                Require(!running.Contains(form), "Disposed processing form is still registered as active work");
            }
            finally {
                // Clean the pre-fix failure without concealing it from the assertion.
                Call(program, null, "RemoveProcessingForm", form);
                Set(program, null, "QueueHandler", oldHandler);
            }
        }
    }
    private static void InitialNoAudioBinding(bool authenticate) {
        object auth = authenticate ? Activator.CreateInstance(T("youtube_dl_gui.AuthenticationDetails"), true) : null;
        object kind = Enum.Parse(T("youtube_dl_gui.ArgumentType"), authenticate ? "DownloadAuthenticateVideoNoSound" : "DownloadVideoNoSound");
        using (Form form = (Form)New("youtube_dl_gui.frmExtendedDownloader", "https://example.invalid/fixture", "", false, auth, kind)) {
            object media = Get(form, "MediaDetails");
            Set(media.GetType(), media, "InfoRetrieved", true);
            Set(media.GetType(), media, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
            Set(media.GetType(), media, "VideoDownloadAudio", false);
            Require(((CheckBox)Field(form, "chkVideoDownloadAudio")).Checked, "Fixture must start with the conflicting designer default");
            Call(form.GetType(), form, "SelectedMediaChanged", media);
            Equal(false, Get(media, "VideoDownloadAudio"));
            Equal(false, ((CheckBox)Field(form, "chkVideoDownloadAudio")).Checked);
            Call(form.GetType(), form, "SaveMediaOptions");
            Equal(false, Get(media, "VideoDownloadAudio"));
            Require(ReferenceEquals(auth, Get(media, "Authentication")), "Binding replaced authentication");
        }
    }
    private static void QueueResolverPreservesDownload() {
        string pid = Path.Combine(Environment.CurrentDirectory, "resolver-" + Guid.NewGuid().ToString("N") + ".pid");
        Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "complete");
        Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", pid);
        try {
            LiveExtendedWorker(form => {
                IntPtr handle = form.Handle;
                object worker = Get(form, "ProcessingThread");
                Set(form.GetType(), form, "Status", DownloadState("MergingFiles"));
                Call(form.GetType(), form, "QueueNewItem", "https://example.invalid/queued", false, false, false, null);
                PumpUntil(() => !(bool)Field(form, "QueueResolverRunning"), 10000, "Metadata resolver did not finish");
                Thread resolver = (Thread)Get(form, "QueueResolverThread");
                PumpUntil(() => resolver == null || !resolver.IsAlive, 5000, "Resolver thread did not exit");
                Require(ReferenceEquals(worker, Get(form, "ProcessingThread")), "Queue resolution replaced active transfer ownership");
                Equal(DownloadState("MergingFiles"), Get(form, "Status"));
                Require(((Thread)worker).IsAlive, "Fixture download worker was terminated");
            });
        }
        finally {
            KillFixture(pid);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", null);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", null);
        }
    }
    private delegate bool EnumAuditWindow(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EnumAuditWindow callback, IntPtr data);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int capacity);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr hwnd, int id);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern IntPtr SendAuditButton(IntPtr hwnd, uint message, IntPtr wp, IntPtr lp);
    private static void ChecksumRetryReleasesFile() {
        string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
        Assembly assembly = Assembly.LoadFrom(Path.Combine(root, "youtube-dl-gui-updater", "bin", "Release", "youtube-dl-gui-updater.exe"));
        Type program = assembly.GetType("youtube_dl_gui_updater.Program", true), http = assembly.GetType("murrty.controls.ManagedHttpClient", true);
        Call(assembly.GetType("youtube_dl_gui_updater.Language", true), null, "LoadInternalEnglish");
        Call(http, null, "UpdateDownloadClient", "audit-regression/1.0");
        object client = Activator.CreateInstance(http, true);
        Set(program, null, "DownloadClient", client);
        byte[] replacement = Encoding.UTF8.GetBytes(new string('r', 2048));
        string file = Path.Combine(Environment.CurrentDirectory, "update-retry.part");
        File.WriteAllText(file, "bad checksum");
        string hash;
        using (SHA256 sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(replacement)).Replace("-", "").ToLowerInvariant();
        using (CancellationTokenSource cancellation = new CancellationTokenSource())
        using (LoopbackResponse server = new LoopbackResponse(200, replacement, null, false, "/retry.exe"))
        using (Form form = (Form)Activator.CreateInstance(assembly.GetType("youtube_dl_gui_updater.frmUpdater", true), true))
        using (System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 50 }) {
            Set(program, null, "CancelToken", cancellation);
            IntPtr handle = form.Handle;
            object data = Activator.CreateInstance(assembly.GetType("youtube_dl_gui_updater.UpdateData", false) ?? assembly.GetTypes().Single(t => t.Name == "UpdateData"));
            Set(data.GetType(), data, "UpdateHash", hash);
            Field(form, "UpdateData", data);
            int retries = 0;
            Exception inspection = null;
            uint thread = GetCurrentThreadId();
            timer.Tick += (s, e) => EnumThreadWindows(thread, (window, state) => {
                StringBuilder name = new StringBuilder(256);
                GetClassName(window, name, name.Capacity);
                if (name.ToString() != "#32770") return true;
                IntPtr button = GetDlgItem(window, retries == 0 ? (int)DialogResult.Retry : (int)DialogResult.Abort);
                if (button == IntPtr.Zero) return true;
                try { using (FileStream probe = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } }
                catch (Exception ex) { inspection = ex; }
                retries++;
                SendAuditButton(button, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                return false;
            }, IntPtr.Zero);
            try {
                timer.Start();
                Task task = (Task)Call(form.GetType(), form, "VerifyHash", server.Uri.ToString(), file);
                PumpUntil(() => task.IsCompleted, 15000, "Checksum retry did not complete");
                task.GetAwaiter().GetResult();
                if (inspection != null) throw inspection;
                Equal(1, retries);
                Require(File.ReadAllBytes(file).SequenceEqual(replacement), "Replacement content was not verified and retained");
            }
            finally { timer.Stop(); cancellation.Cancel(); ((IDisposable)client).Dispose(); }
        }
    }
    private static void DisplayedUpdateSkipSurvivesCacheAndChannelChange() {
        Type updater = T("youtube_dl_gui.Updater"), general = T("youtube_dl_gui.General"),
            initialization = T("youtube_dl_gui.Initialization");
        string[] names = { "LastChecked", "LastCheckedLatestRelease", "LastCheckedAllRelease" };
        object[] saved = names.Select(name => updater.GetProperty(name, All).GetValue(null, null)).ToArray();
        object oldBeta = general.GetProperty("DownloadBetaVersions", All).GetValue(null, null);
        object oldSkip = initialization.GetProperty("SkippedVersion", All).GetValue(null, null);
        object oldBetaSkip = initialization.GetProperty("SkippedBetaVersion", All).GetValue(null, null);
        object releaseA = New("murrty.updater.GithubData"), releaseB = New("murrty.updater.GithubData");
        object aVersion = New("murrty.updater.Version", (byte)98, (byte)1, (byte)0, (byte)0);
        object bVersion = New("murrty.updater.Version", (byte)99, (byte)2, (byte)0, (byte)0);
        Set(releaseA.GetType(), releaseA, "Version", aVersion);
        Set(releaseA.GetType(), releaseA, "IsNewerVersion", true);
        Set(releaseA.GetType(), releaseA, "ExecutableHash", new string('a', 64));
        Set(releaseB.GetType(), releaseB, "Version", bVersion);
        Set(releaseB.GetType(), releaseB, "IsNewerVersion", true);
        Set(releaseB.GetType(), releaseB, "ExecutableHash", new string('b', 64));
        using (Form owner = new Form())
        using (System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 50 }) {
            bool observed = false;
            Exception inspection = null;
            timer.Tick += (sender, args) => {
                Form dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(
                    f => f.GetType().FullName == "youtube_dl_gui.frmUpdateAvailable");
                if (dialog == null) return;
                timer.Stop();
                try {
                    Require(ReferenceEquals(releaseA, Get(dialog, "UpdateData")), "Unexpected displayed release");
                    Set(general, null, "DownloadBetaVersions", true);
                    foreach (string name in names) Set(updater, null, name, releaseB);
                    observed = true;
                }
                catch (Exception ex) { inspection = ex; }
                finally { dialog.DialogResult = DialogResult.Ignore; }
            };
            try {
                Set(general, null, "DownloadBetaVersions", false);
                Set(updater, null, "LastChecked", releaseA);
                Set(updater, null, "LastCheckedLatestRelease", releaseA);
                owner.Show();
                timer.Start();
                Task task = (Task)Call(updater, null, "ShowUpdateForm", owner, true);
                PumpUntil(() => task.IsCompleted, 5000, "Update prompt did not finish");
                task.GetAwaiter().GetResult();
                if (inspection != null) throw inspection;
                Require(observed, "Actual release dialog did not open");
                Equal(aVersion, initialization.GetProperty("SkippedVersion", All).GetValue(null, null));
                Equal(oldBetaSkip, initialization.GetProperty("SkippedBetaVersion", All).GetValue(null, null));
                Equal(0, updater.GetField("ApplicationUpdatePromptRunning", All).GetValue(null));
            }
            finally {
                timer.Stop();
                Set(general, null, "DownloadBetaVersions", oldBeta);
                Set(initialization, null, "SkippedVersion", oldSkip);
                Set(initialization, null, "SkippedBetaVersion", oldBetaSkip);
                for (int i = 0; i < names.Length; i++) Set(updater, null, names[i], saved[i]);
            }
        }
    }

    private static void LanguageRefreshPreservesSelectionWhenEnumerationFails() {
        string oldDirectory = Environment.CurrentDirectory;
        string root = Path.Combine(oldDirectory, "language-refresh-" + Guid.NewGuid().ToString("N"));
        string lang = Path.Combine(root, "lang");
        Directory.CreateDirectory(lang);
        File.WriteAllText(Path.Combine(lang, "Fixture.ini"), "fixture");
        try {
            Environment.CurrentDirectory = root;
            using (Form form = (Form)New("youtube_dl_gui.frmLanguage")) {
                ComboBox combo = (ComboBox)Field(form, "cbLanguages");
                Call(form.GetType(), form, "LoadFiles", "Fixture");
                Equal("Fixture", combo.GetItemText(combo.SelectedItem));
                string[] before = combo.Items.Cast<string>().ToArray();
                var acl = Directory.GetAccessControl(lang);
                var blocked = Directory.GetAccessControl(lang);
                using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent()) {
                    blocked.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity.User,
                        System.Security.AccessControl.FileSystemRights.ListDirectory,
                        System.Security.AccessControl.AccessControlType.Deny));
                }
                try {
                    Directory.SetAccessControl(lang, blocked);
                    Throws<UnauthorizedAccessException>(() => Call(form.GetType(), form, "LoadFiles", "Fixture"));
                    Require(before.SequenceEqual(combo.Items.Cast<string>()), "Failed refresh replaced the valid language list");
                    Equal("Fixture", combo.GetItemText(combo.SelectedItem));
                }
                finally { Directory.SetAccessControl(lang, acl); }
                File.Delete(Path.Combine(lang, "Fixture.ini"));
                Call(form.GetType(), form, "LoadFiles", "Fixture");
                Equal(0, combo.SelectedIndex);
                Equal("English (Internal)", combo.GetItemText(combo.SelectedItem));
            }
        }
        finally {
            Environment.CurrentDirectory = oldDirectory;
            Directory.Delete(root, true);
        }
    }

    static partial void RunReconciliationTests() {
        Test("RELEASE.DisplayedSkipSurvivesCacheAndChannelChange", DisplayedUpdateSkipSurvivesCacheAndChannelChange);
        Test("LOCALIZATION.RefreshFailurePreservesSelection", LanguageRefreshPreservesSelectionWhenEnumerationFails);
        Test("N010.DisposedProcessingFormIsUnregistered", ProcessingFormDisposal);
        Test("N012.StaleProviderMetadataCannotStartDownload", StaleProviderMetadataIsRejected);
        Test("N011.StableReleaseRequestKeepsItsChannel", () => UpdateChannelSnapshot(false));
        Test("N011.BetaReleaseRequestKeepsItsChannel", () => UpdateChannelSnapshot(true));
        Test("RELEASE.EmptyBetaFeedIsNoUpdate", () => EmptyApplicationReleaseFeedIsNoUpdate(true, "[]"));
        Test("RELEASE.EmptyStableFeedIsNoUpdate", () => EmptyApplicationReleaseFeedIsNoUpdate(false, "[]"));
        Test("RELEASE.PrereleaseOnlyFeedIsNoStableUpdate", () => EmptyApplicationReleaseFeedIsNoUpdate(false, "[" + ApplicationReleaseJson("99.0.0", true) + "]"));
        Test("RELEASE.ForkProjectIdentityIsConsistent", ForkProjectIdentityIsConsistent);
        Test("C1.ResolverCompletionPreservesActiveDownload", QueueResolverPreservesDownload);
        Test("C5.FirstBindingPreservesNoAudio", () => InitialNoAudioBinding(false));
        Test("C5.FirstAuthenticatedBindingPreservesNoAudio", () => InitialNoAudioBinding(true));
        Test("C4.ChecksumRetryReleasesAndReverifiesFile", ChecksumRetryReleasesFile);
        Test("Authentication.PasswordsAndCloneAreIndependent", () => {
            object auth = Activator.CreateInstance(T("youtube_dl_gui.AuthenticationDetails"), true);
            string password = "audit two  spaces \u03bb";
            Call(auth.GetType(), auth, "SetPassword", password);
            Call(auth.GetType(), auth, "SetMediaPassword", "media-" + password);
            object clone = Call(auth.GetType(), auth, "Clone");
            Equal(password, Call(clone.GetType(), clone, "GetPassword"));
            Equal("media-" + password, Call(clone.GetType(), clone, "GetMediaPassword"));
            Require(!ReferenceEquals(Get(auth, "Password"), Get(clone, "Password")), "Password buffers are shared");
            Require(!ReferenceEquals(Get(auth, "MediaPassword"), Get(clone, "MediaPassword")), "Media password buffers are shared");
            Call(clone.GetType(), clone, "SetPassword", "changed");
            Equal(password, Call(auth.GetType(), auth, "GetPassword"));
        });
        Test("C2.ExtendedCustomSourceIsOperand", () => {
            object media = New("youtube_dl_gui.ExtendedMediaDetails", "--config-locations=untrusted");
            Set(media.GetType(), media, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
            Require((bool)Call(media.GetType(), media, "GenerateArguments"), "Extended generation failed");
            Require(((string)Get(media, "Arguments")).EndsWith("-- --config-locations=untrusted", StringComparison.Ordinal), "Extended URL became an option");
        });
        Test("C2.SearchAndCollectionOperandsRemainSupported", () => {
            foreach (string source in new[] { "ytsearch2:two  words", "https://www.youtube.com/example/videos", "https://example.invalid/playlist?list=a" }) {
                Require(Generate(Download(source)).EndsWith("-- " + Escape(source), StringComparison.Ordinal), "Supported source was lost or rewritten");
            }
        });
    }
}
