using System;
using System.Drawing;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static PropertyInfo Wave15Property(Type type, string name) {
        for (Type cursor = type; cursor != null; cursor = cursor.BaseType) {
            PropertyInfo property = cursor.GetProperty(name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (property != null) return property;
        }
        throw new MissingMemberException(type.FullName, name);
    }

    private static void Wave15Set(object target, string name, object value) {
        Wave15Property(target.GetType(), name).SetValue(target, value, null);
    }

    private static object Wave15Get(object target, string name) {
        return Wave15Property(target.GetType(), name).GetValue(target, null);
    }

    private static object Wave15Authentication(string user, string password, string twoFactor, string mediaPassword) {
        Type type = T("youtube_dl_gui.AuthenticationDetails");
        object auth = Activator.CreateInstance(type);
        Wave15Set(auth, "Username", user);
        MethodInfo setPassword = type.GetMethod("SetPassword", BindingFlags.Public | BindingFlags.Instance,
            null, new[] { typeof(string) }, null);
        Require(setPassword != null, "AuthenticationDetails.SetPassword(string) was not found");
        setPassword.Invoke(auth, new object[] { password });
        Wave15Set(auth, "TwoFactor", twoFactor);
        MethodInfo setMediaPassword = type.GetMethod("SetMediaPassword", BindingFlags.Public | BindingFlags.Instance,
            null, new[] { typeof(string) }, null);
        Require(setMediaPassword != null, "AuthenticationDetails.SetMediaPassword(string) was not found");
        setMediaPassword.Invoke(auth, new object[] { mediaPassword });
        return auth;
    }

    private static void GenericDownloadSidecarsAreOperationUnique() {
        string output = Path.Combine(Environment.CurrentDirectory, "sidecar-" + Guid.NewGuid().ToString("N") + ".exe");
        using (Form first = (Form)New("youtube_dl_gui.frmGenericDownloadProgress", "http://127.0.0.1:1/a", output))
        using (Form second = (Form)New("youtube_dl_gui.frmGenericDownloadProgress", "http://127.0.0.1:1/b", output)) {
            string firstTemp = (string)Wave15Get(first, "TempFile");
            string secondTemp = (string)Wave15Get(second, "TempFile");
            string firstBackup = (string)Wave15Get(first, "BackupFile");
            string secondBackup = (string)Wave15Get(second, "BackupFile");
            Require(!string.Equals(firstTemp, secondTemp, StringComparison.OrdinalIgnoreCase), "Independent generic downloads share the same temp sidecar");
            Require(!string.Equals(firstBackup, secondBackup, StringComparison.OrdinalIgnoreCase), "Independent generic downloads share the same backup sidecar");
            Require(!string.Equals(firstTemp, output + ".tmp", StringComparison.OrdinalIgnoreCase), "Generic download still uses deterministic .tmp sidecar");
            Require(!string.Equals(firstBackup, output + ".bck", StringComparison.OrdinalIgnoreCase), "Generic download still uses deterministic .bck sidecar");
        }
    }

    private static string Wave15GenerateQuick(object quick) {
        MethodInfo generate = quick.GetType().GetMethod("GenerateArguments", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
            null, new[] { typeof(Action<string>) }, null);
        Require(generate != null, "DownloadInfo.GenerateArguments(Action<string>) was not found");
        Equal(true, generate.Invoke(quick, new object[] { (Action<string>)(s => { }) }));
        return (string)Wave15Get(quick, "Arguments");
    }

    private static void GeneratedProviderArgumentsDoNotExposeSecrets() {
        const string user = "audit-user";
        const string password = "audit-password-47";
        const string twoFactor = "audit-2fa-83";
        const string mediaPassword = "audit-media-password-91";
        object auth = Wave15Authentication(user, password, twoFactor, mediaPassword);

        object quick = Download("https://example.invalid/video");
        Wave15Set(quick, "Authentication", auth);
        string quickArgs = Wave15GenerateQuick(quick);
        foreach (string secret in new[] { password, twoFactor, mediaPassword })
            Require(quickArgs.IndexOf(secret, StringComparison.Ordinal) < 0, "Quick downloader exposed authentication secret in argv");
        foreach (string flag in new[] { "--password ", "--twofactor ", "--video-password " })
            Require(quickArgs.IndexOf(flag, StringComparison.Ordinal) < 0, "Quick downloader still transports a secret option in argv: " + flag);

        Type extendedType = T("youtube_dl_gui.ExtendedMediaDetails");
        object extended = Activator.CreateInstance(extendedType, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null, new object[] { "https://example.invalid/video" }, System.Globalization.CultureInfo.InvariantCulture);
        try {
            Wave15Set(extended, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
            Wave15Set(extended, "CustomArguments", "--simulate");
            Wave15Set(extended, "Authentication", Wave15Authentication(user, password, twoFactor, mediaPassword));
            MethodInfo generateArguments = extendedType.GetMethod("GenerateArguments", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null, Type.EmptyTypes, null);
            Require(generateArguments != null, "ExtendedMediaDetails.GenerateArguments() was not found");
            Equal(true, generateArguments.Invoke(extended, null));
            string extendedArgs = (string)Wave15Get(extended, "Arguments");
            foreach (string secret in new[] { password, twoFactor, mediaPassword })
                Require(extendedArgs.IndexOf(secret, StringComparison.Ordinal) < 0, "Extended downloader exposed authentication secret in argv");
            foreach (string flag in new[] { "--password ", "--twofactor ", "--video-password " })
                Require(extendedArgs.IndexOf(flag, StringComparison.Ordinal) < 0, "Extended downloader still transports a secret option in argv: " + flag);
        }
        finally {
            IDisposable disposable = extended as IDisposable;
            if (disposable != null) disposable.Dispose();
        }
    }

    private static void ProviderAuthenticationConfigIsPrivateAndEphemeral() {
        Type config = T("youtube_dl_gui.ProviderAuthenticationConfig");
        object auth = Wave15Authentication("audit-user", "audit-secret", "audit-2fa", "audit-media");
        MethodInfo create = config.GetMethod("Create", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null, new[] { T("youtube_dl_gui.AuthenticationDetails") }, null);
        Require(create != null, "ProviderAuthenticationConfig.Create(AuthenticationDetails) was not found");
        object instance = create.Invoke(null, new[] { auth });
        Require(instance is IDisposable, "Provider authentication config is not disposable");
        string path = (string)Wave15Get(instance, "FilePath");
        try {
            Require(File.Exists(path), "Provider authentication config was not created");
            string text = File.ReadAllText(path);
            Require(text.Contains("audit-secret") && text.Contains("audit-2fa") && text.Contains("audit-media"), "Provider authentication config omitted required secrets");
            FileSecurity security = File.GetAccessControl(path);
            Require(security.AreAccessRulesProtected, "Provider authentication config inherits permissive ACLs");
            SecurityIdentifier current = WindowsIdentity.GetCurrent().User;
            AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules) {
                SecurityIdentifier identity = (SecurityIdentifier)rule.IdentityReference;
                Require(identity.Equals(current) || identity.IsWellKnown(WellKnownSidType.LocalSystemSid),
                    "Provider authentication config grants an unexpected principal: " + identity.Value);
            }
        }
        finally { ((IDisposable)instance).Dispose(); }
        Require(!File.Exists(path), "Provider authentication config survived disposal");
    }

    private static int RunPrivateStateChild(string assembly, string marker, string mode) {
        try {
            App = Assembly.LoadFrom(assembly);
            Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
            Type log = T("murrty.logging.Log");
            Call(log, null, "WriteRawProviderHistory", true, "private-session-sentinel");
            string session = (string)log.GetProperty("SessionHistoryPath", All).GetValue(null, null);
            if (mode == "sweep") return File.Exists(session) ? 0 : 8;
            object auth = Wave15Authentication("audit-user", "private-auth-sentinel", "", "");
            object config = Call(T("youtube_dl_gui.ProviderAuthenticationConfig"), null, "Create", auth);
            string credential = (string)Get(config, "FilePath");
            File.WriteAllLines(marker + ".tmp", new[] { session, credential });
            File.Move(marker + ".tmp", marker);
            Thread.Sleep(Timeout.Infinite);
            GC.KeepAlive(config);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 9; }
    }

    private static void PrivateTempRecoveryPreservesLiveAndUnrelatedState() {
        string root = Path.Combine(Path.GetTempPath(), "private-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string staleMarker = Path.Combine(root, "stale.txt"), liveMarker = Path.Combine(root, "live.txt");
        Process stale = null, live = null;
        string[] stalePaths = null, livePaths = null;
        Func<string, string, Process> start = (marker, mode) => {
            var info = new ProcessStartInfo(Self, "--private-state-child " + Escape(App.Location) + " " + Escape(marker) + " " + mode) {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root
            };
            info.EnvironmentVariables["TEMP"] = root;
            info.EnvironmentVariables["TMP"] = root;
            return Process.Start(info);
        };
        try {
            stale = start(staleMarker, "hold");
            PumpUntil(() => File.Exists(staleMarker) && File.ReadAllLines(staleMarker).Length == 2, 10000, "Stale state child did not start");
            stalePaths = File.ReadAllLines(staleMarker);
            live = start(liveMarker, "hold");
            PumpUntil(() => File.Exists(liveMarker) && File.ReadAllLines(liveMarker).Length == 2, 10000, "Live state child did not start");
            livePaths = File.ReadAllLines(liveMarker);
            Require(stalePaths.All(File.Exists) && livePaths.All(File.Exists), "Live private state was scavenged");
            Require(File.ReadAllText(stalePaths[0]).Contains("private-session-sentinel"), "Raw session fixture missing");
            Require(File.ReadAllText(stalePaths[1]).Contains("private-auth-sentinel"), "Credential fixture missing");
            foreach (string path in stalePaths.Concat(livePaths))
                Require(File.GetAccessControl(path).AreAccessRulesProtected, "Private temporary file inherits ACLs");
            string unrelated = Path.Combine(root, "youtube-dl-gui-private-v2-" + stale.Id + "-" +
                stale.StartTime.ToUniversalTime().Ticks + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(unrelated);
            File.WriteAllText(Path.Combine(unrelated, "provider.conf"), "unrelated sentinel");
            string unexpected = Path.Combine(Path.GetDirectoryName(stalePaths[1]), "unrelated.txt");
            File.WriteAllText(unexpected, "unknown contents");
            stale.Kill();
            Require(stale.WaitForExit(5000), "Crash fixture did not terminate");
            Require(stalePaths.All(File.Exists), "Fixture did not simulate abrupt termination");
            using (Process restart = start(Path.Combine(root, "restart.txt"), "sweep")) {
                Require(WaitForHarnessChild(restart, 15000), "Restart fixture hung");
                Equal(0, restart.ExitCode);
            }
            Require(!File.Exists(stalePaths[0]), "Stale session log survived startup");
            Require(File.Exists(stalePaths[1]) && File.Exists(unexpected), "Unknown directory contents were removed");
            Require(livePaths.All(File.Exists), "Restart removed another live process's state");
            Equal("unrelated sentinel", File.ReadAllText(Path.Combine(unrelated, "provider.conf")));
            File.Delete(unexpected);
            using (Process restart = start(Path.Combine(root, "restart2.txt"), "sweep")) {
                Require(WaitForHarnessChild(restart, 15000), "Second restart fixture hung");
                Equal(0, restart.ExitCode);
            }
            Require(!File.Exists(stalePaths[1]), "Stale auth config survived restart");
            Require(livePaths.All(File.Exists), "Second restart removed live state");
        }
        finally {
            if (stale != null) { StopHarnessProcess(stale); stale.Dispose(); }
            if (live != null) { StopHarnessProcess(live); live.Dispose(); }
            Directory.Delete(root, true);
        }
    }

    private static void NormalDiagnosticUrlsAreRedacted() {
        Type log = T("murrty.logging.Log");
        string source = "https://user:pass@example.invalid/path?ok=1&token=abc123&api_key=def456&signature=ghi789#fragment-secret";
        MethodInfo redact = log.GetMethod("RedactDiagnosticValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null, new[] { typeof(string) }, null);
        Require(redact != null, "Log.RedactDiagnosticValue(string) was not found");
        string redacted = (string)redact.Invoke(null, new object[] { source });
        Require(redacted.Contains("https://example.invalid/path"), "Diagnostic redaction lost the useful URL location");
        Require(redacted.Contains("ok=1"), "Diagnostic redaction removed a non-secret query value");
        foreach (string secret in new[] { "user", "pass", "abc123", "def456", "ghi789", "fragment-secret" })
            Require(redacted.IndexOf(secret, StringComparison.Ordinal) < 0, "Diagnostic redaction retained secret material: " + secret);
        Require(redacted.IndexOf("[REDACTED]", StringComparison.Ordinal) >= 0, "Diagnostic redaction did not mark removed values");
    }

    private static void ApplicationDiagnosticCallersRedactUrls() {
        Type log = T("murrty.logging.Log");
        Type program = T("youtube_dl_gui.Program");
        Type downloads = T("youtube_dl_gui.Downloads");
        Type verification = T("youtube_dl_gui.Verification");
        string secret = Guid.NewGuid().ToString("N");
        string source = "https://user-" + secret + ":password-" + secret
            + "@example.invalid/path?token=token-" + secret + "&ordinary=ok#fragment-" + secret;
        string expected = (string)Call(log, null, "RedactDiagnosticValue", source);
        string session = (string)log.GetProperty("SessionHistoryPath", All).GetValue(null, null);
        object previousExtended = downloads.GetProperty("ExtendedDownloaderPreferExtendedForm", All).GetValue(null, null);
        object previousProvider = verification.GetProperty("YoutubeDlPath", All).GetValue(null, null);
        string previousMode = Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE");
        string previousPid = Environment.GetEnvironmentVariable("YTDL_AUDIT_PID_FILE");
        string pid = Path.Combine(Environment.CurrentDirectory, "resolver-redaction-" + secret + ".pid");
        try {
            Set(downloads, null, "ExtendedDownloaderPreferExtendedForm", false);
            bool presented = false;
            object audio = Enum.Parse(T("youtube_dl_gui.ArgumentType"), "DownloadAudio");
            Call(program, null, "ProcessCopyDataCore", source, audio, "",
                (Action<Form>)(form => { presented = true; form.Dispose(); }),
                (Action<string>)(message => { throw new Exception("Unexpected archive error"); }));
            Require(presented, "Audio IPC dispatch did not reach the real presentation boundary");

            Set(verification, null, "YoutubeDlPath", Self);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "complete");
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", pid);
            LiveExtendedWorker(form => {
                IntPtr handle = form.Handle;
                Call(form.GetType(), form, "QueueNewItem", source, false, false, false, null);
                PumpUntil(() => !(bool)Field(form, "QueueResolverRunning"), 10000, "Metadata resolver did not finish");
                Thread resolver = (Thread)Get(form, "QueueResolverThread");
                PumpUntil(() => resolver == null || !resolver.IsAlive, 5000, "Resolver thread did not exit");
                Require(File.Exists(pid), "Fixture provider was not launched");
            });
            string history = File.ReadAllText(session);
            foreach (string prefix in new[] { "ProcessCopyData called: DownloadAudio >", "Unable to retrieve queued media details for" }) {
                string message = Array.Find(history.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries),
                    line => line.Contains(prefix) && line.Contains("example.invalid/path?token="));
                Require(message != null, "Missing actual application diagnostic: " + prefix);
                Require(message.Contains(expected), "Application diagnostic bypassed URL redaction: " + prefix);
                Require(!message.Contains(secret), "Application diagnostic exposed userinfo, token or fragment: " + prefix);
            }
        }
        finally {
            KillFixture(pid);
            Set(downloads, null, "ExtendedDownloaderPreferExtendedForm", previousExtended);
            Set(verification, null, "YoutubeDlPath", previousProvider);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", previousMode);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", previousPid);
        }
    }

    private static void ExecutableTrustRecognizesAuthenticode() {
        Type trust = T("youtube_dl_gui.ExecutableTrust");
        string system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        Require(File.Exists(system), "Signed Windows executable fixture is unavailable");
        MethodInfo getStatus = trust.GetMethod("GetStatus", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null, new[] { typeof(string) }, null);
        Require(getStatus != null, "ExecutableTrust.GetStatus(string) was not found");
        object valid = getStatus.Invoke(null, new object[] { system });
        Equal("Valid", valid.ToString());

        string unsigned = Path.Combine(Environment.CurrentDirectory, "unsigned-" + Guid.NewGuid().ToString("N") + ".exe");
        try {
            File.WriteAllText(unsigned, "not a signed executable");
            object status = getStatus.Invoke(null, new object[] { unsigned });
            Require(status.ToString() != "Valid", "Unsigned fixture was accepted as Authenticode-valid");
        }
        finally { try { File.Delete(unsigned); } catch { } }
    }

    private static void RemoteThumbnailAlwaysUsesIsolatedDecoder() {
        byte[] png;
        using (Bitmap bitmap = new Bitmap(2, 3))
        using (MemoryStream memory = new MemoryStream()) {
            bitmap.Save(memory, System.Drawing.Imaging.ImageFormat.Png);
            png = memory.ToArray();
        }
        string pid = Path.Combine(Environment.CurrentDirectory, "thumbnail-isolation-" + Guid.NewGuid().ToString("N") + ".pid");
        string record = pid + ".input";
        PropertyInfo ffmpegPath = T("youtube_dl_gui.Verification").GetProperty("FFmpegPath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        object previousFfmpeg = ffmpegPath.GetValue(null, null);
        Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", "thumbnail-normalize");
        Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", pid);
        Environment.SetEnvironmentVariable("YTDL_AUDIT_THUMB_INPUT", record);
        using (LoopbackResponse server = new LoopbackResponse(200, png, null, false, "/preview.png")) {
            try {
                ffmpegPath.SetValue(null, Path.Combine(Path.GetDirectoryName(Self), "ThumbnailFixture.exe"), null);
                using (Image image = (Image)Call(T("youtube_dl_gui.YoutubeDlData"), ThumbnailData(server.Uri), "GetThumbnail")) {
                    Equal(2, image.Width);
                    Equal(3, image.Height);
                }
                Require(File.Exists(record), "Ordinary remote PNG bypassed the isolated decoder process");
                string input = File.ReadAllText(record);
                Require(!File.Exists(input), "Isolated thumbnail decoder left its normalized output behind");
            }
            finally {
                KillFixture(pid);
                Environment.SetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE", null);
                Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", null);
                Environment.SetEnvironmentVariable("YTDL_AUDIT_THUMB_INPUT", null);
                ffmpegPath.SetValue(null, previousFfmpeg, null);
                try { File.Delete(record); } catch { }
            }
        }
    }

    private static void RunRepairWave15Tests() {
        Test("CURRENT_O008.GenericDownloadSidecarsAreOperationUnique", GenericDownloadSidecarsAreOperationUnique);
        Test("CURRENT_O016.GeneratedProviderArgumentsDoNotExposeSecrets", GeneratedProviderArgumentsDoNotExposeSecrets);
        Test("CURRENT_O016.ProviderAuthenticationConfigIsPrivateAndEphemeral", ProviderAuthenticationConfigIsPrivateAndEphemeral);
        Test("SECURITY.PrivateTempRecoveryPreservesLiveAndUnrelatedState", PrivateTempRecoveryPreservesLiveAndUnrelatedState);
        Test("CURRENT_O017.NormalDiagnosticUrlsAreRedacted", NormalDiagnosticUrlsAreRedacted);
        Test("SECURITY.ApplicationDiagnosticCallersRedactUrls", ApplicationDiagnosticCallersRedactUrls);
        Test("POLICY_P003.ExecutableTrustRecognizesAuthenticode", ExecutableTrustRecognizesAuthenticode);
        Test("POLICY_P005.RemoteThumbnailAlwaysUsesIsolatedDecoder", RemoteThumbnailAlwaysUsesIsolatedDecoder);
        RunRepairWave16Tests();
    }
}