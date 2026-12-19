using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Xml.Linq;

// Runs against the compiled application, not a transcription of its algorithms.
// The child modes perform no network access and never touch a media library.
internal static partial class AuditRegression {
    static partial void RunProcessTests();
    static partial void RunHttpTests();
    static partial void RunBoundaryTests();
    static partial void RunUiTests();
    static partial void RunConverterTests();
    static partial void RunUpdaterTests();
    static partial void RunPackagingTests();
    static partial void RunReconciliationTests();
    static partial void RunRepairWave2Tests();
    static partial void RunRepairWave3Tests();
    static partial void RunRepairWave4Tests();
    static partial void RunRepairWave5Tests();
    private static Assembly App;
    private static readonly BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static readonly List<XElement> Results = new List<XElement>();
    private static readonly Dictionary<MethodInfo, string> NamedRegressionMethods = new Dictionary<MethodInfo, string>();
    private static string Self { get { return Assembly.GetExecutingAssembly().Location; } }
    private static Type T(string name) { return App.GetType(name, true); }
    private static object Call(Type type, object target, string name, params object[] args) {
        MethodInfo method = type.GetMethods(All).Single(m => m.Name == name && m.GetParameters().Length == args.Length);
        try { return method.Invoke(target, args); }
        catch (TargetInvocationException e) { throw e.InnerException; }
    }
    private static void Set(Type type, object target, string name, object value) {
        type.GetProperty(name, All).SetValue(target, value, null);
    }
    private static object Get(object target, string name) { return target.GetType().GetProperty(name, All).GetValue(target, null); }
    private static object New(string name, params object[] args) {
        try { return Activator.CreateInstance(T(name), All, null, args, CultureInfo.InvariantCulture); }
        catch (TargetInvocationException e) { throw e.InnerException; }
    }
    private static void Equal(object expected, object actual) {
        if (!object.Equals(expected, actual)) throw new Exception("Expected [" + expected + "]; actual [" + actual + "]");
    }
    private static void Require(bool value, string message) { if (!value) throw new Exception(message); }
    private static void Throws<TException>(Action action) where TException : Exception {
        try { action(); } catch (TException) { return; }
        throw new Exception("Expected " + typeof(TException).Name);
    }
    private static void RegisterNamedRegression(Dictionary<MethodInfo, string> methods, string name, Action action) {
        MethodInfo method = action.Method;
        // Captured lambdas may deliberately run the same generated method
        // with different arguments. Only guard direct named static delegates.
        if (action.Target != null || !method.IsStatic || method.Name.StartsWith("<", StringComparison.Ordinal)
            || method.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)) return;
        string previous;
        if (methods.TryGetValue(method, out previous))
            throw new InvalidOperationException("Duplicate named regression delegate: " + previous + " and " + name + " -> " + method.Name);
        methods.Add(method, name);
    }

    private static void NamedRegressionProbe() { }

    private static void DuplicateNamedRegressionMethodsAreRejected() {
        var methods = new Dictionary<MethodInfo, string>();
        RegisterNamedRegression(methods, "first", NamedRegressionProbe);
        Throws<InvalidOperationException>(() => RegisterNamedRegression(methods, "second", NamedRegressionProbe));
        Equal(1, methods.Count);
    }

    private static void Test(string name, Action action) {
        Console.WriteLine("RUN " + name);
        var watch = Stopwatch.StartNew();
        var result = new XElement("testcase", new XAttribute("name", name), new XAttribute("classname", "AuditRegression"));
        try { RegisterNamedRegression(NamedRegressionMethods, name, action); action(); Console.WriteLine("PASS " + name); }
        catch (Exception e) { result.Add(new XElement("failure", new XAttribute("message", e.Message), e.ToString())); Console.WriteLine("FAIL " + name + ": " + e.Message); }
        result.Add(new XAttribute("time", watch.Elapsed.TotalSeconds.ToString(CultureInfo.InvariantCulture)));
        Results.Add(result);
    }
    private static string Escape(string value) { return (string)Call(T("youtube_dl_gui.ArgumentList"), null, "EscapeArgument", value); }
    private static object Time(int seconds, int milliseconds) { return New("murrty.controls.Time", 0, 0, seconds, milliseconds); }
    private static string Join(string[] values, string separator, int limit) { return (string)Call(T("youtube_dl_gui.Extensions"), null, "JoinUntilLimit", values, separator, limit); }
    private static string LanguageValue(string line) {
        object[] args = { line, null, null };
        Call(T("youtube_dl_gui.Language"), null, "GetControlInfo", args);
        return (string)args[2];
    }
    private static object Download(string source) {
        object info = New("youtube_dl_gui.DownloadInfo", source);
        Set(info.GetType(), info, "Type", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Video"));
        Set(info.GetType(), info, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
        return info;
    }
    private static string Generate(object info) {
        Require((bool)Call(info.GetType(), info, "GenerateArguments", (Action<string>)(s => { })), "Argument generation failed");
        return (string)Get(info, "Arguments");
    }
    private static void TestArguments() {
        Test("D002.WindowsArgumentRoundTrip", () => {
            string[] values = { "", "plain", "two  spaces", "tab\there", "quote\"here", "trailing slash \\", "\\\\server\\share\\", "--help", "https://example.invalid/?x=1&y=2", "a\\\\\"b", "unicode-\u03bb" };
            using (Process p = Process.Start(new ProcessStartInfo(Self, "--echo " + string.Join(" ", values.Select(Escape))) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })) {
                // Drain concurrently, but enforce an actual process deadline.
                // Reading stdout to EOF first could block forever on a stalled child.
                System.Threading.Tasks.Task<string> output =
                    System.Threading.Tasks.Task.Run(() => p.StandardOutput.ReadToEnd());
                Require(WaitForHarnessChild(p, 10000), "Recording child hung");
                Require(output.Wait(2000), "Recording child stdout did not close");
                string data = output.Result;
                Equal(0, p.ExitCode);
                string[] actual = data.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => Encoding.UTF8.GetString(Convert.FromBase64String(x.Substring(1)))).ToArray();
                Equal(values.Length, actual.Length);
                for (int i = 0; i < values.Length; i++) Equal(values[i], actual[i]);
            }
        });
        Test("D002.QuickSourceIsOperand", () => Require(Generate(Download("--help")).EndsWith("-- --help", StringComparison.Ordinal), "Source was not placed after --"));
        Test("D032.QuotedWhitespacePreserved", () => {
            object info = Download("https://example.invalid/video");
            string custom = "--add-header \"X-Audit: two  spaces\"";
            Set(info.GetType(), info, "CustomArguments", custom);
            Require(Generate(info).Contains(custom), "Quoted custom value was rewritten");
        });
        Test("D017.ExplicitPlaylistDoesNotDisablePlaylist", () => {
            object info = Download("https://example.invalid/watch?v=1&list=2");
            Set(info.GetType(), info, "PlaylistSelection", Enum.Parse(T("youtube_dl_gui.PlaylistSelectionType"), "PlaylistItems"));
            Set(info.GetType(), info, "PlaylistSelectionArg", "2,5");
            string args = Generate(info);
            Require(args.Contains("--playlist-items 2,5"), "Selection not forwarded");
            Require(!args.Contains("--no-playlist"), "Explicit playlist disabled");
        });
        Test("D017.SingleVideoDefaultPreserved", () => Require(Generate(Download("https://example.invalid/video")).Contains("--no-playlist"), "Single-video default changed"));
    }
    [STAThread]
    private static int Main(string[] args) {
        if (args.Length == 4 && args[0] == "--instance-pipe-child")
            return RunInstancePipeChild(args[1], args[2], args[3]);
        if (args.Length == 3 && args[0] == "--language-save-child")
            return RunLanguageSaveChild(args[1], args[2]);
        if (args.Length == 2 && args[0] == "--static-tool-child")
            return RunStaticToolChild(args[1]);
        if (args.Length == 4 && args[0] == "--main-preferences-child")
            return RunMainPreferencesChild(args[1], args[2], int.Parse(args[3], CultureInfo.InvariantCulture));
        if (args.Length == 2 && args[0] == "--graceful-tray-child")
            return RunGracefulTrayChild(args[1]);
        if (args.Length == 4 && args[0] == "--vbr-dispatch-child")
            return RunVbrDispatchChild(args[1], int.Parse(args[2], CultureInfo.InvariantCulture), int.Parse(args[3], CultureInfo.InvariantCulture));
        if (args.Length == 3 && args[0] == "--profile-roundtrip-child")
            return RunProfileRoundtripChild(args[1], args[2]);
        if (args.Length == 2 && args[0] == "--preset-privacy-child")
            return RunPresetPrivacyChild(args[1]);
        if (args.Length == 3 && args[0] == "--preset-history-child")
            return RunPresetHistoryChild(args[1], args[2]);
        if (args.Length == 2 && args[0] == "--history-pending-child")
            return RunHistoryPendingChild(args[1]);
        if (args.Length == 4 && args[0] == "--updater-fatal-child")
            return RunUpdaterFatalChild(args[1], args[2], args[3]);
        if (args.Length == 3 && args[0] == "--conversion-guard-child")
            return RunExtendedConverterGuardChild(args[1], args[2]);
        if (args.Length == 3 && args[0] == "--settings-transaction-child")
            return RunSettingsTransactionChild(args[1], args[2]);
        if (args.Length == 4 && args[0] == "--private-state-child")
            return RunPrivateStateChild(args[1], args[2], args[3]);
        if (args.Length == 3 && args[0] == "--session-quota-child")
            return RunSessionQuotaChild(args[1], args[2]);
        if (args.Length == 3 && args[0] == "--clipboard-exit-child")
            return RunActualClipboardExitChild(args[1], args[2]);
        if (args.Contains("--simulate") || args.Contains("-show_streams")) {
            string mode = Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE");
            string pidPath = Environment.GetEnvironmentVariable("YTDL_AUDIT_PID_FILE");
            if (string.IsNullOrEmpty(mode) || string.IsNullOrEmpty(pidPath)) return 2;
            WriteFixtureIdentity(pidPath);
            if (mode == "hang") { Thread.Sleep(Timeout.Infinite); return 0; }
            if (mode == "root-exit") return RunRootExitFixture(pidPath);
            if (mode == "release") {
                Stopwatch deadline = Stopwatch.StartNew();
                while (!File.Exists(pidPath + ".release")) {
                    if (deadline.ElapsedMilliseconds >= 20000) return 4;
                    Thread.Sleep(25);
                }
            }
            if (mode == "metadata-truncated") Console.Write("{\"title\":\"incomplete");
            else if (mode == "metadata-plain") Console.Write("provider error");
            else if (mode == "metadata-trailing") Console.Write("{\"title\":\"fixture\"}garbage");
            else if (mode == "metadata-valid" || mode == "metadata-failed")
                Console.Write("{\"title\":\"fixture\"}\r\n");
            else if (mode == "metadata-null-entry") Console.Write("{\"entries\":[{\"entries\":[null]}]}");
            else if (mode == "metadata-null-format") Console.Write("{\"formats\":[null]}");
            else if (mode == "metadata-proxy") {
                int proxy = Array.IndexOf(args, "--proxy");
                if (proxy < 0 || proxy + 1 >= args.Length || args[proxy + 1] != "http://[::1]:8080/") return 9;
                Console.Write("{\"title\":\"fixture\"}");
            }
            else if (mode == "probe-valid" || mode == "probe-failed")
                Console.Write("{\"streams\":[{\"index\":0,\"codec_type\":\"video\"}]}");
            else if (mode == "probe-null") Console.Write("{\"streams\":[null]}");
            else if (mode != "metadata-empty") Console.Write("{}");
            return mode == "metadata-failed" || mode == "probe-failed" ? 7 : 0;
        }
        if (args.Length > 0 && args[0] == "--echo") {
            foreach (string value in args.Skip(1)) Console.WriteLine("=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)));
            return 0;
        }
        if (args.Length >= 2 && args[0] == "--fixture") {
            if (args[1] == "exit") {
                // This immediate-exit child is only a positive launch marker.
                // No PID-based cleanup ever uses it. Publish directly so the
                // protected-directory test exercises ordinary child creation,
                // not an unrelated temporary-file rename.
                if (args.Length >= 3) File.WriteAllText(args[2], "started");
                Console.Error.Write("fixture failure");
                return 7;
            }
            if (args.Length >= 3) WriteFixtureIdentity(args[2]);
            if (args[1] == "hang") { Thread.Sleep(Timeout.Infinite); return 0; }
            if (args[1] == "root-exit") return RunRootExitFixture(args[2]);
            if (args[1] == "tree") {
                // Wait for the runner to attach ownership before creating a descendant.
                Thread.Sleep(250);
                using (Process child = Process.Start(new ProcessStartInfo(Self, "--fixture hang \"" + args[2] + ".child\"") { UseShellExecute = false, CreateNoWindow = true })) {
                    Thread.Sleep(Timeout.Infinite);
                }
                return 0;
            }
            if (args[1] == "session-flood" || args[1] == "session-locked") {
                int lines = args[1] == "session-flood" ? 3072 : 64;
                string block = new string('x', 4095);
                Thread stderr = new Thread(() => {
                    for (int i = 0; i < lines; i++) Console.Error.WriteLine(block);
                });
                stderr.Start();
                for (int i = 0; i < lines; i++) Console.WriteLine(block);
                stderr.Join();
                Console.WriteLine("AUDIT-QUOTA-OUT-END");
                Console.Error.WriteLine("AUDIT-QUOTA-ERR-END");
                return 0;
            }
            if (args[1] == "large") { Console.Write(new string('x', 1048576)); return 0; }
            if (args[1] == "stdin") { Console.In.ReadToEnd(); Console.Write("EOF"); return 0; }
            return 2;
        }
        if (args.Length != 2) { Console.Error.WriteLine("Usage: AuditRegression.exe application.exe results.xml"); return 2; }
        string assemblyPath = Path.GetFullPath(args[0]);
        string resultPath = Path.GetFullPath(args[1]);
        string originalDirectory = Environment.CurrentDirectory;
        string originalPath = Environment.GetEnvironmentVariable("PATH");
        string scratch = Path.Combine(Path.GetTempPath(), "youtube-dl-gui-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try {
            Environment.CurrentDirectory = scratch;
            // Test provider selection with *real discoverable executables* instead of
            // only mutating a private cached path. A provider switch must invalidate
            // and rediscover its executable; the previous Self-only fixture masked that.
            foreach (string provider in new[] {
                "yt-dlp.exe", "yt-dlp-nightly.exe", "youtube-dl.exe", "youtube-dl-nightly.exe"
            }) {
                File.Copy(Self, Path.Combine(scratch, provider));
            }
            Environment.SetEnvironmentVariable("PATH", scratch + ";" + originalPath);
            // Configuration and file operations are isolated from the user's installation.
            File.WriteAllText(Path.Combine(scratch, "youtube-dl-gui.ini"), "[youtube-dl-gui]\r\nfirstTime=False\r\nCheckForUpdatesOnLaunch=False\r\nAutoUpdateYoutubeDl=False\r\n");
            App = Assembly.LoadFrom(assemblyPath);
            Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
            Set(T("youtube_dl_gui.Verification"), null, "YoutubeDlPath", Self);
            Set(T("youtube_dl_gui.Verification"), null, "FFmpegPath", Self);
            Test("Harness.DuplicateNamedRegressionMethodsAreRejected", DuplicateNamedRegressionMethodsAreRejected);
            Test("H001.UncSourcePreserved", () => {
                const string source = "\\\\server\\share\\video.mkv";
                object media = New("youtube_dl_gui.ExtendedMediaDetails", source);
                Equal(source, Get(media, "URL"));
            });
            Test("H004.FractionalSeconds", () => {
                foreach (int ms in new[] { 1, 5, 50, 500, 999 }) {
                    Equal("0." + ms.ToString("D3", CultureInfo.InvariantCulture), Time(0, ms).ToString());
                    Equal("1." + ms.ToString("D3", CultureInfo.InvariantCulture), Time(1, ms).ToString());
                }
            });
            Test("H005.JoinSeparatorAndLimit", () => {
                Equal("a,b", Join(new[] { "a", "b" }, ",", 3));
                Equal("a", Join(new[] { "a", "b" }, ",", 2));
                Equal("", Join(new[] { "long" }, ",", 2));
                Equal("a::b", Join(new[] { "a", "b", "c" }, "::", 4));
                Equal("a b", Join(new[] { "a", "b" }, " ", 3));
            });
            Test("H006.ForwardRangeAndEquality", () => {
                object first = New("murrty.controls.TimeOffset", Time(1, 0), Time(2, 0));
                object second = New("murrty.controls.TimeOffset", Time(1, 0), Time(2, 0));
                MethodInfo equals = first.GetType().GetMethod("Equals", new[] { first.GetType() });
                Require((bool)equals.Invoke(first, new[] { second }), "Typed equality failed");
                Require(first.Equals(second), "Object equality failed");
                Equal(first.GetHashCode(), second.GetHashCode());
                Throws<ArgumentOutOfRangeException>(() => New("murrty.controls.TimeOffset", Time(2, 0), Time(1, 0)));
            });
            Test("D034.LanguageUrlAndEquals", () => Equal("https://example.invalid/help?x=1&y=2", LanguageValue("key = https://example.invalid/help?x=1&y=2")));
            Test("D034.LanguageInlineComment", () => Equal("value", LanguageValue("key = value // comment")));
            Test("D034.LanguageQuotedSlashes", () => Equal("\"literal // content\"", LanguageValue("key = \"literal // content\" // comment")));
            TestArguments();
            RunProcessTests();
            RunHttpTests();
            RunBoundaryTests();
            RunUiTests();
            RunConverterTests();
            RunReconciliationTests();
            RunRepairWave2Tests();
            RunRepairWave3Tests();
            RunRepairWave4Tests();
            RunUpdaterTests();
            RunPackagingTests();
        }
        catch (Exception e) { Test("Harness.Initialization", () => { throw e; }); }
        finally {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            Environment.CurrentDirectory = originalDirectory;
            try { Directory.Delete(scratch, true); } catch (IOException) { }
            int failures = Results.Count(x => x.Element("failure") != null);
            Directory.CreateDirectory(Path.GetDirectoryName(resultPath));
            new XDocument(new XElement("testsuite", new XAttribute("name", "Compiled application audit"), new XAttribute("tests", Results.Count), new XAttribute("failures", failures), Results)).Save(resultPath);
        }
        return Results.Any(x => x.Element("failure") != null) ? 1 : 0;
    }
}