#nullable enable
namespace youtube_dl_gui;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using murrty.controls;
internal static class Program {
    /// <summary>
    /// Gets the curent version of the program.
    /// </summary>
    public static Version CurrentVersion { get; } = new(3, 3, 0, 2);
    /// <summary>
    /// Gets whether the program is running in debug mode.
    /// </summary>
    internal static bool DebugMode { get; private set; }
    /// <summary>
    /// Gets whether the program is running as administrator.
    /// </summary>
    public static bool IsAdmin { get; private set; }
    /// <summary>
    /// Gets or sets the exit code of the application.
    /// </summary>
    public static int ExitCode { get; internal set; }
    /// <summary>
    /// Gets or sets whether the update was checked this run.
    /// </summary>
    internal static bool UpdateChecked { get; set; }
    /// <summary>
    /// Gets or sets whether the program is starting an update.
    /// </summary>
    internal static bool IsUpdating { get; set; }

    /// <summary>
    /// Represents the GUID of the program. Used for enforcing the mutex.
    /// </summary>
    public static string ProgramGUID { get; } = ((GuidAttribute)Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(GuidAttribute), true)[0]).Value;
    /// <summary>
    /// The full path of the program.
    /// </summary>
    public static string FullProgramPath { get; } = Process.GetCurrentProcess().MainModule.FileName;
    /// <summary>
    /// The path of the program, not inculding file name.
    /// </summary>
    public static string ProgramPath { get; } = Path.GetDirectoryName(FullProgramPath);
    /// <summary>
    /// The user-agent used for web client calls.
    /// </summary>
    public static string UserAgent { get; } = "youtube-dl-gui/" + CurrentVersion;

    /// <summary>
    /// The list of running downloads or conversions.
    /// </summary>
    internal static QueueList<Form> RunningActions { get; } = [];
    private static int BackgroundActionCount;
    internal static bool HasRunningActions =>
        !RunningActions.IsEmpty || Volatile.Read(ref BackgroundActionCount) > 0;
    /// <summary>
    /// The image list used for batch actions.
    /// </summary>
    internal static ImageList BatchStatusImages { get; private set; } = null!;
    /// <summary>
    /// The image list used for the extended downloader.
    /// </summary>
    internal static ImageList ExtendedDownloaderSelectedImages { get; private set; } = null!;

    /// <summary>
    /// The mutex used for enforcing the applications' single instance.
    /// </summary>
    private static Mutex Instance { get; set; } = null!;
    /// <summary>
    /// The main form used for the application.
    /// </summary>
    public static frmMain? MainForm { get; private set; }
    /// <summary>
    /// The argument handler for sent arguments.
    /// </summary>
    private static MessageHandler QueueHandler { get; set; } = null!;
    /// <summary>
    /// Represents the HttpClient used through the applications' life.
    /// </summary>
    internal static ManagedHttpClient HttpClient { get; private set; } = null!;
    internal static bool UpdaterEnabled { get; private set; } = true;
