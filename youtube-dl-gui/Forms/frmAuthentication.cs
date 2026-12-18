#nullable enable
namespace youtube_dl_gui;
using System.IO;
using System.Windows.Forms;
public partial class frmAuthentication : LocalizedForm {
    /// <summary>
    /// Gets or sets the authentication data for the instance.
    /// </summary>
    public AuthenticationDetails? Authentication { get; set; }

    private readonly Func<OpenFileDialog, DialogResult> CookieFilePicker;
    private readonly Action<string> CookieValidationWarning;

    public frmAuthentication() : this(null, null) { }

    internal frmAuthentication(Func<OpenFileDialog, DialogResult>? cookieFilePicker, Action<string>? cookieValidationWarning) {
        CookieFilePicker = cookieFilePicker ?? (dialog => dialog.ShowDialog(this));
        CookieValidationWarning = cookieValidationWarning ?? (message => MessageBox.Show(this, message,
            Language.frmAuthentication, MessageBoxButtons.OK, MessageBoxIcon.Warning));
        InitializeComponent();
        txtCookiesFile.ButtonClick += BrowseCookieFile;
        LoadLanguage();
    }
    public frmAuthentication(AuthenticationDetails? Details) : this() => Authentication = Details;

    public override void LoadLanguage() {
        this.Text = Language.frmAuthentication;
        lbAuthNotice.Text = Language.lbAuthNotice;
        lbAuthUsername.Text = Language.lbAuthUsername;
        lbAuthPassword.Text = Language.lbAuthPassword;
        lbAuth2Factor.Text = Language.lbAuth2Factor;
        lbAuthVideoPassword.Text = Language.lbAuthVideoPassword;
        chkAuthUseNetrc.Text = Language.chkAuthUseNetrc;
        lbAuthCookiesFromFile.Text = Language.lbAuthCookiesFromFile;
        lbAuthCookiesFromBrowser.Text = Language.lbAuthCookiesFromBrowser;
        lbAuthNoSave.Text = Language.lbAuthNoSave;
        btnAuthBeginDownload.Text = Language.btnAuthBeginDownload;
        btnAuthGenericCancel.Text = Language.GenericCancel;

        chkAuthUseNetrc.Location = new(
            //(this.Size.Width - chkAuthUseNetrc.Size.Width) / 2,
            (this.ClientSize.Width - chkAuthUseNetrc.Size.Width) / 2,
            chkAuthUseNetrc.Location.Y
        );
    }

    private void chkPasswordVisible_CheckedChanged(object sender, EventArgs e) {
        txtPassword.PasswordChar = chkPasswordVisible.Checked ? '\0' : '●';
    }
    private void chkVideoPassVisible_CheckedChanged(object sender, EventArgs e) {
        txtVideoPassword.PasswordChar = chkVideoPassVisible.Checked ? '\0' : '●';
    }
    private void BrowseCookieFile(object? sender, EventArgs e) {
        using OpenFileDialog dialog = new() {
            Title = Language.lbAuthCookiesFromFile,
            Filter = "Cookie files (*.txt)|*.txt|All files (*.*)|*.*",
            CheckFileExists = true,
            CheckPathExists = true,
            ValidateNames = true,
            Multiselect = false,
            RestoreDirectory = true
        };
        try {
            if (!txtCookiesFile.Text.IsNullEmptyWhitespace()) {
                string? directory = Path.GetDirectoryName(Path.GetFullPath(txtCookiesFile.Text));
                if (directory is not null && Directory.Exists(directory)) dialog.InitialDirectory = directory;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or System.Security.SecurityException) { }
        if (CookieFilePicker(dialog) == DialogResult.OK)
            txtCookiesFile.Text = dialog.FileName;
    }

    private void btnAuthBeginDownload_Click(object sender, EventArgs e) {
        // Validate an explicitly requested cookie file before publishing an
        // authentication object or clearing any of the user's input.
        string? cookieFile = null;
        if (!txtCookiesFile.Text.IsNullEmptyWhitespace()) {
            try {
                string path = Path.GetFullPath(txtCookiesFile.Text);
                if (!File.Exists(path)) throw new FileNotFoundException();
                using (FileStream readable = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
                cookieFile = path;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException) {
                DialogResult = DialogResult.None;
                CookieValidationWarning("The requested cookie file does not exist or cannot be read. Select a readable file, or clear the field if cookie-file authentication is not intended.");
                txtCookiesFile.Focus();
                return;
            }
        }

        Authentication = new();

        if (!txtUsername.Text.IsNullEmptyWhitespace()) {
            Authentication.Username = txtUsername.Text;
            txtUsername.Text = string.Empty;
        }
        if (!txtPassword.Text.IsNullEmptyWhitespace()) {
            Authentication.SetPassword(txtPassword.Text);
            txtPassword.Text = string.Empty;
        }
        if (!txt2Factor.Text.IsNullEmptyWhitespace()) {
            Authentication.TwoFactor = txt2Factor.Text;
            txt2Factor.Text = string.Empty;
        }
        if (!txtVideoPassword.Text.IsNullEmptyWhitespace()) {
            Authentication.SetMediaPassword(txtVideoPassword.Text);
            txtVideoPassword.Text = string.Empty;
        }
        if (cookieFile is not null) {
            Authentication.CookiesFile = cookieFile;
            txtCookiesFile.Text = string.Empty;
        }
        if (!txtCookiesFromBrowser.Text.IsNullEmptyWhitespace()) {
            Authentication.CookiesFromBrowser = txtCookiesFromBrowser.Text;
            txtCookiesFromBrowser.Text = string.Empty;
        }
        Authentication.NetRC = chkAuthUseNetrc.Checked;

        this.DialogResult = DialogResult.OK;
    }
    private void btnAuthGenericCancel_Click(object sender, EventArgs e) {
        txtUsername.Text = string.Empty;
        txtPassword.Text = string.Empty;
        txt2Factor.Text = string.Empty;
        txtVideoPassword.Text = string.Empty;
        chkAuthUseNetrc.Checked = false;
        this.DialogResult = DialogResult.Cancel;
    }

    private void llCookiesFromBrowserHint_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e) {
        if (!Program.TryOpenWebUrl("https://github.com/yt-dlp/yt-dlp#authentication-options")) {
            Log.MessageBox("The authentication documentation could not be opened in the default browser.");
        }
    }
}