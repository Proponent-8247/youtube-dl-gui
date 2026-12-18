#nullable enable
namespace youtube_dl_gui;
using System.Windows.Forms;
public partial class frmArchiveDownloader : LocalizedForm {
    public frmArchiveDownloader() {
        InitializeComponent();
        LoadLanguage();

        this.Load += (s, e) => {
            if (Saved.ArchiveDownloaderLocation.Valid) {
                this.StartPosition = FormStartPosition.Manual;
                this.Location = Saved.ArchiveDownloaderLocation;
            }
        };
        this.FormClosing += (s, e) => Saved.ArchiveDownloaderLocation = this.Location;
        txtArchiveDownloaderHint.MouseEnter += (s, e) => {
            if (!General.HoverOverURLTextBoxToPaste) {
                return;
            }

            try {
                txtArchiveDownloaderHint.Text = Clipboard.GetText();
            }
            catch (System.Runtime.InteropServices.ExternalException) {
                // The clipboard can be temporarily locked by another process.
            }
        };
    }
    public override void LoadLanguage() {
        this.Text = Language.frmArchiveDownloader;
        lbArchiveDownloaderDescription.Text = Language.lbArchiveDownloaderDescription;
        txtArchiveDownloaderHint.TextHint = Language.txtArchiveDownloaderHint;
        btnDownload.Text = Language.sbDownload;
        btnExtendedDownload.Text = Language.mExtendedDownloadForm;
    }
    private void Download(bool Extended) => DownloadCore(Extended, null, null);

    internal void DownloadCore(bool extended, Action<Form>? present, Action<string>? report) {
        if (!Program.TryCreateArchiveDownloadForm(txtArchiveDownloaderHint.Text, extended, false,
            out Form? form, out string error)) {
            txtArchiveDownloaderHint.Focus();
            if (report is not null) report(error);
            else MessageBox.Show(this, error, "Archive download", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (present is not null) present(form!);
        else if (extended) form!.Show();
        else {
            using (form!) form.ShowDialog(this);
        }
    }
    private void btnDownload_Click(object sender, EventArgs e) => Download(false);
    private void btnExtendedDownload_Click(object sender, EventArgs e) => Download(true);
}