#if DEBUG
    internal static bool AuditUpdaterIpcMode { get; private set; }
    internal static int AuditUpdaterRejectedRequests;
    internal static string AuditUpdaterIpcScenario => Environment.GetEnvironmentVariable("YTDL_AUDIT_IPC_SCENARIO") ?? string.Empty;
    internal static void WriteAuditUpdaterIpcResult(string Value) {
        string? PathValue = Environment.GetEnvironmentVariable("YTDL_AUDIT_IPC_MAIN_RESULT");
        if (string.IsNullOrWhiteSpace(PathValue)) return;
        try { File.AppendAllText(PathValue, Value + Environment.NewLine); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
#endif

    // An abandoned named mutex is granted to the waiter as its new owner.
    // Treat that state as acquired rather than crashing at process startup.
    private static bool TryAcquireInstanceMutex(Mutex mutex) {
        try { return mutex.WaitOne(TimeSpan.Zero, true); }
        catch (AbandonedMutexException) { return true; }
    }

    [STAThread]
    private static int Main(string[] args) {
        if (args.Length == 1 && args[0].TrimStart('-').Equals("installprotocol", StringComparison.OrdinalIgnoreCase)) {
            IsAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
            return SystemRegistry.SetRegistry();
        }

#if DEBUG
        if (args.Length == 1 && args[0].Equals("--audit-updater-ipc", StringComparison.Ordinal)) {
            // First observable signal before WinForms/locale and message-pump setup.
            // Distinguishes slow process boot from an IPC handshake deadlock.
            WriteAuditUpdaterIpcResult("bootstrap-entered=1");
            return RunAuditUpdaterIpc();
        }
        DebugMode = true;
        Instance = new(true, ProgramGUID);
#else
        Instance = new(false, ProgramGUID);
        if (!TryAcquireInstanceMutex(Instance)) {
            // A secondary instance owns no mutex; dispose its handle before IPC forwarding.
            Instance.Dispose();
            nint hwnd = CopyData.FindWindow(null, ProgramGUID);

            if (hwnd != 0) {
                List<(ArgumentType Type, string? Data)> Arguments;
                if (args.Length > 0 && (Arguments = youtube_dl_gui.Arguments.RetrieveArguments(args)).Count > 0) {
                    for (int i = 0; i < Arguments.Count; i++) {
                        if (Arguments[i].Data is not string Data) {
                            continue;
                        }

                        nint valPointer = 0;
                        nint cdsPointer = 0;
                        try {
                            byte[] bytes = Encoding.Unicode.GetBytes(Data);
                            valPointer = Marshal.AllocHGlobal(bytes.Length);
                            Marshal.Copy(bytes, 0, valPointer, bytes.Length);

                            CopyDataStruct copyData = new() {
                                dwData = (nint)Arguments[i].Type,
                                cbData = bytes.Length,
                                lpData = valPointer
                            };

                            cdsPointer = CopyData.NintAlloc(copyData);
                            if (!CopyData.TrySendMessage(
                                hWnd: hwnd,
                                Msg: CopyData.WM_COPYDATA,
                                wParam: 0x1,
                                lParam: cdsPointer,
                                TimeoutMilliseconds: 2000)) {
                                Log.Write("Timed out while forwarding an argument to the existing application instance.");
                            }

                            // wParam should be the handle to the Window that sent the message.
                            // Since WM_COPYDATA is overridden, I can DO WHAT I WANT.
                            // Regardless, wParam is unused in this program, so.
                            // 0x1 = The data was sent from another instance.

                            Marshal.FreeHGlobal(cdsPointer);
                            cdsPointer = 0;
                            Marshal.FreeHGlobal(valPointer);
                            valPointer = 0;
                        }
                        finally {
                            if (cdsPointer != 0) {
                                Marshal.FreeHGlobal(cdsPointer);
                            }
                            if (valPointer != 0) {
                                Marshal.FreeHGlobal(valPointer);
                            }
                        }
                    }
                }
                else if (!CopyData.TrySendMessage(hwnd, CopyData.WM_SHOWFORM, 0, 0, 2000)) {
                    Log.Write("Timed out while asking the existing application instance to show itself.");
                }
            }

            return 1152;
        }
#endif

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        Log.Write("Initializing application");

        IsAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

        if (Environment.CurrentDirectory != ProgramPath) {
            Log.Write("The current directory is wrong.");
            Environment.CurrentDirectory = ProgramPath;
        }

        Thread.CurrentThread.Name = "Main application thread";
        ManagedHttpClient.UpdateDownloadClient(UserAgent);
        ManagedHttpClient.UpdateSyncContext(SynchronizationContext.Current);
        HttpClient = new();

        if (Initialization.firstTime) {
            if (!RunFirstTimeSetup()) {
                return 1;
            }
        }
        else {
            Language.LoadLanguage(string.IsNullOrWhiteSpace(Initialization.LanguageFile) ? null :
                Path.Combine(Environment.CurrentDirectory, "lang", Initialization.LanguageFile + ".ini"));
        }

        BatchStatusImages = new() {
            ColorDepth = ColorDepth.Depth32Bit,
            TransparentColor = System.Drawing.Color.Transparent
        };
        BatchStatusImages.Images.Add(Properties.Resources.waiting);  // 0
        BatchStatusImages.Images.Add(Properties.Resources.download); // 1
        BatchStatusImages.Images.Add(Properties.Resources.finished); // 2
        BatchStatusImages.Images.Add(Properties.Resources.error);    // 3

        ExtendedDownloaderSelectedImages = new() {
            ColorDepth = ColorDepth.Depth32Bit,
            TransparentColor = System.Drawing.Color.Transparent
        };
        ExtendedDownloaderSelectedImages.Images.Add(Properties.Resources.best);             // 0
        ExtendedDownloaderSelectedImages.Images.Add(Properties.Resources.selected);         // 1
        ExtendedDownloaderSelectedImages.Images.Add(Properties.Resources.best_disabled);    // 2
        ExtendedDownloaderSelectedImages.Images.Add(Properties.Resources.selected_disabled);// 3

        //throw new Exception("test");
        murrty.controls.natives.Consts.UpdateHand();
        Formats.LoadCustomFormats();
        SetTls();

        (QueueHandler = new()).Show();

        Arguments.ParseArguments(args);
        if (CheckArgs()) {
            AwaitActions();
            return ExitCode;
        }

        // Etc.
        (MainForm = new frmMain()).ShowDialog();
        MainForm = null;

        if (HasRunningActions) {
            AwaitActions();
        }

        Instance?.ReleaseMutex();

        return ExitCode;
    }

#if DEBUG
    private static int RunAuditUpdaterIpc() {
        DebugMode = true;
        AuditUpdaterIpcMode = true;
        ExitCode = 1;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Language.LoadInternalEnglish();
        if (Environment.CurrentDirectory != ProgramPath) Environment.CurrentDirectory = ProgramPath;

        string Hash = Environment.GetEnvironmentVariable("YTDL_AUDIT_IPC_HASH") ?? string.Empty;
        string UpdaterPath = Environment.GetEnvironmentVariable("YTDL_AUDIT_UPDATER_PATH") ?? string.Empty;
        if (Hash.Length != 64 || !File.Exists(UpdaterPath)) {
            WriteAuditUpdaterIpcResult("setup-error=1");
            return ExitCode;
        }

        WriteAuditUpdaterIpcResult($"app-ptr-size={IntPtr.Size}");
        WriteAuditUpdaterIpcResult($"app-update-size={Marshal.SizeOf<UpdateData>()}");
        WriteAuditUpdaterIpcResult($"app-copydata-size={Marshal.SizeOf<CopyDataStruct>()}");

        QueueHandler = new();
        WriteAuditUpdaterIpcResult("message-handler-created=1");
        QueueHandler.Shown += (_, _) => {
            WriteAuditUpdaterIpcResult("message-loop-shown=1");
            try {
                int UpdaterProcessId = Updater.BeginAuditUpdate(Hash, UpdaterPath);
                WriteAuditUpdaterIpcResult($"updater-pid={UpdaterProcessId}");
            }
            catch (Exception ex) {
                WriteAuditUpdaterIpcResult($"launch-error={ex.GetType().Name}");
                QueueHandler.Dispose();
            }
        };
        Application.Run(QueueHandler);
        return ExitCode;
    }
#endif

    private static bool RunFirstTimeSetup() {
        using ApplicationContext SetupContext = new();
        bool SetupSucceeded = false;
        ExceptionDispatchInfo? SetupException = null;

        EventHandler? BeginSetup = null;
        BeginSetup = async (_, _) => {
            Application.Idle -= BeginSetup;
            try {
                SetupSucceeded = await FirstTimeSetup();
            }
            catch (Exception ex) {
                SetupException = ExceptionDispatchInfo.Capture(ex);
            }
            finally {
                SetupContext.ExitThread();
            }
        };

        Application.Idle += BeginSetup;
        Application.Run(SetupContext);
        SetupException?.Throw();
        return SetupSucceeded;
    }

    private static async Task<bool> FirstTimeSetup() {
        Log.Write("Initiating first time setup.");
        Language.LoadInternalEnglish();

        // Select a language first
        using frmLanguage LangPicker = new();
        if (LangPicker.ShowDialog() != DialogResult.OK) {
            return false;
        }

        if (Log.MessageBox(Language.dlgFirstTimeInitialMessage, MessageBoxButtons.YesNo) != DialogResult.Yes) {
            return false;
        }

        Initialization.firstTime = false;
        Downloads.downloadPath = Downloads.DefaultDownloadPath;

        if (Log.MessageBox(Language.dlgFirstTimeDownloadFolder, MessageBoxButtons.YesNo) == DialogResult.Yes) {
            using BetterFolderBrowserNS.BetterFolderBrowser fbd = new() {
                RootFolder = Downloads.downloadPath,
                Title = Language.dlgFindDownloadFolder
            };

            if (fbd.ShowDialog() == DialogResult.OK) {
                Downloads.downloadPath = fbd.SelectedPath;
            }
        }

        if (!Verification.YoutubeDlAvailable && Log.MessageBox(Language.dlgFirstTimeDownloadYoutubeDl, MessageBoxButtons.YesNo) == DialogResult.Yes) {
            // Explicit first-run consent remains create-only for a new static target.
            // Keep the provider lease across metadata and installation.
            await Updater.RunProviderUpdateAsync(false, false, null, true);
        }

        if (!Verification.FfmpegAvailable && Log.MessageBox(Language.dlgFirstTimeDownloadFfmpeg, MessageBoxButtons.YesNo) == DialogResult.Yes) {
            await Updater.InstallFirstTimeFfmpeg(null);
        }

        Log.Write("First time setup has concluded.");
        return true;
    }

    private static void AwaitActions() {
        QueueHandler.AwaitExit();
        // AwaitExit may dispose the hidden handler immediately if all actions
        // finished just before the exit gate was armed.
        if (!QueueHandler.IsDisposed) Application.Run(QueueHandler);
    }

    internal static void KillProcessTree(uint ProcessId) {
        try {
            using ManagementObjectSearcher searcher = new("SELECT * FROM Win32_Process WHERE ParentProcessId=" + ProcessId);
            using ManagementObjectCollection collection = searcher.Get();
            if (collection.Count > 0) {
                foreach (var proc in collection) {
                    uint id = (uint)proc["ProcessID"];
                    if ((int)id != ProcessId) {
                        try {
                            KillProcessTree(id);
                            using Process procInstance = Process.GetProcessById((int)id);
                            if (!procInstance.HasExited)
                                procInstance.Kill();
                        }
                        catch (Exception ex) {
                            Log.ReportException(ex);
                        }
                    }
                }
            }
        }
        catch (Exception ex) {
            Log.ReportException(ex);
        }
    }

    internal static bool CheckArgs(List<(ArgumentType Type, string? Data)>? args = null) =>
        CheckArgsCore(args, null, null);

    // Per-dispatch presentation seam: tests execute the actual routing and
    // form construction without starting a network operation.
    internal static bool CheckArgsCore(List<(ArgumentType Type, string? Data)>? args,
        Action<Form>? presentDownload, Action<string>? reportArchiveError) {
        args ??= Arguments.ParsedArguments;
        if (args.Count > 0) {
            int PassedCount = 0;
            for (int i = 0; i < args.Count; i++) {
                (ArgumentType Type, string? Data) Arg = args[i];
                if (Arg.Data.IsNullEmptyWhitespace()) {
                    continue;
                }

                PassedCount++;
                string approvedExternalCustomArguments = string.Empty;
                if (Arg.Type is ArgumentType.DownloadCustom or ArgumentType.DownloadAuthenticateCustom &&
                    !TryApproveExternalCustomArguments(Arg.Data,
                        youtube_dl_gui.CustomArguments.LastUsedYtdlArgument,
                        ConfirmExternalCustomArguments, out approvedExternalCustomArguments)) {
                    PassedCount--;
                    Log.Write("External custom download canceled: saved options were not approved for this URL.");
                    continue;
                }
                AuthenticationDetails? Auth = null;
                if (Arg.Type == ArgumentType.DownloadAuthenticateVideo || Arg.Type == ArgumentType.DownloadAuthenticateAudio || Arg.Type == ArgumentType.DownloadAuthenticateCustom) {
                    Auth = AuthenticationDetails.GetAuthentication();
                    if (Auth is null) {
                        PassedCount--;
                        continue;
                    }
                }

                if (Arg.Type is ArgumentType.DownloadArchived or ArgumentType.DownloadArchivedNoSound) {
                    if (!DispatchArchiveDownload(Arg.Data, Arg.Type, presentDownload, reportArchiveError))
                        PassedCount--;
                    continue;
                }

                if (Downloads.ExtendedDownloaderPreferExtendedForm) {
                    new frmExtendedDownloader(Arg.Data,
                        Arg.Type is ArgumentType.DownloadCustom or ArgumentType.DownloadAuthenticateCustom
                            ? approvedExternalCustomArguments : null, false, Auth, Arg.Type).Show();
                    continue;
                }

                // TODO: Implement the rest of the argument types
                switch (Arg.Type) {
                    case ArgumentType.DownloadVideo:
                    case ArgumentType.DownloadAuthenticateVideo: {
                        DownloadInfo NewVideo = new(Arg.Data) {
                            Type = DownloadType.Video,
                            VideoQuality = (VideoQualityType)Saved.videoQuality,
                            VideoFormat = (VideoFormatType)Saved.VideoFormat,
                            SkipAudioForVideos = !Downloads.VideoDownloadSound,
                            Authentication = Auth,
                        };
                        new frmDownloader(NewVideo).Show();
                    } break;
                    case ArgumentType.DownloadAudio:
                    case ArgumentType.DownloadAuthenticateAudio: {
                        DownloadInfo NewAudio = new(Arg.Data) {
                            Type = DownloadType.Audio,
                            UseVBR = Downloads.AudioDownloadAsVBR,
                            AudioFormat = (AudioFormatType)Saved.AudioFormat,
                            Authentication = Auth,
                        };
                        if (Downloads.AudioDownloadAsVBR)
                            NewAudio.AudioVBRQuality = (AudioVBRQualityType)Saved.AudioVBRQuality;
                        else
                            NewAudio.AudioCBRQuality = (AudioCBRQualityType)Saved.audioQuality;
                        Form form = new frmDownloader(NewAudio);
                        if (presentDownload is null) form.Show(); else presentDownload(form);
                    } break;
                    case ArgumentType.DownloadCustom:
                    case ArgumentType.DownloadAuthenticateCustom: {
                        DownloadInfo NewCustom = new(Arg.Data) {
                            Type = DownloadType.Custom,
                            CustomArguments = approvedExternalCustomArguments,
                            Authentication = Auth,
                        };
                        new frmDownloader(NewCustom).Show();
                    } break;
                    default: {
                        PassedCount--;
                    } break;
                }
            }
            return PassedCount > 0;
        }
        return false;
    }

    // External URL commands may originate in a browser or another process.
    // Saved provider arguments could include Authorization headers, cookies or
    // process hooks. Never reuse them against a new origin without consent.
    internal static bool TryApproveExternalCustomArguments(string url, string? inherited,
        Func<string, string, bool> confirm, out string approved) {
        approved = string.Empty;
        if (string.IsNullOrWhiteSpace(url) || url.Length > 4096 || confirm is null) return false;
        if (string.IsNullOrWhiteSpace(inherited)) return true;
        if (inherited.Length > 8192) return false;
        if (!confirm(url, inherited)) return false;
        approved = inherited;
        return true;
    }

    private static bool ConfirmExternalCustomArguments(string url, string args) {
        string message =
            "An external command or website asked youtube-dl-gui to download:\n\n" +
            url + "\n\nusing previously saved custom provider arguments:\n\n" +
            args + "\n\nThese options can include credentials, cookies or command hooks. " +
            "They may reach the requested destination. Continue only if you explicitly trust it.";
        return MessageBox.Show(Form.ActiveForm, message, "Review external custom download",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    internal static bool IsValidDownloadCopyData(CopyDataStruct Data) {
        long Kind = (long)Data.dwData;
        return Data.lpData != IntPtr.Zero && Data.cbData > 0 && Data.cbData <= 1024 * 1024
            && (Data.cbData & 1) == 0
            && Kind >= (long)ArgumentType.DownloadVideo && Kind <= (long)ArgumentType.DownloadArchivedNoSound;
    }

    internal static bool ShouldSkipVideoAudio(ArgumentType Type) =>
        Type == ArgumentType.DownloadVideoNoSound ||
        Type == ArgumentType.DownloadAuthenticateVideoNoSound ||
        ((Type == ArgumentType.DownloadVideo || Type == ArgumentType.DownloadAuthenticateVideo) && !Downloads.VideoDownloadSound);

    internal static void ParseCopyData(ref Message m, string CustomArguments) =>
        ParseCopyDataCore(ref m, CustomArguments, null, null);

    internal static void ParseCopyDataCore(ref Message m, string CustomArguments,
        Action<Form>? presentDownload, Action<string>? reportArchiveError) {
        if (m.LParam == IntPtr.Zero) {
            m.Result = IntPtr.Zero;
            return;
        }

        CopyDataStruct cds = Marshal.PtrToStructure<CopyDataStruct>(m.LParam);
        if (!IsValidDownloadCopyData(cds)) {
            m.Result = IntPtr.Zero;
            return;
        }

        byte[] bytes = new byte[cds.cbData];
        Marshal.Copy(cds.lpData, bytes, 0, cds.cbData);
        string URL = Encoding.Unicode.GetString(bytes);
        ArgumentType Type = (ArgumentType)cds.dwData;
        switch (Type) {
            case ArgumentType.DownloadVideo:
            case ArgumentType.DownloadAuthenticateVideo:
            case ArgumentType.DownloadVideoNoSound:
            case ArgumentType.DownloadAuthenticateVideoNoSound: {
                AuthenticationDetails? Auth = null;
                if (Type == ArgumentType.DownloadAuthenticateVideo || Type == ArgumentType.DownloadAuthenticateVideoNoSound) {
                    Auth = AuthenticationDetails.GetAuthentication();
                    if (Auth is null) {
                        Log.Write("Authentication required, but the user cancelled the dialog.");
                        return;
                    }
                }

                Form DownloadForm;
                if (Downloads.ExtendedDownloaderPreferExtendedForm) {
                    DownloadForm = new frmExtendedDownloader(
                        URL: URL,
                        CustomArguments: CustomArguments,
                        Archived: false,
                        Auth: Auth,
                        InitialArgumentType: Type);
                }
                else {
                    DownloadInfo NewInfo = new(URL: URL) {
                        Type = DownloadType.Video,
                        VideoQuality = (VideoQualityType)Saved.videoQuality,
                        VideoFormat = (VideoFormatType)Saved.VideoFormat,
                        SkipAudioForVideos = ShouldSkipVideoAudio(Type),
                        CustomArguments = CustomArguments,
                        Authentication = Auth,
                    };
                    DownloadForm = new frmDownloader(Info: NewInfo);
                }
                DownloadForm.Show();
            } break;

            case ArgumentType.DownloadAudio:
            case ArgumentType.DownloadAuthenticateAudio: {
                AuthenticationDetails? Auth = null;
                if (Type == ArgumentType.DownloadAuthenticateAudio) {
                    Auth = AuthenticationDetails.GetAuthentication();
                    if (Auth is null) {
                        Log.Write("Authentication required, but the user cancelled the dialog.");
                        return;
                    }
                }

                Form DownloadForm;
                if (Downloads.ExtendedDownloaderPreferExtendedForm) {
                    DownloadForm = new frmExtendedDownloader(
                        URL: URL,
                        CustomArguments: CustomArguments,
                        Archived: false,
                        Auth: Auth,
                        InitialArgumentType: Type);
                }
                else {
                    DownloadInfo NewInfo = new(URL: URL) {
                        Type = DownloadType.Audio,
                        UseVBR = Downloads.AudioDownloadAsVBR,
                        AudioFormat = (AudioFormatType)Saved.AudioFormat,
                        CustomArguments = CustomArguments,
                        Authentication = Auth,
                    };

                    if (Downloads.AudioDownloadAsVBR)
                        NewInfo.AudioVBRQuality = (AudioVBRQualityType)Saved.AudioVBRQuality;
                    else
                        NewInfo.AudioCBRQuality = (AudioCBRQualityType)Saved.audioQuality;

                    DownloadForm = new frmDownloader(Info: NewInfo);
                }
                if (presentDownload is null) DownloadForm.Show(); else presentDownload(DownloadForm);
            } break;

            case ArgumentType.DownloadCustom:
            case ArgumentType.DownloadAuthenticateCustom: {
                string inherited = CustomArguments.IsNullEmptyWhitespace()
                    ? youtube_dl_gui.CustomArguments.LastUsedYtdlArgument : CustomArguments;
                if (!TryApproveExternalCustomArguments(URL, inherited,
                    ConfirmExternalCustomArguments, out string approvedCustomArguments)) {
                    Log.Write("Second-instance custom download canceled: options were not approved for this URL.");
                    return;
                }
                CustomArguments = approvedCustomArguments;
                AuthenticationDetails? Auth = null;
                if (Type == ArgumentType.DownloadAuthenticateCustom) {
                    Auth = AuthenticationDetails.GetAuthentication();
                    if (Auth is null) {
                        Log.Write("Authentication required, but the user cancelled the dialog.");
                        return;
                    }
                }

                Form DownloadForm;
                if (Downloads.ExtendedDownloaderPreferExtendedForm) {
                    DownloadForm = new frmExtendedDownloader(
                        URL: URL,
                        CustomArguments: CustomArguments,
                        Archived: false,
                        Auth: Auth,
                        InitialArgumentType: Type);
                }
                else {
                    DownloadInfo NewInfo = new(URL: URL) {
                        Type = DownloadType.Custom,
                        CustomArguments = CustomArguments,
                        Authentication = Auth,
                    };
                    DownloadForm = new frmDownloader(Info: NewInfo);
                }
                DownloadForm.Show();
            } break;

            case ArgumentType.DownloadArchived:
            case ArgumentType.DownloadArchivedNoSound:
                DispatchArchiveDownload(URL, Type, presentDownload, reportArchiveError);
                break;
        }
    }
    internal static void ProcessCopyData(string? URL, ArgumentType Type, string CustomArguments) =>
        ProcessCopyDataCore(URL, Type, CustomArguments, null, null);

    internal static void ProcessCopyDataCore(string? URL, ArgumentType Type, string CustomArguments,
        Action<Form>? presentDownload, Action<string>? reportArchiveError) {
        if (URL.IsNullEmptyWhitespace()) {
            return;
        }

        Log.Write($"ProcessCopyData called: {Type} > {Log.RedactDiagnosticValue(URL)}");

        switch (Type) {
            case ArgumentType.DownloadVideo:
            case ArgumentType.DownloadAuthenticateVideo: {
                AuthenticationDetails? Auth = null;
                if (Type == ArgumentType.DownloadAuthenticateVideo) {
                    Auth = AuthenticationDetails.GetAuthentication();
                    if (Auth is null) {
                        Log.Write("Authentication required, but the user cancelled the dialog.");
                        return;
                    }
                }

                Form DownloadForm;
                if (Downloads.ExtendedDownloaderPreferExtendedForm) {
                    DownloadForm = new frmExtendedDownloader(
                        URL: URL,
                        CustomArguments: CustomArguments,
                        Archived: false,
                        Auth: Auth,
                        InitialArgumentType: Type);
                }
                else {
                    DownloadInfo NewInfo = new(URL: URL) {
                        Type = DownloadType.Video,
                        VideoQuality = (VideoQualityType)Saved.videoQuality,
                        VideoFormat = (VideoFormatType)Saved.VideoFormat,
                        SkipAudioForVideos = !Downloads.VideoDownloadSound,
                        CustomArguments = CustomArguments,
                        Authentication = Auth,
                    };
                    DownloadForm = new frmDownloader(Info: NewInfo);
                }
                DownloadForm.Show();
            } break;

            case ArgumentType.DownloadAudio:
            case ArgumentType.DownloadAuthenticateAudio: {
                AuthenticationDetails? Auth = null;
                if (Type == ArgumentType.DownloadAuthenticateAudio) {
                    Auth = AuthenticationDetails.GetAuthentication();
                    if (Auth is null) {
                        Log.Write("Authentication required, but the user cancelled the dialog.");
                        return;
                    }
                }

                Form DownloadForm;
                if (Downloads.ExtendedDownloaderPreferExtendedForm) {
                    DownloadForm = new frmExtendedDownloader(
                        URL: URL,
                        CustomArguments: CustomArguments,
                        Archived: false,
                        Auth: Auth,
                        InitialArgumentType: Type);
                }
                else {
                    DownloadInfo NewInfo = new(URL: URL) {
                        Type = DownloadType.Audio,
                        UseVBR = Downloads.AudioDownloadAsVBR,
                        AudioFormat = (AudioFormatType)Saved.AudioFormat,
                        CustomArguments = CustomArguments,
                        Authentication = Auth,
                    };

                    if (Downloads.AudioDownloadAsVBR)
                        NewInfo.AudioVBRQuality = (AudioVBRQualityType)Saved.AudioVBRQuality;
                    else
                        NewInfo.AudioCBRQuality = (AudioCBRQualityType)Saved.audioQuality;

                    DownloadForm = new frmDownloader(Info: NewInfo);
                }
                if (presentDownload is null) DownloadForm.Show(); else presentDownload(DownloadForm);
            } break;

            case ArgumentType.DownloadCustom:
            case ArgumentType.DownloadAuthenticateCustom: {
                string inherited = CustomArguments.IsNullEmptyWhitespace()
                    ? youtube_dl_gui.CustomArguments.LastUsedYtdlArgument : CustomArguments;
                if (!TryApproveExternalCustomArguments(URL, inherited,
                    ConfirmExternalCustomArguments, out string approvedCustomArguments)) {
                    Log.Write("Second-instance custom download canceled: options were not approved for this URL.");
                    return;
                }
                CustomArguments = approvedCustomArguments;
                AuthenticationDetails? Auth = null;
                if (Type == ArgumentType.DownloadAuthenticateCustom) {
                    Auth = AuthenticationDetails.GetAuthentication();
                    if (Auth is null) {
                        Log.Write("Authentication required, but the user cancelled the dialog.");
                        return;
                    }
                }

                Form DownloadForm;
                if (Downloads.ExtendedDownloaderPreferExtendedForm) {
                    DownloadForm = new frmExtendedDownloader(
                        URL: URL,
                        CustomArguments: CustomArguments,
                        Archived: false,
                        Auth: Auth,
                        InitialArgumentType: Type);
                }
                else {
                    DownloadInfo NewInfo = new(URL: URL) {
                        Type = DownloadType.Custom,
                        CustomArguments = CustomArguments,
                    Authentication = Auth,
                    };
                    DownloadForm = new frmDownloader(Info: NewInfo);
                }
               DownloadForm.Show();
            } break;

            case ArgumentType.DownloadArchived:
            case ArgumentType.DownloadArchivedNoSound:
                DispatchArchiveDownload(URL, Type, presentDownload, reportArchiveError);
                break;
        }
    }

    internal static bool TryCreateArchiveDownloadForm(string? input, bool extended, bool noSound,
        out Form? form, out string error) {
        form = null;
        string? key = input is null ? null : DownloadHelper.GetYoutubeVideoKey(input);
        if (!DownloadHelper.IsYoutubeKey(key)) {
            error = "Enter a valid YouTube video URL or 11-character video ID.";
            return false;
        }
        if (!DownloadHelper.SupportsArchivedYoutube(Downloads.YtdlType)) {
            error = DownloadHelper.ArchivedYoutubeProviderError;
            return false;
        }

        // The legacy archived no-sound aliases mean video-only. Use a strict
        // bestvideo selection, even with extended-form preference enabled,
        // so a missing video-only format cannot silently select audio.
        if (extended && !noSound)
            form = new frmExtendedDownloader($"ytarchive:{key}", true);
        else {
            DownloadInfo info = new($"https://archived.youtube.com/watch?v={key}") {
                CustomArguments = (noSound ? "-f bestvideo " : string.Empty) + $"ytarchive:{key}",
                MostlyCustomArguments = true,
                ArchivedSource = true,
                Type = DownloadType.Custom,
                SkipAudioForVideos = noSound
            };
            form = new frmDownloader(info);
        }
        error = string.Empty;
        return true;
    }

    private static bool DispatchArchiveDownload(string? input, ArgumentType type,
        Action<Form>? present, Action<string>? report) {
        if (!TryCreateArchiveDownloadForm(input, Downloads.ExtendedDownloaderPreferExtendedForm,
            type == ArgumentType.DownloadArchivedNoSound, out Form? form, out string error)) {
            Log.Write(error);
            if (report is not null) report(error);
            else MessageBox.Show(Form.ActiveForm, error, "Archive download", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        if (present is not null) present(form!);
        else form!.Show();
        return true;
    }

    private const string UpstreamProjectUrl = "https://github.com/murrty/youtube-dl-gui";

    internal static string NormalizeApplicationProjectUrl(string Value) {
        if (Value.StartsWith(UpstreamProjectUrl, StringComparison.OrdinalIgnoreCase)) {
            return GithubLinks.ApplicationRepositoryUrl + Value.Substring(UpstreamProjectUrl.Length);
        }
        return Value;
    }

    internal static bool IsWebUrl(string? Value) {
        if (!Uri.TryCreate(Value, UriKind.Absolute, out Uri? ParsedUri)) {
            return false;
        }
        return ParsedUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || ParsedUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryOpenWebUrl(string? Value) {
        if (Value is null) {
            return false;
        }
        Value = NormalizeApplicationProjectUrl(Value);
        if (!IsWebUrl(Value)) {
            return false;
        }
        try {
            using Process? Browser = Process.Start(new ProcessStartInfo(Value) { UseShellExecute = true });
            return Browser is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                or InvalidOperationException
                                or NotSupportedException
                                or ArgumentException) {
            Log.Write($"Unable to open a web link in the default browser: {ex.Message}");
            return false;
        }
    }

    internal static string CalculateSha256Hash(string File) {
        using SHA256 ComputeUpdaterHash = SHA256.Create();
        using FileStream UpdaterStream = System.IO.File.OpenRead(File);
        string UpdaterHash = BitConverter.ToString(ComputeUpdaterHash.ComputeHash(UpdaterStream)).Replace("-", "").ToLowerInvariant();
        UpdaterStream.Close();
        return UpdaterHash;
    }

    internal static void KillForUpdate() {
#if DEBUG
        if (AuditUpdaterIpcMode) {
            WriteAuditUpdaterIpcResult("ack=1");
            if (!AuditUpdaterIpcScenario.Equals("cancel", StringComparison.OrdinalIgnoreCase)) {
                ExitCode = 0;
                if (QueueHandler is not null && QueueHandler.IsHandleCreated && !QueueHandler.IsDisposed) {
                    QueueHandler.BeginInvoke((Action)QueueHandler.Dispose);
                }
            }
            return;
        }
#endif
        // Form diposes
        // Any downloads/conversion/merges in progress will finish before fully closing for updates.
        MainForm?.RemoveTrayIcon();
        MainForm?.Dispose();
    }

    internal static nint GetMessagesHandle() => QueueHandler.Handle;

    internal static void SetTls() {
        try { //try TLS 1.3
            System.Net.ServicePointManager.SecurityProtocol = (System.Net.SecurityProtocolType)12288
                                                            | System.Net.SecurityProtocolType.Tls12;
            Log.Write("TLS 1.3 and TLS 1.2 are enabled.");
        }
        catch (NotSupportedException) {
            try { //try TLS 1.2
                System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12;
                Log.Write("TLS 1.2 will be used.");
            }
            catch (NotSupportedException) {
                UpdaterEnabled = false;
                Log.Write("TLS 1.2+ is unavailable; Github updating is disabled.");
            }
        }
    }

    internal static void BeginBackgroundAction() =>
        Interlocked.Increment(ref BackgroundActionCount);

    internal static void EndBackgroundAction() {
        Interlocked.Decrement(ref BackgroundActionCount);
        QueueHandler?.CheckExit();
    }

    internal static void AddProcessingForm(Form form) {
        RunningActions.TryAdd(form);
    }

    internal static void RemoveProcessingForm(Form form) {
        if (RunningActions.TryRemove(form))
            QueueHandler.CheckExit();
    }
}