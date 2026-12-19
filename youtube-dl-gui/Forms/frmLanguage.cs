#nullable enable
namespace youtube_dl_gui;
using System.IO;
using System.Windows.Forms;
using murrty.updater;
public partial class frmLanguage : Form {
    public frmLanguage() {
        InitializeComponent();
        LoadLanguage();
        LoadFiles();
        cbLanguages.SelectedIndex = string.IsNullOrWhiteSpace(Language.LoadedFile) ?
            0 : cbLanguages.FindStringExact(Initialization.LanguageFile);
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
    public void LoadFiles() {
        cbLanguages.Items.Clear();
        cbLanguages.Items.Add("English (Internal)");

        if (Directory.Exists(Environment.CurrentDirectory + "\\lang\\")) {
            DirectoryInfo LangFolder = new(Environment.CurrentDirectory + "\\lang\\");
            FileInfo[] LangFiles = LangFolder.GetFiles("*.ini");
            foreach (FileInfo File in LangFiles) {
                cbLanguages.Items.Add(File.Name[..^4]);
            }
        }
    }

    private void btnLanguageRefresh_Click(object sender, EventArgs e) {
        string CurrentFile = cbLanguages.GetItemText(cbLanguages.SelectedItem);
        LoadFiles();
        if (!CurrentFile.IsNullEmptyWhitespace()) {
            cbLanguages.SelectedIndex = cbLanguages.FindStringExact(CurrentFile);
        }
    }
    private async void btnLanguageDownload_Click(object sender, EventArgs e) {
        if (!btnLanguageDownload.Enabled) {
            return;
        }

        btnLanguageDownload.Enabled = false;
        try {
            GithubRepoContent[] AvailableLanguages;
            try {
                AvailableLanguages = await Updater.GetAvailableLanguages();
            }
            catch (Exception ex) {
                AvailableLanguages = [];
                Log.ReportException(ex);
            }

            if (this.IsDisposed || !this.IsHandleCreated) {
                return;
            }

            using frmDownloadLanguage DownloadLanguage = new(AvailableLanguages);
            DialogResult result = DownloadLanguage.ShowDialog();
            string CurrentFile = cbLanguages.GetItemText(cbLanguages.SelectedItem);
            cbLanguages.SelectedIndex = -1;
            LoadFiles();
            if (result == DialogResult.OK) {
                cbLanguages.SelectedIndex = cbLanguages.FindStringExact(DownloadLanguage.FileName ?? CurrentFile);
            }
        }
        finally {
            if (!this.IsDisposed && this.IsHandleCreated) {
                btnLanguageDownload.Enabled = true;
            }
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