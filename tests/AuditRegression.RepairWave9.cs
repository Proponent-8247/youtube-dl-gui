using System;
using System.IO;
using System.Reflection;
using System.Linq;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static string StaticString(Type type, string name) {
        PropertyInfo property = type.GetProperty(name, All);
        Require(property != null, "Missing static string property " + type.FullName + "." + name);
        return (string)property.GetValue(null, null);
    }

    private static string ConstantString(Type type, string name) {
        FieldInfo field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Require(field != null, "Missing static string field " + type.FullName + "." + name);
        return (string)field.GetValue(null);
    }

    private static void MainLanguageRejectsInvalidCompositeFormatsPerKey() {
        Type language = T("youtube_dl_gui.Language");
        Type english = T("youtube_dl_gui.Language+InternalEnglish");
        string path = Path.Combine(Environment.CurrentDirectory, "format-validation-main-" + Guid.NewGuid().ToString("N") + ".ini");
        try {
            File.WriteAllText(path,
                "[Audit]\r\n" +
                "GenericAltError = invalid {1}\r\n" +
                "dlgUpdateNoUpdateAvailable = {1} / {0}\r\n" +
                "lbAboutBody = {{literal}} {0} {1}\r\n");

            Equal(true, Call(language, null, "LoadLanguage", path));
            Equal(ConstantString(english, "GenericAltError"), StaticString(language, "GenericAltError"));
            Equal("{1} / {0}", StaticString(language, "dlgUpdateNoUpdateAvailable"));
            Equal("{{literal}} {0} {1}", StaticString(language, "lbAboutBody"));
        }
        finally {
            Call(language, null, "LoadInternalEnglish");
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void UpdaterLanguageRejectsInvalidCompositeFormatsPerKey() {
        Assembly updater = LoadUpdaterAssembly();
        Type language = updater.GetType("youtube_dl_gui_updater.Language", true);
        Type english = updater.GetType("youtube_dl_gui_updater.Language+InternalEnglish", true);
        MethodInfo load = language.GetMethod("LoadLanguage", All);
        MethodInfo reset = language.GetMethod("LoadInternalEnglish", All);
        string invalidPath = Path.Combine(Environment.CurrentDirectory, "format-validation-updater-invalid-" + Guid.NewGuid().ToString("N") + ".ini");
        string validPath = Path.Combine(Environment.CurrentDirectory, "format-validation-updater-valid-" + Guid.NewGuid().ToString("N") + ".ini");
        try {
            File.WriteAllText(invalidPath,
                "[Audit]\r\n" +
                "dlgUpdaterUpdatedVersionHashMismatchRetryCancel = invalid {2}\r\n");
            Equal(true, load.Invoke(null, new object[] { invalidPath }));
            Equal(ConstantString(english, "dlgUpdaterUpdatedVersionHashNoMatch"),
                StaticString(language, "dlgUpdaterUpdatedVersionHashNoMatch"));

            File.WriteAllText(validPath, "[Audit]\r\ndlgUpdaterUpdatedVersionHashNoMatch = unsafe legacy text {0} {1}\r\n");
            Equal(true, load.Invoke(null, new object[] { validPath }));
            Equal(ConstantString(english, "dlgUpdaterUpdatedVersionHashNoMatch"),
                StaticString(language, "dlgUpdaterUpdatedVersionHashNoMatch"));

            File.WriteAllText(validPath,
                "[Audit]\r\n" +
                "dlgUpdaterUpdatedVersionHashNoMatch = unsafe legacy continue text {0} {1}\r\n" +
                "dlgUpdaterUpdatedVersionHashMismatchRetryCancel = calculated={1}; expected={0}; {{ok}}\r\n");
            Equal(true, load.Invoke(null, new object[] { validPath }));
            Equal("calculated={1}; expected={0}; {{ok}}", StaticString(language, "dlgUpdaterUpdatedVersionHashNoMatch"));
        }
        finally {
            reset.Invoke(null, null);
            try { File.Delete(invalidPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { File.Delete(validPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void LocalizedExecutableFiltersAndRequiredFormats() {
        Type language = T("youtube_dl_gui.Language");
        Type english = T("youtube_dl_gui.Language+InternalEnglish");
        Type updaterLanguage = LoadUpdaterAssembly().GetType("youtube_dl_gui_updater.Language", true);
        string path = Path.Combine(Environment.CurrentDirectory, "localized-filters-" + Guid.NewGuid().ToString("N") + ".ini");
        try {
            foreach (Type type in new[] { language, updaterLanguage }) {
                const string fallback = "Version: {0}";
                foreach (string valid in new[] { "Translated {0}", "{0} / {0}", "{{literal}} {0}", "{0,40}" })
                    Equal(valid, Call(type, null, "ValidateCompositeFormat", valid, fallback, 1, "AuditVersion"));
                foreach (string invalid in new[] { "No version", "{1}", "{0", "{{0}}" })
                    Equal(fallback, Call(type, null, "ValidateCompositeFormat", invalid, fallback, 1, "AuditVersion"));
                Equal("{1} then {0}", Call(type, null, "ValidateCompositeFormat", "{1} then {0}", "{0} {1}", 2, "AuditTwo"));
                Equal("{0} {1}", Call(type, null, "ValidateCompositeFormat", "{0}", "{0} {1}", 2, "AuditTwo"));
                Equal("Translated generic error", Call(type, null, "ValidateCompositeFormat", "Translated generic error", "Error", 1, "Optional"));
            }

            foreach (bool malformed in new[] { true, false }) {
                string first = malformed ? "Provider | invalid | *.*" : "Translated downloader";
                string second = malformed ? "Converter | invalid | *.*" : "Translated converter";
                File.WriteAllText(path, "[Audit]\r\nofdFilterYoutubeDl=" + first + "\r\nofdFilterFFmpeg=" + second + "\r\n");
                Equal(true, Call(language, null, "LoadLanguage", path));
                using (Form form = (Form)New("youtube_dl_gui.frmSettings")) {
                    Func<string, Func<OpenFileDialog, DialogResult>> check = expected => dialog => {
                        Equal(expected + " (*.EXE)|*.exe", dialog.Filter);
                        return DialogResult.Cancel;
                    };
                    Call(form.GetType(), form, "BrowseStaticDownloader", check(malformed ? ConstantString(english, "ofdFilterYoutubeDl") : first));
                    Call(form.GetType(), form, "BrowseStaticFfmpeg", check(malformed ? ConstantString(english, "ofdFilterFFmpeg") : second));
                }
            }

            // All runtime localized composite keys use the placeholder set
            // declared by their internal English strings; compare rendered values.
            string[] keys = { "GenericAltError", "dlgUpdateNoUpdateAvailable", "dlgUpdateNoBetaUpdateAvailable",
                "dlgUpateYoutubeDlNoUpdateRequired", "lbAboutBody", "frmExtendedDownloaderRetrieving",
                "lbUpdateAvailableUpdateVersion", "lbUpdateAvailableCurrentVersion", "lbUpdateSize" };
            foreach (string file in Directory.GetFiles(Path.Combine(RepositoryRoot(), "Languages"), "*.ini")) {
                Equal(true, Call(language, null, "LoadLanguage", file));
                foreach (string key in keys) {
                    string fallback = ConstantString(english, key);
                    object[] markers = { "VERSION-ONE-SENTINEL", "VERSION-TWO-SENTINEL" };
                    string reference = string.Format(fallback, markers);
                    string rendered = string.Format(StaticString(language, key), markers);
                    foreach (string marker in markers)
                        if (reference.Contains(marker))
                            Require(rendered.Contains(marker), Path.GetFileName(file) + " lost required placeholder in " + key);
                }
            }
        }
        finally {
            Call(language, null, "LoadInternalEnglish");
            Call(updaterLanguage, null, "LoadInternalEnglish");
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void RunRepairWave9Tests() {
        Test("CURRENT_O035.MainLanguageCompositeFormatsAreValidated", MainLanguageRejectsInvalidCompositeFormatsPerKey);
        Test("CURRENT_O035.UpdaterLanguageCompositeFormatsAreValidated", UpdaterLanguageRejectsInvalidCompositeFormatsPerKey);
        Test("LOCALIZATION.ExecutableFiltersAndRequiredFormats", LocalizedExecutableFiltersAndRequiredFormats);
        RunRepairWave10Tests();
    }
}
