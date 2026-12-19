using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static partial class AuditRegression {
    private sealed class DownloadHistoryFixture : IDisposable {
        private readonly Type downloads;
        private readonly Type history;
        private readonly object snapshot;
        private readonly string oldDownloadPath;
        private readonly string oldFileNameSchema;
        private readonly int oldYtdlType;
        private readonly string oldKnownFileNameSchemas;
        public readonly string Root;

        private bool disposed;

        public DownloadHistoryFixture(bool createRoot, Action afterFirstMutation = null) {
            downloads = T("youtube_dl_gui.Downloads");
            history = T("youtube_dl_gui.DownloadHistory");
            snapshot = Call(history, null, "CaptureSettings");
            oldDownloadPath = (string)downloads.GetProperty("downloadPath", All).GetValue(null, null);
            oldFileNameSchema = (string)downloads.GetProperty("fileNameSchema", All).GetValue(null, null);
            oldYtdlType = (int)downloads.GetProperty("YtdlType", All).GetValue(null, null);
            oldKnownFileNameSchemas = (string)history.GetField("fKnownFileNameSchemas", All).GetValue(null);

            Root = Path.Combine(Environment.CurrentDirectory, "download-history-" + Guid.NewGuid().ToString("N"));
            try {
                if (createRoot) Directory.CreateDirectory(Root);
                Set(downloads, null, "downloadPath", Root);
                if (afterFirstMutation != null) afterFirstMutation();
                Set(downloads, null, "fileNameSchema", "%(title)s-%(id)s.%(ext)s");
                Set(downloads, null, "YtdlType", 0); // yt-dlp
    
                history.GetField("fSettingsCommitPending", All).SetValue(null, false);
                history.GetField("fEnabled", All).SetValue(null, false);
                history.GetField("fArchivePath", All).SetValue(null, string.Empty);
                history.GetField("fKeepBackup", All).SetValue(null, true);
                history.GetField("fFailIfUnavailable", All).SetValue(null, true);
                history.GetField("fEverEnabled", All).SetValue(null, false);
                history.GetField("fNeedsReconciliation", All).SetValue(null, false);
                history.GetField("fBoundLibraryRoot", All).SetValue(null, string.Empty);
                history.GetField("fBoundArchivePath", All).SetValue(null, string.Empty);
                history.GetField("fInventoryRoots", All).SetValue(null, string.Empty);
                history.GetField("fKnownFileNameSchemas", All).SetValue(null, string.Empty);
                history.GetField("PreparedKey", All).SetValue(null, null);
            }
            catch (Exception setupError) {
                try { Dispose(); }
                catch (Exception restoreError) {
                    throw new AggregateException("Fixture setup and rollback both failed.", setupError, restoreError);
                }
                throw;
            }
        }

        public string Archive { get { return Path.Combine(Root, "yt-dlp-archive.txt"); } }
        public Type History { get { return history; } }
        public Type Downloads { get { return downloads; } }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            var failures = new List<Exception>();
            Action<Action> restore = action => {
                try { action(); } catch (Exception ex) { failures.Add(ex); }
            };
            restore(() => Call(history, null, "RestoreSettings", snapshot));
            restore(() => Set(downloads, null, "downloadPath", oldDownloadPath));
            restore(() => Set(downloads, null, "fileNameSchema", oldFileNameSchema));
            restore(() => Set(downloads, null, "YtdlType", oldYtdlType));
            restore(() => history.GetField("fKnownFileNameSchemas", All).SetValue(null, oldKnownFileNameSchemas));
            restore(() => { if (Directory.Exists(Root)) Directory.Delete(Root, true); });
            if (failures.Count != 0)
                throw new AggregateException("Download History fixture restoration failed.", failures);
        }
    }

    private static void DownloadHistoryFixtureCleanupFailuresAreNotHidden() {
        Type history = T("youtube_dl_gui.DownloadHistory"), downloads = T("youtube_dl_gui.Downloads");
        object knownGood = Call(history, null, "CaptureSettings");
        object priorRoot = downloads.GetProperty("downloadPath", All).GetValue(null, null);
        string before = HistoryIniSnapshot();
        string failedRoot = null;
        Throws<IOException>(() => new DownloadHistoryFixture(true, () => {
            failedRoot = (string)downloads.GetProperty("downloadPath", All).GetValue(null, null);
            throw new IOException("Injected fixture setup failure");
        }));
        Require(failedRoot != null && !Directory.Exists(failedRoot), "Failed fixture setup leaked its root");
        Equal(priorRoot, downloads.GetProperty("downloadPath", All).GetValue(null, null));
        Equal(before, HistoryIniSnapshot());

        try {
            // RestoreSettings rejects pending snapshots. Force this failure to
            // prove Dispose still restores the other settings and surfaces it.
            history.GetField("fSettingsCommitPending", All).SetValue(null, true);
            var fixture = new DownloadHistoryFixture(true);
            Throws<AggregateException>(() => fixture.Dispose());
            Require(!Directory.Exists(fixture.Root), "Restore failure prevented fixture cleanup");
            Equal(priorRoot, downloads.GetProperty("downloadPath", All).GetValue(null, null));
        }
        finally { Call(history, null, "RestoreSettings", knownGood); }
        Equal(before, HistoryIniSnapshot());
        using (var next = new DownloadHistoryFixture(true)) {
            Require(Directory.Exists(next.Root), "Subsequent fixture could not initialize");
        }
        Equal(priorRoot, downloads.GetProperty("downloadPath", All).GetValue(null, null));
        Equal(before, HistoryIniSnapshot());
    }

    private static string DownloadHistoryStateName(object report) {
        return Get(report, "State").ToString();
    }

    private static bool DownloadHistoryCanReconcile(object report) {
        return (bool)Get(report, "CanReconcile");
    }

    private static string[] DownloadHistoryArchiveLines(string path) {
        if (!File.Exists(path)) return new string[0];
        return File.ReadAllLines(path).Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
    }

    private static string DownloadHistoryWriteMedia(string root, string name) {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, "fixture", new UTF8Encoding(false));
        return path;
    }

    private static string DownloadHistoryWriteMediaWithInfo(string root, string name, string extractorKey, string id) {
        string media = DownloadHistoryWriteMedia(root, name);
        string stem = Path.Combine(Path.GetDirectoryName(media), Path.GetFileNameWithoutExtension(media));
        File.WriteAllText(stem + ".info.json", "{\"id\":\"" + id + "\",\"extractor_key\":\"" + extractorKey + "\"}", new UTF8Encoding(false));
        return media;
    }

    private static object DownloadHistoryReconcile(DownloadHistoryFixture fixture, string configuredArchive, bool allowMigration) {
        object report = Call(fixture.History, null, "ReconcileLibrary", configuredArchive, true, allowMigration);
        Equal("Healthy", DownloadHistoryStateName(report));
        return report;
    }

    private static object DownloadHistoryEnable(DownloadHistoryFixture fixture, string configuredArchive) {
        object report = DownloadHistoryReconcile(fixture, configuredArchive, true);
        Call(fixture.History, null, "CommitSettings", true, configuredArchive, true, report);
        Equal(true, fixture.History.GetProperty("Enabled", All).GetValue(null, null));
        return report;
    }

    private static bool DownloadHistoryArguments(Type history, string schema, string custom, out string arguments, out string error, out object execution) {
        object[] call = { schema, custom, null, null, null };
        bool result = (bool)Call(history, null, "TryGetArchiveArguments", call);
        arguments = (string)call[2];
        error = (string)call[3];
        execution = call[4];
        return result;
    }

    private static void DownloadHistoryNeverEnabledIsNoOp() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(false)) {
            Set(fixture.Downloads, null, "fileNameSchema", "%(title)s.%(ext)s");
            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s.%(ext)s", null, out arguments, out error, out execution));
            Equal(string.Empty, arguments);
            Equal(null, execution);
            Require(!Directory.Exists(fixture.Root), "Never-enabled Download History created the media library or archive");

            Set(fixture.Downloads, null, "fileNameSchema", "%(title)s-%(id)s.%(ext)s");
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Missing", DownloadHistoryStateName(analysis));
            Equal(true, DownloadHistoryCanReconcile(analysis));
            Require(!Directory.Exists(fixture.Root), "Dry-run validation created a new library directory");

            object reconciled = DownloadHistoryReconcile(fixture, string.Empty, true);
            Equal(0, Get(reconciled, "ArchiveEntries"));
            Require(Directory.Exists(fixture.Root), "Explicit reconciliation did not initialize a new default library directory");
            Require(File.Exists(fixture.Archive), "Explicit reconciliation did not create the initial archive");
        }
    }

    private static void DownloadHistoryTemplateAndArguments() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            Equal(true, Call(fixture.History, null, "HasRequiredIdTemplate", "%(uploader)s\\%(title)s-%(id)s.%(ext)s"));
            Equal(false, Call(fixture.History, null, "HasRequiredIdTemplate", "%(id)s\\%(title)s.%(ext)s"));
            Equal("%(uploader)s\\%(title)s-%(id)s.%(ext)s",
                Call(fixture.History, null, "AddRequiredIdTemplate", "%(uploader)s\\%(title)s.%(ext)s"));

            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            Require(arguments.Contains("--download-archive \"" + fixture.Archive + "\""), "Native archive path was not generated");
            Require(arguments.Contains("--no-break-on-existing"), "Safe collection traversal option was not generated");
            Require(arguments.IndexOf("--break-on-existing", StringComparison.Ordinal) < 0, "Unsafe break-on-existing was generated");
            Require(execution != null, "Protected arguments did not return an execution context");

            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "--download-archive=other.txt", out arguments, out error, out execution));
            Require(error.Contains("owns --download-archive"), "Conflicting custom archive argument was not rejected clearly");
            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "\"--download-archive\" \"other.txt\"", out arguments, out error, out execution));
            Require(error.Contains("owns --download-archive"), "Quoted custom archive option token bypassed native archive ownership");
            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "--break-on-existing", out arguments, out error, out execution));
            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "\"--break-on-existing\"", out arguments, out error, out execution));
            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "--break-per-input", out arguments, out error, out execution));
            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "\"--break-per-input\"", out arguments, out error, out execution));
            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s.%(ext)s", null, out arguments, out error, out execution));

            Set(fixture.Downloads, null, "YtdlType", 2); // youtube-dl, not yt-dlp
            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            Set(fixture.Downloads, null, "YtdlType", 0);
        }
    }


    private static void DownloadHistoryRequiresAuthoritativeMetadataForRebuild() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            Require(arguments.Contains("--write-info-json"),
                "Protected arguments did not force authoritative per-media info JSON for total-loss recovery");

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--write-info-json", out arguments, out error, out execution));
            Require(arguments.Contains("--write-info-json"),
                "Compatible explicit info JSON request disturbed protected metadata retention");

            foreach (string custom in new[] {
                "--no-write-info-json",
                "--no-write-info"
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    custom, out arguments, out error, out execution));
                Require(error.IndexOf("info", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("metadata", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("rebuild", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Conflicting metadata-disable option was not rejected clearly: " + custom);
                Equal(null, execution);
            }

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--no-write-info-json", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRequiresRecoverableMediaExtensionTemplate() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string unsafeSchema in new[] {
                "%(title)s-%(id)s.txt",
                "%(title)s-%(id)s",
                "%(title)s-%(id)s.%%(ext)s",
                "%(title)s-%(id)s.%(ext)s.backup"
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, unsafeSchema, null,
                    out arguments, out error, out execution));
                Require(error.IndexOf("extension", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("%(ext)s", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("rebuild", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Unrecoverable media-extension schema was rejected without an actionable explanation: " + unsafeSchema);
                Equal(null, execution);
            }

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                null, out arguments, out error, out execution));

            object extended = New("youtube_dl_gui.ExtendedMediaDetails", "https://www.youtube.com/watch?v=9qFjkwAElDs");
            Set(extended.GetType(), extended, "FileNameSchema", "%(title)s-%(id)s");
            Set(extended.GetType(), extended, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
            Set(extended.GetType(), extended, "CustomArguments", "--skip-download");
            Require((bool)Call(extended.GetType(), extended, "GenerateArguments"),
                "Extended downloader no longer normalizes its effective schema to terminal .%(ext)s before protected validation");
            Require(((string)Get(extended, "Arguments")).Contains("%(title)s-%(id)s.%(ext)s"),
                "Extended downloader protected output did not retain its historical terminal extension normalization");

            object prepared = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Healthy", DownloadHistoryStateName(prepared));
            Set(fixture.Downloads, null, "fileNameSchema", "%(title)s-%(id)s.txt");
            Throws<InvalidOperationException>(() =>
                Call(fixture.History, null, "CommitSettings", true, string.Empty, true, prepared));
            Set(fixture.Downloads, null, "fileNameSchema", "%(title)s-%(id)s.%(ext)s");

            string sourceRoot = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
            string settingsSource = File.ReadAllText(Path.Combine(sourceRoot, "youtube-dl-gui", "Forms", "frmSettings.cs"));
            string historyDialogSource = File.ReadAllText(Path.Combine(sourceRoot, "youtube-dl-gui", "Forms", "frmDownloadHistory.cs"));
            Require(settingsSource.Contains("DownloadHistory.HasRequiredExtensionTemplate"),
                "Parent Settings does not enforce the protected terminal media-extension template");
            Require(historyDialogSource.Contains("DownloadHistory.HasRequiredExtensionTemplate"),
                "Download History dialog does not enforce the protected terminal media-extension template");

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.txt",
                null, out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRequiresCaseExactRecoveryTemplateKeys() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            Equal(false, Call(fixture.History, null, "HasRequiredIdTemplate",
                "%(title)s-%(ID)s.%(ext)s"));
            Equal(false, Call(fixture.History, null, "HasRequiredExtensionTemplate",
                "%(title)s-%(id)s.%(EXT)s"));

            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            foreach (string unsafeSchema in new[] {
                "%(title)s-%(ID)s.%(ext)s",
                "%(title)s-%(id)s.%(EXT)s",
                "%(title)s-%(ID)s.%(EXT)s"
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, unsafeSchema, null,
                    out arguments, out error, out execution));
                Require(error.IndexOf("%(id)s", StringComparison.Ordinal) >= 0 ||
                        error.IndexOf("%(ext)s", StringComparison.Ordinal) >= 0 ||
                        error.IndexOf("filename", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("extension", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Case-mismatched recovery template key was rejected without an actionable explanation: " + unsafeSchema);
                Equal(null, execution);
            }

            string invalidHistoricalSchema = "%(title)s-%(ID)s.%(ext)s";
            FieldInfo knownSchemas = fixture.History.GetField("fKnownFileNameSchemas", All);
            knownSchemas.SetValue(null,
                "v2:" + Convert.ToBase64String(new UTF8Encoding(false).GetBytes(invalidHistoricalSchema)));
            string validSchema = "%(title)s-%(id)s.%(ext)s";
            Equal(true, DownloadHistoryArguments(fixture.History, validSchema,
                null, out arguments, out error, out execution));
            string encodedValidSchema = Convert.ToBase64String(new UTF8Encoding(false).GetBytes(validSchema));
            string persistedSchemas = (string)knownSchemas.GetValue(null);
            Require(persistedSchemas.Split('|').Contains(encodedValidSchema),
                "An invalid historical case variant suppressed persistence of the valid case-exact protected schema");

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(ID)s.%(EXT)s",
                null, out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            const string id = "aB_Cd-Ef123";
            File.WriteAllText(fixture.Archive, "youtube " + id + Environment.NewLine, new UTF8Encoding(false));
            DownloadHistoryWriteMedia(fixture.Root, id + ".mp4");
            string invalidHistoricalSchema = "%(ID)s.%(ext)s";
            fixture.History.GetField("fKnownFileNameSchemas", All).SetValue(null,
                "v2:" + Convert.ToBase64String(new UTF8Encoding(false).GetBytes(invalidHistoricalSchema)));

            object rebuilt = Call(fixture.History, null, "RebuildLibrary",
                fixture.Archive, false, false, string.Empty);
            Equal("Unsafe", DownloadHistoryStateName(rebuilt));
            Equal(1, Get(rebuilt, "CompletedMedia"));
            Equal(0, Get(rebuilt, "FilenameRecovered"));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
        }
    }

    private static void DownloadHistoryValidationExplainsMissingExtensionTemplate() {
        string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
        string dialogSource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Forms", "frmDownloadHistory.cs"));
        int start = dialogSource.IndexOf("private async void ValidateArchive()", StringComparison.Ordinal);
        int end = dialogSource.IndexOf("private async void RebuildArchive()", start, StringComparison.Ordinal);
        Require(start >= 0 && end > start, "Could not inspect Download History validation messaging");
        string validationSource = dialogSource.Substring(start, end - start);
        Require(validationSource.Contains("%(id)s") && validationSource.Contains("%(ext)s"),
            "Validate Archive does not explain both protected filename recovery requirements after rejecting the candidate schema");
    }

    private static void DownloadHistoryManagementUsesYtDlpArchivePathExpansion() {
        string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
        string dialogSource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Forms", "frmDownloadHistory.cs"));

        int browseStart = dialogSource.IndexOf("private void BrowseArchive(", StringComparison.Ordinal);
        Require(browseStart >= 0, "Could not inspect archive Browse path handling");
        int browseEnd = dialogSource.IndexOf("private bool TryGetCandidate(", browseStart, StringComparison.Ordinal);
        Require(browseEnd > browseStart, "Could not inspect archive Browse path handling");
        string browseSource = dialogSource.Substring(browseStart, browseEnd - browseStart);

        int openStart = dialogSource.IndexOf("private void OpenLocation(", StringComparison.Ordinal);
        Require(openStart >= 0, "Could not inspect Open Location path handling");
        int openEnd = dialogSource.IndexOf("private void ResetHistory(", openStart, StringComparison.Ordinal);
        Require(openEnd > openStart, "Could not inspect Open Location path handling");
        string openSource = dialogSource.Substring(openStart, openEnd - openStart);

        int resetStart = openEnd;
        int resetEnd = dialogSource.IndexOf("private async void SaveAndClose(", resetStart, StringComparison.Ordinal);
        Require(resetEnd > resetStart, "Could not inspect Reset History path handling");
        string resetSource = dialogSource.Substring(resetStart, resetEnd - resetStart);

        foreach (string source in new[] { browseSource, openSource, resetSource }) {
            Require(source.Contains("DownloadHistory.ResolveYtDlpDirectPath"),
                "Archive management UI does not use yt-dlp-compatible direct-path expansion");
            Require(!source.Contains("Environment.ExpandEnvironmentVariables"),
                "Archive management UI still uses .NET-only environment expansion for a provider path");
        }
    }

    private static void DownloadHistoryHonorsEscapedIdTemplateSemantics() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            Equal(true, Call(fixture.History, null, "HasRequiredIdTemplate", "%(title)s-%(id)s.%(ext)s"));
            Equal(false, Call(fixture.History, null, "HasRequiredIdTemplate", "%(title)s-%%(id)s.%(ext)s"));
            Equal(false, Call(fixture.History, null, "HasRequiredIdTemplate", "%(title)s-%%%%(id)s.%(ext)s"));
            Equal(true, Call(fixture.History, null, "HasRequiredIdTemplate", "%%%(id)s.%(ext)s"));

            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%%(id)s.%(ext)s", null, out arguments, out error, out execution));
            Require(error.IndexOf("%(id)s", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    error.IndexOf("filename", StringComparison.OrdinalIgnoreCase) >= 0,
                "Escaped literal ID token was rejected without identifying the filename-ID requirement");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            const string id = "aB_Cd-Ef123";
            string archive = Path.Combine(fixture.Root, "escaped-schema-history.txt");
            File.WriteAllText(archive, "youtube " + id + Environment.NewLine, new UTF8Encoding(false));
            DownloadHistoryWriteMedia(fixture.Root, "%" + id + ".mp4");
            string oddRunSchema = "%%%(id)s.%(ext)s";
            fixture.History.GetField("fKnownFileNameSchemas", All).SetValue(null,
                "v2:" + Convert.ToBase64String(new UTF8Encoding(false).GetBytes(oddRunSchema)));

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", archive, false, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(1, Get(rebuilt, "CompletedMedia"));
            Equal(1, Get(rebuilt, "FilenameRecovered"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
        }
    }

    private static void DownloadHistoryRejectsParentTraversalFilenameSchemas() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string schema in new[] {
                "..\\outside\\%(id)s.%(ext)s",
                "../outside/%(id)s.%(ext)s",
                "creator\\..\\outside\\%(id)s.%(ext)s",
                "%(uploader)s\\%(id)s.%(ext)s",
                ".%(uploader)s\\%(id)s.%(ext)s",
                "..%(uploader)s\\%(id)s.%(ext)s",
                "creator-%(uploader)s\\%(id)s.%(ext)s",
                "...%(uploader)s\\%(id)s.%(ext)s",
                "$YTDL_GUI_SCHEMA_ROOT\\%(id)s.%(ext)s",
                "$YTDL_GUI_SCHEMA_ROOT\\%(id)s.%(ext)s",
                "%YTDL_GUI_SCHEMA_ROOT%\\%(id)s.%(ext)s",
                "$YTDL_GUI_SCHEMA_ROOT-%(id)s.%(ext)s",
                "$$$YTDL_GUI_SCHEMA_ROOT\\%(id)s.%(ext)s"
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, schema, null, out arguments, out error, out execution));
                Require(error.IndexOf("parent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("path", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("directory", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("environment", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Potential parent traversal schema was not rejected clearly: " + schema);
                Equal(null, execution);
            }

            foreach (string schema in new[] {
                "creator\\series\\%(id)s.%(ext)s",
                "%%YTDL_GUI_SCHEMA_ROOT%\\%(id)s.%(ext)s"
            }) {
                Require(DownloadHistoryArguments(fixture.History, schema, null, out arguments, out error, out execution),
                    "Safe protected filename schema was rejected: " + schema + " :: " + error);
            }

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Require(DownloadHistoryArguments(fixture.History, "..\\outside\\%(id)s.%(ext)s",
                null, out arguments, out error, out execution),
                "Disabling Download History unexpectedly kept filename containment enforcement active: " + error);
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRejectsUnsafeProtectedFilenameSchemas() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            string[] unsafeSchemas = {
                "%(title)s-%(id)s\" --.%(ext)s",
                "%(title)s-%(id)s\r--.%(ext)s",
                "%(title)s-%(id)s\n--.%(ext)s",
                "%(title)s-%(id)s\t--.%(ext)s"
            };
            foreach (string schema in unsafeSchemas) {
                Equal(false, DownloadHistoryArguments(fixture.History, schema, null, out arguments, out error, out execution));
                Require(error.IndexOf("filename", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("schema", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Unsafe protected filename schema was not rejected clearly");
            }

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, unsafeSchemas[0], null, out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }


    private static void DownloadHistoryDisablesPlaylistConcatenationWhileProtected() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);

            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            Require(arguments.Contains("--concat-playlist never"),
                "Protected arguments do not disable yt-dlp's default multi-video playlist concatenation");
            Require(arguments.IndexOf("--no-break-on-existing", StringComparison.Ordinal) >= 0,
                "Playlist concat protection disturbed safe archive traversal arguments");

            foreach (string custom in new[] { "--concat-playlist always", "--concat-playlist=multi_video" }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(error.IndexOf("concat", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("concaten", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Conflicting custom playlist concatenation was not rejected clearly: " + custom);
            }
        }
    }

    private static void DownloadHistoryRejectsCustomArgumentsThatBreakProtection() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            string[] unsafeArguments = {
                "-o custom-%(title)s.%(ext)s",
                "-ocustom-%(id)s.%(ext)s",
                "--output=custom-%(id)s.%(ext)s",
                "-P elsewhere",
                "-Pelsewhere",
                "--paths=home:elsewhere",
                "--force-write-archive",
                "--force-write-download-archive",
                "--force-download-archive",
                "--force-write-a",
                "--force-write-d",
                "--force-d",
                "--no-part",
                "--trim-filenames 80",
                "--trim-file-names 80",
                "--break-per-in",
                "--download-arch legacy.txt",
                "-- https://example.invalid/video",
                "\"--\" https://example.invalid/video"
            };
            foreach (string custom in unsafeArguments) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(!string.IsNullOrEmpty(error), "Unsafe custom argument was rejected without an explanation: " + custom);
            }

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "--write-info-json --skip-download -p secret -O %(id)s", out arguments, out error, out execution));
            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "-o custom.%(ext)s --no-part --force-write-archive", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRejectsEmbeddedNullCustomArguments() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            string custom = "--proxy http://example.invalid" + '\0' + "--output escaped.%(ext)s";

            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                custom, out arguments, out error, out execution));
            Require(error.IndexOf("null", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    error.IndexOf("NUL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    error.IndexOf("control", StringComparison.OrdinalIgnoreCase) >= 0,
                "Embedded NUL custom argument was not rejected clearly");
            Equal(null, execution);

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                custom, out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRejectsUnbalancedCustomArgumentQuotes() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] {
                "--proxy \"http://example.invalid",
                "--proxy \"http://example.invalid\\\""
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(error.IndexOf("quote", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("argument", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Unbalanced custom quoting was not rejected clearly: " + custom);
                Equal(null, execution);
            }

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--proxy \"http://example.invalid/path?q=a b\"", out arguments, out error, out execution));
            Require(arguments.Contains("--download-archive"), "Balanced quoted custom value disturbed protected archive arguments");

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--proxy \"http://example.invalid", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRejectsPartialSectionDownloads() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] {
                "--download-sections \"*00:00:10-00:00:20\"",
                "--download-sections=\"*00:01:00-inf\""
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(error.IndexOf("section", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("partial", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("range", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Protected partial-section request was not rejected clearly: " + custom);
                Equal(null, execution);
            }

            object media = New("youtube_dl_gui.ExtendedMediaDetails", "https://www.youtube.com/watch?v=9qFjkwAElDs");
            Set(media.GetType(), media, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
            Set(media.GetType(), media, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Video"));
            object format = New("youtube_dl_gui.YoutubeDlSubdata+Format");
            Set(format.GetType(), format, "Identifier", "18");
            Set(format.GetType(), format, "Extension", "mp4");
            System.Windows.Forms.ListViewItem item = new System.Windows.Forms.ListViewItem();
            item.Tag = format;
            Set(media.GetType(), media, "SelectedVideoItem", item);
            Set(media.GetType(), media, "StartTime", Time(10, 0));

            Equal(false, Call(media.GetType(), media, "GenerateArguments"));
            Equal(null, Get(media, "DownloadHistoryExecution"));

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, Call(media.GetType(), media, "GenerateArguments"));
            Require(((string)Get(media, "Arguments")).Contains("--download-sections"),
                "Disabling Download History unexpectedly removed the existing partial-section behavior");
        }
    }

    private static void DownloadHistoryRejectsClusteredShortOutputOverrides() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] {
                "-qooutside-%(id)s.%(ext)s",
                "-qPelsewhere",
                "-sqooutside-%(id)s.%(ext)s",
                "-svPelsewhere"
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(error.IndexOf("output", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("path", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Clustered short output/path override was not rejected clearly: " + custom);
            }

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "-fbestvideo", out arguments, out error, out execution));
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "-qfbestvideo", out arguments, out error, out execution));
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "-uuserwitho", out arguments, out error, out execution));
        }
    }


    private static void DownloadHistoryRejectsSourceAndExtractorIdentityOverrides() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            string[] unsafeArguments = {
                "--load-info-json saved.info.json",
                "--load-info saved.info.json",
                "--use-extractors generic",
                "--use-extractor generic",
                "--ies generic",
                "--force-generic-extractor",
                "--force-generic-ext"
            };
            foreach (string custom in unsafeArguments) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(error.IndexOf("identity", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("extractor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("source", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Source/extractor identity override was not rejected clearly: " + custom);
            }

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            foreach (string custom in new[] {
                "--load-info-json saved.info.json",
                "--use-extractors generic",
                "--ies generic",
                "--force-generic-extractor"
            }) {
                Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Equal(string.Empty, arguments);
            }
        }
    }

    private static void DownloadHistoryRejectsMetadataIdentityRewrites() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            string[] unsafeArguments = {
                "--parse-metadata %(title)s:%(id)s",
                "--parse-met %(title)s:%(id)s",
                "--replace-in-metadata id old new",
                "--metadata-from-title %(id)s"
            };
            foreach (string custom in unsafeArguments) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(error.IndexOf("metadata", StringComparison.OrdinalIgnoreCase) >= 0, "Identity-changing metadata option was not rejected clearly: " + custom);
            }
            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "--parse-metadata %(title)s:%(id)s", out arguments, out error, out execution));
        }
    }

    private static void DownloadHistoryRejectsUnsafeExtensionCompatibility() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] {
                "--compat-options allow-unsafe-ext",
                "--compat-options=all",
                "--compat-options=-youtube-dl",
                "--compat-opt youtube-dl,allow-unsafe-ext"
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(error.IndexOf("extension", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("unsafe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("compat", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Unsafe extension compatibility was not rejected clearly: " + custom);
                Equal(null, execution);
            }

            foreach (string custom in new[] {
                "--compat-options -allow-unsafe-ext",
                "--compat-options youtube-dl",
                "--compat-options youtube-dlc",
                "--compat-options allow-unsafe-ext,-allow-unsafe-ext",
                "--compat-options all,-all"
            }) {
                Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(arguments.Contains("--compat-options -allow-unsafe-ext"),
                    "Protected suffix did not force unsafe extensions off: " + custom);
            }

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--compat-options allow-unsafe-ext", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRejectsArbitraryStateMutationHooks() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] {
                "--print-to-file \"youtube forged\" forged.txt",
                "--print-to-f \"youtube forged\" forged.txt",
                "--netrc-cmd \"echo credentials\"",
                "--netrc-cm \"echo credentials\""
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(error.IndexOf("write", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("command", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("state", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("hook", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Arbitrary mutation hook was not rejected clearly: " + custom);
                Equal(null, execution);
            }

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--print %(id)s", out arguments, out error, out execution));
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--netrc", out arguments, out error, out execution));

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--print-to-file \"youtube forged\" forged.txt --netrc-cmd \"echo credentials\"", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRejectsCookieWritebackCollisions() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string target in new[] { fixture.Archive, fixture.Archive + ".bak", fixture.Archive + ".lock" }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    "--cookies \"" + target + "\"", out arguments, out error, out execution));
                Require(error.IndexOf("cookie", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        (error.IndexOf("archive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         error.IndexOf("protected", StringComparison.OrdinalIgnoreCase) >= 0),
                    "Cookie writeback collision was not rejected clearly: " + target);
                Equal(null, execution);

                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    "--cookies=\"" + target + "\"", out arguments, out error, out execution));
                Equal(null, execution);
            }

            // Start from previously generated, unconsumed arguments. Both a
            // fresh request and a rejected regeneration must be fail-closed.
            foreach (string target in new[] { fixture.Archive, fixture.Archive + ".bak", fixture.Archive + ".lock" }) {
                Type authType = T("youtube_dl_gui.AuthenticationDetails");
                // The general reflection helper includes static constructors.
                // AuthenticationDetails has a static initializer and an instance
                // default constructor; bind the instance constructor explicitly.
                object authentication = authType.GetConstructor(Type.EmptyTypes).Invoke(new object[0]);
                Set(authType, authentication, "CookiesFile", target);
                using (IDisposable standard = (IDisposable)Download("https://www.youtube.com/watch?v=9qFjkwAElDs"))
                using (IDisposable extended = (IDisposable)New("youtube_dl_gui.ExtendedMediaDetails", "https://www.youtube.com/watch?v=9qFjkwAElDs")) {
                    var diagnostics = new List<string>();
                    Action<string> report = message => diagnostics.Add(message);
                    Set(extended.GetType(), extended, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
                    Set(extended.GetType(), extended, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
                    Set(extended.GetType(), extended, "CustomArguments", "--skip-download");

                    Equal(true, Call(standard.GetType(), standard, "GenerateArguments", report));
                    Require(Get(standard, "DownloadHistoryExecution") != null, "Standard positive control was not protected");
                    Equal(true, Call(extended.GetType(), extended, "GenerateArguments"));
                    Require(Get(extended, "DownloadHistoryExecution") != null, "Extended positive control was not protected");

                    diagnostics.Clear();
                    Set(standard.GetType(), standard, "Authentication", authentication);
                    Set(extended.GetType(), extended, "Authentication", authentication);
                    Equal(false, Call(standard.GetType(), standard, "GenerateArguments", report));
                    Equal(null, Get(standard, "DownloadHistoryExecution"));
                    Require(diagnostics.Any(message => message.IndexOf("cookie", StringComparison.OrdinalIgnoreCase) >= 0),
                        "Standard authentication collision was not reported");
                    Require(string.IsNullOrEmpty((string)Get(standard, "Arguments")), "Standard authentication collision retained executable arguments");
                    Require(string.IsNullOrEmpty((string)Get(standard, "ArgumentsCensored")), "Standard authentication collision retained stale display arguments");
                    Equal(false, Call(extended.GetType(), extended, "GenerateArguments"));
                    Equal(null, Get(extended, "DownloadHistoryExecution"));
                    Require(string.IsNullOrEmpty((string)Get(extended, "Arguments")), "Extended authentication collision retained executable arguments");
                    Require(string.IsNullOrEmpty((string)Get(extended, "ArgumentsCensored")), "Extended authentication collision retained stale display arguments");
                }
            }

            string safeCookies = Path.Combine(fixture.Root, "provider-cookies.txt");
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--cookies \"" + safeCookies + "\"", out arguments, out error, out execution));
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--cookies-from-browser firefox", out arguments, out error, out execution));

            MethodInfo validateAuthCookie = fixture.History.GetMethod("ValidateAuthenticationCookiePath", All);
            if (validateAuthCookie == null) throw new Exception("Missing protected authentication cookie-path validator");
            object[] collisionArgs = { fixture.Archive, execution, string.Empty };
            Equal(false, validateAuthCookie.Invoke(null, collisionArgs));
            Require(((string)collisionArgs[2]).IndexOf("cookie", StringComparison.OrdinalIgnoreCase) >= 0,
                "Authentication cookie collision helper did not return an actionable error");
            object[] safeArgs = { safeCookies, execution, string.Empty };
            Equal(true, validateAuthCookie.Invoke(null, safeArgs));

            string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
            string standardSource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Classes", "DataClasses", "DownloadInfo.cs"));
            string extendedSource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Classes", "DataClasses", "ExtendedMediaDetails.cs"));
            Require(standardSource.Contains("ValidateAuthenticationCookiePath(Authentication?.CookiesFile, HistoryExecution"),
                "Standard downloader does not validate app-configured cookie writeback against protected archive state");
            Require(extendedSource.Contains("ValidateAuthenticationCookiePath(Authentication?.CookiesFile, HistoryExecution"),
                "Extended downloader does not validate app-configured cookie writeback against protected archive state");

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--cookies \"" + fixture.Archive + "\"", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRejectsDanglingCookieWritebackOption() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--cookies", out arguments, out error, out execution));
            Require(error.IndexOf("cookie", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    (error.IndexOf("value", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     error.IndexOf("path", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     error.IndexOf("protected", StringComparison.OrdinalIgnoreCase) >= 0),
                "Dangling cookie option was not rejected with an actionable protected-write error");
            Equal(null, execution);

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--cookies", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryExpandsDollarCookiePathsLikeYtDlp() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            const string variable = "YTDL_GUI_AUDIT_COOKIE_PATH";
            string previous = Environment.GetEnvironmentVariable(variable);
            try {
                Environment.SetEnvironmentVariable(variable, fixture.Archive);
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    "--cookies \"$" + variable + "\"", out arguments, out error, out execution));
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    "--cookies \"$" + "{" + variable + "}\"", out arguments, out error, out execution));

                Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    null, out arguments, out error, out execution));
                MethodInfo validateAuthCookie = fixture.History.GetMethod("ValidateAuthenticationCookiePath", All);
                if (validateAuthCookie == null) throw new Exception("Missing authentication cookie-path validator");
                object[] authArgs = { "$" + variable, execution, string.Empty };
                Equal(false, validateAuthCookie.Invoke(null, authArgs));

                string safe = Path.Combine(fixture.Root, "safe-cookie.txt");
                Environment.SetEnvironmentVariable(variable, safe);
                Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    "--cookies \"$" + variable + "\"", out arguments, out error, out execution));

                Environment.SetEnvironmentVariable(variable, "~");
                Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    "--cookies \"$" + variable + "\"", out arguments, out error, out execution));
                Require(error.Length == 0, "Cookie normalization expanded '~' after environment substitution instead of matching yt-dlp expanduser-before-expandvars order");
            }
            finally {
                Environment.SetEnvironmentVariable(variable, previous);
            }
        }
    }

    private static void DownloadHistoryRejectsRawChildProcessArguments() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] {
                "--postprocessor-args \"ffmpeg_o:-progress forged.txt\"",
                "--ppa \"ffmpeg_o:-progress forged.txt\"",
                "--postprocessor-a \"ffmpeg_o:-progress forged.txt\"",
                "--downloader-args \"curl:--trace-ascii forged.txt\"",
                "--external-downloader-args \"curl:--trace-ascii forged.txt\"",
                "--downloader-a \"curl:--trace-ascii forged.txt\""
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(error.IndexOf("argument", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("child", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("postprocessor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("downloader", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Raw child-process argument injection was not rejected clearly: " + custom);
                Equal(null, execution);
            }

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--remux-video mp4 --split-chapters --downloader aria2c", out arguments, out error, out execution));

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--ppa \"ffmpeg_o:-progress forged.txt\" --downloader-args \"curl:--trace-ascii forged.txt\"",
                out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRejectsDestructiveCacheRemoval() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            string cacheRoot = Path.Combine(fixture.Root, "cache-library");

            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--cache-dir \"" + cacheRoot + "\" --rm-cache-dir", out arguments, out error, out execution));
            Require(error.IndexOf("cache", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    (error.IndexOf("remove", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     error.IndexOf("delete", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     error.IndexOf("destructive", StringComparison.OrdinalIgnoreCase) >= 0),
                "Recursive cache removal was not rejected clearly");
            Equal(null, execution);

            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--rm-c", out arguments, out error, out execution));
            Equal(null, execution);

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--cache-dir \"" + cacheRoot + "\"", out arguments, out error, out execution));

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--cache-dir \"" + cacheRoot + "\" --rm-cache-dir", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }


    private static void DownloadHistoryRejectsCacheWritebackCollisions() {
        string oldXdgCacheHome = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        string externalRoot = Path.Combine(Environment.CurrentDirectory,
            "download-history-cache-collision-" + Guid.NewGuid().ToString("N"));
        string defaultBase = Path.Combine(externalRoot, "default");
        string defaultCache = Path.Combine(defaultBase, "yt-dlp");
        string customCache = Path.Combine(externalRoot, "custom");
        string safeCache = Path.Combine(externalRoot, "safe");
        Directory.CreateDirectory(Path.Combine(defaultCache, "soundcloud"));
        Directory.CreateDirectory(Path.Combine(customCache, "soundcloud"));
        Directory.CreateDirectory(safeCache);

        try {
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", defaultBase);

            using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
                string archive = Path.Combine(defaultCache, "soundcloud", "client_id.json");
                DownloadHistoryEnable(fixture, archive);
                string arguments, error;
                object execution;

                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    null, out arguments, out error, out execution));
                Require(error.IndexOf("cache", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Default yt-dlp cache collision was not rejected clearly");
                Equal(null, execution);

                Require(DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    "--no-cache-dir", out arguments, out error, out execution),
                    "Explicit cache disable did not make the default-cache collision safe: " + error);
            }

            using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
                string archive = Path.Combine(customCache, "soundcloud", "client_id.json");
                DownloadHistoryEnable(fixture, archive);
                string arguments, error;
                object execution;
                string colliding = "--cache-dir \"" + customCache + "\"";

                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    colliding, out arguments, out error, out execution));
                Require(error.IndexOf("cache", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Custom yt-dlp cache collision was not rejected clearly");
                Equal(null, execution);

                Require(DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    colliding + " --no-cache-dir", out arguments, out error, out execution),
                    "A later --no-cache-dir did not disable the colliding custom cache: " + error);

                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    "--no-cache-dir " + colliding, out arguments, out error, out execution));
                Equal(null, execution);

                Require(DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    "--cache-dir \"" + safeCache + "\"", out arguments, out error, out execution),
                    "Non-colliding custom cache root was rejected: " + error);

                Call(fixture.History, null, "CommitSettings", false, archive, true, null);
                Require(DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    colliding, out arguments, out error, out execution),
                    "Disabling Download History unexpectedly kept cache-collision enforcement active");
                Equal(string.Empty, arguments);
            }
        }
        finally {
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", oldXdgCacheHome);
            if (Directory.Exists(externalRoot)) Directory.Delete(externalRoot, true);
        }
    }


    private static void DownloadHistoryRejectsTestModePartialCompletion() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] { "--test", "--tes", "--te" }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    custom, out arguments, out error, out execution));
                Require(error.IndexOf("test", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("partial", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("sample", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Protected test mode was not rejected clearly: " + custom);
                Equal(null, execution);
            }

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--check-formats", out arguments, out error, out execution));

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--test", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRejectsFalseCompletionErrorControls() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] {
                "-i",
                "--ignore-errors",
                "--ignore-e",
                "--ignore-no-formats-error",
                "--ignore-n"
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    custom, out arguments, out error, out execution));
                Require(error.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("archive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("complete", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("format", StringComparison.OrdinalIgnoreCase) >= 0,
                    "False-completion error control was not rejected clearly: " + custom);
                Equal(null, execution);
            }

            foreach (string custom in new[] {
                "--no-abort-on-error",
                "--abort-on-error",
                "--no-ignore-errors",
                "--no-ignore-no-formats-error"
            }) {
                Require(DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    custom, out arguments, out error, out execution),
                    "Fail-closed neighboring error control was rejected: " + custom + " :: " + error);
            }

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "-i --ignore-no-formats-error", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryForcesCompleteFragmentDownloads() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] {
                "--skip-unavailable-fragments",
                "--skip-u",
                "--no-abort-on-unavailable-fragments",
                "--no-abort-on-u"
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    custom, out arguments, out error, out execution));
                Require(error.IndexOf("fragment", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("complete", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("archive", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Partial-fragment control was not rejected clearly: " + custom);
                Equal(null, execution);
            }

            foreach (string custom in new[] {
                "--abort-on-unavailable-fragments",
                "--no-skip-unavailable-fragments"
            }) {
                Require(DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    custom, out arguments, out error, out execution),
                    "Fail-closed fragment control was rejected: " + custom + " :: " + error);
                Require(arguments.Contains("--abort-on-unavailable-fragments"),
                    "Protected suffix did not force fail-closed fragment handling");
            }

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                null, out arguments, out error, out execution));
            Require(arguments.Contains("--abort-on-unavailable-fragments"),
                "Protected suffix does not override yt-dlp's default fragment-skipping behavior");

            bool oldSkip = (bool)fixture.Downloads.GetProperty("SkipUnavailableFragments", All).GetValue(null, null);
            try {
                Set(fixture.Downloads, null, "SkipUnavailableFragments", true);

                object standard = New("youtube_dl_gui.DownloadInfo", "https://www.youtube.com/watch?v=9qFjkwAElDs");
                Set(standard.GetType(), standard, "Type", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Video"));
                Set(standard.GetType(), standard, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
                Require((bool)Call(standard.GetType(), standard, "GenerateArguments",
                    (Action<string>)(delegate(string ignored) { })), "Standard protected fragment arguments failed to generate");
                string standardArgs = (string)Get(standard, "Arguments");
                int standardSkip = standardArgs.IndexOf("--skip-unavailable-fragments", StringComparison.Ordinal);
                int standardAbort = standardArgs.LastIndexOf("--abort-on-unavailable-fragments", StringComparison.Ordinal);
                Require(standardSkip >= 0 && standardAbort > standardSkip,
                    "Standard protected suffix did not override the app's fragment-skip setting");

                object extended = New("youtube_dl_gui.ExtendedMediaDetails", "https://www.youtube.com/watch?v=9qFjkwAElDs");
                Set(extended.GetType(), extended, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
                Set(extended.GetType(), extended, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Video"));
                Set(extended.GetType(), extended, "SkipUnavailableFragments", true);
                object format = New("youtube_dl_gui.YoutubeDlSubdata+Format");
                Set(format.GetType(), format, "Identifier", "18");
                Set(format.GetType(), format, "Extension", "mp4");
                System.Windows.Forms.ListViewItem item = new System.Windows.Forms.ListViewItem();
                item.Tag = format;
                Set(extended.GetType(), extended, "SelectedVideoItem", item);
                Require((bool)Call(extended.GetType(), extended, "GenerateArguments"),
                    "Extended protected fragment arguments failed to generate");
                string extendedArgs = (string)Get(extended, "Arguments");
                int extendedSkip = extendedArgs.IndexOf("--skip-unavailable-fragments", StringComparison.Ordinal);
                int extendedAbort = extendedArgs.LastIndexOf("--abort-on-unavailable-fragments", StringComparison.Ordinal);
                Require(extendedSkip >= 0 && extendedAbort > extendedSkip,
                    "Extended protected suffix did not override the per-download fragment-skip setting");
            }
            finally {
                Set(fixture.Downloads, null, "SkipUnavailableFragments", oldSkip);
            }

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--skip-unavailable-fragments", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryRejectsExecutablePathAndSelfUpdateOverrides() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] {
                "-U",
                "--update",
                "--update-to custom@example",
                "--ffmpeg-location \"C:\\audit\\ffmpeg.exe\"",
                "--ffmpeg \"C:\\audit\\ffmpeg.exe\"",
                "--downloader \"C:\\audit\\aria2c.exe\"",
                "--external-downloader \"..\\audit\\curl.exe\"",
                "--js-runtimes \"node:C:\\audit\\node.exe\""
            }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    custom, out arguments, out error, out execution));
                Require(error.IndexOf("executable", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("update", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("runtime", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("downloader", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("ffmpeg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("process", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Executable/provider override was not rejected clearly: " + custom);
                Equal(null, execution);
            }

            foreach (string custom in new[] {
                "--no-update",
                "--downloader aria2c",
                "--external-downloader \"dash,m3u8:native\"",
                "--js-runtimes node",
                "--no-js-runtimes"
            }) {
                Require(DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    custom, out arguments, out error, out execution),
                    "Safe built-in provider/runtime selection was rejected: " + custom + " :: " + error);
            }

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--update-to custom@example --downloader \"C:\\audit\\aria2c.exe\"",
                out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryMatchesYtDlpPathExpansion() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            const string variable = "YTDL_GUI_HISTORY_ROOT";
            const string dollarVariable = "YTDL_GUI_DOLLAR_TARGET";
            const string percentVariable = "YTDL_GUI_PERCENT_TARGET";
            string previous = Environment.GetEnvironmentVariable(variable);
            string previousDollar = Environment.GetEnvironmentVariable(dollarVariable);
            string previousPercent = Environment.GetEnvironmentVariable(percentVariable);
            try {
                Environment.SetEnvironmentVariable(variable, fixture.Root);
                Environment.SetEnvironmentVariable(dollarVariable, "expanded-dollar");
                Environment.SetEnvironmentVariable(percentVariable, "expanded-percent");

                string expectedMediaRoot = Path.GetFullPath(Path.Combine(fixture.Root, "media"));
                Equal(expectedMediaRoot, Call(fixture.History, null, "ResolveActiveDownloadRoot", "$" + variable + "\\media"));
                Equal(expectedMediaRoot, Call(fixture.History, null, "ResolveActiveDownloadRoot", "$" + "{" + variable + "}\\media"));
                Equal(expectedMediaRoot, Call(fixture.History, null, "ResolveActiveDownloadRoot", "%" + variable + "%\\media"));

                string home = Environment.GetEnvironmentVariable("USERPROFILE");
                if (!string.IsNullOrEmpty(home)) {
                    Equal(Path.GetFullPath(Path.Combine(home, "media")),
                        Call(fixture.History, null, "ResolveActiveDownloadRoot", "~\\media"));
                }

                string expectedArchive = Path.Combine(fixture.Root, "history.txt");
                fixture.History.GetField("fArchivePath", All).SetValue(null, "$" + variable + "\\history.txt");
                Equal(Path.GetFullPath(expectedArchive), fixture.History.GetProperty("EffectiveArchivePath", All).GetValue(null, null));

                string literalPhysical = Path.Combine(fixture.Root, "$" + dollarVariable + "%" + percentVariable + "%", "history.txt");
                string escaped = (string)Call(fixture.History, null, "EscapeYtDlpLiteralPathForArgument", literalPhysical);
                Equal(literalPhysical, Call(fixture.History, null, "ResolveYtDlpDirectPath", escaped));

                string privateUseRoot = Path.Combine(fixture.Root, "\uE000literal", "media");
                Equal(Path.GetFullPath(privateUseRoot),
                    Call(fixture.History, null, "ResolveActiveDownloadRoot", privateUseRoot));

                string quotedLiteralPhysical = Path.Combine(
                    fixture.Root,
                    "'$" + dollarVariable + "%" + percentVariable + "%'",
                    "$" + dollarVariable + "%" + percentVariable + "%",
                    "history.txt");
                string quotedEscaped = (string)Call(fixture.History, null, "EscapeYtDlpLiteralPathForArgument", quotedLiteralPhysical);
                Equal(Path.GetFullPath(quotedLiteralPhysical),
                    Call(fixture.History, null, "ResolveYtDlpDirectPath", quotedEscaped));

                string dynamicRoot = Path.Combine(fixture.Root, "%(uploader)s");
                Throws<InvalidOperationException>(delegate {
                    Call(fixture.History, null, "ResolveActiveDownloadRoot", dynamicRoot);
                });

                fixture.History.GetField("fArchivePath", All).SetValue(null, string.Empty);
                Set(fixture.Downloads, null, "downloadPath", dynamicRoot);
                string arguments, error;
                object execution;
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    null, out arguments, out error, out execution));
                Require(error.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("path", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("template", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Dynamic active download root was not rejected clearly");

                string sourceRoot = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
                string historySource = File.ReadAllText(Path.Combine(sourceRoot, "youtube-dl-gui", "Classes", "DownloadHistory.cs"));
                string dialogSource = File.ReadAllText(Path.Combine(sourceRoot, "youtube-dl-gui", "Forms", "frmDownloadHistory.cs"));
                Require(historySource.Contains("EscapeYtDlpLiteralPathForArgument(preparedArchive)"),
                    "Protected archive arguments are not escaped back to the exact locked physical path");
                Require(dialogSource.Contains("DownloadHistory.NormalizeConfiguredArchivePathForUi"),
                    "Download History dialog path normalization does not use provider-compatible archive expansion");
            }
            finally {
                Environment.SetEnvironmentVariable(variable, previous);
                Environment.SetEnvironmentVariable(dollarVariable, previousDollar);
                Environment.SetEnvironmentVariable(percentVariable, previousPercent);
            }
        }
    }

    private static void DownloadHistoryIsolationPrecedesDanglingCustomOptions() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);

            object standard = New("youtube_dl_gui.DownloadInfo", "https://www.youtube.com/watch?v=9qFjkwAElDs");
            Set(standard.GetType(), standard, "Type", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
            Set(standard.GetType(), standard, "CustomArguments", "--proxy");
            Set(standard.GetType(), standard, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
            Require((bool)Call(standard.GetType(), standard, "GenerateArguments", (Action<string>)(delegate(string ignored) { })),
                "Standard dangling-option control did not generate arguments");
            string standardArgs = (string)Get(standard, "Arguments");
            int standardCustom = standardArgs.IndexOf("--proxy", StringComparison.Ordinal);
            int standardFirstIsolation = standardArgs.IndexOf("--ignore-config", StringComparison.Ordinal);
            int standardLastIsolation = standardArgs.LastIndexOf("--ignore-config", StringComparison.Ordinal);
            Require(standardFirstIsolation >= 0 && standardFirstIsolation < standardCustom && standardLastIsolation > standardCustom,
                "Standard protected isolation does not bracket raw custom arguments");

            object mostlyCustom = New("youtube_dl_gui.DownloadInfo", "https://www.youtube.com/watch?v=9qFjkwAElDs");
            Set(mostlyCustom.GetType(), mostlyCustom, "Type", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
            Set(mostlyCustom.GetType(), mostlyCustom, "MostlyCustomArguments", true);
            Set(mostlyCustom.GetType(), mostlyCustom, "CustomArguments", "--proxy");
            Set(mostlyCustom.GetType(), mostlyCustom, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
            Require((bool)Call(mostlyCustom.GetType(), mostlyCustom, "GenerateArguments", (Action<string>)(delegate(string ignored) { })),
                "Mostly-custom dangling-option control did not generate arguments");
            string mostlyArgs = (string)Get(mostlyCustom, "Arguments");
            int mostlyCustomIndex = mostlyArgs.IndexOf("--proxy", StringComparison.Ordinal);
            Require(mostlyArgs.IndexOf("--ignore-config", StringComparison.Ordinal) < mostlyCustomIndex &&
                    mostlyArgs.LastIndexOf("--ignore-config", StringComparison.Ordinal) > mostlyCustomIndex,
                "Mostly-custom protected isolation does not survive argument-buffer replacement");

            object extended = New("youtube_dl_gui.ExtendedMediaDetails", "https://www.youtube.com/watch?v=9qFjkwAElDs");
            Set(extended.GetType(), extended, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
            Set(extended.GetType(), extended, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
            Set(extended.GetType(), extended, "CustomArguments", "--proxy");
            Require((bool)Call(extended.GetType(), extended, "GenerateArguments"),
                "Extended dangling-option control did not generate arguments");
            string extendedArgs = (string)Get(extended, "Arguments");
            int extendedCustom = extendedArgs.IndexOf("--proxy", StringComparison.Ordinal);
            Require(extendedArgs.IndexOf("--ignore-config", StringComparison.Ordinal) < extendedCustom &&
                    extendedArgs.LastIndexOf("--ignore-config", StringComparison.Ordinal) > extendedCustom,
                "Extended protected isolation does not bracket raw custom arguments");
        }
    }

    private static void DownloadHistoryProtectsMostlyCustomOutputBeforeRawArguments() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);

            object mostlyCustom = New("youtube_dl_gui.DownloadInfo", "https://www.youtube.com/watch?v=9qFjkwAElDs");
            Set(mostlyCustom.GetType(), mostlyCustom, "Type", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
            Set(mostlyCustom.GetType(), mostlyCustom, "MostlyCustomArguments", true);
            Set(mostlyCustom.GetType(), mostlyCustom, "CustomArguments",
                "https://www.youtube.com/watch?v=9qFjkwAElDs --proxy");
            Set(mostlyCustom.GetType(), mostlyCustom, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
            Require((bool)Call(mostlyCustom.GetType(), mostlyCustom, "GenerateArguments", (Action<string>)(delegate(string ignored) { })),
                "Protected mostly-custom dangling-option fixture did not generate arguments");

            string protectedArgs = (string)Get(mostlyCustom, "Arguments");
            int customIndex = protectedArgs.IndexOf("--proxy", StringComparison.Ordinal);
            int outputIndex = protectedArgs.IndexOf("-o \"", StringComparison.Ordinal);
            Require(outputIndex >= 0 && outputIndex < customIndex,
                "Protected mostly-custom output option occurs after raw custom arguments and can be consumed as a dangling option value");
            Require(protectedArgs.LastIndexOf("--ignore-config", StringComparison.Ordinal) > customIndex,
                "Protected mostly-custom suffix no longer follows raw custom arguments");

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            object disabled = New("youtube_dl_gui.DownloadInfo", "https://www.youtube.com/watch?v=9qFjkwAElDs");
            Set(disabled.GetType(), disabled, "Type", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
            Set(disabled.GetType(), disabled, "MostlyCustomArguments", true);
            Set(disabled.GetType(), disabled, "CustomArguments",
                "https://www.youtube.com/watch?v=9qFjkwAElDs --proxy");
            Set(disabled.GetType(), disabled, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
            Require((bool)Call(disabled.GetType(), disabled, "GenerateArguments", (Action<string>)(delegate(string ignored) { })),
                "Disabled-history mostly-custom control did not preserve existing argument generation");
            Require(((string)Get(disabled, "Arguments")).IndexOf("--download-archive", StringComparison.Ordinal) < 0,
                "Disabled-history mostly-custom control unexpectedly gained archive protection arguments");
        }
    }

    private static void DownloadHistoryRejectsNonNativeArchiveEncodings() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            MethodInfo readArchive = fixture.History.GetMethod("TryReadArchive", All);
            if (readArchive == null) throw new Exception("Missing native archive reader");

            Func<string, bool> read = delegate(string file) {
                object[] args = { file, new HashSet<string>(StringComparer.Ordinal), string.Empty };
                return (bool)readArchive.Invoke(null, args);
            };

            string plain = Path.Combine(fixture.Root, "plain-utf8.txt");
            File.WriteAllText(plain, "youtube 9qFjkwAElDs\n", new UTF8Encoding(false));
            Equal(true, read(plain));

            string bom = Path.Combine(fixture.Root, "utf8-bom.txt");
            File.WriteAllText(bom, "youtube 9qFjkwAElDs\n", new UTF8Encoding(true));
            Equal(false, read(bom));

            string utf16 = Path.Combine(fixture.Root, "utf16.txt");
            File.WriteAllText(utf16, "youtube 9qFjkwAElDs\n", Encoding.Unicode);
            Equal(false, read(utf16));

            string malformed = Path.Combine(fixture.Root, "malformed-utf8.txt");
            byte[] prefix = Encoding.ASCII.GetBytes("youtube 9qFjkwAElDs");
            File.WriteAllBytes(malformed, prefix.Concat(new byte[] { 0xC3, 0x28, 0x0A }).ToArray());
            Equal(false, read(malformed));
        }
    }

    private static void DownloadHistoryRejectsArbitraryPostprocessorHooks() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            string[] unsafeArguments = {
                "--exec echo changed",
                "--exe echo changed",
                "--exec-before-download echo changed",
                "--use-postprocessor AuditPlugin"
            };
            foreach (string custom in unsafeArguments) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(error.IndexOf("postprocessor", StringComparison.OrdinalIgnoreCase) >= 0 || error.IndexOf("exec", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Arbitrary postprocessor hook was not rejected clearly: " + custom);
            }
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "--remux-video mp4 --split-chapters", out arguments, out error, out execution));
        }
    }

    private static void DownloadHistoryRejectsIdOutputOverride() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "--id", out arguments, out error, out execution));
            Require(error.IndexOf("output", StringComparison.OrdinalIgnoreCase) >= 0, "The hidden --id output override was not rejected clearly");
            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "--id", out arguments, out error, out execution));
        }
    }

    private static void DownloadHistoryRejectsInjectedMetadataArchiveRecords() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string media = DownloadHistoryWriteMedia(fixture.Root, "Injected-legityoutube evil.mp4");
            string stem = Path.Combine(Path.GetDirectoryName(media), Path.GetFileNameWithoutExtension(media));
            File.WriteAllText(stem + ".info.json", "{\"id\":\"legit\\nyoutube evil\",\"extractor_key\":\"Youtube\"}", new UTF8Encoding(false));

            object report = Call(fixture.History, null, "ReconcileLibrary", string.Empty, true, true);
            Equal("Unsafe", DownloadHistoryStateName(report));
            Equal(1, Get(report, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive), "Metadata ID containing a record boundary was written into the archive");
            Require(File.Exists(media), "Rejected metadata identity unexpectedly changed the media path");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string media = DownloadHistoryWriteMedia(fixture.Root, "Injected extractor.mp4");
            string stem = Path.Combine(Path.GetDirectoryName(media), Path.GetFileNameWithoutExtension(media));
            File.WriteAllText(stem + ".info.json", "{\"id\":\"evilId\",\"extractor_key\":\"Youtube legitId\\nyoutube\"}", new UTF8Encoding(false));

            object report = Call(fixture.History, null, "ReconcileLibrary", string.Empty, true, true);
            Equal("Unsafe", DownloadHistoryStateName(report));
            Equal(1, Get(report, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive), "Metadata extractor containing a record boundary was written into the archive");
            Require(File.Exists(media), "Rejected extractor identity unexpectedly changed the media path");
        }
    }

    private static void DownloadHistoryRecoversSupportedMediaExtensions() {
        string[] extensions = { ".f4v", ".mk3d", ".divx", ".ogv", ".f4a", ".f4b", ".m4r", ".ogx", ".spx", ".vorbis", ".weba", ".nut", ".swf", ".mp2", ".tta", ".aifc" };
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string[] ids = new string[extensions.Length];
            for (int i = 0; i < extensions.Length; i++) {
                ids[i] = ((char)('A' + i)).ToString() + "1234567890";
                DownloadHistoryWriteMediaWithInfo(fixture.Root, "Media-" + ids[i] + extensions[i], "Youtube", ids[i]);
            }

            object enabled = DownloadHistoryEnable(fixture, string.Empty);
            Equal(extensions.Length, Get(enabled, "ArchiveEntries"));
            File.Delete(fixture.Archive);
            if (File.Exists(fixture.Archive + ".bak")) File.Delete(fixture.Archive + ".bak");

            object rebuilt = DownloadHistoryReconcile(fixture, string.Empty, true);
            Equal(extensions.Length, Get(rebuilt, "ArchiveEntries"));
            string[] archiveLines = DownloadHistoryArchiveLines(fixture.Archive);
            foreach (string id in ids) Require(archiveLines.Contains("youtube " + id), "Archive rebuild omitted supported media extension for ID " + id);
        }
    }

    private static void DownloadHistoryInventoriesCurrentDirectMediaExtensions() {
        string[] extensions = {
            ".3ga", ".adts", ".asx", ".au", ".isma", ".ismv", ".it", ".m2t", ".m4s", ".mid",
            ".mng", ".mod", ".mp1", ".mp2v", ".mp4a", ".mp4v", ".mpa", ".mpeg1", ".mpeg2", ".mpeg4",
            ".mpga", ".mxf", ".ogm", ".qt", ".ra", ".rm", ".shn", ".vid", ".vp9", ".xm", ".unknown_video"
        };
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            List<string> mediaPaths = new List<string>();
            List<byte[]> mediaBytes = new List<byte[]>();
            for (int i = 0; i < extensions.Length; i++) {
                string id = "direct" + i.ToString("D4");
                string media = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Direct-" + id + extensions[i], "Generic", id);
                mediaPaths.Add(media);
                mediaBytes.Add(File.ReadAllBytes(media));
            }

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal(extensions.Length, Get(analysis, "CompletedMedia"));
            Equal(extensions.Length, Get(analysis, "MetadataRecovered"));
            Equal(0, Get(analysis, "UnresolvedMedia"));

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(extensions.Length, Get(rebuilt, "ArchiveEntries"));
            string[] lines = DownloadHistoryArchiveLines(fixture.Archive);
            for (int i = 0; i < extensions.Length; i++) {
                string id = "direct" + i.ToString("D4");
                Require(lines.Contains("generic " + id), "Explicit rebuild omitted current direct-media extension " + extensions[i]);
                Require(File.Exists(mediaPaths[i]) && mediaBytes[i].SequenceEqual(File.ReadAllBytes(mediaPaths[i])),
                    "Direct-media inventory modified an existing " + extensions[i] + " file");
            }
        }
    }

    private static void DownloadHistoryInventoriesStoryboardMedia() {
        const string id = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string media = DownloadHistoryWriteMediaWithInfo(
                fixture.Root, "Storyboard-" + id + ".mhtml", "Youtube", id);
            byte[] mediaBefore = File.ReadAllBytes(media);
            string info = Path.ChangeExtension(media, ".info.json");
            byte[] infoBefore = File.ReadAllBytes(info);

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal(1, Get(analysis, "CompletedMedia"));
            Equal(1, Get(analysis, "MetadataRecovered"));
            Equal(0, Get(analysis, "UnresolvedMedia"));

            object rebuilt = Call(fixture.History, null, "RebuildLibrary",
                string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(1, Get(rebuilt, "ArchiveEntries"));
            Require(DownloadHistoryArchiveLines(fixture.Archive).Contains("youtube " + id),
                "Explicit rebuild omitted current yt-dlp MHTML storyboard media");
            Require(mediaBefore.SequenceEqual(File.ReadAllBytes(media)),
                "Storyboard inventory modified the existing MHTML media file");
            Require(infoBefore.SequenceEqual(File.ReadAllBytes(info)),
                "Storyboard inventory modified the existing info JSON sidecar");
        }
    }

    private static void DownloadHistoryRebuildsDeletedArchiveFromIds() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Video-" + id + ".webm", "Youtube", id);
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Video-copy-" + id + ".mp4", "Youtube", id);
            object enabled = DownloadHistoryEnable(fixture, string.Empty);
            Equal(1, Get(enabled, "ArchiveEntries"));
            Equal(1, DownloadHistoryArchiveLines(fixture.Archive).Length);

            File.Delete(fixture.Archive);
            if (File.Exists(fixture.Archive + ".bak")) File.Delete(fixture.Archive + ".bak");
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Missing", DownloadHistoryStateName(analysis));
            Equal(true, DownloadHistoryCanReconcile(analysis));
            object rebuilt = DownloadHistoryReconcile(fixture, string.Empty, true);
            Equal(1, Get(rebuilt, "ArchiveEntries"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
        }
    }

    private static void DownloadHistoryParsesFormattedFilenameSchemas() {
        const string id = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            Set(fixture.Downloads, null, "fileNameSchema", "%(title).200B-%(id)s-%(upload_date)s.%(ext)s");
            DownloadHistoryWriteMedia(fixture.Root, "Title-" + id + "-20260915.mp4");
            File.WriteAllText(fixture.Archive, "youtube " + id + "\r\n", new UTF8Encoding(false));
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal(1, Get(analysis, "FilenameRecovered"));
            Equal(0, Get(analysis, "UnresolvedMedia"));
            Equal("Healthy", DownloadHistoryStateName(analysis));
        }
    }

    private static void DownloadHistoryRecoversHistoricalProtectedSchemas() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            Set(fixture.Downloads, null, "fileNameSchema", "%(id)s--%(title)s.%(ext)s");
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(id)s--%(title)s.%(ext)s", null, out arguments, out error, out execution));
            DownloadHistoryWriteMediaWithInfo(fixture.Root, id + "--historical-title.mp4", "Youtube", id);

            Set(fixture.Downloads, null, "fileNameSchema", "NEW-%(id)s.%(ext)s");
            File.Delete(fixture.Archive);
            File.Delete(fixture.Archive + ".bak");
            object rebuilt = Call(fixture.History, null, "ReconcileLibrary", string.Empty, true, true);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Require(DownloadHistoryArchiveLines(fixture.Archive).Contains("youtube " + id), "Archive loss could not recover a file written with an earlier protected filename schema");
        }
    }

    private static void DownloadHistoryPreservesDelimiterBearingSchemas() {
        const string id = "aB_Cd-Ef123";
        const string historical = "%(chapters&has chapters|no chapters)s-%(id)s.%(ext)s";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            Set(fixture.Downloads, null, "fileNameSchema", historical);
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, historical, null, out arguments, out error, out execution));
            string persisted = (string)fixture.History.GetField("fKnownFileNameSchemas", All).GetValue(null);
            Require(persisted.StartsWith("v2:", StringComparison.Ordinal), "Protected filename schema history was not migrated to unambiguous encoding");

            DownloadHistoryWriteMedia(fixture.Root, "has chapters-" + id + ".mp4");
            File.WriteAllText(fixture.Archive, "youtube " + id + "\r\n", new UTF8Encoding(false));
            Set(fixture.Downloads, null, "fileNameSchema", "NEW-%(id)s.%(ext)s");
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal(0, Get(analysis, "UnresolvedMedia"));
            Equal(1, Get(analysis, "FilenameRecovered"));
        }
    }

    private static void DownloadHistoryUnderstandsIdPlacementFromSchema() {
        const string id = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            Set(fixture.Downloads, null, "fileNameSchema", "%(id)s--%(title)s.%(ext)s");
            DownloadHistoryWriteMedia(fixture.Root, id + "--Title.webm");
            File.WriteAllText(fixture.Archive, "youtube " + id + "\r\n", new UTF8Encoding(false));
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal(1, Get(analysis, "FilenameRecovered"));
            Equal(0, Get(analysis, "UnresolvedMedia"));
            DownloadHistoryReconcile(fixture, string.Empty, true);
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
        }
    }

    private static void DownloadHistoryRejectsReparsePointTraversal() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string target = Path.Combine(Environment.CurrentDirectory, "download-history-link-target-" + Guid.NewGuid().ToString("N"));
            string link = Path.Combine(fixture.Root, "linked-library");
            Directory.CreateDirectory(target);
            DownloadHistoryWriteMedia(target, "Outside-ABCDEFGHIJK.mp4");
            try {
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo {
                    FileName = "cmd.exe",
                    Arguments = "/d /c mklink /J \"" + link + "\" \"" + target + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (System.Diagnostics.Process process = System.Diagnostics.Process.Start(psi)) {
                    Require(WaitForHarnessChild(process, 5000), "Junction creation did not complete");
                    Equal(0, process.ExitCode);
                }
                object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
                Equal("Unavailable", DownloadHistoryStateName(analysis));
                Require(((string)Get(analysis, "Message")).IndexOf("reparse", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Reparse-point library traversal did not fail with an explicit safety message");
            }
            finally {
                if (Directory.Exists(link)) Directory.Delete(link);
                if (Directory.Exists(target)) Directory.Delete(target, true);
            }
        }
    }


    private static void DownloadHistoryCreateDirectoryJunction(string link, string target) {
        System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo {
            FileName = "cmd.exe", Arguments = "/d /c mklink /J \"" + link + "\" \"" + target + "\"",
            UseShellExecute = false, CreateNoWindow = true
        };
        using (System.Diagnostics.Process process = System.Diagnostics.Process.Start(psi)) {
            Require(WaitForHarnessChild(process, 10000), "Output junction fixture timed out");
            Equal(0, process.ExitCode);
        }
    }

    private static void DownloadHistoryPinsProtectedOutputDirectories() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string target = Path.Combine(Environment.CurrentDirectory, "outside-output-" + Guid.NewGuid().ToString("N"));
            string link = Path.Combine(fixture.Root, "creator");
            Directory.CreateDirectory(target);
            try {
                string arguments, error;
                object execution;
                DownloadHistoryCreateDirectoryJunction(link, target);
                Equal(false, DownloadHistoryArguments(fixture.History, "creator\\%(id)s.%(ext)s", null,
                    out arguments, out error, out execution));
                Require(error.IndexOf("reparse", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Protected schema junction did not fail clearly: " + error);
                Equal(null, execution);
                Directory.Delete(link);

                Require(DownloadHistoryArguments(fixture.History, "creator\\series\\%(id)s.%(ext)s", null,
                    out arguments, out error, out execution), error);
                DownloadHistoryCreateDirectoryJunction(link, target);
                Throws<InvalidOperationException>(() => Call(execution.GetType(), execution, "AcquireValidatedLease"));
                Require(!Directory.Exists(Path.Combine(target, "series")), "Late junction caused writes outside the library");
                Directory.Delete(link);

                Require(DownloadHistoryArguments(fixture.History, "%(id)s.%(ext)s", null,
                    out arguments, out error, out execution), error);
                // The actual generated template includes the application's
                // additional output folders, not only the user's schema.
                string batch = Path.Combine(fixture.Root, "# Batch Downloads #");
                DownloadHistoryCreateDirectoryJunction(batch, target);
                try {
                    object[] binding = { Path.Combine(batch, "Video", "%(id)s.%(ext)s"), null, null };
                    Equal(false, Call(execution.GetType(), execution, "TryBindOutputTemplate", binding));
                    Require(((string)binding[2]).IndexOf("reparse", StringComparison.OrdinalIgnoreCase) >= 0,
                        "App-generated batch folder junction was not refused");
                }
                finally { Directory.Delete(batch); }

                Require(DownloadHistoryArguments(fixture.History, "creator\\series\\%(id)s.%(ext)s", null,
                    out arguments, out error, out execution), error);
                using (IDisposable lease = (IDisposable)Call(execution.GetType(), execution, "AcquireValidatedLease")) {
                    string folder = Path.Combine(link, "series");
                    Require(Directory.Exists(folder), "Static output chain was not prepared");
                    string media = Path.Combine(folder, "test.mp4");
                    File.WriteAllText(media, "fixture");
                    Equal("fixture", File.ReadAllText(media));
                    bool blocked = false;
                    try { Directory.Move(link, link + "-moved"); }
                    catch (IOException) { blocked = true; }
                    catch (UnauthorizedAccessException) { blocked = true; }
                    Require(blocked, "Provider-lifetime output guard allowed a descendant rename");
                }
                Directory.Move(link, link + "-moved");
                Directory.Move(link + "-moved", link);
                Require(!Directory.EnumerateFileSystemEntries(target).Any(), "Protected fixture wrote outside the library");
            }
            finally {
                if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(link);
                Directory.Delete(target, true);
            }
        }
    }

    private static void DownloadHistoryPermitsExplicitRootJunction() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string alias = Path.Combine(Environment.CurrentDirectory, "selected-root-" + Guid.NewGuid().ToString("N"));
            DownloadHistoryCreateDirectoryJunction(alias, fixture.Root);
            try {
                Set(fixture.Downloads, null, "downloadPath", alias);
                DownloadHistoryEnable(fixture, string.Empty);
                string arguments, error;
                object execution;
                Require(DownloadHistoryArguments(fixture.History, "creator\\%(id)s.%(ext)s", null,
                    out arguments, out error, out execution), error);
                using (IDisposable lease = (IDisposable)Call(execution.GetType(), execution, "AcquireValidatedLease")) {
                    string path = Path.Combine(alias, "creator", "video.mp4");
                    File.WriteAllText(path, "fixture");
                    Equal("fixture", File.ReadAllText(Path.Combine(fixture.Root, "creator", "video.mp4")));
                }
            }
            finally { Directory.Delete(alias); }
        }
    }

    private static void DownloadHistoryCreateFileSymlink(string link, string target) {
        System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo {
            FileName = "cmd.exe",
            Arguments = "/d /c mklink \"" + link + "\" \"" + target + "\"",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)) {
            Require(WaitForHarnessChild(p, 10000), "File-symlink fixture creation timed out");
            Equal(0, p.ExitCode);
        }
        Require((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0,
            "Expected a file reparse point for the archive-state negative fixture");
    }

    private static void DownloadHistoryRejectsReparseArchiveAndCompanions() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string foreign = Path.Combine(Environment.CurrentDirectory, "foreign-ledger-" + Guid.NewGuid().ToString("N") + ".txt");
            byte[] sentinel = new UTF8Encoding(false).GetBytes("youtube 9qFjkwAElDs\r\n");
            File.WriteAllBytes(foreign, sentinel);
            try {
                DownloadHistoryCreateFileSymlink(fixture.Archive, foreign);
                object[] read = { fixture.Archive, new HashSet<string>(StringComparer.Ordinal), null };
                Equal(false, Call(fixture.History, null, "TryReadArchive", read));
                Require(((string)read[2]).IndexOf("reparse", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Archive reparse point did not cause an explicit read rejection");
                Throws<InvalidOperationException>(() => Call(fixture.History, null, "ReconcileLibrary", string.Empty, true, false, string.Empty));
                Require(sentinel.SequenceEqual(File.ReadAllBytes(foreign)),
                    "First-use archive validation modified the reparse target");
            }
            finally {
                if (File.Exists(fixture.Archive)) File.Delete(fixture.Archive);
                if (File.Exists(foreign)) File.Delete(foreign);
            }
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null, string.Empty);
            string foreign = Path.Combine(Environment.CurrentDirectory, "foreign-state-" + Guid.NewGuid().ToString("N") + ".txt");
            byte[] sentinel = new UTF8Encoding(false).GetBytes("UNOWNED STATE\r\n");
            File.WriteAllBytes(foreign, sentinel);
            string backup = fixture.Archive + ".bak";
            string lockFile = fixture.Archive + ".lock";
            try {
                if (File.Exists(backup)) File.Delete(backup);
                DownloadHistoryCreateFileSymlink(backup, foreign);
                Throws<InvalidOperationException>(() => Call(fixture.History, null, "ResetHistory"));
                Require(File.Exists(fixture.Archive) && sentinel.SequenceEqual(File.ReadAllBytes(foreign)),
                    "Rejected reparse backup damaged the bound archive or foreign target");
                File.Delete(backup);
                if (File.Exists(lockFile)) File.Delete(lockFile);
                DownloadHistoryCreateFileSymlink(lockFile, foreign);
                Throws<InvalidOperationException>(() => Call(fixture.History, null, "ResetHistory"));
                Require(File.Exists(fixture.Archive) && sentinel.SequenceEqual(File.ReadAllBytes(foreign)),
                    "Rejected reparse lock damaged the bound archive or foreign target");
                File.Delete(lockFile);
                Call(fixture.History, null, "ResetHistory");
                Require(!File.Exists(fixture.Archive),
                    "Ordinary bound archive could not reset after removing malicious companions");
            }
            finally {
                if (File.Exists(backup)) File.Delete(backup);
                if (File.Exists(lockFile)) File.Delete(lockFile);
                if (File.Exists(foreign)) File.Delete(foreign);
            }
        }
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr securityAttributes);

    private static void DownloadHistoryCreateHardLink(string alias, string existing) {
        Require(CreateHardLinkW(alias, existing, IntPtr.Zero),
            "Windows hard-link fixture failed with native error " + Marshal.GetLastWin32Error());
        Require(File.Exists(alias), "Hard-link fixture was not created");
    }

    private static void DownloadHistoryHardLinksCannotOwnProtectedState() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string foreign = Path.Combine(Environment.CurrentDirectory, "foreign-hardlinked-history-" +
                Guid.NewGuid().ToString("N") + ".txt");
            byte[] bytes = new UTF8Encoding(false).GetBytes("youtube 9qFjkwAElDs\r\n");
            File.WriteAllBytes(foreign, bytes);
            try {
                DownloadHistoryCreateHardLink(fixture.Archive, foreign);
                object[] read = { fixture.Archive, new HashSet<string>(StringComparer.Ordinal), null };
                Equal(false, Call(fixture.History, null, "TryReadArchive", read));
                Require(((string)read[2]).IndexOf("hard link", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Read did not reject an unowned hard-linked archive by file identity");
                Throws<InvalidOperationException>(() =>
                    Call(fixture.History, null, "AnalyzeLibrary", string.Empty));
                Require(bytes.SequenceEqual(File.ReadAllBytes(foreign)),
                    "Rejecting a hard-linked archive modified the unrelated file");
            }
            finally {
                if (File.Exists(fixture.Archive)) File.Delete(fixture.Archive);
                if (File.Exists(foreign)) File.Delete(foreign);
            }
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null, string.Empty);
            string foreign = Path.Combine(Environment.CurrentDirectory, "foreign-hardlinked-state-" +
                Guid.NewGuid().ToString("N") + ".txt");
            byte[] bytes = new UTF8Encoding(false).GetBytes("youtube 9qFjkwAElDs\r\n");
            File.WriteAllBytes(foreign, bytes);
            string backup = fixture.Archive + ".bak";
            string lockFile = fixture.Archive + ".lock";
            try {
                if (File.Exists(backup)) File.Delete(backup);
                DownloadHistoryCreateHardLink(backup, foreign);
                Throws<InvalidOperationException>(() => Call(fixture.History, null, "ResetHistory"));
                Require(File.Exists(fixture.Archive) && bytes.SequenceEqual(File.ReadAllBytes(foreign)),
                    "Hard-linked backup collision damaged the bound archive or the target");
                File.Delete(backup);
                if (File.Exists(lockFile)) File.Delete(lockFile);
                DownloadHistoryCreateHardLink(lockFile, foreign);
                Throws<InvalidOperationException>(() => Call(fixture.History, null, "ResetHistory"));
                Require(File.Exists(fixture.Archive) && bytes.SequenceEqual(File.ReadAllBytes(foreign)),
                    "Hard-linked lock collision damaged the bound archive or the target");
                File.Delete(lockFile);
                Call(fixture.History, null, "ResetHistory");
                Require(!File.Exists(fixture.Archive), "Ordinary bound archive failed to reset after removing hard links");
            }
            finally {
                if (File.Exists(backup)) File.Delete(backup);
                if (File.Exists(lockFile)) File.Delete(lockFile);
                if (File.Exists(foreign)) File.Delete(foreign);
            }
        }
    }

    private static void DownloadHistoryCookieAliasesUsePhysicalIdentity() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string archiveArgs, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null,
                out archiveArgs, out error, out execution));
            string distinct = Path.Combine(fixture.Root, "distinct-cookies.txt");
            string hardAlias = Path.Combine(fixture.Root, "alias-cookies.txt");
            string junction = Path.Combine(Environment.CurrentDirectory, "aliased-history-directory-" +
                Guid.NewGuid().ToString("N"));
            try {
                File.WriteAllBytes(distinct, File.ReadAllBytes(fixture.Archive));
                object[] separateArgs = { distinct, execution, null };
                Equal(true, Call(fixture.History, null, "ValidateAuthenticationCookiePath", separateArgs));
                DownloadHistoryCreateHardLink(hardAlias, fixture.Archive);
                object[] cookieArgs = { hardAlias, execution, null };
                Equal(false, Call(fixture.History, null, "ValidateAuthenticationCookiePath", cookieArgs));
                Require(!string.IsNullOrWhiteSpace((string)cookieArgs[2]),
                    "Hard-linked cookie alias rejection must explain the collision");
                File.Delete(hardAlias);

                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo {
                    FileName = "cmd.exe",
                    Arguments = "/d /c mklink /J \"" + junction + "\" \"" + fixture.Root + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)) {
                    Require(p.WaitForExit(10000), "Junction alias fixture timed out");
                    Equal(0, p.ExitCode);
                }
                string junctionAlias = Path.Combine(junction, Path.GetFileName(fixture.Archive));
                Require(!string.Equals(Path.GetFullPath(junctionAlias), Path.GetFullPath(fixture.Archive),
                    StringComparison.OrdinalIgnoreCase), "Fixture did not establish a second lexical path");
                object[] junctionArgs = { junctionAlias, execution, null };
                Equal(false, Call(fixture.History, null, "ValidateAuthenticationCookiePath", junctionArgs));
                Require(!string.IsNullOrWhiteSpace((string)junctionArgs[2]),
                    "Alternate-directory alias to protected archive escaped identity detection");
            }
            finally {
                if (File.Exists(hardAlias)) File.Delete(hardAlias);
                if (File.Exists(distinct)) File.Delete(distinct);
                if (Directory.Exists(junction)) Directory.Delete(junction);
            }
        }
    }

    private static void DownloadHistoryRejectsUntrustedRemoteEjsScripts() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string[] malicious = {
                "--remote-components ejs:github",
                "--remote-components=ejs:github",
                "--remote-c ejs:github",
                "\"--remote-components\" \"ejs:github\"",
                "--remote-components ejs:npm",
                "--extractor-args youtube-ejs:dev=true;repo=arbitrary/repository",
                "--extractor-args=youtube-ejs:dev=true;repo=arbitrary/repository",
                "--extractor-a youtube-ejs:repo=arbitrary/repository",
                "--extractor-args \"youtube-ejs:script_version=unverified\"",
                "--extractor-args \"youtube-ejs:dev=true\" --remote-c ejs:github"
            };
            foreach (string custom in malicious) {
                string arguments, error;
                object execution;
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    custom, out arguments, out error, out execution));
                Require(error.IndexOf("JavaScript", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    error.IndexOf("EJS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    error.IndexOf("remote", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Unverified EJS source was rejected without a useful explanation: " + custom);
                Equal(null, execution);
            }

            string safeArguments, safeError;
            object safeExecution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--extractor-args youtube:player_client=web", out safeArguments, out safeError, out safeExecution));
            Require(safeArguments.IndexOf("--download-archive", StringComparison.Ordinal) >= 0,
                "Safe extractor tuning lost native archive protection");
            Require(safeExecution != null, "Safe extractor tuning no longer prepares a protected session");

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            string disabledArguments, disabledError;
            object disabledExecution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--remote-components ejs:github --extractor-args youtube-ejs:dev=true",
                out disabledArguments, out disabledError, out disabledExecution));
            Equal(string.Empty, disabledArguments);
            Equal(null, disabledExecution);
        }
    }

    private static void DownloadHistoryRecoversRestrictedYtDlpIdSanitization() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            const string accentedId = "äabc";
            DownloadHistoryWriteMedia(fixture.Root, "Restricted-aabc.mp4");
            File.WriteAllText(fixture.Archive, "rokfin " + accentedId + Environment.NewLine, new UTF8Encoding(false));

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Healthy", DownloadHistoryStateName(analysis));
            Equal(1, Get(analysis, "FilenameRecovered"));
            Equal(0, Get(analysis, "UnresolvedMedia"));
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            const string leadingInvalidId = "/abc";
            DownloadHistoryWriteMedia(fixture.Root, "Restricted-abc.mp4");
            File.WriteAllText(fixture.Archive, "rokfin " + leadingInvalidId + Environment.NewLine, new UTF8Encoding(false));

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Healthy", DownloadHistoryStateName(analysis));
            Equal(1, Get(analysis, "FilenameRecovered"));
            Equal(0, Get(analysis, "UnresolvedMedia"));
        }
    }

    private static void DownloadHistoryRecoversSanitizedProviderIds() {
        const string id = "stream/31332";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string original = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Legacy Rokfin.mp4", "Rokfin", id);
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Missing", DownloadHistoryStateName(analysis));
            Equal(0, Get(analysis, "MigrationCount"));
            DownloadHistoryReconcile(fixture, string.Empty, false);
            string expected = Path.Combine(fixture.Root, "Legacy Rokfin-stream\u29F831332.mp4");
            Require(!File.Exists(expected), "Inventory created a renamed provider media path");
            Require(File.Exists(original), "Metadata-backed provider media was renamed during inventory");
            Require(File.Exists(Path.Combine(fixture.Root, "Legacy Rokfin.info.json")), "Metadata sidecar was renamed during inventory");
            Equal("rokfin " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());

            File.Delete(fixture.Archive);
            if (File.Exists(fixture.Archive + ".bak")) File.Delete(fixture.Archive + ".bak");
            DownloadHistoryReconcile(fixture, string.Empty, true);
            Equal("rokfin " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMedia(fixture.Root, "Restricted-stream_31332.mp4");
            File.WriteAllText(fixture.Archive, "rokfin " + id + "\r\n", new UTF8Encoding(false));
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Healthy", DownloadHistoryStateName(analysis));
            Equal(1, Get(analysis, "FilenameRecovered"));
        }
    }

    private static void DownloadHistoryContainsSplitChapterOutputs() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            Equal(true, DownloadHistoryArguments(fixture.History,
                "%(title)s-%(id)s.%(ext)s", "--split-chapters",
                out arguments, out error, out execution));
            Require(arguments.IndexOf("--paths", StringComparison.Ordinal) >= 0 &&
                    arguments.IndexOf("chapter:", StringComparison.OrdinalIgnoreCase) >= 0,
                "Protected split chapters do not have an app-owned chapter output path");
            Require(arguments.IndexOf(Path.GetFullPath(fixture.Root), StringComparison.OrdinalIgnoreCase) >= 0,
                "Protected chapter output path is not rooted in the active download library");

            object standard = New("youtube_dl_gui.DownloadInfo",
                "https://www.youtube.com/watch?v=9qFjkwAElDs");
            Set(standard.GetType(), standard, "Type", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Video"));
            Set(standard.GetType(), standard, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
            Set(standard.GetType(), standard, "CustomArguments", "--split-chapters");
            Require((bool)Call(standard.GetType(), standard, "GenerateArguments",
                (Action<string>)(delegate(string ignored) { })),
                "Protected split-chapter standard arguments failed to generate");
            string standardArgs = (string)Get(standard, "Arguments");
            Require(standardArgs.IndexOf("--split-chapters", StringComparison.Ordinal) >= 0 &&
                    standardArgs.LastIndexOf("--paths", StringComparison.Ordinal) >
                    standardArgs.IndexOf("--split-chapters", StringComparison.Ordinal),
                "App-owned chapter containment does not follow raw custom split-chapter arguments");

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History,
                "%(title)s-%(id)s.%(ext)s", "--split-chapters",
                out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryEscapesProtectedChapterPathArgument() {
        Type argumentList = T("youtube_dl_gui.ArgumentList");
        string syntheticChapterPath = "chapter:C:\\Library With Space\\";
        string escaped = (string)Call(argumentList, null, "EscapeArgument", syntheticChapterPath);
        Require(escaped.StartsWith("\"", StringComparison.Ordinal) &&
                escaped.EndsWith("\\\\\"", StringComparison.Ordinal),
            "Generic Windows argument escaping does not protect a quoted trailing backslash");

        string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
        string historySource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Classes", "DownloadHistory.cs"));
        Require(historySource.Contains("ArgumentList.EscapeArgument(\"chapter:\" + preparedChapterRootArgument)"),
            "Protected chapter output path is hand-quoted instead of using the Windows argument escaper");
    }

    private static void DownloadHistoryRecognizesSplitChapterIds() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMedia(fixture.Root, "Video - 001 Intro [" + id + "].mp4");
            File.WriteAllText(fixture.Archive, "youtube " + id + "\r\n", new UTF8Encoding(false));
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Healthy", DownloadHistoryStateName(analysis));
            Equal(1, Get(analysis, "FilenameRecovered"));
            Equal(0, Get(analysis, "UnresolvedMedia"));
        }
    }

    private static void DownloadHistoryRebuildsDerivedMediaAfterTotalArchiveLoss() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string parent = DownloadHistoryWriteMedia(fixture.Root, "Z Parent-" + id + ".mp4");
            string info = Path.ChangeExtension(parent, ".info.json");
            File.WriteAllText(info,
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"requested_formats\":[{\"format_id\":\"137\"},{\"format_id\":\"140\"}],\"format_id\":\"137+140\"}",
                new UTF8Encoding(false));
            string chapter = DownloadHistoryWriteMedia(fixture.Root, "A Chapter - 001 Intro [" + id + "].mp4");
            string keptFormat = DownloadHistoryWriteMedia(fixture.Root, "Z Parent-" + id + ".f137.webm");
            byte[] parentBefore = File.ReadAllBytes(parent);
            byte[] infoBefore = File.ReadAllBytes(info);
            byte[] chapterBefore = File.ReadAllBytes(chapter);
            byte[] keptBefore = File.ReadAllBytes(keptFormat);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(true, DownloadHistoryCanReconcile(rebuilt));
            Equal(3, Get(rebuilt, "CompletedMedia"));
            Equal(3, Get(rebuilt, "IdentifiedMedia"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
            Require(parentBefore.SequenceEqual(File.ReadAllBytes(parent)), "Derived-media rebuild rewrote canonical media");
            Require(infoBefore.SequenceEqual(File.ReadAllBytes(info)), "Derived-media rebuild rewrote canonical metadata");
            Require(chapterBefore.SequenceEqual(File.ReadAllBytes(chapter)), "Derived-media rebuild rewrote split chapter output");
            Require(keptBefore.SequenceEqual(File.ReadAllBytes(keptFormat)), "Derived-media rebuild rewrote retained format output");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string ownerStem = Path.Combine(fixture.Root, "Components-" + id);
            string info = ownerStem + ".info.json";
            File.WriteAllText(info,
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"format_id\":\"137+140\",\"formats\":[{\"format_id\":\"137\"},{\"format_id\":\"140\"},{\"format_id\":\"999\"}]}",
                new UTF8Encoding(false));
            string videoComponent = DownloadHistoryWriteMedia(fixture.Root, "Components-" + id + ".f137.webm");
            string audioComponent = DownloadHistoryWriteMedia(fixture.Root, "Components-" + id + ".f140.m4a");
            byte[] infoBefore = File.ReadAllBytes(info);
            byte[] videoBefore = File.ReadAllBytes(videoComponent);
            byte[] audioBefore = File.ReadAllBytes(audioComponent);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(true, DownloadHistoryCanReconcile(rebuilt));
            Equal(2, Get(rebuilt, "CompletedMedia"));
            Equal(2, Get(rebuilt, "IdentifiedMedia"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
            Require(infoBefore.SequenceEqual(File.ReadAllBytes(info)), "Component-only rebuild rewrote owner metadata");
            Require(videoBefore.SequenceEqual(File.ReadAllBytes(videoComponent)), "Component-only rebuild rewrote retained video format");
            Require(audioBefore.SequenceEqual(File.ReadAllBytes(audioComponent)), "Component-only rebuild rewrote retained audio format");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string ownerStem = Path.Combine(fixture.Root, "Unexpected-" + id);
            File.WriteAllText(ownerStem + ".info.json",
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"format_id\":\"137+140\",\"formats\":[{\"format_id\":\"137\"},{\"format_id\":\"140\"},{\"format_id\":\"999\"}]}",
                new UTF8Encoding(false));
            string unexpected = DownloadHistoryWriteMedia(fixture.Root, "Unexpected-" + id + ".f999.webm");
            byte[] unexpectedBefore = File.ReadAllBytes(unexpected);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Require(DownloadHistoryStateName(rebuilt) == "Partial" || DownloadHistoryStateName(rebuilt) == "Unsafe",
                "Unselected format component did not keep rebuild fail-closed");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive), "Unselected format component caused an archive rewrite");
            Require(unexpectedBefore.SequenceEqual(File.ReadAllBytes(unexpected)), "Unselected format component was modified");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Parent-" + id + ".mp4", "Youtube", id);
            string unrelated = DownloadHistoryWriteMedia(fixture.Root, "Unrelated-UNKNOWN_MEDIA.mp4");
            byte[] unrelatedBefore = File.ReadAllBytes(unrelated);
            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Require(DownloadHistoryStateName(rebuilt) == "Partial" || DownloadHistoryStateName(rebuilt) == "Unsafe",
                "Unrelated unresolved media did not keep rebuild fail-closed");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Require(!File.Exists(fixture.Archive), "Fail-closed derived-media rebuild wrote an archive despite unrelated unresolved media");
            Require(unrelatedBefore.SequenceEqual(File.ReadAllBytes(unrelated)), "Fail-closed derived-media rebuild modified unrelated media");
        }
    }

    private static void DownloadHistoryBoundsAllInfoJsonRecoveryPaths() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            Type history = fixture.History;
            int cap = (int)history.GetField("MaxInfoJsonBytes", All).GetRawConstantValue();
            int tokenCap = (int)history.GetField("MaxInfoJsonStructuralTokens", All).GetRawConstantValue();
            string normal = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Normal-" + id + ".mp4", "Youtube", id);
            string exact = Path.ChangeExtension(normal, ".info.json");
            // Exact-byte budget and a genuinely large single description.
            string prefix = "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"description\":\"";
            string suffix = "\"}";
            File.WriteAllText(exact, prefix + new string('x', cap - prefix.Length - suffix.Length) + suffix, new UTF8Encoding(false));
            Equal((long)cap, new FileInfo(exact).Length);
            Require(Call(history, null, "ReadBoundedInfoJson", exact) != null, "Exact-limit metadata was rejected");
            File.AppendAllText(exact, " ", new UTF8Encoding(false));
            Equal(null, Call(history, null, "ReadBoundedInfoJson", exact));
            File.WriteAllText(exact, "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\"}", new UTF8Encoding(true));
            Require(Call(history, null, "ReadBoundedInfoJson", exact) != null, "UTF-8 BOM metadata was rejected");

            string deep = DownloadHistoryWriteMedia(fixture.Root, "Deep.mp4");
            string deepInfo = Path.ChangeExtension(deep, ".info.json");
            File.WriteAllText(deepInfo, "{\"id\":\"deep\",\"extractor_key\":\"Youtube\",\"data\":" +
                new string('[', 300) + "0" + new string(']', 300) + "}", new UTF8Encoding(false));
            Equal(null, Call(history, null, "ReadBoundedInfoJson", deepInfo));

            string dense = DownloadHistoryWriteMedia(fixture.Root, "Dense.mp4");
            string denseInfo = Path.ChangeExtension(dense, ".info.json");
            File.WriteAllText(denseInfo, "{\"id\":\"dense\",\"extractor_key\":\"Youtube\",\"data\":[" +
                string.Join(",", Enumerable.Repeat("0", tokenCap + 1)) + "]}", new UTF8Encoding(false));
            Equal(null, Call(history, null, "ReadBoundedInfoJson", denseInfo));

            string bad = DownloadHistoryWriteMedia(fixture.Root, "Bad.mp4");
            string badInfo = Path.ChangeExtension(bad, ".info.json");
            File.WriteAllBytes(badInfo, new byte[] { 0x7b, 0x22, 0xff, 0x22, 0x7d });
            object[] invalid = { bad, null, null, null };
            Equal(null, Call(history, null, "TryRecoverFromInfoJson", invalid));

            List<string> oversized = new List<string>();
            for (int i = 0; i < 3; i++) {
                string media = DownloadHistoryWriteMedia(fixture.Root, "Large-" + i + ".mp4");
                string info = Path.ChangeExtension(media, ".info.json");
                using (FileStream stream = File.Create(info)) stream.SetLength((long)cap * 4 + i);
                oversized.Add(info);
                Equal(false, Call(history, null, "MetadataSelectsFormatId", info, "137"));
            }
            string[] metadata = new[] { exact, deepInfo, denseInfo, badInfo }.Concat(oversized).ToArray();
            long[] sizes = metadata.Select(path => new FileInfo(path).Length).ToArray();
            string[] hashes = metadata.Select(FileSha256).ToArray();
            object report = Call(history, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal(false, DownloadHistoryCanReconcile(report));
            Equal(1, Get(report, "IdentifiedMedia"));
            Equal(6, Get(report, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive), "Unresolved metadata caused archive publication");
            for (int i = 0; i < metadata.Length; i++) {
                Equal(sizes[i], new FileInfo(metadata[i]).Length);
                Equal(hashes[i], FileSha256(metadata[i]));
            }
            foreach (string path in metadata.Skip(1)) {
                File.Delete(Path.ChangeExtension(path.Substring(0, path.Length - ".info.json".Length), ".mp4"));
                File.Delete(path);
            }
            object recovered = Call(history, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(recovered));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
        }
    }

    private static void DownloadHistoryIgnoresOnlyOwnedPostprocessWorkingMedia() {
        const string id = "9qFjkwAElDs", other = "9qFjkwAElDt";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string owner = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Parent-" + id + ".mp4", "Youtube", id);
            string temp = DownloadHistoryWriteMedia(fixture.Root, "Parent-" + id + ".temp.mp4");
            string keyframes = DownloadHistoryWriteMedia(fixture.Root, "Parent-" + id + ".keyframes.temp.mp4");
            string absentOwner = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Missing-" + other + ".mp4", "Youtube", other);
            File.Delete(absentOwner);
            string unfinished = DownloadHistoryWriteMedia(fixture.Root, "Missing-" + other + ".temp.mp4");
            string[] paths = { owner, Path.ChangeExtension(owner, ".info.json"), temp, keyframes, unfinished,
                Path.ChangeExtension(absentOwner, ".info.json") };
            byte[][] before = paths.Select(File.ReadAllBytes).ToArray();
            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(1, Get(rebuilt, "CompletedMedia"));
            Equal(1, Get(rebuilt, "IdentifiedMedia"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
            for (int i = 0; i < paths.Length; i++)
                Require(before[i].SequenceEqual(File.ReadAllBytes(paths[i])), "Recovery modified working/owner file: " + paths[i]);
        }
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Parent-" + id + ".mp4", "Youtube", id);
            string unowned = DownloadHistoryWriteMedia(fixture.Root, "Unrelated-" + id + ".temp.mp4");
            byte[] before = File.ReadAllBytes(unowned);
            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive), "Unowned .temp file caused a ledger rewrite");
            Require(before.SequenceEqual(File.ReadAllBytes(unowned)), "Unowned file modified");
        }
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            Set(fixture.Downloads, null, "fileNameSchema", "%(title)s-%(id)s.temp.%(ext)s");
            string owner = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Literal-" + id + ".temp.mp4", "Youtube", id);
            string temp = DownloadHistoryWriteMedia(fixture.Root, "Literal-" + id + ".temp.temp.mp4");
            string keyframes = DownloadHistoryWriteMedia(fixture.Root, "Literal-" + id + ".temp.keyframes.temp.mp4");
            string[] paths = { owner, Path.ChangeExtension(owner, ".info.json"), temp, keyframes };
            byte[][] before = paths.Select(File.ReadAllBytes).ToArray();
            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(1, Get(rebuilt, "CompletedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
            for (int i = 0; i < paths.Length; i++)
                Require(before[i].SequenceEqual(File.ReadAllBytes(paths[i])), "Literal-schema media modified");
        }
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            // Both a historical plain schema and a literal .temp schema
            // are known. Ambiguity must not hide canonical user media.
            Set(fixture.Downloads, null, "fileNameSchema", "%(title)s-%(id)s.temp.%(ext)s");
            fixture.History.GetField("fKnownFileNameSchemas", All).SetValue(null, "%(title)s-%(id)s.%(ext)s");
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Ambiguous-" + id + ".mp4", "Youtube", id);
            string canonical = DownloadHistoryWriteMedia(fixture.Root, "Ambiguous-" + id + ".temp.mp4");
            byte[] before = File.ReadAllBytes(canonical);
            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive), "Ambiguous literal .temp media was hidden");
            Require(before.SequenceEqual(File.ReadAllBytes(canonical)), "Ambiguous media modified");
        }
    }

    private static void DownloadHistoryWorkingResidueDoesNotInflateKnownLedgerInventory() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string owner = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Parent-" + id + ".mp4", "Youtube", id);
            string temp = DownloadHistoryWriteMedia(fixture.Root, "Parent-" + id + ".temp.mp4");
            string keyframes = DownloadHistoryWriteMedia(fixture.Root, "Parent-" + id + ".keyframes.temp.mp4");
            string[] paths = { owner, Path.ChangeExtension(owner, ".info.json"), temp, keyframes };
            string[] before = paths.Select(FileSha256).ToArray();
            File.WriteAllText(fixture.Archive, "youtube " + id + "\r\n", new UTF8Encoding(false));
            object checkedLibrary = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Healthy", DownloadHistoryStateName(checkedLibrary));
            Equal(1, Get(checkedLibrary, "CompletedMedia"));
            Equal(1, Get(checkedLibrary, "IdentifiedMedia"));
            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(1, Get(rebuilt, "CompletedMedia"));
            Equal(1, Get(rebuilt, "ArchiveEntries"));
            for (int i = 0; i < paths.Length; i++) Equal(before[i], FileSha256(paths[i]));
        }
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Parent-" + id + ".mp4", "Youtube", id);
            string candidate = DownloadHistoryWriteMedia(fixture.Root, "Parent-" + id + ".temp.mp4");
            // The exact same stem can be a different extractor's canonical
            // source ID. An ambiguous known identity must not be hidden.
            File.WriteAllText(fixture.Archive, "youtube " + id + "\r\ngeneric " + id + ".temp\r\n", new UTF8Encoding(false));
            string hash = FileSha256(candidate);
            Type matcher = fixture.History.GetNestedType("FileNameIdentityMatcher", All);
            object match = Activator.CreateInstance(matcher, All, null,
                new object[] { new[] { "youtube " + id, "generic " + id + ".temp" } }, null);
            Equal(true, Call(matcher, match, "HasCanonicalStem", candidate));
            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal(2, Get(rebuilt, "CompletedMedia"));
            Require(DownloadHistoryArchiveLines(fixture.Archive).Contains("generic " + id + ".temp"), "Distinct known archive identity was dropped");
            Equal(hash, FileSha256(candidate));
        }
    }

    private static void DownloadHistoryRebuildsRetainedPostprocessOriginalsAfterTotalArchiveLoss() {
        const string id = "9qFjkwAElDs";

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string owner = DownloadHistoryWriteMediaWithInfo(
                fixture.Root, "Parent-" + id + ".mp4", "Youtube", id);
            string info = Path.ChangeExtension(owner, ".info.json");
            string uncut = DownloadHistoryWriteMedia(
                fixture.Root, "Parent-" + id + ".uncut.mp4");
            byte[] ownerBefore = File.ReadAllBytes(owner);
            byte[] infoBefore = File.ReadAllBytes(info);
            byte[] uncutBefore = File.ReadAllBytes(uncut);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary",
                string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(true, DownloadHistoryCanReconcile(rebuilt));
            Equal(2, Get(rebuilt, "CompletedMedia"));
            Equal(2, Get(rebuilt, "IdentifiedMedia"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
            Require(ownerBefore.SequenceEqual(File.ReadAllBytes(owner)),
                "Retained-uncut rebuild modified canonical media");
            Require(infoBefore.SequenceEqual(File.ReadAllBytes(info)),
                "Retained-uncut rebuild modified authoritative metadata");
            Require(uncutBefore.SequenceEqual(File.ReadAllBytes(uncut)),
                "Retained-uncut rebuild modified the retained original");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(
                fixture.Root, "Parent-" + id + ".mp4", "Youtube", id);
            string unrelatedUncut = DownloadHistoryWriteMedia(
                fixture.Root, "Unrelated-" + id + ".uncut.mp4");
            byte[] unrelatedBefore = File.ReadAllBytes(unrelatedUncut);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary",
                string.Empty, true, false, string.Empty);
            Require(DownloadHistoryStateName(rebuilt) == "Partial" ||
                    DownloadHistoryStateName(rebuilt) == "Unsafe",
                "Unowned same-ID .uncut media did not keep rebuild fail-closed");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive),
                "Unowned same-ID .uncut media caused an archive rewrite");
            Require(unrelatedBefore.SequenceEqual(File.ReadAllBytes(unrelatedUncut)),
                "Fail-closed retained-uncut rebuild modified unrelated media");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string owner = DownloadHistoryWriteMediaWithInfo(
                fixture.Root, "Audio-" + id + ".m4a", "Youtube", id);
            string info = Path.ChangeExtension(owner, ".info.json");
            string original = DownloadHistoryWriteMedia(
                fixture.Root, "Audio-" + id + ".orig.m4a");
            byte[] ownerBefore = File.ReadAllBytes(owner);
            byte[] infoBefore = File.ReadAllBytes(info);
            byte[] originalBefore = File.ReadAllBytes(original);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary",
                string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(true, DownloadHistoryCanReconcile(rebuilt));
            Equal(2, Get(rebuilt, "CompletedMedia"));
            Equal(2, Get(rebuilt, "IdentifiedMedia"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
            Require(ownerBefore.SequenceEqual(File.ReadAllBytes(owner)),
                "Retained-orig rebuild modified canonical media");
            Require(infoBefore.SequenceEqual(File.ReadAllBytes(info)),
                "Retained-orig rebuild modified authoritative metadata");
            Require(originalBefore.SequenceEqual(File.ReadAllBytes(original)),
                "Retained-orig rebuild modified the retained original");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(
                fixture.Root, "Audio-" + id + ".m4a", "Youtube", id);
            string unrelatedOrig = DownloadHistoryWriteMedia(
                fixture.Root, "Unrelated-" + id + ".orig.m4a");
            byte[] unrelatedBefore = File.ReadAllBytes(unrelatedOrig);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary",
                string.Empty, true, false, string.Empty);
            Require(DownloadHistoryStateName(rebuilt) == "Partial" ||
                    DownloadHistoryStateName(rebuilt) == "Unsafe",
                "Unowned same-ID .orig media did not keep rebuild fail-closed");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive),
                "Unowned same-ID .orig media caused an archive rewrite");
            Require(unrelatedBefore.SequenceEqual(File.ReadAllBytes(unrelatedOrig)),
                "Fail-closed retained-orig rebuild modified unrelated media");
        }
    }

    private static void DownloadHistoryValidatesRetainedFormatComponents() {
        const string id = "9qFjkwAElDs";

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string ownerStem = Path.Combine(fixture.Root, "Punctuation-" + id);
            string info = ownerStem + ".info.json";
            const string formatId = "audio.main (English)";
            File.WriteAllText(info,
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"requested_formats\":[{\"format_id\":\"" + formatId + "\"}]}",
                new UTF8Encoding(false));
            string component = DownloadHistoryWriteMedia(fixture.Root,
                "Punctuation-" + id + ".f" + formatId + ".m4a");
            byte[] infoBefore = File.ReadAllBytes(info);
            byte[] componentBefore = File.ReadAllBytes(component);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(true, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "CompletedMedia"));
            Equal(1, Get(rebuilt, "IdentifiedMedia"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
            Require(infoBefore.SequenceEqual(File.ReadAllBytes(info)), "Punctuation format recovery rewrote owner metadata");
            Require(componentBefore.SequenceEqual(File.ReadAllBytes(component)), "Punctuation format recovery rewrote retained component");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string parent = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Parent-" + id + ".mp4", "Youtube", id);
            string info = Path.ChangeExtension(parent, ".info.json");
            File.WriteAllText(info,
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"requested_formats\":[{\"format_id\":\"137\"}],\"format_id\":\"137\"}",
                new UTF8Encoding(false));
            string unexpected = DownloadHistoryWriteMedia(fixture.Root, "Parent-" + id + ".f999.webm");
            byte[] parentBefore = File.ReadAllBytes(parent);
            byte[] infoBefore = File.ReadAllBytes(info);
            byte[] unexpectedBefore = File.ReadAllBytes(unexpected);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Require(DownloadHistoryStateName(rebuilt) == "Partial" || DownloadHistoryStateName(rebuilt) == "Unsafe",
                "Canonical parent identity incorrectly promoted an unselected retained component");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive), "Unselected retained component caused an archive rewrite");
            Require(parentBefore.SequenceEqual(File.ReadAllBytes(parent)), "Fail-closed retained-component check rewrote canonical media");
            Require(infoBefore.SequenceEqual(File.ReadAllBytes(info)), "Fail-closed retained-component check rewrote canonical metadata");
            Require(unexpectedBefore.SequenceEqual(File.ReadAllBytes(unexpected)), "Fail-closed retained-component check rewrote unexpected media");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string ownerStem = Path.Combine(fixture.Root, "Mismatch-" + id);
            File.WriteAllText(ownerStem + ".info.json",
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"requested_formats\":[{\"format_id\":\"137\"}],\"format_id\":\"137+999\"}",
                new UTF8Encoding(false));
            string unexpected = DownloadHistoryWriteMedia(fixture.Root, "Mismatch-" + id + ".f999.webm");

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Require(DownloadHistoryStateName(rebuilt) == "Partial" || DownloadHistoryStateName(rebuilt) == "Unsafe",
                "Combined format_id fallback overrode authoritative requested_formats");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive), "Inconsistent retained-format metadata caused an archive rewrite");
            Require(File.Exists(unexpected), "Inconsistent retained-format metadata modified the candidate");
        }
    }

    private static void DownloadHistoryDisambiguatesCleanMergedFormatIds() {
        const string id = "9qFjkwAElDs";

        // Clean yt-dlp info JSON removes requested_formats. A selected format ID may itself
        // contain '+', so the merged top-level format_id must be decomposed against the
        // preserved formats catalogue instead of blindly splitting on every plus sign.
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string ownerStem = Path.Combine(fixture.Root, "Plus-" + id);
            string info = ownerStem + ".info.json";
            File.WriteAllText(info,
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"format_id\":\"video+audio+main\",\"formats\":[{\"format_id\":\"video\"},{\"format_id\":\"audio+main\"},{\"format_id\":\"main\"}]}",
                new UTF8Encoding(false));
            string component = DownloadHistoryWriteMedia(fixture.Root, "Plus-" + id + ".faudio+main.m4a");
            byte[] infoBefore = File.ReadAllBytes(info);
            byte[] componentBefore = File.ReadAllBytes(component);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(true, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "CompletedMedia"));
            Equal(1, Get(rebuilt, "IdentifiedMedia"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
            Require(infoBefore.SequenceEqual(File.ReadAllBytes(info)), "Plus-bearing format proof rewrote clean metadata");
            Require(componentBefore.SequenceEqual(File.ReadAllBytes(component)), "Plus-bearing format proof rewrote retained media");
        }

        // If the same combined string has multiple valid decompositions, a component is
        // recoverable only when every decomposition proves that exact format was selected.
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string ownerStem = Path.Combine(fixture.Root, "Ambiguous-" + id);
            File.WriteAllText(ownerStem + ".info.json",
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"format_id\":\"video+audio+main\",\"formats\":[{\"format_id\":\"video\"},{\"format_id\":\"audio+main\"},{\"format_id\":\"audio\"},{\"format_id\":\"main\"}]}",
                new UTF8Encoding(false));
            string ambiguous = DownloadHistoryWriteMedia(fixture.Root, "Ambiguous-" + id + ".fmain.m4a");
            byte[] ambiguousBefore = File.ReadAllBytes(ambiguous);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Require(DownloadHistoryStateName(rebuilt) == "Partial" || DownloadHistoryStateName(rebuilt) == "Unsafe",
                "Ambiguous clean format_id decomposition promoted an unproven component");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive), "Ambiguous clean format proof caused an archive rewrite");
            Require(ambiguousBefore.SequenceEqual(File.ReadAllBytes(ambiguous)), "Ambiguous clean format proof modified retained media");
        }

        // A .f<format> component needs persisted catalogue evidence after clean-info stripping.
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string ownerStem = Path.Combine(fixture.Root, "NoCatalogue-" + id);
            File.WriteAllText(ownerStem + ".info.json",
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"format_id\":\"137+140\"}",
                new UTF8Encoding(false));
            string component = DownloadHistoryWriteMedia(fixture.Root, "NoCatalogue-" + id + ".f137.webm");

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Require(DownloadHistoryStateName(rebuilt) == "Partial" || DownloadHistoryStateName(rebuilt) == "Unsafe",
                "Retained component without a persisted formats catalogue was treated as authoritatively selected");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive), "Unproven clean retained component caused an archive rewrite");
            Require(File.Exists(component), "Unproven clean retained component was modified");
        }
    }


    private static void DownloadHistoryRejectsLocalExtractorPageSubstitution() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] { "--load-pages", "--load-p" }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    custom, out arguments, out error, out execution));
                Require(error.IndexOf("page", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("source", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("extract", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Local extractor-page substitution was rejected without an actionable explanation: " + custom);
                Equal(null, execution);
            }

            Require(DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--dump-pages", out arguments, out error, out execution),
                "Console-only extractor page dumping was unnecessarily blocked: " + error);
            Require(execution != null, "Console-only page-debug option lost the protected execution context");

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--load-pages", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
            Equal(null, execution);
        }
    }


    private static void DownloadHistoryRejectsExtractorPageDumpWrites() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            foreach (string custom in new[] { "--write-pages", "--write-pa" }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                    custom, out arguments, out error, out execution));
                Require(error.IndexOf("page", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("write", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("state", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Extractor page-dump write was rejected without an actionable explanation: " + custom);
                Equal(null, execution);
            }

            Require(DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--dump-pages", out arguments, out error, out execution),
                "Console-only page dumping was unnecessarily blocked: " + error);
            Require(execution != null, "Console-only page dumping lost the protected execution context");

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s",
                "--write-pages", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
            Equal(null, execution);
        }
    }


    private static void DownloadHistoryDoesNotInferYoutubeFromIdShape() {
        const string ambiguousId = "ABCDEFGHIJK";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMedia(fixture.Root, "Generic-" + ambiguousId + ".mp4");
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Unsafe", DownloadHistoryStateName(analysis));
            Equal(1, Get(analysis, "UnresolvedMedia"));
            Equal(false, DownloadHistoryCanReconcile(analysis));
            Require(!File.Exists(fixture.Archive), "Ambiguous 11-character filename ID was incorrectly promoted into a YouTube archive entry");
        }
    }


    private static void DownloadHistoryRejectsDisplayExtractorAsNativeIdentity() {
        const string id = "UgytZKpehg-hEMBSn3F4AaABCQ";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string media = DownloadHistoryWriteMedia(fixture.Root, "Clip metadata.mp4");
            string stem = Path.Combine(Path.GetDirectoryName(media), Path.GetFileNameWithoutExtension(media));
            File.WriteAllText(stem + ".info.json",
                "{\"id\":\"" + id + "\",\"extractor\":\"youtube:clip\"}", new UTF8Encoding(false));

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Unsafe", DownloadHistoryStateName(analysis));
            Equal(0, Get(analysis, "MetadataRecovered"));
            Equal(1, Get(analysis, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive),
                "Display-style extractor metadata was promoted into a native archive identity");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string media = DownloadHistoryWriteMedia(fixture.Root, "Clip native key.mp4");
            string stem = Path.Combine(Path.GetDirectoryName(media), Path.GetFileNameWithoutExtension(media));
            File.WriteAllText(stem + ".info.json",
                "{\"id\":\"" + id + "\",\"extractor\":\"youtube:clip\",\"ie_key\":\"YoutubeClip\"}", new UTF8Encoding(false));

            object reconciled = Call(fixture.History, null, "ReconcileLibrary", string.Empty, true, false);
            Equal("Healthy", DownloadHistoryStateName(reconciled));
            Equal("youtubeclip " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
        }
    }

    private static void DownloadHistoryUsesTopLevelInfoJsonIdentity() {
        const string correctId = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string media = DownloadHistoryWriteMedia(fixture.Root, "Nested Metadata.mp4");
            string stem = Path.Combine(Path.GetDirectoryName(media), Path.GetFileNameWithoutExtension(media));
            File.WriteAllText(stem + ".info.json", "{\"formats\":[{\"id\":\"WRONG_ID_01\",\"extractor_key\":\"WrongExtractor\"}],\"id\":\"" + correctId + "\",\"extractor_key\":\"Youtube\"}", new UTF8Encoding(false));

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Missing", DownloadHistoryStateName(analysis));
            Equal(1, Get(analysis, "MetadataRecovered"));
            DownloadHistoryReconcile(fixture, string.Empty, false);
            Equal("youtube " + correctId, DownloadHistoryArchiveLines(fixture.Archive).Single());
            Require(File.Exists(media), "Metadata recovery renamed the original media");
            Require(File.Exists(stem + ".info.json"), "Metadata recovery renamed the original info sidecar");
            Require(!File.Exists(Path.Combine(fixture.Root, "Nested Metadata-" + correctId + ".mp4")), "Metadata recovery created a renamed media path");
            Require(!File.Exists(Path.Combine(fixture.Root, "Nested Metadata-WRONG_ID_01.mp4")), "Nested metadata identity was incorrectly trusted as the media identity");
        }
    }

    private static void DownloadHistoryMigratesLegacyMetadata() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string original = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Legacy Title.mp4", "Youtube", id);
            string metadata = Path.Combine(fixture.Root, "Legacy Title.info.json");
            byte[] mediaBefore = File.ReadAllBytes(original);
            byte[] metadataBefore = File.ReadAllBytes(metadata);
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Missing", DownloadHistoryStateName(analysis));
            Equal(0, Get(analysis, "MigrationCount"));
            Equal(1, Get(analysis, "MetadataRecovered"));

            object reconciled = Call(fixture.History, null, "ReconcileLibrary", string.Empty, true, false);
            Equal("Healthy", DownloadHistoryStateName(reconciled));
            Require(File.Exists(original) && File.Exists(metadata), "Legacy inventory changed existing paths");
            Require(mediaBefore.SequenceEqual(File.ReadAllBytes(original)), "Legacy inventory rewrote media contents");
            Require(metadataBefore.SequenceEqual(File.ReadAllBytes(metadata)), "Legacy inventory rewrote metadata contents");
            Require(!File.Exists(Path.Combine(fixture.Root, "Legacy Title-" + id + ".mp4")), "Legacy inventory created a renamed media path");
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
        }
    }

    private static void DownloadHistoryInventoryNeverMutatesMediaFamilies() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string directory = Path.Combine(fixture.Root, "youtube.com", "Video", "Casual Geographic");
            Directory.CreateDirectory(directory);
            string media = DownloadHistoryWriteMediaWithInfo(directory, "Animal Facts That I Got WRONG-" + id + ".webm", "Youtube", id);
            string stem = Path.Combine(directory, "Animal Facts That I Got WRONG-" + id);
            File.WriteAllText(stem + ".description", "description", new UTF8Encoding(false));
            File.WriteAllText(stem + ".webp", "thumbnail", new UTF8Encoding(false));
            File.WriteAllText(stem + ".vtt", "subtitle", new UTF8Encoding(false));
            File.WriteAllText(stem + ".live_chat.json", "{\"chat\":true}", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(directory, "Casual Geographic - Videos-channel.info.json"), "{\"id\":\"channel\"}", new UTF8Encoding(false));
            string[] paths = Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly);
            Dictionary<string, byte[]> before = paths.ToDictionary(path => path, path => File.ReadAllBytes(path), StringComparer.OrdinalIgnoreCase);

            DownloadHistoryReconcile(fixture, string.Empty, false);
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
            Equal(before.Count, Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly).Length);
            foreach (KeyValuePair<string, byte[]> item in before) {
                Require(File.Exists(item.Key), "Inventory moved or renamed existing library file: " + item.Key);
                Require(item.Value.SequenceEqual(File.ReadAllBytes(item.Key)), "Inventory rewrote existing library file: " + item.Key);
            }
            Require(File.Exists(media), "Inventory moved the representative media file");
        }
    }

    // Historical reviewed name retained until the independent regression
    // manifest can be revised. There is no media migration anymore. This
    // distinct failure fixture tests the current non-mutating transaction.
    private static void DownloadHistoryMigrationFailureRollsBackMedia() {
        const string first = "9qFjkwAElDs", second = "9qFjkwAElDt";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string initial = DownloadHistoryWriteMediaWithInfo(fixture.Root, "First-" + first + ".mp4", "Youtube", first);
            DownloadHistoryEnable(fixture, string.Empty);
            string media = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Legacy Title.mp4", "Youtube", second);
            string stem = Path.Combine(fixture.Root, "Legacy Title");
            File.WriteAllText(stem + ".description", "description", new UTF8Encoding(false));
            File.WriteAllText(stem + ".vtt", "subtitle", new UTF8Encoding(false));
            string[] mediaFiles = { initial, Path.ChangeExtension(initial, ".info.json"),
                media, stem + ".info.json", stem + ".description", stem + ".vtt" };
            string[] before = mediaFiles.Select(FileSha256).ToArray();
            string primaryHash = FileSha256(fixture.Archive);
            string backupHash = FileSha256(fixture.Archive + ".bak");
            // Reads remain allowed; the actual archive replace/write must fail.
            using (FileStream denyWrite = new FileStream(fixture.Archive, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                object refused = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
                Equal("Unavailable", DownloadHistoryStateName(refused));
                Equal(false, DownloadHistoryCanReconcile(refused));
                Equal(primaryHash, FileSha256(fixture.Archive));
                Equal(backupHash, FileSha256(fixture.Archive + ".bak"));
                for (int i = 0; i < mediaFiles.Length; i++) Equal(before[i], FileSha256(mediaFiles[i]));
            }
            object recovered = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(recovered));
            string[] entries = DownloadHistoryArchiveLines(fixture.Archive);
            Equal(2, entries.Length);
            Require(entries.Contains("youtube " + first) && entries.Contains("youtube " + second),
                "Rebuild could not retry safely after the injected refusal");
            Equal(FileSha256(fixture.Archive), FileSha256(fixture.Archive + ".bak"));
            for (int i = 0; i < mediaFiles.Length; i++) Equal(before[i], FileSha256(mediaFiles[i]));
        }
    }

    private static void DownloadHistoryBlocksPartialAndUnsafeLibraries() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Known-" + id + ".mp4", "Youtube", id);
            DownloadHistoryWriteMedia(fixture.Root, "Unknown.mp4");
            object partial = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Partial", DownloadHistoryStateName(partial));
            Equal(false, DownloadHistoryCanReconcile(partial));
            Require(!File.Exists(fixture.Archive), "Partial library unexpectedly initialized an archive");

            File.Delete(Path.Combine(fixture.Root, "Known-" + id + ".mp4"));
            for (int i = 0; i < 2048; i++) DownloadHistoryWriteMedia(fixture.Root, "unknown\\item-" + i.ToString("D4") + ".mp4");
            object unsafeReport = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Unsafe", DownloadHistoryStateName(unsafeReport));
            Equal(false, DownloadHistoryCanReconcile(unsafeReport));
            Require((int)Get(unsafeReport, "UnresolvedMedia") >= 2049, "Large unidentified library was not counted as unresolved");
            Require(!File.Exists(fixture.Archive), "Unsafe library silently created an empty archive");
        }
    }

    private static void DownloadHistoryUnexpectedLossRequiresExplicitReset() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            object report = DownloadHistoryEnable(fixture, string.Empty);
            Require(File.Exists(fixture.Archive), "Initial archive was not created");
            File.Delete(fixture.Archive);
            if (File.Exists(fixture.Archive + ".bak")) File.Delete(fixture.Archive + ".bak");

            object missing = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Missing", DownloadHistoryStateName(missing));
            Equal(false, DownloadHistoryCanReconcile(missing));

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Call(fixture.History, null, "ResetHistory");
            Equal(false, fixture.History.GetProperty("EverEnabled", All).GetValue(null, null));
            object resetState = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Missing", DownloadHistoryStateName(resetState));
            Equal(true, DownloadHistoryCanReconcile(resetState));
        }
    }

    private static void DownloadHistoryBackupRefreshRejectsCorruption() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            File.WriteAllText(fixture.Archive, "youtube 9qFjkwAElDs\r\nyoutube aB_Cd-Ef123\r\n", new UTF8Encoding(false));
            Call(fixture.History, null, "RefreshBackupAfterRun");
            string backupBefore = File.ReadAllText(fixture.Archive + ".bak", new UTF8Encoding(false));
            Require(backupBefore.Contains("youtube aB_Cd-Ef123"), "Successful native archive append was not copied to backup");

            File.WriteAllText(fixture.Archive, "youtube poisoned123\r\ninvalid-line-without-space\r\n", new UTF8Encoding(false));
            Call(fixture.History, null, "RefreshBackupAfterRun");
            Equal(backupBefore, File.ReadAllText(fixture.Archive + ".bak", new UTF8Encoding(false)));

            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            string repaired = File.ReadAllText(fixture.Archive, new UTF8Encoding(false));
            Require(repaired.Contains("youtube 9qFjkwAElDs") && repaired.Contains("youtube aB_Cd-Ef123"), "Valid backup was not restored after primary corruption");
            Require(repaired.IndexOf("poisoned123", StringComparison.Ordinal) < 0, "Corrupt primary content survived backup recovery");
        }
    }

    private static void DownloadHistoryValidArchiveTruncationPreservesBackup() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            File.WriteAllText(fixture.Archive, "youtube oldEntry001\r\n", new UTF8Encoding(false));
            Call(fixture.History, null, "RefreshBackupAfterRun");
            Require(DownloadHistoryArchiveLines(fixture.Archive + ".bak").Contains("youtube oldEntry001"), "Known-good archive entry was not backed up");

            File.WriteAllText(fixture.Archive, "youtube newEntry002\r\n", new UTF8Encoding(false));
            Call(fixture.History, null, "RefreshBackupAfterRun");
            string[] preserved = DownloadHistoryArchiveLines(fixture.Archive + ".bak");
            Require(preserved.Contains("youtube oldEntry001") && !preserved.Contains("youtube newEntry002"), "A truncated primary archive overwrote the last good backup");

            object report = Call(fixture.History, null, "ReconcileLibrary", string.Empty, true, true);
            Equal("Healthy", DownloadHistoryStateName(report));
            string[] repaired = DownloadHistoryArchiveLines(fixture.Archive);
            Require(repaired.Contains("youtube oldEntry001") && repaired.Contains("youtube newEntry002"), "Reconciliation did not union the valid primary archive with its last good backup");
            string[] refreshed = DownloadHistoryArchiveLines(fixture.Archive + ".bak");
            Require(refreshed.Contains("youtube oldEntry001") && refreshed.Contains("youtube newEntry002"), "Reconciliation did not refresh the backup after repairing archive truncation");
        }
    }

    private static void DownloadHistoryCorruptArchiveDoesNotTrustPartialLines() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Recovered-" + id + ".mp4", "Youtube", id);
            DownloadHistoryEnable(fixture, string.Empty);
            Require(File.Exists(fixture.Archive + ".bak"), "Established default archive did not create its expected backup");
            File.WriteAllText(fixture.Archive, "youtube poisoned123\r\ninvalid-line-without-space\r\n", new UTF8Encoding(false));

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Invalid", DownloadHistoryStateName(analysis));
            Equal(true, DownloadHistoryCanReconcile(analysis));
            DownloadHistoryReconcile(fixture, string.Empty, true);
            string[] lines = DownloadHistoryArchiveLines(fixture.Archive);
            Equal(1, lines.Length);
            Equal("youtube " + id, lines[0]);
            Require(lines.All(x => x.IndexOf("poisoned123", StringComparison.Ordinal) < 0), "Parser trusted entries preceding a corrupt established archive line");
        }
    }

    private static void DownloadHistoryRefusesUninitializedDefaultArchiveCollision() {
        const string id = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Existing-" + id + ".mp4", "Youtube", id);
            byte[] collision = new UTF8Encoding(false).GetBytes("THIS DEFAULT-NAMED FILE WAS NOT CREATED BY DOWNLOAD HISTORY\r\n");
            File.WriteAllBytes(fixture.Archive, collision);

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Invalid", DownloadHistoryStateName(analysis));
            Equal(false, DownloadHistoryCanReconcile(analysis));

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Invalid", DownloadHistoryStateName(rebuilt));
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Require(collision.SequenceEqual(File.ReadAllBytes(fixture.Archive)),
                "First-use reconciliation overwrote an uninitialized default archive-path collision");
            Require(!File.Exists(fixture.Archive + ".bak"),
                "First-use default collision created a backup and thereby claimed ownership of an unrelated file");
        }
    }

    private static void DownloadHistoryDisableReenableReconcilesChanges() {
        const string first = "9qFjkwAElDs";
        const string second = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "First-" + first + ".mp4", "Youtube", first);
            DownloadHistoryEnable(fixture, string.Empty);
            string beforeDisable = File.ReadAllText(fixture.Archive, new UTF8Encoding(false));
            Require(File.Exists(fixture.Archive + ".bak"), "Backup was not preserved before disable test");

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            Equal(string.Empty, arguments);
            Equal(beforeDisable, File.ReadAllText(fixture.Archive, new UTF8Encoding(false)));
            Require(File.Exists(fixture.Archive + ".bak"), "Disabling history deleted the backup");
            Equal("Dormant", fixture.History.GetProperty("LastReport", All).GetValue(null, null).GetType().GetProperty("State", All).GetValue(fixture.History.GetProperty("LastReport", All).GetValue(null, null), null).ToString());

            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Second-" + second + ".webm", "Youtube", second);
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Missing", DownloadHistoryStateName(analysis));
            object reconciled = DownloadHistoryReconcile(fixture, string.Empty, true);
            Call(fixture.History, null, "CommitSettings", true, string.Empty, true, reconciled);
            string[] lines = DownloadHistoryArchiveLines(fixture.Archive);
            Require(lines.Contains("youtube " + first) && lines.Contains("youtube " + second), "Re-enable did not reconcile media downloaded while history was disabled");
        }
    }

    private static void DownloadHistoryValidArchiveDoesNotPromoteUnarchivedFile() {
        const string trusted = "9qFjkwAElDs";
        const string failed = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Trusted-" + trusted + ".mp4", "Youtube", trusted);
            DownloadHistoryEnable(fixture, string.Empty);
            DownloadHistoryWriteMedia(fixture.Root, "Failed-looking-" + failed + ".mp4");

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Healthy", DownloadHistoryStateName(analysis));
            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false);
            Equal("Partial", DownloadHistoryStateName(rebuilt));
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            string[] lines = DownloadHistoryArchiveLines(fixture.Archive);
            Require(lines.Contains("youtube " + trusted), "Trusted archive entry disappeared");
            Require(!lines.Contains("youtube " + failed), "Ambiguous final-looking file was promoted during explicit rebuild");
        }
    }

    private static void DownloadHistoryExplicitRebuildRecoversAuthoritativeMissingEntry() {
        const string trusted = "9qFjkwAElDs";
        const string recovered = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Trusted-" + trusted + ".mp4", "Youtube", trusted);
            DownloadHistoryEnable(fixture, string.Empty);
            string existing = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Existing legacy media.mp4", "Youtube", recovered);

            object normal = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Healthy", DownloadHistoryStateName(normal));
            Require(!DownloadHistoryArchiveLines(fixture.Archive).Contains("youtube " + recovered), "Ordinary validation promoted an unarchived physical file");

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            string[] lines = DownloadHistoryArchiveLines(fixture.Archive);
            Require(lines.Contains("youtube " + trusted) && lines.Contains("youtube " + recovered), "Explicit rebuild did not union authoritative physical identity with existing archive history");
            Require(File.Exists(existing), "Explicit rebuild changed the authoritative media path");
            Require(File.Exists(Path.Combine(fixture.Root, "Existing legacy media.info.json")), "Explicit rebuild changed the authoritative metadata path");
        }
    }


    private static void DownloadHistoryInventoriesGifMediaConservatively() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string media = DownloadHistoryWriteMedia(fixture.Root, "Animated-" + id + ".mp4");
            string gif = DownloadHistoryWriteMedia(fixture.Root, "Animated-" + id + ".gif");
            string info = Path.ChangeExtension(media, ".info.json");
            File.WriteAllText(info,
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"ext\":\"mp4\",\"thumbnails\":[{\"ext\":\"gif\",\"url\":\"https://example.invalid/thumb.gif\"}]}", new UTF8Encoding(false));
            byte[] mediaBefore = File.ReadAllBytes(media);
            byte[] gifBefore = File.ReadAllBytes(gif);
            byte[] infoBefore = File.ReadAllBytes(info);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(1, Get(rebuilt, "CompletedMedia"));
            Equal(1, Get(rebuilt, "MetadataRecovered"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
            Require(mediaBefore.SequenceEqual(File.ReadAllBytes(media)), "Thumbnail classification modified the real media file");
            Require(gifBefore.SequenceEqual(File.ReadAllBytes(gif)), "Thumbnail classification modified the thumbnail file");
            Require(infoBefore.SequenceEqual(File.ReadAllBytes(info)), "Thumbnail classification modified adjacent metadata");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string gif = DownloadHistoryWriteMedia(fixture.Root, "Failed-" + id + ".gif");
            File.WriteAllText(Path.ChangeExtension(gif, ".info.json"),
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"ext\":\"gif\",\"thumbnails\":[{\"ext\":\"gif\",\"url\":\"https://example.invalid/thumb.gif\"}]}", new UTF8Encoding(false));

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Unsafe", DownloadHistoryStateName(rebuilt));
            Equal(1, Get(rebuilt, "CompletedMedia"));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Require(!DownloadHistoryArchiveLines(fixture.Archive).Contains("youtube " + id),
                "Possible pre-download thumbnail residue invented a native history identity");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string gif = DownloadHistoryWriteMedia(fixture.Root, "Direct-" + id + ".gif");
            File.WriteAllText(Path.ChangeExtension(gif, ".info.json"),
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"ext\":\"gif\",\"thumbnails\":[{\"ext\":\"jpg\",\"url\":\"https://example.invalid/thumb.jpg\"}]}", new UTF8Encoding(false));

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(1, Get(rebuilt, "CompletedMedia"));
            Equal(1, Get(rebuilt, "MetadataRecovered"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string gif = DownloadHistoryWriteMedia(fixture.Root, "Known-" + id + ".gif");
            File.WriteAllText(Path.ChangeExtension(gif, ".info.json"),
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"ext\":\"gif\",\"thumbnails\":[{\"url\":\"https://example.invalid/thumb.gif?size=large\"}]}", new UTF8Encoding(false));
            File.WriteAllText(fixture.Archive, "youtube " + id + Environment.NewLine, new UTF8Encoding(false));

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Healthy", DownloadHistoryStateName(analysis));
            Equal(1, Get(analysis, "CompletedMedia"));
            Equal(0, Get(analysis, "UnresolvedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMedia(fixture.Root, "Unknown.gif");
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Unsafe", DownloadHistoryStateName(analysis));
            Equal(1, Get(analysis, "CompletedMedia"));
            Equal(1, Get(analysis, "UnresolvedMedia"));
            Equal(false, DownloadHistoryCanReconcile(analysis));
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            foreach (string custom in new[] {
                "--recode-video gif",
                "--recode-video mp4>gif",
                "--remux-video gif",
                "--remux-video=mp4>gif"
            }) {
                Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(arguments.Contains("--download-archive"), "Compatible GIF postprocessing lost protected archive arguments: " + custom);
                Require(execution != null, "Compatible GIF postprocessing did not retain protected execution context: " + custom);
            }
        }
    }

    private static void DownloadHistoryIgnoresIndexedThumbnailSidecars() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string media = DownloadHistoryWriteMedia(fixture.Root, "Indexed-" + id + ".mp4");
            string info = Path.ChangeExtension(media, ".info.json");
            string thumbnail = DownloadHistoryWriteMedia(fixture.Root, "Indexed-" + id + ".0.gif");
            File.WriteAllText(info,
                "{\"id\":\"" + id + "\",\"extractor_key\":\"Youtube\",\"ext\":\"mp4\",\"thumbnails\":[{\"id\":0,\"ext\":\"gif\",\"url\":\"https://example.invalid/zero.gif\"},{\"id\":\"1\",\"ext\":\"jpg\",\"url\":\"https://example.invalid/one.jpg\"}]}", new UTF8Encoding(false));
            byte[] mediaBefore = File.ReadAllBytes(media);
            byte[] infoBefore = File.ReadAllBytes(info);
            byte[] thumbnailBefore = File.ReadAllBytes(thumbnail);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(1, Get(rebuilt, "CompletedMedia"));
            Equal(1, Get(rebuilt, "MetadataRecovered"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
            Equal("youtube " + id, DownloadHistoryArchiveLines(fixture.Archive).Single());
            Require(mediaBefore.SequenceEqual(File.ReadAllBytes(media)), "Indexed-thumbnail scan modified real media");
            Require(infoBefore.SequenceEqual(File.ReadAllBytes(info)), "Indexed-thumbnail scan modified metadata");
            Require(thumbnailBefore.SequenceEqual(File.ReadAllBytes(thumbnail)), "Indexed-thumbnail scan modified sidecar");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            const string mismatchId = "aB_Cd-Ef123";
            string media = DownloadHistoryWriteMedia(fixture.Root, "Mismatch-" + mismatchId + ".mp4");
            File.WriteAllText(Path.ChangeExtension(media, ".info.json"),
                "{\"id\":\"" + mismatchId + "\",\"extractor_key\":\"Youtube\",\"ext\":\"mp4\",\"thumbnails\":[{\"id\":\"0\",\"ext\":\"gif\",\"url\":\"https://example.invalid/zero.gif\"},{\"id\":\"2\",\"ext\":\"jpg\",\"url\":\"https://example.invalid/two.jpg\"}]}", new UTF8Encoding(false));
            DownloadHistoryWriteMedia(fixture.Root, "Mismatch-" + mismatchId + ".1.gif");

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Partial", DownloadHistoryStateName(analysis));
            Equal(2, Get(analysis, "CompletedMedia"));
            Equal(1, Get(analysis, "UnresolvedMedia"));
            Equal(false, DownloadHistoryCanReconcile(analysis));
        }
    }

    private static void DownloadHistoryRejectsArchiveOutputCollisions() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string colliding = Path.Combine(fixture.Root, "Future-" + id + ".info.json");
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", colliding, string.Empty);
            Equal("Invalid", DownloadHistoryStateName(analysis));
            Equal(false, DownloadHistoryCanReconcile(analysis));
            Require(!File.Exists(colliding), "Collision validation created the dangerous in-tree archive target");

            string safe = Path.Combine(fixture.Root, "custom-history.txt");
            object reconciled = Call(fixture.History, null, "ReconcileLibrary", safe, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(reconciled));
            Equal(true, DownloadHistoryCanReconcile(reconciled));
            Require(File.Exists(safe), "Safe in-tree .txt archive was not initialized");
        }

        string outsideRoot = Path.Combine(Environment.CurrentDirectory,
            "download-history-external-archive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideRoot);
        try {
            using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
                string outside = Path.Combine(outsideRoot, "history.info.json");
                object reconciled = Call(fixture.History, null, "ReconcileLibrary", outside, true, false, string.Empty);
                Equal("Healthy", DownloadHistoryStateName(reconciled));
                Equal(true, DownloadHistoryCanReconcile(reconciled));
                Require(File.Exists(outside), "Out-of-tree custom archive was rejected unnecessarily");
            }
        }
        finally {
            if (Directory.Exists(outsideRoot)) Directory.Delete(outsideRoot, true);
        }
    }


    private static void DownloadHistoryIgnoresPlaylistMediaLikeThumbnailSidecars() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string stem = Path.Combine(fixture.Root, "Playlist Cover");
            string info = stem + ".info.json";
            string thumbnail = stem + ".gif";
            File.WriteAllText(info,
                "{\"_type\":\"playlist\",\"id\":\"PL-audit\",\"extractor_key\":\"YoutubeTab\",\"thumbnails\":[{\"ext\":\"gif\",\"url\":\"https://example.invalid/playlist.gif\"}]}",
                new UTF8Encoding(false));
            File.WriteAllText(thumbnail, "playlist-thumbnail", new UTF8Encoding(false));
            byte[] infoBefore = File.ReadAllBytes(info);
            byte[] thumbnailBefore = File.ReadAllBytes(thumbnail);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(true, DownloadHistoryCanReconcile(rebuilt));
            Equal(0, Get(rebuilt, "CompletedMedia"));
            Equal(0, Get(rebuilt, "UnresolvedMedia"));
            Equal(0, DownloadHistoryArchiveLines(fixture.Archive).Length);
            Require(infoBefore.SequenceEqual(File.ReadAllBytes(info)), "Playlist thumbnail classification rewrote playlist metadata");
            Require(thumbnailBefore.SequenceEqual(File.ReadAllBytes(thumbnail)), "Playlist thumbnail classification rewrote playlist thumbnail");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string stem = Path.Combine(fixture.Root, "Playlist Mismatch");
            File.WriteAllText(stem + ".info.json",
                "{\"_type\":\"playlist\",\"id\":\"PL-mismatch\",\"extractor_key\":\"YoutubeTab\",\"thumbnails\":[{\"ext\":\"jpg\",\"url\":\"https://example.invalid/playlist.jpg\"}]}",
                new UTF8Encoding(false));
            string candidate = stem + ".gif";
            File.WriteAllText(candidate, "unknown-gif", new UTF8Encoding(false));

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false, string.Empty);
            Require(DownloadHistoryStateName(rebuilt) == "Partial" || DownloadHistoryStateName(rebuilt) == "Unsafe",
                "Playlist metadata with a mismatched thumbnail extension hid an unknown media-like file");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Equal(1, Get(rebuilt, "UnresolvedMedia"));
            Require(!File.Exists(fixture.Archive), "Mismatched playlist thumbnail metadata caused an archive rewrite");
            Require(File.Exists(candidate), "Mismatched playlist thumbnail candidate was modified");
        }
    }


    private static void DownloadHistoryIgnoresFailedAndSidecarFiles() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            File.WriteAllText(Path.Combine(fixture.Root, "Video-9qFjkwAElDs.mp4.part"), "partial");
            File.WriteAllText(Path.Combine(fixture.Root, "Video-9qFjkwAElDs.mp4.ytdl"), "partial");
            File.WriteAllText(Path.Combine(fixture.Root, "Video-9qFjkwAElDs.info.json"), "{}", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(fixture.Root, "thumbnail.jpg"), "image");
            File.WriteAllText(Path.Combine(fixture.Root, "subtitle.vtt"), "subtitle");
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal(0, Get(analysis, "CompletedMedia"));
            Equal(0, Get(analysis, "UnresolvedMedia"));
            Equal(true, DownloadHistoryCanReconcile(analysis));
        }
    }

    private static void DownloadHistoryDisabledIntervalWithoutIdsFailsSafe() {
        const string trusted = "9qFjkwAElDs";
        const string recoverable = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Trusted-" + trusted + ".mp4", "Youtube", trusted);
            DownloadHistoryEnable(fixture, string.Empty);
            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Set(fixture.Downloads, null, "fileNameSchema", "%(title)s.%(ext)s");
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Recoverable.mp4", "Youtube", recoverable);
            DownloadHistoryWriteMedia(fixture.Root, "Unresolved.mp4");

            object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
            Equal("Partial", DownloadHistoryStateName(analysis));
            Equal(false, DownloadHistoryCanReconcile(analysis));
            Equal(0, Get(analysis, "MigrationCount"));
            Require(File.Exists(Path.Combine(fixture.Root, "Recoverable.mp4")), "Partial inventory mutated recoverable media despite unresolved files");
            Require(!File.Exists(Path.Combine(fixture.Root, "Recoverable-" + recoverable + ".mp4")), "Partial inventory created a renamed media path");
        }
    }

    private static void DownloadHistoryMissingParentHardStopsWithoutPersistence() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string parent = Path.Combine(fixture.Root, "missing-parent");
            string custom = Path.Combine(parent, "history.txt");
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", custom);
            Equal("Unavailable", DownloadHistoryStateName(analysis));
            Equal(false, DownloadHistoryCanReconcile(analysis));
            Require(!Directory.Exists(parent), "Validation silently created an unavailable custom archive parent");
            object reconcile = Call(fixture.History, null, "ReconcileLibrary", custom, true, true);
            Equal("Unavailable", DownloadHistoryStateName(reconcile));
            Require(!Directory.Exists(parent), "Reconciliation silently created an unavailable custom archive parent");
            Equal(string.Empty, fixture.History.GetProperty("ArchivePath", All).GetValue(null, null));
        }
    }

    private static void DownloadHistoryManagementFailsFastWhenBusy() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            IDisposable active = (IDisposable)Call(execution.GetType(), execution, "AcquireValidatedLease");
            try {
                object analysis = Call(fixture.History, null, "AnalyzeLibrary", string.Empty);
                Equal("Unavailable", DownloadHistoryStateName(analysis));
                Require(((string)Get(analysis, "Message")).Contains("another protected download"), "Busy validation did not fail fast with an actionable message");
                Throws<InvalidOperationException>(() => Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null));
                Equal(true, fixture.History.GetProperty("Enabled", All).GetValue(null, null));
            }
            finally { active.Dispose(); }

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(false, fixture.History.GetProperty("Enabled", All).GetValue(null, null));
        }
    }

    private static void DownloadHistoryExecutionLeaseRejectsArchiveTruncation() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            File.WriteAllText(fixture.Archive, "youtube oldEntry001\r\n", new UTF8Encoding(false));
            Call(fixture.History, null, "RefreshBackupAfterRun");

            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            File.WriteAllText(fixture.Archive, "youtube newEntry002\r\n", new UTF8Encoding(false));
            Throws<InvalidOperationException>(() => Call(execution.GetType(), execution, "AcquireValidatedLease"));

            object repairedExecution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out repairedExecution));
            string[] repaired = DownloadHistoryArchiveLines(fixture.Archive);
            Require(repaired.Contains("youtube oldEntry001") && repaired.Contains("youtube newEntry002"), "Regenerating a rejected command did not reconcile the truncated primary archive with its last-good backup");
            using (IDisposable lease = (IDisposable)Call(repairedExecution.GetType(), repairedExecution, "AcquireValidatedLease")) { }
        }
    }



    private static void DownloadHistoryExecutionLeaseRejectsBackupFreePreparedTruncation() {
        const string first = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Prepared-" + first + ".mp4", "Youtube", first);
            object prepared = Call(fixture.History, null, "ReconcileLibrary", string.Empty, false, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(prepared));
            Call(fixture.History, null, "CommitSettings", true, string.Empty, false, prepared, string.Empty);
            Require(!File.Exists(fixture.Archive + ".bak"), "Backup-free prepared truncation fixture unexpectedly created a backup");

            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            File.WriteAllText(fixture.Archive, string.Empty, new UTF8Encoding(false));

            Throws<InvalidOperationException>(() => Call(execution.GetType(), execution, "AcquireValidatedLease"));
            Equal(true, fixture.History.GetProperty("NeedsReconciliation", All).GetValue(null, null));
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Prepared-" + first + ".mp4", "Youtube", first);
            object prepared = Call(fixture.History, null, "ReconcileLibrary", string.Empty, false, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(prepared));
            Call(fixture.History, null, "CommitSettings", true, string.Empty, false, prepared, string.Empty);

            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            File.AppendAllText(fixture.Archive, "youtube aB_Cd-Ef123" + Environment.NewLine, new UTF8Encoding(false));

            using (IDisposable lease = (IDisposable)Call(execution.GetType(), execution, "AcquireValidatedLease")) { }
            Require(DownloadHistoryArchiveLines(fixture.Archive).Contains("youtube " + first),
                "A post-preparation superset append displaced an identity from the prepared ledger snapshot");
        }
    }


    private static void DownloadHistoryPreservesSameSessionLedgerFloorWithoutBackup() {
        const string first = "9qFjkwAElDs";
        const string second = "aB_Cd-Ef123";

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "First-" + first + ".mp4", "Youtube", first);
            object prepared = Call(fixture.History, null, "ReconcileLibrary", string.Empty, false, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(prepared));
            Call(fixture.History, null, "CommitSettings", true, string.Empty, false, prepared, string.Empty);
            Require(!File.Exists(fixture.Archive + ".bak"), "Same-session floor fixture unexpectedly created a backup");

            File.AppendAllText(fixture.Archive, "youtube " + second + Environment.NewLine, new UTF8Encoding(false));
            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));

            File.WriteAllText(fixture.Archive, "youtube " + first + Environment.NewLine, new UTF8Encoding(false));
            object laterExecution;
            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out laterExecution));
            Require(error.IndexOf("identit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    error.IndexOf("rebuild", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    error.IndexOf("ledger", StringComparison.OrdinalIgnoreCase) >= 0,
                "Later preparation did not explain the same-session ledger shrink");
            Equal(null, laterExecution);
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "First-" + first + ".mp4", "Youtube", first);
            object prepared = Call(fixture.History, null, "ReconcileLibrary", string.Empty, false, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(prepared));
            Call(fixture.History, null, "CommitSettings", true, string.Empty, false, prepared, string.Empty);

            string arguments, error;
            object oldExecution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out oldExecution));

            using (IDisposable lease = (IDisposable)Call(oldExecution.GetType(), oldExecution, "AcquireValidatedLease")) {
                File.AppendAllText(fixture.Archive, "youtube " + second + Environment.NewLine, new UTF8Encoding(false));
                Call(oldExecution.GetType(), oldExecution, "RefreshBackupAfterRun");
            }
            Require(!File.Exists(fixture.Archive + ".bak"), "No-backup provider completion unexpectedly created a backup");

            File.WriteAllText(fixture.Archive, "youtube " + first + Environment.NewLine, new UTF8Encoding(false));
            Throws<InvalidOperationException>(() => Call(oldExecution.GetType(), oldExecution, "AcquireValidatedLease"));
        }
    }

    private static void DownloadHistoryRetentionOffDoesNotRestoreFromStaleBackupAlone() {
        const string first = "9qFjkwAElDs";
        const string newer = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "First-" + first + ".mp4", "Youtube", first);
            DownloadHistoryEnable(fixture, string.Empty);
            Require(File.Exists(fixture.Archive + ".bak"), "Retention-off stale-backup test did not establish a valid backup");

            fixture.History.GetField("fKeepBackup", All).SetValue(null, false);
            File.AppendAllText(fixture.Archive, "youtube " + newer + Environment.NewLine, new UTF8Encoding(false));
            string[] beforeLoss = DownloadHistoryArchiveLines(fixture.Archive);
            Require(beforeLoss.Contains("youtube " + first) && beforeLoss.Contains("youtube " + newer),
                "Retention-off stale-backup test did not establish a newer primary-only identity");

            File.Delete(fixture.Archive);
            fixture.History.GetField("PreparedKey", All).SetValue(null, null);

            string arguments, error;
            object execution;
            Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            Require(error.IndexOf("rebuild", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    error.IndexOf("backup", StringComparison.OrdinalIgnoreCase) >= 0,
                "Retention-off primary loss did not fail with an actionable rebuild/backup error");
            Require(!File.Exists(fixture.Archive),
                "Normal protected preparation recreated a missing primary from a backup that may be stale because retention is off");
            Equal(null, execution);
        }
    }

    private static void DownloadHistoryArchiveRelocationRejectsStaleBackupOnlySource() {
        const string first = "9qFjkwAElDs";
        const string newer = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "First-" + first + ".mp4", "Youtube", first);
            DownloadHistoryEnable(fixture, string.Empty);
            string oldArchive = fixture.Archive;
            Require(File.Exists(oldArchive + ".bak"), "Archive-relocation stale-backup test did not establish a valid backup");

            fixture.History.GetField("fKeepBackup", All).SetValue(null, false);
            File.AppendAllText(oldArchive, "youtube " + newer + Environment.NewLine, new UTF8Encoding(false));
            File.Delete(oldArchive);

            string replacement = Path.Combine(fixture.Root, "replacement-history.txt");
            object prepared = Call(fixture.History, null, "RebuildLibrary", replacement, false, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(prepared));
            Require(DownloadHistoryArchiveLines(replacement).Contains("youtube " + first),
                "Replacement candidate did not recover current physical media");

            Throws<InvalidOperationException>(() =>
                Call(fixture.History, null, "CommitSettings", true, replacement, false, prepared, string.Empty));
            Equal(Path.GetFullPath(oldArchive), fixture.History.GetProperty("BoundArchivePath", All).GetValue(null, null));
            Require(!DownloadHistoryArchiveLines(replacement).Contains("youtube " + newer),
                "Stale retained backup unexpectedly supplied a newer identity that it never contained");
        }
    }

    private static void DownloadHistoryExecutionLeaseUsesExistingBackupWhenRetentionOff() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            File.WriteAllText(fixture.Archive, "youtube oldEntry001\r\n", new UTF8Encoding(false));
            Call(fixture.History, null, "RefreshBackupAfterRun");
            Require(File.Exists(fixture.Archive + ".bak"), "Last-good backup was not established for retention-off execution test");

            fixture.History.GetField("fKeepBackup", All).SetValue(null, false);
            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));

            File.WriteAllText(fixture.Archive, "youtube newEntry002\r\n", new UTF8Encoding(false));
            Throws<InvalidOperationException>(() => Call(execution.GetType(), execution, "AcquireValidatedLease"));

            object repairedExecution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out repairedExecution));
            string[] repaired = DownloadHistoryArchiveLines(fixture.Archive);
            Require(repaired.Contains("youtube oldEntry001") && repaired.Contains("youtube newEntry002"),
                "Regenerating after retention-off truncation did not union the valid existing backup into the primary");
            using (IDisposable lease = (IDisposable)Call(repairedExecution.GetType(), repairedExecution, "AcquireValidatedLease")) { }
        }
    }

    private static void DownloadHistoryExecutionContextRejectsSettingChanges() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            Require(execution != null, "Protected command did not capture an archive execution context");

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Throws<InvalidOperationException>(() => Call(execution.GetType(), execution, "AcquireValidatedLease"));

            DownloadHistoryEnable(fixture, string.Empty);
            object reboundExecution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out reboundExecution));
            string otherDirectory = Path.Combine(fixture.Root, "other-ledger");
            Directory.CreateDirectory(otherDirectory);
            string otherArchive = Path.Combine(otherDirectory, "history.txt");
            object reboundReport = DownloadHistoryReconcile(fixture, otherArchive, true);
            Call(fixture.History, null, "CommitSettings", true, otherArchive, true, reboundReport);
            Throws<InvalidOperationException>(() => Call(reboundExecution.GetType(), reboundExecution, "AcquireValidatedLease"));

            object providerExecution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out providerExecution));
            Set(fixture.Downloads, null, "YtdlType", 2); // youtube-dl, not yt-dlp
            Throws<InvalidOperationException>(() => Call(providerExecution.GetType(), providerExecution, "AcquireValidatedLease"));
            Set(fixture.Downloads, null, "YtdlType", 0);
        }
    }

    // Legacy audit ID retained so guarded repair history never removes existing coverage.
    private static void DownloadHistoryExecutionContextSurvivesDisableButNotReset() {
        DownloadHistoryExecutionContextRejectsSettingChanges();
    }


    private static void DownloadHistoryFirstUseRaceAcquiresFileLockAfterDirectoryAppears() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(false)) {
            IDisposable lease = null;
            try {
                lease = (IDisposable)Call(fixture.History, null, "AcquireArchiveLease");
                Require(!Directory.Exists(fixture.Root), "First-use race fixture unexpectedly created the library while acquiring the lease");

                Directory.CreateDirectory(fixture.Root); // competing session creates the default archive parent
                object[] initialize = { fixture.Root, fixture.Archive, lease, null };
                Equal(true, Call(fixture.History, null, "TryInitializeNewDefaultLibrary", initialize));

                bool blocked = false;
                try {
                    using (FileStream competing = new FileStream(fixture.Archive + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
                }
                catch (IOException) { blocked = true; }
                Require(blocked, "First-use initialization observed an existing directory but failed to upgrade the lease to the cross-session file lock");
            }
            finally {
                if (lease != null) lease.Dispose();
            }

            using (FileStream afterRelease = new FileStream(fixture.Archive + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
        }
    }

    private static bool HistoryLeaseCleanupFaultInjection;

    private static void DownloadHistoryLeaseSerializesWorkers() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryReconcile(fixture, string.Empty, true);
            IDisposable first = (IDisposable)Call(fixture.History, null, "AcquireArchiveLease");
            ManualResetEvent started = new ManualResetEvent(false);
            ManualResetEvent acquired = new ManualResetEvent(false);
            Exception workerError = null;
            Thread worker = new Thread(delegate() {
                started.Set();
                try {
                    using (IDisposable second = (IDisposable)Call(fixture.History, null, "AcquireArchiveLease")) acquired.Set();
                }
                catch (Exception ex) { workerError = ex; acquired.Set(); }
            });
            worker.IsBackground = true;
            bool workerStarted = false;
            try {
                worker.Start();
                workerStarted = true;
                if (HistoryLeaseCleanupFaultInjection)
                    throw new InvalidOperationException("Injected lease-serialization cleanup failure.");
                Require(started.WaitOne(2000), "Second history worker did not start");
                Thread.Sleep(200);
                Require(!acquired.WaitOne(0), "Two workers acquired the same archive lease concurrently");
                first.Dispose();
                first = null;
                Require(acquired.WaitOne(3000), "Waiting history worker did not acquire the archive after release");
                Require(worker.Join(3000), "Waiting history worker did not finish");
                if (workerError != null) throw workerError;
            }
            finally {
                // Never dispose an event while the worker can still call Set().
                // Releasing the held lease lets any blocked second worker finish.
                if (first != null) first.Dispose();
                bool joined = !workerStarted || worker.Join(5000);
                if (!joined) {
                    try { worker.Interrupt(); } catch (ThreadStateException) { }
                    joined = worker.Join(3000);
                }
                if (joined) {
                    started.Dispose();
                    acquired.Dispose();
                }
                else {
                    // Retain handles rather than cause unhandled ObjectDisposedException
                    // in a still-running background thread; fail this testcase visibly.
                    throw new TimeoutException("Lease worker survived failure cleanup; synchronization handles were preserved.");
                }
            }
        }
    }

    private static void DownloadHistoryLeaseWaitHonorsCancellation() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            IDisposable first = (IDisposable)Call(execution.GetType(), execution, "AcquireValidatedLease");
            ManualResetEvent started = new ManualResetEvent(false);
            ManualResetEvent cancel = new ManualResetEvent(false);
            ManualResetEvent finished = new ManualResetEvent(false);
            Exception workerError = null;
            string marker = Path.Combine(fixture.Root, "blocked-provider.pid");
            Thread worker = new Thread(delegate() {
                started.Set();
                try {
                    Func<bool> cancelled = delegate() { return cancel.WaitOne(0); };
                    using (IDisposable launch = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch", execution, cancelled))
                    using (var provider = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                        if ((bool)Call(launch.GetType(), launch, "TryStart", provider)) {
                            WaitForHarnessChild(provider, 5000);
                            workerError = new Exception("Cancelled waiter unexpectedly launched the provider");
                        }
                        else workerError = new Exception("Cancelled blocked waiter unexpectedly acquired the protected lease");
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { workerError = ex; }
                finally { finished.Set(); }
            });
            worker.IsBackground = true;
            bool workerStarted = false;
            try {
                worker.Start();
                workerStarted = true;
                if (HistoryLeaseCleanupFaultInjection)
                    throw new InvalidOperationException("Injected protected-lease cancellation cleanup failure.");
                Require(started.WaitOne(2000), "Protected lease waiter did not start");
                Thread.Sleep(200);
                Require(!finished.WaitOne(0), "Protected lease waiter did not actually block behind the active worker");
                cancel.Set();
                Require(finished.WaitOne(2000), "Cancellation did not interrupt the protected archive lease wait");
                Require(worker.Join(2000), "Cancelled protected lease waiter did not finish");
                if (workerError != null) throw workerError;
                Require(!File.Exists(marker), "Blocked, cancelled provider worker produced a start marker");
            }
            finally {
                // Signal cancellation before releasing the first lease; this
                // avoids falsely acquiring it and prevents use-after-dispose.
                cancel.Set();
                first.Dispose();
                bool joined = !workerStarted || worker.Join(5000);
                if (!joined) {
                    try { worker.Interrupt(); } catch (ThreadStateException) { }
                    joined = worker.Join(3000);
                }
                if (joined) {
                    started.Dispose();
                    cancel.Dispose();
                    finished.Dispose();
                }
                else {
                    throw new TimeoutException("Protected lease worker survived cleanup; signals remain undisposed.");
                }
            }
        }
    }

    private static void DownloadHistoryCancellationIsRecheckedBeforeProcessStart() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            Require(DownloadHistoryArguments(fixture.History, "%(id)s.%(ext)s", null,
                out arguments, out error, out execution), error);
            bool cancelled = false;
            Func<bool> cancellation = () => cancelled;
            string marker = Path.Combine(fixture.Root, "cancelled-launch.pid");
            using (IDisposable launch = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch", execution, cancellation))
            using (var process = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                cancelled = true; // actual lease already acquired
                Equal(false, Call(launch.GetType(), launch, "TryStart", process));
                Require(!File.Exists(marker), "A cancelled protected launch started its child");
            }
            using (IDisposable launch = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch", null, cancellation))
            using (var process = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                Equal(false, Call(launch.GetType(), launch, "TryStart", process));
                Require(!File.Exists(marker), "A cancelled unprotected launch started its child");
            }
            cancelled = false;
            using (IDisposable launch = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch", execution, cancellation))
            using (var process = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                Equal(true, Call(launch.GetType(), launch, "TryStart", process));
                Require(WaitForHarnessChild(process, 5000), "Valid guarded process did not finish");
                Equal(7, process.ExitCode);
                Require(File.Exists(marker), "Positive control did not actually launch");
            }
        }
    }

    private static void DownloadHistoryActualLaunchRefusesLateJunction() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            Require(DownloadHistoryArguments(fixture.History, "creator\\%(id)s.%(ext)s", null,
                out arguments, out error, out execution), error);
            string target = Path.Combine(Environment.CurrentDirectory, "outside-launch-" + Guid.NewGuid().ToString("N"));
            string link = Path.Combine(fixture.Root, "creator");
            Directory.CreateDirectory(target);
            string marker = Path.Combine(link, "provider-launched.pid");
            try {
                DownloadHistoryCreateDirectoryJunction(link, target);
                Throws<InvalidOperationException>(() => {
                    using (IDisposable launch = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch",
                        execution, (Func<bool>)(() => false)))
                    using (var process = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                        Call(launch.GetType(), launch, "TryStart", process);
                    }
                });
                Require(!Directory.EnumerateFileSystemEntries(target).Any(), "Provider wrote through the late junction");
                Directory.Delete(link);
                using (IDisposable launch = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch",
                    execution, (Func<bool>)(() => false)))
                using (var process = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                    Equal(true, Call(launch.GetType(), launch, "TryStart", process));
                    Require(WaitForHarnessChild(process, 5000), "Positive launch did not finish");
                    Equal(7, process.ExitCode);
                    Require(File.Exists(marker), "Positive control did not write into the original root");
                }
            }
            finally {
                if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(link);
                Directory.Delete(target, true);
            }
        }
    }

    private static void DownloadHistorySettingsRejectIdRemovalWhileEnabled() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            object report = DownloadHistoryEnable(fixture, string.Empty);
            Set(fixture.Downloads, null, "fileNameSchema", "%(title)s.%(ext)s");
            Throws<InvalidOperationException>(() => Call(fixture.History, null, "CommitSettings", true, string.Empty, true, report));

            string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
            string settingsSource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Forms", "frmSettings.cs"));
            Require(settingsSource.Contains("DownloadHistory.Enabled") &&
                    settingsSource.Contains("DownloadHistory.HasRequiredIdTemplate"),
                "Main Settings no longer blocks ID removal while history is enabled");
            Require(settingsSource.Contains("DownloadHistory.EverEnabled") &&
                    settingsSource.IndexOf("strongly recommended", StringComparison.OrdinalIgnoreCase) >= 0,
                "Disabled-state ID removal warning is missing");
            Require(settingsSource.IndexOf("Disable Download History before changing libraries", StringComparison.Ordinal) < 0, "Main Settings still blocks path-agnostic download-folder changes while history is enabled");
            Require(settingsSource.Contains("unsavedSchema") && settingsSource.Contains("Unsaved download settings"), "Opening Download History does not warn about an unsaved filename-format change");
            Require(settingsSource.Contains("history.ShowDialog(this) != DialogResult.OK"), "Cancelling Download History can overwrite unsaved filename-format UI state");
            Require(settingsSource.Contains("Download History requires yt-dlp or yt-dlp nightly") && settingsSource.Contains("selectedProvider is not"), "Main Settings does not prevent an incompatible provider switch while history is enabled");
            string historyDialogSource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Forms", "frmDownloadHistory.cs"));
            Require(historyDialogSource.Contains("Reset History operates only on the currently saved archive"), "Reset History does not guard against an unsaved archive-path change");
        }
    }

    private static void DownloadHistoryLibraryBindingPreventsCrossLibraryReuse() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string ledgerDirectory = Path.Combine(fixture.Root, "ledger");
            Directory.CreateDirectory(ledgerDirectory);
            string custom = Path.Combine(ledgerDirectory, "history.txt");
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Original-" + id + ".mp4", "Youtube", id);
            DownloadHistoryEnable(fixture, custom);

            string secondLibrary = Path.Combine(fixture.Root, "second-library");
            Directory.CreateDirectory(secondLibrary);
            Set(fixture.Downloads, null, "downloadPath", secondLibrary);
            object analysis = Call(fixture.History, null, "AnalyzeLibrary", custom);
            Equal("Healthy", DownloadHistoryStateName(analysis));
            Equal(true, DownloadHistoryCanReconcile(analysis));
            Require(DownloadHistoryArchiveLines(custom).Contains("youtube " + id), "Changing physical media roots invalidated an existing native archive identity");
        }
    }


    private static void DownloadHistoryActiveRootChangeTriggersInventoryRecovery() {
        const string first = "9qFjkwAElDs";
        const string second = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string initial = Path.Combine(fixture.Root, "initial-downloads");
            string next = Path.Combine(fixture.Root, "next-downloads");
            string ledger = Path.Combine(fixture.Root, "ledger");
            Directory.CreateDirectory(initial);
            Directory.CreateDirectory(next);
            Directory.CreateDirectory(ledger);
            Set(fixture.Downloads, null, "downloadPath", initial);

            DownloadHistoryWriteMediaWithInfo(initial, "Initial-" + first + ".mp4", "Youtube", first);
            string archive = Path.Combine(ledger, "history.txt");
            object prepared = Call(fixture.History, null, "RebuildLibrary", archive, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(prepared));
            Call(fixture.History, null, "CommitSettings", true, archive, true, prepared, string.Empty);
            Require(DownloadHistoryArchiveLines(archive).Contains("youtube " + first), "Initial active-root identity was not archived");

            Set(fixture.Downloads, null, "downloadPath", next);
            DownloadHistoryWriteMediaWithInfo(next, "AlreadyHere-" + second + ".webm", "Youtube", second);

            object reconciled = Call(fixture.History, null, "ReconcileLibrary", archive, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(reconciled));
            string[] entries = DownloadHistoryArchiveLines(archive);
            Require(entries.Contains("youtube " + first), "Changing the active inventory root pruned prior history");
            Require(entries.Contains("youtube " + second), "Ordinary management reconciliation ignored authoritative media in the newly selected active root");
        }
    }

    private static void DownloadHistoryRefusesUnrecognizedArchiveOverwrite() {
        const string id = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string collision = DownloadHistoryWriteMediaWithInfo(fixture.Root, "DoNotReplace-" + id + ".mp4", "Youtube", id);
            byte[] before = File.ReadAllBytes(collision);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", collision, true, false, string.Empty);

            Require(before.SequenceEqual(File.ReadAllBytes(collision)),
                "Rebuild overwrote an existing unbound user file that was selected as the archive path");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Require(DownloadHistoryStateName(rebuilt) == "Invalid" || DownloadHistoryStateName(rebuilt) == "Unsafe",
                "Unrecognized invalid archive collision was not rejected fail-closed");
        }
    }


    private static void DownloadHistoryCompanionLockAndTempFilesAreNonDestructive() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string custom = Path.Combine(fixture.Root, "companion-history.txt");
            string lockPath = custom + ".lock";
            byte[] lockBytes = new UTF8Encoding(false).GetBytes("user-lock-sentinel");
            File.WriteAllBytes(lockPath, lockBytes);
            fixture.History.GetField("fArchivePath", All).SetValue(null, custom);

            using (IDisposable lease = (IDisposable)Call(fixture.History, null, "AcquireArchiveLease")) { }
            Require(File.Exists(lockPath), "Archive lease disposal deleted a pre-existing lock-path file");
            Require(lockBytes.SequenceEqual(File.ReadAllBytes(lockPath)), "Archive lease modified a pre-existing lock-path file");

            string tempPath = custom + ".tmp";
            byte[] tempBytes = new UTF8Encoding(false).GetBytes("user-temp-sentinel");
            File.WriteAllBytes(tempPath, tempBytes);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", custom, false, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Require(File.Exists(tempPath), "Atomic archive creation consumed a pre-existing fixed temp-path file");
            Require(tempBytes.SequenceEqual(File.ReadAllBytes(tempPath)), "Atomic archive creation overwrote a pre-existing fixed temp-path file");
        }
    }

    private static void DownloadHistoryResetPreservesUnownedTempCompanions() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string custom = Path.Combine(fixture.Root, "reset-history.txt");
            File.WriteAllText(custom, "youtube 9qFjkwAElDs" + Environment.NewLine, new UTF8Encoding(false));
            string temp = custom + ".tmp";
            string backupTemp = custom + ".bak.tmp";
            byte[] tempBytes = new UTF8Encoding(false).GetBytes("user-primary-temp");
            byte[] backupTempBytes = new UTF8Encoding(false).GetBytes("user-backup-temp");
            File.WriteAllBytes(temp, tempBytes);
            File.WriteAllBytes(backupTemp, backupTempBytes);

            // Reset may destroy only an archive actually bound by a successful enable.
            // The old test bypassed ownership by writing private fields directly.
            DownloadHistoryEnable(fixture, custom);
            Call(fixture.History, null, "CommitSettings", false, custom, true, null, string.Empty);
            Equal(Path.GetFullPath(custom),
                Path.GetFullPath((string)fixture.History.GetProperty("BoundArchivePath", All).GetValue(null, null)));
            Call(fixture.History, null, "ResetHistory");
            Require(!File.Exists(custom), "Reset did not remove the successfully bound archive");

            Require(File.Exists(temp) && tempBytes.SequenceEqual(File.ReadAllBytes(temp)),
                "Reset History deleted or modified an unowned fixed primary temp-path collision");
            Require(File.Exists(backupTemp) && backupTempBytes.SequenceEqual(File.ReadAllBytes(backupTemp)),
                "Reset History deleted or modified an unowned fixed backup temp-path collision");
        }
    }

    private static void DownloadHistoryRefusesInvalidBackupCollisionBeforePrimaryMutation() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string custom = Path.Combine(fixture.Root, "backup-collision-history.txt");
            string backup = custom + ".bak";
            byte[] backupBytes = new UTF8Encoding(false).GetBytes("THIS IS USER DATA, NOT A NATIVE ARCHIVE" + Environment.NewLine);
            File.WriteAllBytes(backup, backupBytes);
            DownloadHistoryWriteMediaWithInfo(fixture.Root, "Existing-" + id + ".mp4", "Youtube", id);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", custom, true, false, string.Empty);

            Require(!File.Exists(custom), "Rebuild mutated the primary archive before rejecting an invalid backup collision");
            Require(File.Exists(backup) && backupBytes.SequenceEqual(File.ReadAllBytes(backup)),
                "Rebuild overwrote an invalid pre-existing backup-path collision");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Require(DownloadHistoryStateName(rebuilt) == "Invalid" || DownloadHistoryStateName(rebuilt) == "Unavailable",
                "Invalid backup collision was not rejected fail-closed");
        }
    }

    private static void DownloadHistoryBoundCustomArchiveCorruptionRequiresExplicitReset() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string ledgerDirectory = Path.Combine(fixture.Root, "ledger");
            Directory.CreateDirectory(ledgerDirectory);
            string custom = Path.Combine(ledgerDirectory, "bound-history.txt");
            string media = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Bound-" + id + ".mp4", "Youtube", id);

            object prepared = Call(fixture.History, null, "RebuildLibrary", custom, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(prepared));
            Call(fixture.History, null, "CommitSettings", true, custom, true, prepared, string.Empty);
            Require(File.Exists(custom), "Bound custom archive was not created");
            Require(File.Exists(custom + ".bak"), "Bound custom archive backup was not created");

            File.Delete(custom + ".bak");
            byte[] corrupt = new UTF8Encoding(false).GetBytes("THIS IS NOT A NATIVE ARCHIVE\r\n");
            File.WriteAllBytes(custom, corrupt);
            byte[] mediaBefore = File.ReadAllBytes(media);

            object rebuilt = Call(fixture.History, null, "RebuildLibrary", custom, true, false, string.Empty);

            Require(corrupt.SequenceEqual(File.ReadAllBytes(custom)),
                "Rebuild overwrote a corrupt bound custom archive without a valid backup");
            Require(mediaBefore.SequenceEqual(File.ReadAllBytes(media)),
                "Refused custom-archive recovery modified existing media");
            Equal(false, DownloadHistoryCanReconcile(rebuilt));
            Equal("Invalid", DownloadHistoryStateName(rebuilt));
        }
    }

    private static void DownloadHistoryArchiveFileIsNotInventoryMedia() {
        string scanRoot = Path.Combine(Environment.CurrentDirectory,
            "download-history-archive-scan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scanRoot);
        try {
            using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
                string archive = Path.Combine(scanRoot, "application-history.mp4");
                object prepared = Call(fixture.History, null, "RebuildLibrary", archive, true, false, scanRoot);
                Equal("Healthy", DownloadHistoryStateName(prepared));
                Call(fixture.History, null, "CommitSettings", true, archive, true, prepared, scanRoot);

                object rebuilt = Call(fixture.History, null, "RebuildLibrary", archive, true, false, scanRoot);
                Equal("Healthy", DownloadHistoryStateName(rebuilt));
                Equal(0, Get(rebuilt, "CompletedMedia"));
                Require(File.Exists(archive), "Explicit rebuild removed the application-owned archive");
            }
        }
        finally {
            if (Directory.Exists(scanRoot)) Directory.Delete(scanRoot, true);
        }
    }


    private static void DownloadHistoryArchiveRelocationPreservesLedgerOnlyIdentities() {
        const string physical = "9qFjkwAElDs";
        const string ledgerOnly = "ledgerOnlyIdentity001";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string initial = Path.Combine(fixture.Root, "initial-downloads");
            string next = Path.Combine(fixture.Root, "next-downloads");
            string offline = Path.Combine(fixture.Root, "offline-media");
            Directory.CreateDirectory(initial);
            Directory.CreateDirectory(next);
            Directory.CreateDirectory(offline);
            Set(fixture.Downloads, null, "downloadPath", initial);

            string media = DownloadHistoryWriteMediaWithInfo(initial, "Original-" + physical + ".mp4", "Youtube", physical);
            string metadata = Path.Combine(initial, "Original-" + physical + ".info.json");
            DownloadHistoryEnable(fixture, string.Empty);
            string oldArchive = (string)fixture.History.GetProperty("EffectiveArchivePath", All).GetValue(null, null);
            File.AppendAllText(oldArchive, "youtube " + ledgerOnly + Environment.NewLine, new UTF8Encoding(false));
            Call(fixture.History, null, "RefreshBackupAfterRun");
            Require(DownloadHistoryArchiveLines(oldArchive).Contains("youtube " + ledgerOnly),
                "Archive-only historical identity was not established before relocation");

            File.Move(media, Path.Combine(offline, Path.GetFileName(media)));
            File.Move(metadata, Path.Combine(offline, Path.GetFileName(metadata)));
            Set(fixture.Downloads, null, "downloadPath", next);

            string newArchive = Path.Combine(next, "relocated-history.txt");
            object prepared = Call(fixture.History, null, "ReconcileLibrary", newArchive, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(prepared));
            Call(fixture.History, null, "CommitSettings", true, newArchive, true, prepared, string.Empty);

            string[] migrated = DownloadHistoryArchiveLines(newArchive);
            Require(migrated.Contains("youtube " + physical),
                "Archive relocation lost an identity whose physical media was no longer in a current scan root");
            Require(migrated.Contains("youtube " + ledgerOnly),
                "Archive relocation lost a ledger-only historical identity");
            Equal(Path.GetFullPath(newArchive), fixture.History.GetProperty("EffectiveArchivePath", All).GetValue(null, null));
            Require(File.Exists(oldArchive), "Archive relocation destructively removed the previous ledger");
        }
    }

    private static void DownloadHistoryArchiveRelocationRequiresReadablePreviousLedger() {
        const string id = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string initial = Path.Combine(fixture.Root, "initial-downloads");
            string next = Path.Combine(fixture.Root, "next-downloads");
            Directory.CreateDirectory(initial);
            Directory.CreateDirectory(next);
            Set(fixture.Downloads, null, "downloadPath", initial);

            string media = DownloadHistoryWriteMediaWithInfo(initial, "Move-" + id + ".mp4", "Youtube", id);
            string metadata = Path.Combine(initial, "Move-" + id + ".info.json");
            DownloadHistoryEnable(fixture, string.Empty);
            string oldArchive = (string)fixture.History.GetProperty("EffectiveArchivePath", All).GetValue(null, null);
            if (File.Exists(oldArchive)) File.Delete(oldArchive);
            if (File.Exists(oldArchive + ".bak")) File.Delete(oldArchive + ".bak");

            File.Move(media, Path.Combine(next, Path.GetFileName(media)));
            File.Move(metadata, Path.Combine(next, Path.GetFileName(metadata)));
            Set(fixture.Downloads, null, "downloadPath", next);

            string newArchive = Path.Combine(next, "replacement-history.txt");
            object prepared = Call(fixture.History, null, "ReconcileLibrary", newArchive, true, false, string.Empty);
            Equal("Healthy", DownloadHistoryStateName(prepared));
            Throws<InvalidOperationException>(() =>
                Call(fixture.History, null, "CommitSettings", true, newArchive, true, prepared, string.Empty));
            Equal(Path.GetFullPath(oldArchive), fixture.History.GetProperty("BoundArchivePath", All).GetValue(null, null));
        }
    }

    private static void DownloadHistoryDialogCanSelectNewDefaultArchiveAfterRootChange() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string initial = Path.Combine(fixture.Root, "initial-downloads");
            string next = Path.Combine(fixture.Root, "next-downloads");
            Directory.CreateDirectory(initial);
            Directory.CreateDirectory(next);
            Set(fixture.Downloads, null, "downloadPath", initial);
            DownloadHistoryEnable(fixture, string.Empty);

            string oldBound = (string)fixture.History.GetProperty("BoundArchivePath", All).GetValue(null, null);
            Set(fixture.Downloads, null, "downloadPath", next);
            string newDefault = (string)fixture.History.GetProperty("DefaultArchivePath", All).GetValue(null, null);
            Type dialog = T("youtube_dl_gui.frmDownloadHistory");

            string normalizedNew = (string)Call(dialog, null, "NormalizeConfiguredPath", newDefault);
            Require(!string.IsNullOrWhiteSpace(normalizedNew),
                "Selecting the new active root's default archive path collapsed back to the old bound archive");
            Equal(Path.GetFullPath(newDefault), Path.GetFullPath(normalizedNew));

            string normalizedBound = (string)Call(dialog, null, "NormalizeConfiguredPath", oldBound);
            Equal(string.Empty, normalizedBound);
        }
    }


    private static void DownloadHistoryResetRequiresOwnedBoundArchive() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string unowned = Path.Combine(fixture.Root, "never-owned-history.txt");
            byte[] original = new UTF8Encoding(false).GetBytes("THIS IS NOT DOWNLOAD HISTORY\r\n");
            File.WriteAllBytes(unowned, original);

            Call(fixture.History, null, "CommitSettings", false, unowned, true, null, string.Empty);
            Throws<InvalidOperationException>(() => Call(fixture.History, null, "ResetHistory"));
            Require(File.Exists(unowned) && original.SequenceEqual(File.ReadAllBytes(unowned)),
                "Reset History deleted a configured file that was never established as owned history");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string bound = (string)fixture.History.GetProperty("BoundArchivePath", All).GetValue(null, null);
            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null, string.Empty);

            string unowned = Path.Combine(fixture.Root, "disabled-future-history.txt");
            byte[] original = new UTF8Encoding(false).GetBytes("UNOWNED FUTURE TARGET\r\n");
            File.WriteAllBytes(unowned, original);

            Throws<InvalidOperationException>(() =>
                Call(fixture.History, null, "CommitSettings", false, unowned, true, null, string.Empty));
            Equal(Path.GetFullPath(bound),
                Path.GetFullPath((string)fixture.History.GetProperty("EffectiveArchivePath", All).GetValue(null, null)));
            Require(original.SequenceEqual(File.ReadAllBytes(unowned)),
                "Rejected disabled archive-path change modified the unowned target");

            Call(fixture.History, null, "ResetHistory");
            Require(!File.Exists(bound), "Explicit Reset did not delete the actually bound archive");
            Require(File.Exists(unowned) && original.SequenceEqual(File.ReadAllBytes(unowned)),
                "Explicit Reset deleted the rejected unowned archive target");
        }

        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string custom = Path.Combine(fixture.Root, "owned-custom-history.txt");
            DownloadHistoryEnable(fixture, custom);
            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null, string.Empty);
            Equal(Path.GetFullPath(custom),
                Path.GetFullPath((string)fixture.History.GetProperty("EffectiveArchivePath", All).GetValue(null, null)));
        }
    }

    private static void DownloadHistoryResetUsesEffectiveArchiveForImplicitBoundPath() {
        string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
        string dialogSource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Forms", "frmDownloadHistory.cs"));

        int resetStart = dialogSource.IndexOf("private void ResetHistory(object? sender, EventArgs e)", StringComparison.Ordinal);
        int saveStart = dialogSource.IndexOf("private async void SaveAndClose", resetStart, StringComparison.Ordinal);
        Require(resetStart >= 0 && saveStart > resetStart, "Could not inspect Download History Reset flow");
        string resetSource = dialogSource.Substring(resetStart, saveStart - resetStart);

        Require(resetSource.Contains("? DownloadHistory.EffectiveArchivePath"),
            "Reset History does not resolve an implicit/bound archive to the saved effective archive");
        Require(resetSource.IndexOf("? DownloadHistory.DefaultArchivePath", StringComparison.Ordinal) < 0,
            "Reset History still substitutes the current active root's default for an implicit bound archive");
        Require(resetSource.Contains("Reset History operates only on the currently saved archive"),
            "Reset History lost its protection against a genuinely unsaved archive-path edit");
    }

    private static void DownloadHistoryPathAgnosticHistorySurvivesMediaMoves() {
        const string id = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string media = DownloadHistoryWriteMediaWithInfo(fixture.Root, "Movable-" + id + ".mp4", "Youtube", id);
            string metadata = Path.Combine(fixture.Root, "Movable-" + id + ".info.json");
            DownloadHistoryEnable(fixture, string.Empty);
            string archive = (string)fixture.History.GetProperty("EffectiveArchivePath", All).GetValue(null, null);

            string arguments, error;
            object preparedExecution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out preparedExecution));

            string relocated = Path.Combine(fixture.Root, "relocated");
            Directory.CreateDirectory(relocated);
            File.Move(media, Path.Combine(relocated, Path.GetFileName(media)));
            File.Move(metadata, Path.Combine(relocated, Path.GetFileName(metadata)));
            string futureDownloads = Path.Combine(fixture.Root, "future-downloads");
            Directory.CreateDirectory(futureDownloads);
            Set(fixture.Downloads, null, "downloadPath", futureDownloads);

            Equal(archive, fixture.History.GetProperty("EffectiveArchivePath", All).GetValue(null, null));
            using (IDisposable lease = (IDisposable)Call(preparedExecution.GetType(), preparedExecution, "AcquireValidatedLease")) {
                bool blocked = false;
                try { Directory.Move(fixture.Root, fixture.Root + "-moved"); }
                catch (IOException) { blocked = true; }
                catch (UnauthorizedAccessException) { blocked = true; }
                Require(blocked, "Prepared original output root was not held");
                string probe = Path.Combine(futureDownloads, "writable.txt");
                File.WriteAllText(probe, "new root remains usable");
                File.Delete(probe);
            }
            fixture.History.GetField("PreparedKey", All).SetValue(null, null);
            object nextExecution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out nextExecution));
            Require(arguments.Contains("--download-archive \"" + archive + "\""), "Changing media paths silently rebound the native archive");
            Require(DownloadHistoryArchiveLines(archive).Contains("youtube " + id), "Moving media removed its durable native archive identity");
        }
    }

    private static void DownloadHistoryMultipleInventoryRootsShareOneArchive() {
        const string first = "9qFjkwAElDs";
        const string second = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string active = Path.Combine(fixture.Root, "downloads");
            string existing = Path.Combine(fixture.Root, "existing-library");
            string nested = Path.Combine(existing, "youtube.com", "Video", "Creator");
            Directory.CreateDirectory(active);
            Directory.CreateDirectory(nested);
            Set(fixture.Downloads, null, "downloadPath", active);

            DownloadHistoryWriteMediaWithInfo(active, "Active-" + first + ".mp4", "Youtube", first);
            DownloadHistoryWriteMediaWithInfo(existing, "Duplicate-" + first + ".webm", "Youtube", first);
            string nestedMedia = DownloadHistoryWriteMediaWithInfo(nested, "Existing library item.webm", "Youtube", second);
            string nestedStem = Path.Combine(nested, "Existing library item");
            File.WriteAllText(nestedStem + ".description", "description", new UTF8Encoding(false));
            File.WriteAllText(nestedStem + ".webp", "thumbnail", new UTF8Encoding(false));
            Dictionary<string, byte[]> before = Directory.GetFiles(existing, "*", SearchOption.AllDirectories)
                .ToDictionary(path => path, path => File.ReadAllBytes(path), StringComparer.OrdinalIgnoreCase);

            string customArchive = Path.Combine(fixture.Root, "history.txt");
            string configuredRoots = existing + "|" + nested;
            object rebuilt = Call(fixture.History, null, "RebuildLibrary", customArchive, true, false, configuredRoots);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Equal(3, Get(rebuilt, "CompletedMedia"));
            Equal(2, Get(rebuilt, "ArchiveEntries"));
            string[] archiveLines = DownloadHistoryArchiveLines(customArchive);
            Require(archiveLines.Contains("youtube " + first) && archiveLines.Contains("youtube " + second), "Multiple inventory roots were not unioned into one native archive");
            Require(archiveLines.Length == 2, "Duplicate identities across inventory roots produced duplicate archive records");
            foreach (KeyValuePair<string, byte[]> item in before) {
                Require(File.Exists(item.Key), "Scan-only inventory moved or renamed a library file: " + item.Key);
                Require(item.Value.SequenceEqual(File.ReadAllBytes(item.Key)), "Scan-only inventory rewrote a library file: " + item.Key);
            }
            Require(File.Exists(nestedMedia), "Scan-only inventory moved the nested media file");

            Call(fixture.History, null, "CommitSettings", true, customArchive, true, rebuilt, configuredRoots);
            string persisted = (string)fixture.History.GetProperty("InventoryRoots", All).GetValue(null, null);
            Equal(Path.GetFullPath(existing), persisted);
        }
    }


    private static void DownloadHistoryNormalProtectionIgnoresOfflineInventoryRoots() {
        const string id = "9qFjkwAElDs";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string active = Path.Combine(fixture.Root, "downloads");
            string existing = Path.Combine(fixture.Root, "existing-library");
            Directory.CreateDirectory(active);
            Directory.CreateDirectory(existing);
            Set(fixture.Downloads, null, "downloadPath", active);
            DownloadHistoryWriteMediaWithInfo(existing, "Existing-" + id + ".mp4", "Youtube", id);

            string customArchive = Path.Combine(fixture.Root, "history.txt");
            object rebuilt = Call(fixture.History, null, "RebuildLibrary", customArchive, true, false, existing);
            Equal("Healthy", DownloadHistoryStateName(rebuilt));
            Call(fixture.History, null, "CommitSettings", true, customArchive, true, rebuilt, existing);

            string offline = existing + "-offline";
            Directory.Move(existing, offline);
            fixture.History.GetField("PreparedKey", All).SetValue(null, null); // simulate application restart/cache loss

            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            Require(arguments.Contains("--download-archive \"" + customArchive + "\""), "Healthy path-agnostic archive was not used after its scan-only root went offline");
            Require(!Directory.Exists(existing), "Normal protected command generation recreated or required the offline scan-only root");
            Require(DownloadHistoryArchiveLines(customArchive).Contains("youtube " + id), "Offline inventory root invalidated an already-recorded native identity");
        }
    }

    private static void DownloadHistoryPreparedCommitDoesNotRescanInventory() {
        const string id = "aB_Cd-Ef123";
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string active = Path.Combine(fixture.Root, "downloads");
            string existing = Path.Combine(fixture.Root, "existing-library");
            Directory.CreateDirectory(active);
            Directory.CreateDirectory(existing);
            Set(fixture.Downloads, null, "downloadPath", active);
            DownloadHistoryWriteMediaWithInfo(existing, "Prepared-" + id + ".webm", "Youtube", id);

            string customArchive = Path.Combine(fixture.Root, "history.txt");
            object prepared = Call(fixture.History, null, "ReconcileLibrary", customArchive, true, false, existing);
            Equal("Healthy", DownloadHistoryStateName(prepared));
            string offline = existing + "-offline";
            Directory.Move(existing, offline);

            Call(fixture.History, null, "CommitSettings", true, customArchive, true, prepared, existing);
            Equal(true, fixture.History.GetProperty("Enabled", All).GetValue(null, null));
            Require(DownloadHistoryArchiveLines(customArchive).Contains("youtube " + id), "Prepared archive identity was lost when the scan-only root moved before settings commit");
            Require(!Directory.Exists(existing), "CommitSettings rescanned or recreated a scan-only inventory root after a healthy prepared reconciliation");
        }
    }

    private static void DownloadHistoryLargeLibraryManagementAvoidsRepeatedScans() {
        string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
        string historySource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Classes", "DownloadHistory.cs"));
        string dialogSource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Forms", "frmDownloadHistory.cs"));

        Require(historySource.IndexOf("List<string> mediaFiles = []", StringComparison.Ordinal) < 0,
            "Large-library inventory still materializes the complete media-file list before processing");
        Require(historySource.Contains("FileNameIdentityMatcher"),
            "Filename-only recovery still lacks a reusable archive identity matcher");
        Require(historySource.IndexOf("TryRecoverFromFilename(string mediaPath, HashSet<string> archiveEntries)", StringComparison.Ordinal) < 0,
            "Filename-only recovery still scans the complete archive separately for each media file");

        int commitStart = historySource.IndexOf("public static void CommitSettings(bool enabled, string configuredArchivePath, bool keepBackup, DownloadHistoryReport? preparedReport, string configuredInventoryRoots)", StringComparison.Ordinal);
        int validateStart = historySource.IndexOf("public static DownloadHistoryReport ValidateAndReconcile", commitStart, StringComparison.Ordinal);
        Require(commitStart >= 0 && validateStart > commitStart, "Could not inspect Download History settings commit flow");
        string commitSource = historySource.Substring(commitStart, validateStart - commitStart);
        Require(commitSource.IndexOf("AnalyzeCore(", StringComparison.Ordinal) < 0,
            "CommitSettings still performs a redundant full physical-library scan after a healthy prepared reconciliation");

        int rebuildStart = dialogSource.IndexOf("private async void RebuildArchive()", StringComparison.Ordinal);
        int refreshStart = dialogSource.IndexOf("private void RefreshStatus", rebuildStart, StringComparison.Ordinal);
        Require(rebuildStart >= 0 && refreshStart > rebuildStart, "Rebuild Archive is not an asynchronous management operation");
        string rebuildSource = dialogSource.Substring(rebuildStart, refreshStart - rebuildStart);
        Require(rebuildSource.IndexOf("AnalyzeLibrary(", StringComparison.Ordinal) < 0,
            "Rebuild Archive still performs a redundant analysis scan before the explicit rebuild scan");

        int saveStart = dialogSource.IndexOf("private async void SaveAndClose", StringComparison.Ordinal);
        Require(saveStart >= 0, "Save/enable does not run long inventory work asynchronously");
        string saveSource = dialogSource.Substring(saveStart);
        Require(saveSource.IndexOf("AnalyzeLibrary(", StringComparison.Ordinal) < 0,
            "Save/enable still performs a redundant analysis scan before reconciliation");
        Require(dialogSource.Contains("Task.Run") && dialogSource.Contains("managementOperationInProgress") && dialogSource.Contains("FormClosing"),
            "Long Download History management operations are not kept off the UI thread with re-entry/close protection");
    }


    private static string HistoryIniValue(string key) {
        Type ini = T("youtube_dl_gui.IniProvider");
        MethodInfo read = ini.GetMethod("Read", All, null,
            new[] { typeof(string), typeof(string), typeof(string), typeof(string) }, null);
        return (string)read.Invoke(null, new object[] { "", "<missing>", "DownloadHistory", key });
    }

    private static string HistoryIniSnapshot() {
        return string.Join("\n", new[] { "SettingsCommitPending", "Enabled", "ArchivePath", "KeepBackup",
            "FailIfUnavailable", "EverEnabled", "NeedsReconciliation", "BoundLibraryRoot",
            "BoundArchivePath", "InventoryRoots" }.Select(key => key + "=" + HistoryIniValue(key)));
    }

    private static int RunHistoryPendingChild(string assemblyPath) {
        App = Assembly.LoadFrom(assemblyPath);
        Call(T("youtube_dl_gui.Language"), null, "LoadInternalEnglish");
        string args, error;
        object execution;
        bool generated = DownloadHistoryArguments(T("youtube_dl_gui.DownloadHistory"), "%(id)s.%(ext)s", null, out args, out error, out execution);
        return !generated && execution == null && string.IsNullOrEmpty(args) &&
            error.IndexOf("interrupted", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 9;
    }

    private static void DownloadHistoryActualSettingsWriteFailures() {
        string[] sequence = { "SettingsCommitPending", "Enabled", "ArchivePath", "KeepBackup",
            "FailIfUnavailable", "EverEnabled", "NeedsReconciliation", "BoundLibraryRoot",
            "BoundArchivePath", "InventoryRoots", "Enabled", "SettingsCommitPending" };
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            object prepared = DownloadHistoryReconcile(fixture, string.Empty, true);
            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            foreach (bool initiallyEnabled in new[] { false, true }) {
                if (initiallyEnabled) DownloadHistoryEnable(fixture, string.Empty);
                object knownGood = Call(fixture.History, null, "CaptureSettings");
                string baseline = HistoryIniSnapshot();
                Equal("False", HistoryIniValue("SettingsCommitPending"));

                foreach (bool persistent in new[] { false, true }) {
                    for (int failAt = 0; failAt < sequence.Length; failAt++) {
                        int writes = 0;
                        Action<string> inject = key => {
                            int index = writes++;
                            // Only inspect the first transaction. A rollback has
                            // its own complete marker/guard sequence.
                            if (index < sequence.Length && index <= failAt) {
                                Equal(sequence[index], key);
                                if (index > 0) Equal("True", HistoryIniValue("SettingsCommitPending"));
                                if (index >= 2 && index <= 10) Equal("False", HistoryIniValue("Enabled"));
                            }
                            if (index == failAt || (persistent && index > failAt)) throw new IOException("Injected INI write failure: " + key);
                        };
                        Action commit = () => Call(fixture.History, null, "CommitSettingsCore", !initiallyEnabled,
                            string.Empty, false, initiallyEnabled ? null : prepared, string.Empty, inject);
                        try {
                            if (!persistent) {
                                Throws<IOException>(commit);
                                Equal(baseline, HistoryIniSnapshot());
                                Equal(initiallyEnabled, fixture.History.GetProperty("Enabled", All).GetValue(null, null));
                                Equal(false, fixture.History.GetField("fSettingsCommitPending", All).GetValue(null));
                                Equal(failAt + 1 + sequence.Length, writes);
                            }
                            else {
                                Throws<InvalidOperationException>(commit);
                                Equal(true, fixture.History.GetField("fSettingsCommitPending", All).GetValue(null));
                                Equal(failAt == 0 ? "False" : "True", HistoryIniValue("SettingsCommitPending"));
                                Equal(failAt + 2, writes);
                                string args, error;
                                object execution;
                                Equal(false, DownloadHistoryArguments(fixture.History, "%(id)s.%(ext)s", null, out args, out error, out execution));
                                Equal(null, execution);
                                Require(error.IndexOf("interrupted", StringComparison.OrdinalIgnoreCase) >= 0, "Pending commit refusal was not actionable");
                                Throws<InvalidOperationException>(() => Call(fixture.History, null, "ResetHistory"));
                                Equal("Unsafe", DownloadHistoryStateName(Call(fixture.History, null, "RebuildLibrary", string.Empty, true, false)));
                                string marker = Path.Combine(fixture.Root, "pending-start.pid");
                                using (IDisposable launch = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch", null, (Func<bool>)(() => false)))
                                using (var provider = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                                    Throws<InvalidOperationException>(() => Call(launch.GetType(), launch, "TryStart", provider));
                                    Require(!File.Exists(marker), "Interrupted history commit allowed an unprotected process start");
                                }
                                if (failAt == 5 || failAt == 11) {
                                    // Fresh process reads the actual partially committed INI.
                                    System.Diagnostics.Process child = null;
                                    try {
                                        child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Self,
                                            "--history-pending-child " + Escape(App.Location)) {
                                            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.CurrentDirectory
                                        });
                                        Require(child != null && WaitForHarnessChild(child, 10000), "Pending-settings child did not exit");
                                        Equal(0, child.ExitCode);
                                    }
                                    finally {
                                        StopHarnessProcess(child);
                                        if (child != null) child.Dispose();
                                    }
                                }
                            }
                        }
                        finally {
                            // Explicitly restore an already captured, complete baseline;
                            // no production auto-recovery from ambiguous settings.
                            Call(fixture.History, null, "RestoreSettings", knownGood);
                        }
                        Equal(baseline, HistoryIniSnapshot());
                    }
                }
            }
        }
    }

    private static void DownloadHistorySettingsPersistenceFailsClosed() {
        DownloadHistoryActualSettingsWriteFailures();
        string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
        string historySource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Classes", "DownloadHistory.cs"));

        int helperStart = historySource.IndexOf("private static void PersistSettingsFailClosed(", StringComparison.Ordinal);
        Require(helperStart >= 0, "Download History settings persistence does not use a dedicated fail-closed write helper");
        int helperEnd = historySource.IndexOf("\n    private static ", helperStart + 1, StringComparison.Ordinal);
        Require(helperEnd > helperStart, "Could not inspect the fail-closed Download History settings persistence helper");
        string helper = historySource.Substring(helperStart, helperEnd - helperStart);

        string disableWrite = "IniProvider.Write(false, ConfigName, nameof(Enabled));";
        string finalWrite = "IniProvider.Write(enabled, ConfigName, nameof(Enabled));";
        int guard = helper.IndexOf(disableWrite, StringComparison.Ordinal);
        int final = helper.LastIndexOf(finalWrite, StringComparison.Ordinal);
        Require(guard >= 0 && final > guard, "Settings persistence does not guard the durable state as disabled before dependent writes");
        Require(helper.IndexOf(disableWrite, guard + disableWrite.Length, StringComparison.Ordinal) < 0,
            "Fail-closed settings helper contains an unexpected second disabled guard write");
        Require(helper.IndexOf(finalWrite, 0, StringComparison.Ordinal) == final,
            "The intended Enabled state is written more than once by the fail-closed settings helper");

        foreach (string dependent in new[] {
            "nameof(ArchivePath)", "nameof(KeepBackup)", "nameof(FailIfUnavailable)", "nameof(EverEnabled)",
            "nameof(NeedsReconciliation)", "nameof(BoundLibraryRoot)", "nameof(BoundArchivePath)", "nameof(InventoryRoots)"
        }) {
            int write = helper.IndexOf(dependent, StringComparison.Ordinal);
            Require(write > guard && write < final, "Dependent Download History setting is not durably written between the disabled guard and final enable: " + dependent);
        }

        int commitStart = historySource.IndexOf("public static void CommitSettings(bool enabled, string configuredArchivePath, bool keepBackup, DownloadHistoryReport? preparedReport, string configuredInventoryRoots)", StringComparison.Ordinal);
        int validateStart = historySource.IndexOf("public static DownloadHistoryReport ValidateAndReconcile", commitStart, StringComparison.Ordinal);
        Require(commitStart >= 0 && validateStart > commitStart, "Could not inspect Download History settings commit flow");
        string commit = historySource.Substring(commitStart, validateStart - commitStart);
        Require(commit.Contains("PersistSettingsFailClosed(enabled,"),
            "Target Download History settings are not persisted through the fail-closed helper");
        Require(commit.Contains("PersistSettingsFailClosed(oldEnabled,"),
            "Rollback does not restore prior Download History settings through the same fail-closed helper");
        Require(commit.IndexOf("IniProvider.Write(enabled, ConfigName, nameof(Enabled));", StringComparison.Ordinal) < 0,
            "CommitSettings still writes Enabled directly instead of using fail-closed persistence ordering");
    }


    // Exercise actual form event handlers and real controls. Only native
    // modal presentation is substituted to make the harness deterministic.
    private static void DownloadHistoryActualSettingsGuard() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            var prompts = new List<string>();
            System.Windows.Forms.DialogResult answer = System.Windows.Forms.DialogResult.Cancel;
            int childOpens = 0;
            Func<string, string, System.Windows.Forms.MessageBoxButtons, System.Windows.Forms.MessageBoxIcon, System.Windows.Forms.DialogResult> prompt =
                (message, title, buttons, icon) => { prompts.Add(title + ": " + message); return answer; };
            Func<System.Windows.Forms.Form, System.Windows.Forms.DialogResult> present = child => {
                Equal("youtube_dl_gui.frmDownloadHistory", child.GetType().FullName);
                childOpens++;
                return System.Windows.Forms.DialogResult.Cancel;
            };
            int original = (int)fixture.Downloads.GetProperty("YtdlType", All).GetValue(null, null);
            int incompatible = Convert.ToInt32(Enum.Parse(T("youtube_dl_gui.GitID"), "YoutubeDl"));
            using (var form = (System.Windows.Forms.Form)New("youtube_dl_gui.frmSettings", prompt, present)) {
                Type type = form.GetType();
                Call(type, form, "frmSettings_Load", form, EventArgs.Empty);
                var provider = (System.Windows.Forms.ComboBox)type.GetField("cbSettingsDownloadsUpdatingYtdlType", All).GetValue(form);
                var schema = (System.Windows.Forms.ComboBox)type.GetField("txtSettingsDownloadsFileNameSchema", All).GetValue(form);
                var tab = (System.Windows.Forms.TabPage)type.GetField("tabDownloadsGeneral", All).GetValue(form);
                var historyButton = tab.Controls.OfType<System.Windows.Forms.Button>().Single(button => button.Text == "Download History / Duplicate Prevention...");
                Call(historyButton.GetType(), historyButton, "OnClick", EventArgs.Empty);
                Equal(1, childOpens);
                Equal(0, prompts.Count);
                schema.Text = "unsaved-%(id)s.%(ext)s";
                Call(historyButton.GetType(), historyButton, "OnClick", EventArgs.Empty);
                Equal(1, childOpens);
                Require(prompts.Last().Contains("Unsaved download settings"), "Unsaved schema warning not shown");
                Equal("unsaved-%(id)s.%(ext)s", schema.Text);
                schema.Text = "%(title)s-%(id)s.%(ext)s";
                provider.SelectedIndex = incompatible;
                Equal(original, fixture.Downloads.GetProperty("YtdlType", All).GetValue(null, null));
                Call(historyButton.GetType(), historyButton, "OnClick", EventArgs.Empty);
                Equal(1, childOpens);
                Require(prompts.Last().Contains("Save provider selection first"), "Transient provider warning not shown");
                Call(type, form, "btnSettingsCancel_Click", form, EventArgs.Empty);
                Equal(original, fixture.Downloads.GetProperty("YtdlType", All).GetValue(null, null));
                Equal(false, fixture.History.GetProperty("Enabled", All).GetValue(null, null));
            }

            DownloadHistoryEnable(fixture, string.Empty);
            using (var form = (System.Windows.Forms.Form)New("youtube_dl_gui.frmSettings", prompt, present)) {
                Type type = form.GetType();
                Call(type, form, "frmSettings_Load", form, EventArgs.Empty);
                var provider = (System.Windows.Forms.ComboBox)type.GetField("cbSettingsDownloadsUpdatingYtdlType", All).GetValue(form);
                var schema = (System.Windows.Forms.ComboBox)type.GetField("txtSettingsDownloadsFileNameSchema", All).GetValue(form);
                provider.SelectedIndex = incompatible;
                Equal(original, provider.SelectedIndex);
                Equal(original, fixture.Downloads.GetProperty("YtdlType", All).GetValue(null, null));
                Require(prompts.Last().Contains("Download History requires yt-dlp"), "Incompatible provider warning not shown");
                foreach (string invalid in new[] { "%(title)s.%(ext)s", "%(title)s-%(id)s.txt" }) {
                    schema.Text = invalid;
                    Call(type, form, "btnSettingsSave_Click", form, EventArgs.Empty);
                    Require(!form.IsDisposed, "Invalid schema closed the Settings form as saved");
                    Equal("%(title)s-%(id)s.%(ext)s", fixture.Downloads.GetProperty("fileNameSchema", All).GetValue(null, null));
                    Equal(true, fixture.History.GetProperty("Enabled", All).GetValue(null, null));
                    Require(prompts.Last().Contains("Recoverable filename required"), "Recoverable filename warning not shown");
                }
                Call(type, form, "btnSettingsCancel_Click", form, EventArgs.Empty);
            }

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            answer = System.Windows.Forms.DialogResult.No;
            using (var form = (System.Windows.Forms.Form)New("youtube_dl_gui.frmSettings", prompt, present)) {
                Type type = form.GetType();
                var schema = (System.Windows.Forms.ComboBox)type.GetField("txtSettingsDownloadsFileNameSchema", All).GetValue(form);
                schema.Text = "%(title)s.%(ext)s";
                Call(type, form, "btnSettingsSave_Click", form, EventArgs.Empty);
                Require(!form.IsDisposed, "Disabled-history warning refusal still saved Settings");
                Equal("%(title)s-%(id)s.%(ext)s", fixture.Downloads.GetProperty("fileNameSchema", All).GetValue(null, null));
                Require(prompts.Last().Contains("strongly recommended"), "Previously enabled history did not warn on loss of recoverability");
                Call(type, form, "btnSettingsCancel_Click", form, EventArgs.Empty);
            }
        }
    }

    private static void DownloadHistorySettingsProviderRollbackCannotStrandProtection() {
        DownloadHistoryActualSettingsGuard();
        string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
        string settingsSource = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Forms", "frmSettings.cs"));

        int methodStart = settingsSource.IndexOf("private void AddDownloadHistorySettingsButton()", StringComparison.Ordinal);
        int methodEnd = settingsSource.IndexOf("\n    private void frmSettings_Load", methodStart, StringComparison.Ordinal);
        Require(methodStart >= 0 && methodEnd > methodStart, "Could not inspect the Download History Settings button integration");
        string buttonSource = settingsSource.Substring(methodStart, methodEnd - methodStart);

        int transientProviderGuard = buttonSource.IndexOf("cbSettingsDownloadsUpdatingYtdlType.SelectedIndex != Downloads.YtdlType", StringComparison.Ordinal);
        int childDialog = buttonSource.IndexOf("using frmDownloadHistory history = new()", StringComparison.Ordinal);
        Require(transientProviderGuard >= 0 && childDialog > transientProviderGuard,
            "Download History can still open against a transient provider selection that parent Settings Cancel may roll back");
        Require(buttonSource.IndexOf("save or cancel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                buttonSource.IndexOf("save or revert", StringComparison.OrdinalIgnoreCase) >= 0,
            "Transient provider rollback guard does not give an actionable save/revert instruction");
    }

    private static void DownloadHistoryWorkersUsePreparedContext() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            string args, error;
            object execution;
            // Prepare while protection is off. Enabling it must prevent
            // the stale unprotected command from starting.
            Equal(true, DownloadHistoryArguments(fixture.History, "%(id)s.%(ext)s", null, out args, out error, out execution));
            Equal(null, execution);
            string marker = Path.Combine(fixture.Root, "prepared-context.pid");
            using (IDisposable unprotected = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch", null, (Func<bool>)(() => false))) {
                DownloadHistoryEnable(fixture, string.Empty);
                using (var provider = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                    Throws<InvalidOperationException>(() => Call(unprotected.GetType(), unprotected, "TryStart", provider));
                    Require(!File.Exists(marker), "A previously unprotected command bypassed newly enabled history");
                }
            }
            Equal(true, DownloadHistoryArguments(fixture.History, "%(id)s.%(ext)s", null, out args, out error, out execution));
            string futureRoot = Path.Combine(fixture.Root, "future");
            Directory.CreateDirectory(futureRoot);
            Set(fixture.Downloads, null, "downloadPath", futureRoot);
            using (IDisposable launch = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch", execution, (Func<bool>)(() => false)))
            using (var provider = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                Equal(true, Call(launch.GetType(), launch, "TryStart", provider));
                Require(WaitForHarnessChild(provider, 5000), "Prepared provider launch did not exit");
                Equal(7, provider.ExitCode);
                Require(File.Exists(marker), "Captured-context positive control never launched");
            }
            File.Delete(marker);
            // CommitSettings requires the digest-bearing reconciliation result,
            // not the read-only analysis report.
            object candidate = DownloadHistoryReconcile(fixture, string.Empty, false);
            Call(fixture.History, null, "CommitSettings", true, string.Empty, false, candidate);
            Throws<InvalidOperationException>(() => {
                using (IDisposable launch = (IDisposable)New("youtube_dl_gui.DownloadHistoryProviderLaunch", execution, (Func<bool>)(() => false)))
                using (var provider = new System.Diagnostics.Process { StartInfo = Fixture("exit", marker) }) {
                    Call(launch.GetType(), launch, "TryStart", provider);
                }
            });
            Require(!File.Exists(marker), "Stale prepared backup setting reached the provider");
        }
        string root = Directory.GetParent(Path.GetDirectoryName(App.Location)).Parent.Parent.FullName;
        string standard = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Forms", "frmDownloader.cs"));
        string extended = File.ReadAllText(Path.Combine(root, "youtube-dl-gui", "Forms", "frmExtendedDownloader.cs"));
        Require(standard.Contains("using DownloadHistoryProviderLaunch DownloadLaunch = new(HistoryExecution, () =>") &&
            standard.Contains("DownloadLaunch.TryStart(DownloadProcess)") && !standard.Contains("DownloadProcess.Start();"),
            "Standard downloader bypasses the shared cancellation-aware launch boundary");
        Require(standard.Contains("HistoryExecution?.RefreshBackupAfterRun()"), "Standard downloader does not refresh archive backup after provider execution");
        Require(standard.IndexOf("DownloadHistory.Enabled ? DownloadHistory.AcquireArchiveLease()", StringComparison.Ordinal) < 0, "Standard downloader still binds locking to mutable live settings");
        Require(extended.Contains("using DownloadHistoryProviderLaunch DownloadLaunch = new(HistoryExecution, () =>") &&
            extended.Contains("using DownloadHistoryProviderLaunch DownloadLaunch = new(BatchHistoryExecution, () =>") &&
            extended.Split(new[] { "DownloadLaunch.TryStart(DownloadProcess)" }, StringSplitOptions.None).Length == 3 &&
            !extended.Contains("DownloadProcess.Start();"), "Extended worker paths bypass the shared cancellation-aware launch boundary");
        Require(extended.Contains("HistoryExecution?.RefreshBackupAfterRun()") && extended.Contains("BatchHistoryExecution?.RefreshBackupAfterRun()"), "Extended downloader paths do not refresh archive backups after provider execution");
        Require(extended.IndexOf("DownloadHistory.Enabled ? DownloadHistory.AcquireArchiveLease()", StringComparison.Ordinal) < 0, "Extended downloader still binds locking to mutable live settings");
    }

    private static void DownloadHistoryWiresStandardAndExtendedArguments() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string[] sources = {
                "https://www.youtube.com/watch?v=9qFjkwAElDs",
                "https://www.youtube.com/playlist?list=AUDIT",
                "https://www.youtube.com/ninjasexparty/videos"
            };
            for (int i = 0; i < sources.Length; i++) {
                object info = New("youtube_dl_gui.DownloadInfo", sources[i]);
                Set(info.GetType(), info, "Type", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Video"));
                Set(info.GetType(), info, "FileNameSchema", "%(title)s-%(id)s.%(ext)s");
                if (i > 0) Set(info.GetType(), info, "BatchDownload", true);
                Require((bool)Call(info.GetType(), info, "GenerateArguments", (Action<string>)(delegate(string ignored) { })), "Standard argument generation failed for archive-aware source " + i);
                string args = (string)Get(info, "Arguments");
                Require(args.Contains("--ignore-config"), "Standard protected input did not isolate ambient yt-dlp configuration");
                Require(args.Contains("--download-archive \"" + fixture.Archive + "\""), "Standard input did not use the shared library archive");
                Require(args.Contains("--no-break-on-existing"), "Standard collection path did not preserve full traversal");
                Require(Get(info, "DownloadHistoryExecution") != null, "Standard input did not retain its prepared history context");
            }

            object fallback = New("youtube_dl_gui.DownloadInfo", "https://www.youtube.com/watch?v=9qFjkwAElDs");
            Set(fallback.GetType(), fallback, "Type", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Video"));
            Set(fallback.GetType(), fallback, "FileNameSchema", string.Empty);
            Require((bool)Call(fallback.GetType(), fallback, "GenerateArguments", (Action<string>)(delegate(string ignored) { })), "Standard fallback filename schema failed with Download History enabled");
            string fallbackArgs = (string)Get(fallback, "Arguments");
            Require(fallbackArgs.Contains("%(title)s-%(id)s.%(ext)s") && fallbackArgs.Contains("--download-archive"), "Standard fallback schema lost the mandatory media ID or archive");

            object mostlyCustom = New("youtube_dl_gui.DownloadInfo", "https://archived.youtube.com/watch?v=9qFjkwAElDs");
            Set(mostlyCustom.GetType(), mostlyCustom, "Type", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
            Set(mostlyCustom.GetType(), mostlyCustom, "MostlyCustomArguments", true);
            Set(mostlyCustom.GetType(), mostlyCustom, "CustomArguments", "ytarchive:9qFjkwAElDs");
            Set(mostlyCustom.GetType(), mostlyCustom, "FileNameSchema", string.Empty);
            Require((bool)Call(mostlyCustom.GetType(), mostlyCustom, "GenerateArguments", (Action<string>)(delegate(string ignored) { })), "Mostly-custom archive-aware argument generation failed");
            string mostlyCustomArgs = (string)Get(mostlyCustom, "Arguments");
            Require(mostlyCustomArgs.Contains("%(title)s-%(id)s.%(ext)s") && mostlyCustomArgs.Contains("--download-archive"), "Mostly-custom path lost filename-ID or archive protection");

            object media = New("youtube_dl_gui.ExtendedMediaDetails", "https://www.youtube.com/ninjasexparty/videos");
            Set(media.GetType(), media, "FileNameSchema", string.Empty);
            Set(media.GetType(), media, "SelectedType", Enum.Parse(T("youtube_dl_gui.DownloadType"), "Custom"));
            Set(media.GetType(), media, "CustomArguments", "--skip-download");
            Require((bool)Call(media.GetType(), media, "GenerateArguments"), "Extended archive-aware argument generation failed");
            string extendedArgs = (string)Get(media, "Arguments");
            Require(extendedArgs.Contains("--ignore-config"), "Extended protected input did not isolate ambient yt-dlp configuration");
            Require(extendedArgs.Contains("--download-archive \"" + fixture.Archive + "\""), "Extended input did not use the shared library archive");
            Require(extendedArgs.Contains("--no-break-on-existing"), "Extended collection path did not preserve full traversal");
            Require(extendedArgs.Contains("%(title)s-%(id)s.%(ext)s"), "Extended fallback schema lost the mandatory media ID");
            Require(Get(media, "DownloadHistoryExecution") != null, "Extended input did not retain its prepared history context");
        }
    }

    private static void DownloadHistoryIgnoresAmbientYtDlpConfig() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            Require(arguments.Contains("--ignore-config"), "Protected arguments do not isolate downloads from ambient yt-dlp configuration files");
            Require(arguments.IndexOf("--ignore-config", StringComparison.Ordinal) < arguments.IndexOf("--download-archive", StringComparison.Ordinal), "Ambient-config isolation is not part of the native protected argument prefix");

            string[] bypasses = {
                "--config-locations custom.conf",
                "--config-location custom.conf",
                "--config-loc custom.conf",
                "--alias unsafe \"--force-write-archive\" --unsafe"
            };
            foreach (string custom in bypasses) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(!string.IsNullOrEmpty(error), "Ambient-config bypass was rejected without an explanation: " + custom);
            }

            Call(fixture.History, null, "CommitSettings", false, string.Empty, true, null);
            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "--config-locations custom.conf --alias unsafe \"--no-part\"", out arguments, out error, out execution));
            Equal(string.Empty, arguments);
        }
    }

    private static void DownloadHistoryDisablesAmbientYtDlpPlugins() {
        using (DownloadHistoryFixture fixture = new DownloadHistoryFixture(true)) {
            DownloadHistoryEnable(fixture, string.Empty);
            string arguments, error;
            object execution;

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", null, out arguments, out error, out execution));
            Require(arguments.Contains("--no-plugin-dirs"), "Protected arguments do not disable ambient/default yt-dlp plugins");
            Require(arguments.IndexOf("--ignore-config", StringComparison.Ordinal) < arguments.IndexOf("--no-plugin-dirs", StringComparison.Ordinal),
                "Plugin isolation is not part of the app-owned protected argument prefix");
            Require(arguments.IndexOf("--no-plugin-dirs", StringComparison.Ordinal) < arguments.IndexOf("--download-archive", StringComparison.Ordinal),
                "Plugin isolation is not applied before the app-owned native archive option");

            foreach (string custom in new[] { "--plugin-dirs C:\\audit-plugins", "--plugin-dir C:\\audit-plugins" }) {
                Equal(false, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", custom, out arguments, out error, out execution));
                Require(error.IndexOf("plugin", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Custom plugin-directory option was not rejected clearly: " + custom);
            }

            Equal(true, DownloadHistoryArguments(fixture.History, "%(title)s-%(id)s.%(ext)s", "--no-plugin-dirs", out arguments, out error, out execution));
            Require(arguments.Contains("--no-plugin-dirs"), "A compatible user-supplied plugin-disable option removed app-owned plugin isolation");
        }
    }


    private static void RunDownloadHistoryTests() {
        Test("DOWNLOAD_HISTORY.NeverEnabledIsNoOp", DownloadHistoryNeverEnabledIsNoOp);
        Test("DOWNLOAD_HISTORY.TemplateAndArguments", DownloadHistoryTemplateAndArguments);
        Test("DOWNLOAD_HISTORY.RequiresAuthoritativeMetadataForRebuild", DownloadHistoryRequiresAuthoritativeMetadataForRebuild);
        Test("DOWNLOAD_HISTORY.RequiresRecoverableMediaExtensionTemplate", DownloadHistoryRequiresRecoverableMediaExtensionTemplate);
        Test("DOWNLOAD_HISTORY.ValidationExplainsMissingExtensionTemplate", DownloadHistoryValidationExplainsMissingExtensionTemplate);
        Test("DOWNLOAD_HISTORY.ManagementUsesYtDlpArchivePathExpansion", DownloadHistoryManagementUsesYtDlpArchivePathExpansion);
        Test("DOWNLOAD_HISTORY.RequiresCaseExactRecoveryTemplateKeys", DownloadHistoryRequiresCaseExactRecoveryTemplateKeys);
        Test("DOWNLOAD_HISTORY.HonorsEscapedIdTemplateSemantics", DownloadHistoryHonorsEscapedIdTemplateSemantics);
        Test("DOWNLOAD_HISTORY.RejectsParentTraversalFilenameSchemas", DownloadHistoryRejectsParentTraversalFilenameSchemas);
        Test("DOWNLOAD_HISTORY.RejectsUnsafeProtectedFilenameSchemas", DownloadHistoryRejectsUnsafeProtectedFilenameSchemas);
        Test("DOWNLOAD_HISTORY.DisablesPlaylistConcatenationWhileProtected", DownloadHistoryDisablesPlaylistConcatenationWhileProtected);
        Test("DOWNLOAD_HISTORY.RejectsCustomArgumentsThatBreakProtection", DownloadHistoryRejectsCustomArgumentsThatBreakProtection);
        Test("DOWNLOAD_HISTORY.RejectsUnbalancedCustomArgumentQuotes", DownloadHistoryRejectsUnbalancedCustomArgumentQuotes);
        Test("DOWNLOAD_HISTORY.RejectsEmbeddedNullCustomArguments", DownloadHistoryRejectsEmbeddedNullCustomArguments);
        Test("DOWNLOAD_HISTORY.RejectsPartialSectionDownloads", DownloadHistoryRejectsPartialSectionDownloads);
        Test("DOWNLOAD_HISTORY.RejectsClusteredShortOutputOverrides", DownloadHistoryRejectsClusteredShortOutputOverrides);
        Test("DOWNLOAD_HISTORY.RejectsSourceAndExtractorIdentityOverrides", DownloadHistoryRejectsSourceAndExtractorIdentityOverrides);
        Test("DOWNLOAD_HISTORY.RejectsMetadataIdentityRewrites", DownloadHistoryRejectsMetadataIdentityRewrites);
        Test("DOWNLOAD_HISTORY.RejectsUnsafeExtensionCompatibility", DownloadHistoryRejectsUnsafeExtensionCompatibility);
        Test("DOWNLOAD_HISTORY.RejectsArbitraryStateMutationHooks", DownloadHistoryRejectsArbitraryStateMutationHooks);
        Test("DOWNLOAD_HISTORY.RejectsCookieWritebackCollisions", DownloadHistoryRejectsCookieWritebackCollisions);
        Test("DOWNLOAD_HISTORY.RejectsDanglingCookieWritebackOption", DownloadHistoryRejectsDanglingCookieWritebackOption);
        Test("DOWNLOAD_HISTORY.ExpandsDollarCookiePathsLikeYtDlp", DownloadHistoryExpandsDollarCookiePathsLikeYtDlp);
        Test("DOWNLOAD_HISTORY.RejectsRawChildProcessArguments", DownloadHistoryRejectsRawChildProcessArguments);
        Test("DOWNLOAD_HISTORY.RejectsDestructiveCacheRemoval", DownloadHistoryRejectsDestructiveCacheRemoval);
        Test("DOWNLOAD_HISTORY.RejectsCacheWritebackCollisions", DownloadHistoryRejectsCacheWritebackCollisions);
        Test("DOWNLOAD_HISTORY.RejectsTestModePartialCompletion", DownloadHistoryRejectsTestModePartialCompletion);
        Test("DOWNLOAD_HISTORY.RejectsFalseCompletionErrorControls", DownloadHistoryRejectsFalseCompletionErrorControls);
        Test("DOWNLOAD_HISTORY.ForcesCompleteFragmentDownloads", DownloadHistoryForcesCompleteFragmentDownloads);
        Test("DOWNLOAD_HISTORY.RejectsExecutablePathAndSelfUpdateOverrides", DownloadHistoryRejectsExecutablePathAndSelfUpdateOverrides);
        Test("DOWNLOAD_HISTORY.RejectsUntrustedRemoteEjsScripts", DownloadHistoryRejectsUntrustedRemoteEjsScripts);
        Test("DOWNLOAD_HISTORY.MatchesYtDlpPathExpansion", DownloadHistoryMatchesYtDlpPathExpansion);
        Test("DOWNLOAD_HISTORY.IsolationPrecedesDanglingCustomOptions", DownloadHistoryIsolationPrecedesDanglingCustomOptions);
        Test("DOWNLOAD_HISTORY.ProtectsMostlyCustomOutputBeforeRawArguments", DownloadHistoryProtectsMostlyCustomOutputBeforeRawArguments);
        Test("DOWNLOAD_HISTORY.RejectsNonNativeArchiveEncodings", DownloadHistoryRejectsNonNativeArchiveEncodings);
        Test("DOWNLOAD_HISTORY.RejectsArbitraryPostprocessorHooks", DownloadHistoryRejectsArbitraryPostprocessorHooks);
        Test("DOWNLOAD_HISTORY.RejectsIdOutputOverride", DownloadHistoryRejectsIdOutputOverride);
        Test("DOWNLOAD_HISTORY.RejectsInjectedMetadataArchiveRecords", DownloadHistoryRejectsInjectedMetadataArchiveRecords);
        Test("DOWNLOAD_HISTORY.IgnoresAmbientYtDlpConfig", DownloadHistoryIgnoresAmbientYtDlpConfig);
        Test("DOWNLOAD_HISTORY.DisablesAmbientYtDlpPlugins", DownloadHistoryDisablesAmbientYtDlpPlugins);
        Test("DOWNLOAD_HISTORY.RecoversSupportedMediaExtensions", DownloadHistoryRecoversSupportedMediaExtensions);
        Test("DOWNLOAD_HISTORY.InventoriesCurrentDirectMediaExtensions", DownloadHistoryInventoriesCurrentDirectMediaExtensions);
        Test("DOWNLOAD_HISTORY.InventoriesStoryboardMedia", DownloadHistoryInventoriesStoryboardMedia);
        Test("DOWNLOAD_HISTORY.RebuildsDeletedArchiveFromIds", DownloadHistoryRebuildsDeletedArchiveFromIds);
        Test("DOWNLOAD_HISTORY.RecoversHistoricalProtectedSchemas", DownloadHistoryRecoversHistoricalProtectedSchemas);
        Test("DOWNLOAD_HISTORY.ParsesFormattedFilenameSchemas", DownloadHistoryParsesFormattedFilenameSchemas);
        Test("DOWNLOAD_HISTORY.PreservesDelimiterBearingSchemas", DownloadHistoryPreservesDelimiterBearingSchemas);
        Test("DOWNLOAD_HISTORY.UnderstandsIdPlacementFromSchema", DownloadHistoryUnderstandsIdPlacementFromSchema);
        Test("DOWNLOAD_HISTORY.RejectsReparsePointTraversal", DownloadHistoryRejectsReparsePointTraversal);
        Test("DOWNLOAD_HISTORY.PinsProtectedOutputDirectories", DownloadHistoryPinsProtectedOutputDirectories);
        Test("DOWNLOAD_HISTORY.PermitsExplicitRootJunction", DownloadHistoryPermitsExplicitRootJunction);
        Test("DOWNLOAD_HISTORY.RejectsReparseArchiveAndCompanions", DownloadHistoryRejectsReparseArchiveAndCompanions);
        Test("DOWNLOAD_HISTORY.HardLinksCannotOwnProtectedState", DownloadHistoryHardLinksCannotOwnProtectedState);
        Test("DOWNLOAD_HISTORY.CookieAliasesUsePhysicalIdentity", DownloadHistoryCookieAliasesUsePhysicalIdentity);
        Test("DOWNLOAD_HISTORY.RecoversRestrictedYtDlpIdSanitization", DownloadHistoryRecoversRestrictedYtDlpIdSanitization);
        Test("DOWNLOAD_HISTORY.RecoversSanitizedProviderIds", DownloadHistoryRecoversSanitizedProviderIds);
        Test("DOWNLOAD_HISTORY.ContainsSplitChapterOutputs", DownloadHistoryContainsSplitChapterOutputs);
        Test("DOWNLOAD_HISTORY.EscapesProtectedChapterPathArgument", DownloadHistoryEscapesProtectedChapterPathArgument);
        Test("DOWNLOAD_HISTORY.RecognizesSplitChapterIds", DownloadHistoryRecognizesSplitChapterIds);
        Test("DOWNLOAD_HISTORY.RebuildsDerivedMediaAfterTotalArchiveLoss", DownloadHistoryRebuildsDerivedMediaAfterTotalArchiveLoss);
        Test("RESOURCE.DownloadHistoryBoundsAllInfoJsonRecoveryPaths", DownloadHistoryBoundsAllInfoJsonRecoveryPaths);
        Test("DOWNLOAD_HISTORY.IgnoresOnlyOwnedPostprocessWorkingMedia", DownloadHistoryIgnoresOnlyOwnedPostprocessWorkingMedia);
        Test("DOWNLOAD_HISTORY.WorkingResidueDoesNotInflateKnownLedgerInventory", DownloadHistoryWorkingResidueDoesNotInflateKnownLedgerInventory);
        Test("DOWNLOAD_HISTORY.RebuildsRetainedPostprocessOriginalsAfterTotalArchiveLoss", DownloadHistoryRebuildsRetainedPostprocessOriginalsAfterTotalArchiveLoss);
        Test("DOWNLOAD_HISTORY.ValidatesRetainedFormatComponents", DownloadHistoryValidatesRetainedFormatComponents);
        Test("DOWNLOAD_HISTORY.DisambiguatesCleanMergedFormatIds", DownloadHistoryDisambiguatesCleanMergedFormatIds);
        Test("DOWNLOAD_HISTORY.RejectsLocalExtractorPageSubstitution", DownloadHistoryRejectsLocalExtractorPageSubstitution);
        Test("DOWNLOAD_HISTORY.RejectsExtractorPageDumpWrites", DownloadHistoryRejectsExtractorPageDumpWrites);
        Test("DOWNLOAD_HISTORY.DoesNotInferYoutubeFromIdShape", DownloadHistoryDoesNotInferYoutubeFromIdShape);
        Test("DOWNLOAD_HISTORY.RejectsDisplayExtractorAsNativeIdentity", DownloadHistoryRejectsDisplayExtractorAsNativeIdentity);
        Test("DOWNLOAD_HISTORY.UsesTopLevelInfoJsonIdentity", DownloadHistoryUsesTopLevelInfoJsonIdentity);
        Test("DOWNLOAD_HISTORY.MigratesLegacyMetadata", DownloadHistoryMigratesLegacyMetadata);
        Test("DOWNLOAD_HISTORY.MigrationFailureRollsBackMedia", DownloadHistoryMigrationFailureRollsBackMedia);
        Test("DOWNLOAD_HISTORY.InventoryNeverMutatesMediaFamilies", DownloadHistoryInventoryNeverMutatesMediaFamilies);
        Test("DOWNLOAD_HISTORY.BlocksPartialAndUnsafeLibraries", DownloadHistoryBlocksPartialAndUnsafeLibraries);
        Test("DOWNLOAD_HISTORY.UnexpectedLossRequiresExplicitReset", DownloadHistoryUnexpectedLossRequiresExplicitReset);
        Test("DOWNLOAD_HISTORY.BackupRefreshRejectsCorruption", DownloadHistoryBackupRefreshRejectsCorruption);
        Test("DOWNLOAD_HISTORY.ValidArchiveTruncationPreservesBackup", DownloadHistoryValidArchiveTruncationPreservesBackup);
        Test("DOWNLOAD_HISTORY.CorruptArchiveDoesNotTrustPartialLines", DownloadHistoryCorruptArchiveDoesNotTrustPartialLines);
        Test("DOWNLOAD_HISTORY.RefusesUninitializedDefaultArchiveCollision", DownloadHistoryRefusesUninitializedDefaultArchiveCollision);
        Test("DOWNLOAD_HISTORY.DisableReenableReconcilesChanges", DownloadHistoryDisableReenableReconcilesChanges);
        Test("DOWNLOAD_HISTORY.ValidArchiveDoesNotPromoteUnarchivedFile", DownloadHistoryValidArchiveDoesNotPromoteUnarchivedFile);
        Test("DOWNLOAD_HISTORY.ExplicitRebuildRecoversAuthoritativeMissingEntry", DownloadHistoryExplicitRebuildRecoversAuthoritativeMissingEntry);
        Test("DOWNLOAD_HISTORY.InventoriesGifMediaConservatively", DownloadHistoryInventoriesGifMediaConservatively);
        Test("DOWNLOAD_HISTORY.IgnoresIndexedThumbnailSidecars", DownloadHistoryIgnoresIndexedThumbnailSidecars);
        Test("DOWNLOAD_HISTORY.RejectsArchiveOutputCollisions", DownloadHistoryRejectsArchiveOutputCollisions);
        Test("DOWNLOAD_HISTORY.IgnoresPlaylistMediaLikeThumbnailSidecars", DownloadHistoryIgnoresPlaylistMediaLikeThumbnailSidecars);
        Test("DOWNLOAD_HISTORY.IgnoresFailedAndSidecarFiles", DownloadHistoryIgnoresFailedAndSidecarFiles);
        Test("DOWNLOAD_HISTORY.DisabledIntervalWithoutIdsFailsSafe", DownloadHistoryDisabledIntervalWithoutIdsFailsSafe);
        Test("DOWNLOAD_HISTORY.MissingParentHardStopsWithoutPersistence", DownloadHistoryMissingParentHardStopsWithoutPersistence);
        Test("DOWNLOAD_HISTORY.ManagementFailsFastWhenBusy", DownloadHistoryManagementFailsFastWhenBusy);
        Test("DOWNLOAD_HISTORY.ExecutionContextSurvivesDisableButNotReset", DownloadHistoryExecutionContextSurvivesDisableButNotReset);
        Test("DOWNLOAD_HISTORY.ExecutionContextRejectsSettingChanges", DownloadHistoryExecutionContextRejectsSettingChanges);
        Test("DOWNLOAD_HISTORY.ExecutionLeaseRejectsArchiveTruncation", DownloadHistoryExecutionLeaseRejectsArchiveTruncation);
        Test("DOWNLOAD_HISTORY.ExecutionLeaseRejectsBackupFreePreparedTruncation", DownloadHistoryExecutionLeaseRejectsBackupFreePreparedTruncation);
        Test("DOWNLOAD_HISTORY.PreservesSameSessionLedgerFloorWithoutBackup", DownloadHistoryPreservesSameSessionLedgerFloorWithoutBackup);
        Test("DOWNLOAD_HISTORY.RetentionOffDoesNotRestoreFromStaleBackupAlone", DownloadHistoryRetentionOffDoesNotRestoreFromStaleBackupAlone);
        Test("DOWNLOAD_HISTORY.ArchiveRelocationRejectsStaleBackupOnlySource", DownloadHistoryArchiveRelocationRejectsStaleBackupOnlySource);
        Test("DOWNLOAD_HISTORY.ExecutionLeaseUsesExistingBackupWhenRetentionOff", DownloadHistoryExecutionLeaseUsesExistingBackupWhenRetentionOff);
        Test("DOWNLOAD_HISTORY.LeaseSerializesWorkers", DownloadHistoryLeaseSerializesWorkers);
        Test("DOWNLOAD_HISTORY.FirstUseRaceAcquiresFileLockAfterDirectoryAppears", DownloadHistoryFirstUseRaceAcquiresFileLockAfterDirectoryAppears);
        Test("DOWNLOAD_HISTORY.LeaseWaitHonorsCancellation", DownloadHistoryLeaseWaitHonorsCancellation);
        Test("HARNESS.DownloadHistoryFixtureCleanupFailuresAreNotHidden", DownloadHistoryFixtureCleanupFailuresAreNotHidden);
        Test("DOWNLOAD_HISTORY.CancellationIsRecheckedBeforeProcessStart", DownloadHistoryCancellationIsRecheckedBeforeProcessStart);
        Test("DOWNLOAD_HISTORY.ActualLaunchRefusesLateJunction", DownloadHistoryActualLaunchRefusesLateJunction);
        Test("DOWNLOAD_HISTORY.SettingsRejectIdRemovalWhileEnabled", DownloadHistorySettingsRejectIdRemovalWhileEnabled);
        Test("DOWNLOAD_HISTORY.LibraryBindingPreventsCrossLibraryReuse", DownloadHistoryLibraryBindingPreventsCrossLibraryReuse);
        Test("DOWNLOAD_HISTORY.ActiveRootChangeTriggersInventoryRecovery", DownloadHistoryActiveRootChangeTriggersInventoryRecovery);
        Test("DOWNLOAD_HISTORY.RefusesUnrecognizedArchiveOverwrite", DownloadHistoryRefusesUnrecognizedArchiveOverwrite);
        Test("DOWNLOAD_HISTORY.CompanionLockAndTempFilesAreNonDestructive", DownloadHistoryCompanionLockAndTempFilesAreNonDestructive);
        Test("DOWNLOAD_HISTORY.ResetPreservesUnownedTempCompanions", DownloadHistoryResetPreservesUnownedTempCompanions);
        Test("DOWNLOAD_HISTORY.RefusesInvalidBackupCollisionBeforePrimaryMutation", DownloadHistoryRefusesInvalidBackupCollisionBeforePrimaryMutation);
        Test("DOWNLOAD_HISTORY.BoundCustomArchiveCorruptionRequiresExplicitReset", DownloadHistoryBoundCustomArchiveCorruptionRequiresExplicitReset);
        Test("DOWNLOAD_HISTORY.ArchiveFileIsNotInventoryMedia", DownloadHistoryArchiveFileIsNotInventoryMedia);
        Test("DOWNLOAD_HISTORY.ArchiveRelocationPreservesLedgerOnlyIdentities", DownloadHistoryArchiveRelocationPreservesLedgerOnlyIdentities);
        Test("DOWNLOAD_HISTORY.ArchiveRelocationRequiresReadablePreviousLedger", DownloadHistoryArchiveRelocationRequiresReadablePreviousLedger);
        Test("DOWNLOAD_HISTORY.DialogCanSelectNewDefaultArchiveAfterRootChange", DownloadHistoryDialogCanSelectNewDefaultArchiveAfterRootChange);
        Test("DOWNLOAD_HISTORY.ResetRequiresOwnedBoundArchive", DownloadHistoryResetRequiresOwnedBoundArchive);
        Test("DOWNLOAD_HISTORY.ResetUsesEffectiveArchiveForImplicitBoundPath", DownloadHistoryResetUsesEffectiveArchiveForImplicitBoundPath);
        Test("DOWNLOAD_HISTORY.PathAgnosticHistorySurvivesMediaMoves", DownloadHistoryPathAgnosticHistorySurvivesMediaMoves);
        Test("DOWNLOAD_HISTORY.MultipleInventoryRootsShareOneArchive", DownloadHistoryMultipleInventoryRootsShareOneArchive);
        Test("DOWNLOAD_HISTORY.NormalProtectionIgnoresOfflineInventoryRoots", DownloadHistoryNormalProtectionIgnoresOfflineInventoryRoots);
        Test("DOWNLOAD_HISTORY.PreparedCommitDoesNotRescanInventory", DownloadHistoryPreparedCommitDoesNotRescanInventory);
        Test("DOWNLOAD_HISTORY.LargeLibraryManagementAvoidsRepeatedScans", DownloadHistoryLargeLibraryManagementAvoidsRepeatedScans);
        Test("DOWNLOAD_HISTORY.SettingsPersistenceFailsClosed", DownloadHistorySettingsPersistenceFailsClosed);
        Test("DOWNLOAD_HISTORY.SettingsProviderRollbackCannotStrandProtection", DownloadHistorySettingsProviderRollbackCannotStrandProtection);
        Test("DOWNLOAD_HISTORY.WorkersUsePreparedContext", DownloadHistoryWorkersUsePreparedContext);
        Test("DOWNLOAD_HISTORY.WiresStandardAndExtendedArguments", DownloadHistoryWiresStandardAndExtendedArguments);
    }
}
