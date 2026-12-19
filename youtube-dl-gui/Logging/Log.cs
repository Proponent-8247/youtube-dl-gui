#nullable enable
#define ALLOWUNHANDLEDCATCHING
namespace murrty.logging;
using System.Diagnostics;
using System.IO;
using System.Diagnostics.CodeAnalysis;
using System.Management;
using System.Threading;
using System.Windows.Forms;
using youtube_dl_gui;
using WinMsg = System.Windows.Forms.MessageBox;
/// <summary>
/// This class will control the Errors that get reported in try statements.
/// </summary>
internal static class Log {
    #region Properties & Fields
    /// <summary>
    /// The log form that is used globally to log data.
    /// </summary>
    private static volatile frmLog? LogForm;
    private static readonly object SessionHistorySync = new();
    private static readonly object ErrorFileSync = new();
    private static int ReportingGlobalException;
    private static readonly string SessionHistoryFilePath = Path.Combine(
        Path.GetTempPath(), $"youtube-dl-gui-session-{Process.GetCurrentProcess().Id}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}.log");

    internal static string SessionHistoryPath => SessionHistoryFilePath;

    /// <summary>
    /// Gets the computer versioning information, such as the running operating system, language, etc.
    /// </summary>
    public static string ComputerVersionInformation {
        get;
    } = $"{nameof(ComputerVersionInformation)} not initialized.";

    /// <summary>
    /// Gets whether the log is enabled.
    /// </summary>
    public static bool LogEnabled { get; private set; }

    /// <summary>
    /// Gets or sets whether the log will write to file.
    /// </summary>
    public static bool AllowWritingToFile { get; set; }

    /// <summary>
    /// Gets whether logging is enabled and the log form is created and not disposed.
    /// </summary>
    [MemberNotNullWhen(true, nameof(LogForm))]
    public static bool LogFormUsable => LogEnabled && (LogForm?.IsDisposed == false);

    /// <summary>
    /// Gets whether logging is enabled, the log form is not null, or the log form is not disposed.
    /// </summary>
    [MemberNotNullWhen(true, nameof(LogForm))]
    public static bool LogFormEnabled => LogEnabled || (LogForm?.IsDisposed == false);
    #endregion

