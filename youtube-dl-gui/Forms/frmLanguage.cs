#nullable enable
namespace youtube_dl_gui;
using System.IO;
using System.Windows.Forms;
using murrty.updater;
public partial class frmLanguage : Form {
    public frmLanguage() {
        InitializeComponent();
        LoadLanguage();
        cbLanguages.Items.Add("English (Internal)");
        cbLanguages.SelectedIndex = 0;
        try {
            LoadFiles(string.IsNullOrWhiteSpace(Language.LoadedFile) ? null : Initialization.LanguageFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.ReportException(ex);
        }
        lbCurrentVersion.Text = Program.CurrentVersion.ToString();
    }

    public void LoadLanguage() {
        if (Initialization.firstTime) {
            this.Text = Language.InternalEnglish.frmLanguage;
            btnLanguageRefresh.Text = Language.InternalEnglish.btnLanguageRefresh;
            btnLanguageCancel.Text = Language.InternalEnglish.GenericCancel;
            btnLanguageSave.Text = Language.InternalEnglish.GenericSave;
            btnLanguageDownload.Text = Language.InternalEnglish.btnLanguageDownload;

            lbCurrentLanguageShort.Text = Language.InternalEnglish.CurrentLanguageShort;
            ttLanguage.SetToolTip(lbCurrentLanguageShort, Language.InternalEnglish.CurrentLanguageLong + " (while first time)");
        }
        else {
            this.Text = Language.frmLanguage;
            btnLanguageRefresh.Text = Language.btnLanguageRefresh;
            btnLanguageCancel.Text = Language.GenericCancel;
            btnLanguageSave.Text = Language.GenericSave;
            btnLanguageDownload.Text = Language.btnLanguageDownload;

            lbCurrentLanguageShort.Text = Language.CurrentLanguageShort;
            ttLanguage.SetToolTip(lbCurrentLanguageShort, $"{Language.CurrentLanguageLong} ({Language.CurrentLanguageShort})\nv{Language.CurrentLanguageVersion}");
        }
    }
    private void LoadFiles(string? Preferred) {
        // Enumerate before altering the existing list or selection.
        string[] Files;
        try { Files = Directory.GetFiles(Path.Combine(Environment.CurrentDirectory, "lang"), "*.ini"); }
        catch (DirectoryNotFoundException) { Files = []; }
        string[] Names = Files.Select(Path.GetFileNameWithoutExtension).ToArray()!;
        cbLanguages.BeginUpdate();
        try {
            cbLanguages.Items.Clear();
            cbLanguages.Items.Add("English (Internal)");
            cbLanguages.Items.AddRange(Names);
            int index = string.IsNullOrEmpty(Preferred) ? 0 : cbLanguages.FindStringExact(Preferred);
            cbLanguages.SelectedIndex = index < 0 ? 0 : index;
        }
        finally { cbLanguages.EndUpdate(); }
    }

    private void btnLanguageRefresh_Click(object sender, EventArgs e) {
        try { LoadFiles(cbLanguages.GetItemText(cbLanguages.SelectedItem)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.ReportException(ex);
        }
    }
    private async void btnLanguageDownload_Click(object sender, EventArgs e) {
        if (!btnLanguageDownload.Enabled) return;
        btnLanguageDownload.Enabled = false;
        try {
            GithubRepoContent[] AvailableLanguages = await Updater.GetAvailableLanguages();
            if (this.IsDisposed || !this.IsHandleCreated) return;

            using frmDownloadLanguage DownloadLanguage = new(AvailableLanguages);
            DialogResult result = DownloadLanguage.ShowDialog(this);
            if (this.IsDisposed || !this.IsHandleCreated) return;
            string CurrentFile = cbLanguages.GetItemText(cbLanguages.SelectedItem);
            LoadFiles(result == DialogResult.OK ? DownloadLanguage.FileName ?? CurrentFile : CurrentFile);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) {
            if (!this.IsDisposed && this.IsHandleCreated) Log.ReportException(ex);
        }
        finally {
            if (!this.IsDisposed && this.IsHandleCreated) btnLanguageDownload.Enabled = true;
        }
    }
    private void btnLanguageSave_Click(object sender, EventArgs e) =>
        SaveSelectedLanguage(message => MessageBox.Show(this, message, "Language", MessageBoxButtons.OK, MessageBoxIcon.Warning));

    internal void SaveSelectedLanguage(Action<string> report) {
        if (cbLanguages.SelectedIndex < 0) return;
        string? selection = cbLanguages.SelectedIndex > 0 ? cbLanguages.GetItemText(cbLanguages.SelectedItem) : null;
        string? file = selection is null ? null : Path.Combine(Environment.CurrentDirectory, "lang", selection + ".ini");
        if (!Language.LoadLanguage(file!)) {
            report("The selected language could not be loaded. Internal English is active; the previously saved language has not been changed.");
            LoadLanguage();
            return;
        }
        // Persist only a language that actually loaded successfully.
        Initialization.LanguageFile = selection!; // null deletes key, uses internal English
        this.DialogResult = DialogResult.OK;
    }
    private void btnLanguageCancel_Click(object sender, EventArgs e) {
        this.DialogResult = DialogResult.Cancel;
    }
}