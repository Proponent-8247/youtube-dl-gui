namespace youtube_dl_gui_updater;

using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using murrty.controls;
using murrty.updater;

static class Program {
    internal static string ApplicationName => fApplicationName;
    internal static string ApplicationPath => fApplicationPath;
    internal static string FullApplicationPath => fFullApplicationPath;

    private static readonly string fApplicationName = AppDomain.CurrentDomain.FriendlyName;
    private static readonly string fApplicationPath = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
    private static readonly string fFullApplicationPath = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;

    internal static ManagedHttpClient DownloadClient { get; private set; }
    private static CancellationTokenSource fCancelToken = new();
    internal static CancellationTokenSource CancelToken {
        get {
            while (true) {
                CancellationTokenSource Current = Volatile.Read(ref fCancelToken);
                try { _ = Current.Token; return Current; }
                catch (ObjectDisposedException) {
                    CancellationTokenSource Replacement = new();
                    if (ReferenceEquals(Interlocked.CompareExchange(ref fCancelToken, Replacement, Current), Current)) return Replacement;
                    Replacement.Dispose();
                }
            }
        }
        private set => Volatile.Write(ref fCancelToken, value ?? new CancellationTokenSource());
    }

    public static Version CurrentVersion { get; } = new(1, 6, 0);
    internal static string UserAgent { get; } = $"youtube_dl_gui-updater/{CurrentVersion}";
    internal static DownloadType Type { get; private set; } = DownloadType.None;

    public static int ExitCode { get; set; } = 0;

    [STAThread]
    static int Main(string[] args) {
        Log.InstallProductionExceptionHandlers();
        bool coupled = args.Any(arg => arg.Equals("-pid", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("-pipe", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("-hwnd", StringComparison.OrdinalIgnoreCase));
        // Coupled stubs execute from an owned private directory. Keep the
        // caller's installation working directory for locale and diagnostics.
        string configRoot = coupled ? Environment.CurrentDirectory : ApplicationPath;
#if DEBUG
        Language.LoadInternalEnglish();
#else
        var Value = new StringBuilder(65535);
        NativeMethods.GetPrivateProfileString("youtube-dl-gui", "LanguageFile", "${empty}", Value, 65535, Path.Combine(configRoot, "youtube-dl-gui.ini"));
        string LanguageFile = Value.ToString() == "${empty}" ? null : Value.ToString();
        Language.LoadLanguage(string.IsNullOrWhiteSpace(LanguageFile) ? null : Path.Combine(configRoot, "lang", LanguageFile));
#endif

        string? PipeName = null;
        int ProcessID = 0;

        if (args.Length > 0) {
            bool BreakLoop = false;
            for (int i = 0; i < args.Length; i++) {
                switch (args[i].ToLowerInvariant()) {
                    case "-hwnd":
                        // Legacy parent-coupled window messages are no longer trusted.
                        return 1;
                    case "-pipe": {
                        if (++i >= args.Length) {
                            BreakLoop = true;
                            break;
                        }
                        PipeName = args[i];
                    }
                    break;
                    case "-pid": {
                        if (++i >= args.Length) {
                            BreakLoop = true;
                            break;
                        }
                        if (int.TryParse(args[i], out int pid))
                            ProcessID = pid;
                    }
                    break;
                }
                if (BreakLoop) break;
            }
        }

        ApplicationHandles? ApplicationData = null;
        UpdateData? UpdateData = null;

        ManagedHttpClient.UpdateDownloadClient(UserAgent);
        DownloadClient = new();
        CancelToken = new();

        if (coupled) {
            if (ProcessID <= 0 || !LocalPipe.IsUpdateName(PipeName)) return 1;
            ApplicationData = new(PipeName!, ProcessID);
        }

#if DEBUG
        bool auditIpc = Environment.GetEnvironmentVariable("YTDL_AUDIT_IPC") == "1";
        if (auditIpc) {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (sender, exception) => {
                ExitCode = 1;
                WriteAuditProgramEvidence("thread-exception=" + exception.Exception.GetType().Name);
                Application.ExitThread();
            };
        }
#endif
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        murrty.controls.natives.Consts.UpdateHand();

        if (Environment.CurrentDirectory != configRoot)
            Environment.CurrentDirectory = configRoot;

#if DEBUG
        if (args.Length == 1 && args[0].Equals("--audit-direct-fetch-cancel", StringComparison.Ordinal)) {
            // Exercise the actual Debug EXE, WinForms message pump and delayed
            // release request. No production command-line behavior is added.
            ExitCode = 1;
            SetTls();
            Application.Run(new frmUpdater((UpdateData?)null));
            if (auditIpc) WriteAuditProgramEvidence("exit-code=" + ExitCode);
            return ExitCode;
        }
#endif

        if (ApplicationData is null && UpdateData is null && !InvalidData())
            return 1;

        SetTls();
        Application.Run(ApplicationData is not null ? new frmUpdater(ApplicationData) : new frmUpdater(UpdateData));
#if DEBUG
        if (auditIpc) WriteAuditProgramEvidence("exit-code=" + ExitCode);
#endif
        return ExitCode;
    }

#if DEBUG
    private static void WriteAuditProgramEvidence(string value) {
        string evidence = Environment.GetEnvironmentVariable("YTDL_AUDIT_IPC_UPDATER_RESULT");
        if (string.IsNullOrWhiteSpace(evidence)) return;
        try { File.AppendAllText(evidence, value + Environment.NewLine); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
#endif
    
    private static bool InvalidData() {
        using frmUpdaterInvalidData Invalid = new();
        Type = Invalid.ShowDialog() switch {
            DialogResult.Yes => DownloadType.PreRelease,
            DialogResult.No => DownloadType.Latest,
            _ => DownloadType.None
        };
        return Type != DownloadType.None;
    }
    internal static bool IsWebUrl(string Value) {
        if (!Uri.TryCreate(Value, UriKind.Absolute, out Uri ParsedUri)) {
            return false;
        }
        return ParsedUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || ParsedUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryOpenWebUrl(string Value) {
        if (!IsWebUrl(Value)) {
            return false;
        }
        try {
            using System.Diagnostics.Process Browser = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(Value) { UseShellExecute = true });
            return Browser is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                or InvalidOperationException
                                or NotSupportedException
                                or ArgumentException) {
            return false;
        }
    }

    internal static void SetTls() {
        try { //try TLS 1.3
            System.Net.ServicePointManager.SecurityProtocol = (System.Net.SecurityProtocolType)12288
                                                            | (System.Net.SecurityProtocolType)3072;
        }
        catch (NotSupportedException) {
            // Updates require TLS 1.2 or newer. Do not fall back to obsolete protocols.
            System.Net.ServicePointManager.SecurityProtocol = (System.Net.SecurityProtocolType)3072;
        }
    }
}