    #region Log stuff
    /// <summary>
    /// Initializer
    /// </summary>
    static Log() {
        // Catch any exceptions that are unhandled, so we can report it.
#if RELEASE || ALLOWUNHANDLEDCATCHING
        try {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
#endif

            InitializeSessionHistory();
            murrty.controls.BoundedProcessOutput.RawHistorySink = WriteRawProviderHistory;
            AppDomain.CurrentDomain.ProcessExit += (sender, args) => {
                lock (SessionHistorySync) {
                    try { File.Delete(SessionHistoryFilePath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            };
            EnableLogging();

#if RELEASE || ALLOWUNHANDLEDCATCHING
            Write("Creating unhandled exception event.");
            AppDomain.CurrentDomain.UnhandledException += (sender, exception) => {
                Exception ExceptionRef = exception.ExceptionObject is Exception ex ?
                    ex : new ApplicationException("An unhandled exception occurred, but the exception object is not an exception type.");

                ExceptionInfo NewException = new(ExceptionRef) {
                    ExceptionTime = DateTime.Now,
                    ExceptionType = exception.IsTerminating ? ExceptionType.Unhandled : ExceptionType.Caught,
                    AllowRetry = false
                };
                ReportGlobalException(NewException);
            };

            Write("Creating unhandled thread exception event.");
            Application.ThreadException += (sender, exception) => {
                ExceptionInfo NewException = new(exception.Exception) {
                    ExceptionTime = DateTime.Now,
                    ExceptionType = ExceptionType.ThreadException,
                    AllowRetry = false
                };
                ReportGlobalException(NewException);
            };
        }
        catch (Exception ex) {
            ReportException(ex);
        }
#endif

        // Build up a string containing relevant information about the computer.
        Write("Creating ComputerVersionInformation for exceptions.");
        try {
            ManagementObjectSearcher MgtSearcher = new("SELECT * FROM Win32_OperatingSystem");
        ManagementObject? MgtInfo = MgtSearcher?.Get().Cast<ManagementObject>().FirstOrDefault();

        ComputerVersionInformation = $$"""
            Current Version: {{Program.CurrentVersion}}
            Current Culture: {{Thread.CurrentThread.CurrentCulture.EnglishName}}
            """ + "\n" + (MgtInfo is null ? "The ManagementObject for Win32_OperatingSystem is null and cannot be used." : $$"""
            System Caption: {{MgtInfo.Properties["Caption"].Value ?? "couldn't query"}}
            System Version: {{MgtInfo.Properties["Version"].Value ?? "couldn't query"}}
            Service Pack Major: {{MgtInfo.Properties["ServicePackMajorVersion"].Value ?? "couldn't query"}}
            Service Pack Minor: {{MgtInfo.Properties["ServicePackMinorVersion"].Value ?? "couldn't query"}}
            """);
        }
        catch (Exception ex) {
            ComputerVersionInformation = $"Current Version: {Program.CurrentVersion}\nCurrent Culture: {Thread.CurrentThread.CurrentCulture.EnglishName}\nOS information unavailable: {ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>
    /// Enables the logging form.
    /// </summary>
    //[DebuggerStepThrough]
    public static void EnableLogging() {
        if (LogFormUsable) {
            Write("Logging is already enabled.");
        }
        else {
            LogForm = new();
            LogEnabled = true;
            Write("Logging has been enabled.");
            if (Program.DebugMode) {
                LogForm.Show();
            }
        }
    }

    /// <summary>
    /// Disables the logging form, but debug logging will still occur.
    /// </summary>
    //[DebuggerStepThrough]
    public static void DisableLogging() {
        if (LogFormEnabled) {
            if (LogForm?.IsDisposed == false) {
                if (LogForm.WindowState == FormWindowState.Minimized || LogForm.WindowState == FormWindowState.Maximized) {
                    LogForm.Opacity = 0;
                    LogForm.WindowState = FormWindowState.Normal;
                }

                Saved.LogLocation = LogForm.Location;
                Saved.LogSize = LogForm.Size;
                LogForm.Dispose();
            }

            LogForm = null;
        }
        LogEnabled = false;
    }

    /// <summary>
    /// Shows the log form.
    /// </summary>
    //[DebuggerStepThrough]
    internal static void ShowLog() {
        if (LogFormUsable) {
            LogForm.ShowLog();
        }
    }

    /// <summary>
    /// Hides the log form.
    /// </summary>
    //[DebuggerStepThrough]
    internal static void HideLog() {
        if (LogFormUsable) {
            LogForm.HideLog();
        }
    }

    internal const string RawProviderDiagnosticWarning =
        "WARNING: Raw provider diagnostics below are not redacted and may contain URLs, cookies, tokens, or credentials. Review them before sharing.";

    // Bound the entire session export, including unredacted RAW provider chunks,
    // without ever stopping stdout/stderr pipe draining when the quota is reached.
    internal const int MaxSessionHistoryBytes = 16 * 1024 * 1024;
    internal const int RetainedSessionHistoryBytes = 8 * 1024 * 1024;
    private const string SessionHistoryRotationNotice =
        "\n[SESSION HISTORY TRUNCATED: older session history discarded to enforce the diagnostic storage quota. Newer raw provider output may still contain secrets.]\n";

    // The caller holds SessionHistorySync; the small limit arguments allow the
    // real file-window algorithm to be tested without writing tens of megabytes.
    internal static void AppendBoundedSessionHistory(string FilePath, string Data, int MaxBytes, int RetainBytes) {
        if (MaxBytes < 1024 || RetainBytes < 0 || RetainBytes >= MaxBytes) {
            throw new ArgumentOutOfRangeException(nameof(MaxBytes));
        }
        byte[] notice = new UTF8Encoding(false).GetBytes(SessionHistoryRotationNotice);
        int maxEntry = MaxBytes - RetainBytes - notice.Length;
        if (maxEntry <= notice.Length) throw new ArgumentOutOfRangeException(nameof(RetainBytes));
        byte[] entry = new UTF8Encoding(false).GetBytes(Data);
        if (entry.Length > maxEntry) {
            // Even one hostile input cannot exceed the documented cap.
            int start = entry.Length - (maxEntry - notice.Length);
            while (start < entry.Length && (entry[start] & 0xC0) == 0x80) start++;
            byte[] suffix = new byte[entry.Length - start];
            Buffer.BlockCopy(entry, start, suffix, 0, suffix.Length);
            byte[] bounded = new byte[notice.Length + suffix.Length];
            Buffer.BlockCopy(notice, 0, bounded, 0, notice.Length);
            Buffer.BlockCopy(suffix, 0, bounded, notice.Length, suffix.Length);
            entry = bounded;
        }

        using FileStream stream = new(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (stream.Length + entry.Length > MaxBytes) {
            // Reclaim the oldest bytes in-place; do not create an additional
            // recoverable temp copy of potentially secret unredacted diagnostics.
            int keep = (int)Math.Min(stream.Length, RetainBytes);
            byte[] tail = new byte[keep];
            stream.Seek(-keep, SeekOrigin.End);
            int offset = 0;
            while (offset < keep) {
                int read = stream.Read(tail, offset, keep - offset);
                if (read <= 0) throw new IOException("Session-history retention read was incomplete.");
                offset += read;
            }
            int utf8Boundary = 0;
            while (utf8Boundary < keep && (tail[utf8Boundary] & 0xC0) == 0x80) utf8Boundary++;
            stream.Position = 0;
            stream.SetLength(0);
            stream.Write(notice, 0, notice.Length);
            stream.Write(tail, utf8Boundary, keep - utf8Boundary);
        }
        stream.Seek(0, SeekOrigin.End);
        stream.Write(entry, 0, entry.Length);
    }

    private static void InitializeSessionHistory() {
        lock (SessionHistorySync) {
            try {
                File.WriteAllText(SessionHistoryFilePath,
                    $"youtube-dl-gui session history started {DateTime.Now:O}{Environment.NewLine}{RawProviderDiagnosticWarning}{Environment.NewLine}",
                    new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static void WriteSessionHistory(string Channel, string Message) {
        if (Message is null) return;
        lock (SessionHistorySync) {
            try {
                AppendBoundedSessionHistory(SessionHistoryFilePath,
                    $"[{DateTime.Now:yyyy/MM/dd HH:mm:ss.fff}] [{Channel}] {Message}{Environment.NewLine}",
                    MaxSessionHistoryBytes, RetainedSessionHistoryBytes);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static void WriteRawProviderHistory(bool StandardOutput, string Data) {
        if (string.IsNullOrEmpty(Data)) return;
        WriteSessionHistory(StandardOutput ? "RAW-PROVIDER-STDOUT" : "RAW-PROVIDER-STDERR", Data);
    }

    internal static void WriteQueueHistory(string Action, string Value) {
        WriteSessionHistory("QUEUE", $"{Action}: {RedactDiagnosticValue(Value ?? string.Empty)}");
    }

    internal static bool ExportSessionHistory(string DestinationPath) {
        if (DestinationPath.IsNullEmptyWhitespace()) return false;
        lock (SessionHistorySync) {
            try {
                string Source = Path.GetFullPath(SessionHistoryFilePath);
                string Destination = Path.GetFullPath(DestinationPath);
                if (Source.Equals(Destination, StringComparison.OrdinalIgnoreCase)) return true;
                File.Copy(Source, Destination, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) {
                return false;
            }
        }
    }

    internal static string RedactDiagnosticValue(string Value) {
        if (string.IsNullOrWhiteSpace(Value)
        || !Uri.TryCreate(Value, UriKind.Absolute, out Uri Parsed)
        || (Parsed.Scheme != Uri.UriSchemeHttp && Parsed.Scheme != Uri.UriSchemeHttps)) {
            return Value;
        }

        StringBuilder Result = new();
        Result.Append(Parsed.Scheme).Append("://");
        if (Parsed.HostNameType == UriHostNameType.IPv6) Result.Append('[').Append(Parsed.Host).Append(']');
        else Result.Append(Parsed.Host);
        if (!Parsed.IsDefaultPort) Result.Append(':').Append(Parsed.Port);
        Result.Append(Parsed.AbsolutePath);

        string Query = Parsed.Query.TrimStart('?');
        if (Query.Length > 0) {
            Result.Append('?');
            string[] Parts = Query.Split('&');
            for (int i = 0; i < Parts.Length; i++) {
                if (i > 0) Result.Append('&');
                string Part = Parts[i];
                int EqualsIndex = Part.IndexOf('=');
                string EncodedKey = EqualsIndex >= 0 ? Part[..EqualsIndex] : Part;
                string Key;
                try { Key = Uri.UnescapeDataString(EncodedKey.Replace("+", " ")); }
                catch (UriFormatException) { Key = EncodedKey; }
                if (IsSensitiveDiagnosticKey(Key)) {
                    Result.Append(EncodedKey).Append("=[REDACTED]");
                }
                else {
                    Result.Append(Part);
                }
            }
        }

        if (!string.IsNullOrEmpty(Parsed.Fragment)) Result.Append("#[REDACTED]");
        if (!string.IsNullOrEmpty(Parsed.UserInfo)) Result.Append(" [authority-credentials=[REDACTED]]");
        return Result.ToString();
    }

    private static bool IsSensitiveDiagnosticKey(string Key) {
        string Normalized = new(Key.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        return Normalized is "token" or "accesstoken" or "refreshtoken"
            or "apikey" or "key" or "auth" or "authorization"
            or "sig" or "signature" or "password" or "passwd"
            or "pass" or "secret" or "session" or "sessionid"
            or "cookie" or "credential" or "credentials"
            || Normalized.EndsWith("token", StringComparison.Ordinal)
            || Normalized.EndsWith("secret", StringComparison.Ordinal)
            || Normalized.EndsWith("signature", StringComparison.Ordinal);
    }

    /// <summary>
    /// Writes a message to the log.
    /// </summary>
    /// <param name="message">The message to be sent to the log.</param>
    //[DebuggerStepThrough]
    public static void Write(string message) {
        WriteSessionHistory("LOG", message);
        Debug.Print(message);
        if (LogFormUsable) {
            LogForm.Append(message);
        }
    }

    /// <summary>
    /// Writes a message to the log, not including date/time of the message.
    /// </summary>
    /// <param name="message">The message to be sent to the log.</param>
    [DebuggerStepThrough]
    public static void WriteNoDate(string message) {
        WriteSessionHistory("LOG", message);
        Debug.Print(message);
        if (LogFormUsable) {
            LogForm.AppendNoDate(message);
        }
    }

    /// <summary>
    /// Writes a message to the console, and does not include a date/time of the message.
    /// </summary>
    /// <param name="message">The message to be sent to the console.</param>
    [DebuggerStepThrough]
    public static void WriteToConsole(string message) {
        WriteSessionHistory("CONSOLE", message);
        Console.WriteLine(message);
    }
    #endregion

    #region Exception handling
    /// <summary>
    /// Reports an exception to the user and logs it to the application.
    /// </summary>
    /// <param name="ReceivedException">The receieved exception that will be reported.</param>
    /// <returns>The <see cref="DialogResult"/> of the displayed exception form.</returns>
    public static DialogResult ReportException(Exception ReceivedException) {
        // Gets the time this gets called for reporting the exception time.
        DateTime ExceptionTime = DateTime.Now;

        // Create the exception info class with data relating to the exception and next actions.
        ExceptionInfo ExceptionData = new(ReceivedException, null) {
            AllowRetry = false,
            CustomDescription = null,
            ExceptionTime = ExceptionTime,
            ExtraMessage = null,
            FromLanguage = false,
            SkipDwmComposition = false,
            ExceptionType = ExceptionType.Caught
        };

        // Returns the exception forms dialog result.
        return DisplayException(ExceptionData, AllowWritingToFile);
    }

    /// <summary>
    /// Reports an exception to the user and logs it to the application.
    /// </summary>
    /// <param name="ReceivedException">The receieved exception that will be reported.</param>
    /// <param name="ExtraInfo">Optional extra information regarding the error.</param>
    /// <returns>The <see cref="DialogResult"/> of the displayed exception form.</returns>
    public static DialogResult ReportException(Exception ReceivedException, object? ExtraInfo) {
        // Gets the time this gets called for reporting the exception time.
        DateTime ExceptionTime = DateTime.Now;

        // Create the exception info class with data relating to the exception and next actions.
        ExceptionInfo ExceptionData = new(ReceivedException, ExtraInfo) {
            AllowRetry = false,
            CustomDescription = null,
            ExceptionTime = ExceptionTime,
            ExtraMessage = null,
            FromLanguage = false,
            SkipDwmComposition = false,
            ExceptionType = ExceptionType.Caught
        };

        // Returns the exception forms dialog result.
        return DisplayException(ExceptionData, AllowWritingToFile);
    }

    /// <summary>
    /// Reports an exception that can be retried to the user, and logs it to the application.
    /// </summary>
    /// <param name="ReceivedException">The receieved exception that will be reported.</param>
    /// <returns>The <see cref="DialogResult"/> of the displayed exception form.</returns>
    public static DialogResult ReportRetriableException(Exception ReceivedException) {
        // Gets the time this gets called for reporting the exception time.
        DateTime ExceptionTime = DateTime.Now;

        // Create the exception info class with data relating to the exception and next actions.
        ExceptionInfo ExceptionData = new(ReceivedException, null) {
            AllowRetry = true,
            CustomDescription = null,
            ExceptionTime = ExceptionTime,
            ExtraMessage = null,
            FromLanguage = false,
            SkipDwmComposition = false,
            ExceptionType = ExceptionType.Caught
        };

        // Returns the exception forms dialog result.
        return DisplayException(ExceptionData, AllowWritingToFile);
    }

    /// <summary>
    /// Reports an exception that can be retried to the user, and logs it to the application.
    /// </summary>
    /// <param name="ReceivedException">The receieved exception that will be reported.</param>
    /// <param name="ExtraInfo">Optional extra information regarding the error.</param>
    /// <returns>The <see cref="DialogResult"/> of the displayed exception form.</returns>
    public static DialogResult ReportRetriableException(Exception ReceivedException, object? ExtraInfo) {
        // Gets the time this gets called for reporting the exception time.
        DateTime ExceptionTime = DateTime.Now;

        // Create the exception info class with data relating to the exception and next actions.
        ExceptionInfo ExceptionData = new(ReceivedException, ExtraInfo) {
            AllowRetry = true,
            CustomDescription = null,
            ExceptionTime = ExceptionTime,
            ExtraMessage = null,
            FromLanguage = false,
            SkipDwmComposition = false,
            ExceptionType = ExceptionType.Caught
        };

        // Returns the exception forms dialog result.
        return DisplayException(ExceptionData, AllowWritingToFile);
    }

    /// <summary>
    /// Reports an exception that occurs when language data is being changed.
    /// </summary>
    /// <param name="ReceivedException">The receieved exception that will be reported.</param>
    /// <param name="CanRetry">Whether the problematic issue can be retried.</param>
    /// <returns>The <see cref="DialogResult"/> of the displayed exception form.</returns>
    public static DialogResult ReportLanguageException(Exception ReceivedException, bool CanRetry) {
        // Gets the time this gets called for reporting the exception time.
        DateTime ExceptionTime = DateTime.Now;

        // Create the exception info class with data relating to the exception and next actions.
        ExceptionInfo ExceptionData = new(ReceivedException, null) {
            AllowRetry = CanRetry,
            CustomDescription = null,
            ExceptionTime = ExceptionTime,
            ExtraMessage = null,
            FromLanguage = true,
            SkipDwmComposition = false,
            ExceptionType = ExceptionType.Caught
        };

        // Returns the exception forms dialog result.
        return DisplayException(ExceptionData, AllowWritingToFile);
    }

    /// <summary>
    /// Reports an exception that occurs when language data is being changed.
    /// </summary>
    /// <param name="ReceivedException">The receieved exception that will be reported.</param>
    /// <param name="CanRetry">Whether the problematic issue can be retried.</param>
    /// <param name="ExtraInfo">Optional extra information regarding the error.</param>
    /// <returns>The <see cref="DialogResult"/> of the displayed exception form.</returns>
    public static DialogResult ReportLanguageException(Exception ReceivedException, bool CanRetry, object? ExtraInfo) {
        // Gets the time this gets called for reporting the exception time.
        DateTime ExceptionTime = DateTime.Now;

        // Create the exception info class with data relating to the exception and next actions.
        ExceptionInfo ExceptionData = new(ReceivedException, ExtraInfo) {
            AllowRetry = CanRetry,
            CustomDescription = null,
            ExceptionTime = ExceptionTime,
            ExtraMessage = null,
            FromLanguage = true,
            SkipDwmComposition = false,
            ExceptionType = ExceptionType.Caught
        };

        // Returns the exception forms dialog result.
        return DisplayException(ExceptionData, AllowWritingToFile);
    }

    /// <summary>
    /// Displays an exception dialog.
    /// </summary>
    /// <param name="ReceivedException">The <see cref="ExceptionInfo"/> instance.</param>
    /// <param name="CanWriteToFile">Whether to write the exception to a file.</param>
    /// <returns>The <see cref="DialogResult"/> of the displayed exception form.</returns>
    private static bool ShouldSuppressException(ExceptionInfo exception) =>
        Errors.suppressErrors && !exception.AllowRetry && exception.ExceptionType != ExceptionType.Unhandled;

    private static void ReportGlobalException(ExceptionInfo exception) {
        // Never recursively display errors from the global reporter itself.
        if (Interlocked.Exchange(ref ReportingGlobalException, 1) != 0) return;
        try {
            DisplayException(exception, AllowWritingToFile);
        }
        catch (Exception reporterFailure) {
            try { Console.Error.WriteLine("Global exception reporting failed: " + reporterFailure.GetType().Name); }
            catch { }
            if (exception.ExceptionType == ExceptionType.Unhandled) {
                try { WinMsg.Show("An unrecoverable application error occurred. The application must exit.",
                    Language.ApplicationName, MessageBoxButtons.OK, MessageBoxIcon.Error); }
                catch { }
            }
        }
        finally {
            Interlocked.Exchange(ref ReportingGlobalException, 0);
        }
    }

    private static DialogResult DisplayException(ExceptionInfo ReceivedException, bool CanWriteToFile) {
        // Write it to the log, excluding the date.
        WriteNoDate($"[{ReceivedException.ExceptionTime:yyyy/MM/dd HH:mm:ss.fff}] An {ReceivedException.Exception.GetType().Name} occurred.");

        // Adds the exception to the log form.
        AddExceptionToLog(ReceivedException);

        // Suppression retains its documented override of ordinary error-file
        // logging. Fatal errors and retriable operations must remain visible.
        if (ShouldSuppressException(ReceivedException))
            return DialogResult.None;

        // Persist before showing the dialog, including a terminating error.
        if (CanWriteToFile)
            WriteToFile(ReceivedException);

        using frmException NewException = new(ReceivedException);
        return NewException.ShowDialog(Form.ActiveForm);
    }

    /// <summary>
    /// Adds an exception to the log form.
    /// </summary>
    /// <param name="ReceivedException">The <see cref="Exception"/> receieved.</param>
    private static void AddExceptionToLog(ExceptionInfo ReceivedException) {
        if (LogEnabled)
            LogForm?.AddException(ReceivedException);
    }

    /// <summary>
    /// Writes an exception to a file.
    /// </summary>
    /// <param name="ReceivedException">The <see cref="ExceptionInfo"/> instance.</param>
    private static void WriteToFile(ExceptionInfo ReceivedException) {
        if (AllowWritingToFile) {
            bool RetrySaving = true;
            do {
                try {
                    lock (ErrorFileSync) {
                        string destination = Path.Combine(Environment.CurrentDirectory, "error.log");
                        string stage = Path.Combine(Environment.CurrentDirectory, Guid.NewGuid().ToString("N") + ".error.tmp");
                        bool own = false;
                        try {
                            using (FileStream file = new(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                                own = true;
                                using (StreamWriter writer = new(file, new System.Text.UTF8Encoding(false), 4096, true)) {
                                    writer.Write(ReceivedException.Exception.ToString());
                                    writer.Flush();
                                }
                                file.Flush(true);
                            }
                            if (File.Exists(destination)) File.Replace(stage, destination, null);
                            else File.Move(stage, destination);
                            own = false;
                        }
                        finally {
                            if (own) File.Delete(stage);
                        }
                    }
                    return;
                }
                catch (Exception SaveException) {
                    if (Volatile.Read(ref ReportingGlobalException) != 0) {
                        // A failed crash-log write must not produce another
                        // recursive/retriable exception dialog.
                        try { Console.Error.WriteLine("Could not save error.log: " + SaveException.Message); }
                        catch { }
                        return;
                    }
                    if (DisplayException(new(SaveException) { AllowRetry = true }, false) != DialogResult.Retry) {
                        RetrySaving = false;
                    }
                }
            } while (RetrySaving);
        }
    }
    #endregion

    #region Message box
    /// <summary>
    /// Displays a message dialog with a pre-defined caption.
    /// </summary>
    /// <param name="Message">The message that will be displayed in the dialog.</param>
    /// <returns>The dialog result of the message box.</returns>
    public static DialogResult MessageBox(
        string Message) => WinMsg.Show(Form.ActiveForm, Message, Language.ApplicationName);

    /// <summary>
    /// Displays a message dialog with a pre-defined caption.
    /// </summary>
    /// <param name="Message">The message that will be displayed in the dialog.</param>
    /// <param name="Buttons">The buttons that will appear within the dialog.</param>
    /// <returns>The dialog result of the message box.</returns>
    public static DialogResult MessageBox(
        string Message,
        MessageBoxButtons Buttons = MessageBoxButtons.OK) => WinMsg.Show(Form.ActiveForm, Message, Language.ApplicationName, Buttons);

    /// <summary>
    /// Displays a message dialog with a pre-defined caption.
    /// </summary>
    /// <param name="Message">The message that will be displayed in the dialog.</param>
    /// <param name="Buttons">The buttons that will appear within the dialog.</param>
    /// <param name="Icon">The icon that will appear before the message in the dialog.</param>
    /// <returns>The dialog result of the message box.</returns>
    public static DialogResult MessageBox(
        string Message,
        MessageBoxButtons Buttons,
        MessageBoxIcon Icon) => WinMsg.Show(Form.ActiveForm, Message, Language.ApplicationName, Buttons, Icon);

    /// <summary>
    /// Displays a message dialog with a pre-defined caption.
    /// </summary>
    /// <param name="Message">The message that will be displayed in the dialog.</param>
    /// <param name="Buttons">The buttons that will appear within the dialog.</param>
    /// <param name="DefaultButton">The default button that will be focused when the dialog appears.</param>
    /// <returns>The dialog result of the message box.</returns>
    public static DialogResult MessageBox(
        string Message,
        MessageBoxButtons Buttons,
        MessageBoxDefaultButton DefaultButton) => WinMsg.Show(Form.ActiveForm, Message, Language.ApplicationName, Buttons, MessageBoxIcon.None, DefaultButton);

    /// <summary>
    /// Displays a message dialog with a pre-defined caption.
    /// </summary>
    /// <param name="Message">The message that will be displayed in the dialog.</param>
    /// <param name="Buttons">The buttons that will appear within the dialog.</param>
    /// <param name="Icon">The icon that will appear before the message in the dialog.</param>
    /// <param name="DefaultButton">The default button that will be focused when the dialog appears.</param>
    /// <returns>The dialog result of the message box.</returns>
    public static DialogResult MessageBox(
        string Message,
        MessageBoxButtons Buttons,
        MessageBoxIcon Icon,
        MessageBoxDefaultButton DefaultButton) => WinMsg.Show(Form.ActiveForm, Message, Language.ApplicationName, Buttons, Icon, DefaultButton);
    #endregion
}
