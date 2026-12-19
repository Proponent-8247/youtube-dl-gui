#nullable enable
namespace youtube_dl_gui;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
public partial class frmSettings : LocalizedForm {
    #region vars
    private bool LoadingForm;
    private readonly bool ProtocolAvailable;

    readonly List<string> extensionsName = [];
    readonly List<string> extensionsShort = [];

    private bool RefreshYtdl;
    private bool RefreshFFmpeg;

    private CancellationTokenSource? ProtocolInstallerCancellation;
    private const int ProtocolInstallerTimeoutMilliseconds = 60_000;
    #endregion

    private readonly Func<string, string, MessageBoxButtons, MessageBoxIcon, DialogResult> HistoryPrompt;
    private readonly Func<Form, DialogResult>? HistoryDialogPresenter;

    public frmSettings() : this(null, null) { }

    internal frmSettings(Func<string, string, MessageBoxButtons, MessageBoxIcon, DialogResult>? historyPrompt,
        Func<Form, DialogResult>? historyDialogPresenter) {
        HistoryPrompt = historyPrompt ?? ((message, title, buttons, icon) => MessageBox.Show(this, message, title, buttons, icon));
        HistoryDialogPresenter = historyDialogPresenter;
        LoadingForm = true;
        InitializeComponent();
        AddDownloadHistorySettingsButton();

        cbSettingsDownloadsUpdatingYtdlType.Items.Add($"{GithubLinks.ProviderRepos[0].User}/{GithubLinks.ProviderRepos[0].Repo} (default)");
        for (int i = 1; i < GithubLinks.ProviderRepos.Length; i++) {
            var Repo = GithubLinks.ProviderRepos[i];
            cbSettingsDownloadsUpdatingYtdlType.Items.Add($"{Repo.User}/{Repo.Repo}");
        }

        ProtocolAvailable = SystemRegistry.CheckRegistry();

        LoadLanguage();
        LoadSettings();
    }
    private void AddDownloadHistorySettingsButton() {
        Button button = new() {
            Text = "Download History / Duplicate Prevention...",
            Dock = DockStyle.Bottom,
            Height = 30,
            TabIndex = 1000
        };
        button.Click += (_, _) => {
            if (cbSettingsDownloadsUpdatingYtdlType.SelectedIndex != Downloads.YtdlType) {
                HistoryPrompt(
                    "The download provider selection has an unsaved change. Save or cancel/revert the parent Settings dialog before configuring Download History so the provider cannot be rolled back after protection is enabled.",
                    "Save provider selection first", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool unsavedLibrary = !DownloadHistory.IsCurrentLibraryPath(txtSettingsDownloadsSavePath.Text);
            bool unsavedSchema = !string.Equals(txtSettingsDownloadsFileNameSchema.Text, Downloads.fileNameSchema, StringComparison.Ordinal);
            if (unsavedLibrary || unsavedSchema) {
                string changed = unsavedLibrary && unsavedSchema ? "the download folder and filename format"
                    : unsavedLibrary ? "the download folder" : "the filename format";
                DialogResult answer = HistoryPrompt(
                    "The Settings form has unsaved changes to " + changed + ". Download History uses the currently saved media library and filename format.\r\n\r\n" +
                    "Continue using the currently saved settings? Choose Cancel if you want to save these changes first.",
                    "Unsaved download settings", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                if (answer != DialogResult.OK) return;
            }
            using frmDownloadHistory history = new();
            if (HistoryDialogPresenter is null) {
                if (history.ShowDialog(this) != DialogResult.OK) return;
            }
            else if (HistoryDialogPresenter(history) != DialogResult.OK) return;
            int index = txtSettingsDownloadsFileNameSchema.Items.IndexOf(Downloads.fileNameSchema);
            if (index < 0) {
                txtSettingsDownloadsFileNameSchema.Items.Add(Downloads.fileNameSchema);
                index = txtSettingsDownloadsFileNameSchema.Items.Count - 1;
            }
            txtSettingsDownloadsFileNameSchema.SelectedIndex = index;
        };
        tabDownloadsGeneral.Controls.Add(button);
        button.BringToFront();
    }

    private void frmSettings_Load(object sender, EventArgs e) {
        if (Saved.SettingsFormSize.Valid) {
            this.StartPosition = FormStartPosition.Manual;
            this.Size = Saved.SettingsFormSize;
        }
        LoadingForm = false;
    }
    private void frmSettings_FormClosing(object sender, FormClosingEventArgs e) {
        ProtocolInstallerCancellation?.Cancel();
    }

    public override void LoadLanguage() {
        this.Text = Language.frmSettings;
        btnSettingsCancel.Text = Language.GenericCancel;
        tipSettings.SetToolTip(btnSettingsCancel, Language.btnSettingsCancelHint);
        btnSettingsSave.Text = Language.GenericSave;
        tipSettings.SetToolTip(btnSettingsSave, Language.btnSettingsSaveHint);

        tabSettingsGeneral.Text = Language.tabSettingsGeneral;
        tabSettingsDownloads.Text = Language.tabSettingsDownloads;
        tabSettingsConverter.Text = Language.tabSettingsConverter;
        tabSettingsExtensions.Text = Language.tabSettingsExtensions;
        tabSettingsErrors.Text = Language.tabSettingsErrors;

        tabSettingsGeneralYoutubeDl.Text = Language.tabSettingsGeneralYoutubeDl;
        tabSettingsGeneralFfmpeg.Text = Language.tabSettingsGeneralFfmpeg;
        lbSettingsGeneralYoutubeDlPath.Text = Language.lbSettingsGeneralYoutubeDlPath;
        tipSettings.SetToolTip(lbSettingsGeneralYoutubeDlPath, Language.lbSettingsGeneralYoutubeDlPathHint);
        chkSettingsGeneralUseStaticYoutubeDl.Text = Language.chkSettingsGeneralUseStaticYoutubeDl;
        tipSettings.SetToolTip(chkSettingsGeneralUseStaticYoutubeDl, Language.chkSettingsGeneralUseStaticYoutubeDlHint);
        tipSettings.SetToolTip(txtSettingsGeneralYoutubeDlPath, Language.txtSettingsGeneralYoutubeDlPathHint);
        tipSettings.SetToolTip(btnSettingsGeneralBrowseYoutubeDl, Language.btnSettingsGeneralBrowseYoutubeDlHint);
        lbSettingsGeneralFFmpegDirectory.Text = Language.lbSettingsGeneralFFmpegDirectory;
        tipSettings.SetToolTip(lbSettingsGeneralFFmpegDirectory, Language.lbSettingsGeneralFFmpegDirectoryHint);
        chkSettingsGeneralUseStaticFFmpeg.Text = Language.chkSettingsGeneralUseStaticFFmpeg;
        tipSettings.SetToolTip(chkSettingsGeneralUseStaticFFmpeg, Language.chkSettingsGeneralUseStaticFFmpegHint);
        tipSettings.SetToolTip(txtSettingsGeneralFFmpegPath, Language.txtSettingsGeneralFFmpegPathHint);
        tipSettings.SetToolTip(btnSettingsGeneralBrowseFFmpeg, Language.btnSettingsGeneralBrowseFFmpegHint);
        btnSettingsRedownloadYoutubeDl.Text = Language.btnSettingsRedownloadYoutubeDl;
        tipSettings.SetToolTip(btnSettingsRedownloadYoutubeDl, Language.btnSettingsRedownloadYoutubeDlHint);
        btnSettingsRedownloadFfmpeg.Text = Language.btnSettingsRedownloadFfmpeg;
        tipSettings.SetToolTip(btnSettingsRedownloadFfmpeg, Language.btnSettingsRedownloadFfmpegHint);
        chkSettingsGeneralCheckForUpdatesOnLaunch.Text = Language.chkSettingsGeneralCheckForUpdatesOnLaunch;
        tipSettings.SetToolTip(chkSettingsGeneralCheckForUpdatesOnLaunch, Language.chkSettingsGeneralCheckForUpdatesOnLaunchHint);
        chkSettingsGeneralCheckForBetaUpdates.Text = Language.chkSettingsGeneralCheckForBetaUpdates;
        tipSettings.SetToolTip(chkSettingsGeneralCheckForBetaUpdates, Language.chkSettingsGeneralCheckForBetaUpdatesHint);
        chkSettingsGeneralDeleteUpdaterAfterUpdating.Text = Language.chkSettingsGeneralDeleteUpdaterAfterUpdating;
        tipSettings.SetToolTip(chkSettingsGeneralDeleteUpdaterAfterUpdating, Language.chkSettingsGeneralDeleteUpdaterAfterUpdatingHint);
        chkDeleteOldVersionAfterUpdating.Text = Language.chkDeleteOldVersionAfterUpdating;
        tipSettings.SetToolTip(chkDeleteOldVersionAfterUpdating, Language.chkDeleteOldVersionAfterUpdatingHint);
        chkSettingsGeneralHoverOverUrlToPasteClipboard.Text = Language.chkSettingsGeneralHoverOverUrlToPasteClipboard;
        tipSettings.SetToolTip(chkSettingsGeneralHoverOverUrlToPasteClipboard, Language.chkSettingsGeneralHoverOverUrlToPasteClipboardHint);
        chkSettingsGeneralClearUrlOnDownload.Text = Language.chkSettingsGeneralClearUrlOnDownload;
        tipSettings.SetToolTip(chkSettingsGeneralClearUrlOnDownload, Language.chkSettingsGeneralClearUrlOnDownloadHint);
        chkSettingsGeneralClearClipboardOnDownload.Text = Language.chkSettingsGeneralClearClipboardOnDownload;
        tipSettings.SetToolTip(chkSettingsGeneralClearClipboardOnDownload, Language.chkSettingsGeneralClearClipboardOnDownloadHint);
        chkSettingsGeneralAutoUpdateYoutubeDl.Text = Language.chkSettingsGeneralAutoUpdateYoutubeDl;
        tipSettings.SetToolTip(chkSettingsGeneralAutoUpdateYoutubeDl, Language.chkSettingsGeneralAutoUpdateYoutubeDlHint);
        gbSettingsGeneralCustomArguments.Text = Language.gbSettingsGeneralCustomArguments;
        tipSettings.SetToolTip(gbSettingsGeneralCustomArguments, Language.gbSettingsGeneralCustomArgumentsHint);
        rbSettingsGeneralCustomArgumentsDontSave.Text = Language.rbSettingsGeneralCustomArgumentsDontSave;
        tipSettings.SetToolTip(rbSettingsGeneralCustomArgumentsDontSave, Language.rbSettingsGeneralCustomArgumentsDontSaveHint);
        rbSettingsGeneralCustomArgumentsSaveAsArgsText.Text = Language.rbSettingsGeneralCustomArgumentsSaveAsArgsText;
        tipSettings.SetToolTip(rbSettingsGeneralCustomArgumentsSaveAsArgsText, Language.rbSettingsGeneralCustomArgumentsSaveAsArgsTextHint + " Unencrypted; custom arguments may contain credentials.");
        rbSettingsGeneralCustomArgumentsSaveInSettings.Text = Language.rbSettingsGeneralCustomArgumentsSaveInSettings;
        tipSettings.SetToolTip(rbSettingsGeneralCustomArgumentsSaveInSettings, Language.rbSettingsGeneralCustomArgumentsSaveInSettingsHint + " Unencrypted; custom arguments may contain credentials.");

        lbSettingsDownloadsDownloadPath.Text = Language.lbSettingsDownloadsDownloadPath;
        tipSettings.SetToolTip(lbSettingsDownloadsDownloadPath, Language.lbSettingsDownloadsDownloadPathHint);
        tipSettings.SetToolTip(chkSettingsDownloadsDownloadPathUseRelativePath, Language.chkSettingsDownloadsDownloadPathUseRelativePathHint);
        tipSettings.SetToolTip(txtSettingsDownloadsSavePath, Language.txtSettingsDownloadsSavePathHint);
        tipSettings.SetToolTip(btnSettingsDownloadsBrowseSavePath, Language.btnSettingsDownloadsBrowseSavePathHint);
        tipSettings.SetToolTip(llSettingsDownloadsSchemaHelp, Language.llSettingsDownloadsSchemaHelpHint);
        lbSettingsDownloadsFileNameSchema.Text = Language.lbSettingsDownloadsFileNameSchema;
        tipSettings.SetToolTip(lbSettingsDownloadsFileNameSchema, Language.lbSettingsDownloadsFileNameSchemaHint);
        tipSettings.SetToolTip(txtSettingsDownloadsFileNameSchema, Language.txtSettingsDownloadsFileNameSchemaHint);
        btnSettingsDownloadsFileNameSchemaHistory.Text = Language.btnSettingsDownloadsFileNameSchemaHistory;
        tipSettings.SetToolTip(btnSettingsDownloadsFileNameSchemaHistory, Language.btnSettingsDownloadsFileNameSchemaHistoryHint);

        if (ProtocolAvailable) {
            btnSettingsDownloadsInstallProtocol.Enabled = btnSettingsDownloadsInstallProtocol.ShowUacShield = false;
            btnSettingsDownloadsInstallProtocol.Text = Language.btnSettingsDownloadsInstallProtocolInstalled;
        }
        else {
            btnSettingsDownloadsInstallProtocol.Enabled = btnSettingsDownloadsInstallProtocol.ShowUacShield = true;
            btnSettingsDownloadsInstallProtocol.Text = " " + Language.btnSettingsDownloadsInstallProtocolNotInstalled;
            tipSettings.SetToolTip(btnSettingsDownloadsInstallProtocol, Language.btnSettingsDownloadsInstallProtocolHint);
        }
        llbSettingsDownloadsInstallProtocolMoreInfo.Text = Language.GenericMoreInfo;

        tabDownloadsGeneral.Text = Language.tabDownloadsGeneral;
        tabDownloadsSorting.Text = Language.tabDownloadsSorting;
        tabDownloadsFixes.Text = Language.tabDownloadsFixes;
        tabDownloadsConnection.Text = Language.tabDownloadsConnection;
        tabDownloadsUpdating.Text = Language.tabDownloadsUpdating;
        tabDownloadsBatch.Text = Language.tabDownloadsBatch;
        tabExtendedOptions.Text = Language.tabExtendedOptions;

        chkSettingsDownloadsSaveFormatQuality.Text = Language.chkSettingsDownloadsSaveFormatQuality;
        tipSettings.SetToolTip(chkSettingsDownloadsSaveFormatQuality, Language.chkSettingsDownloadsSaveFormatQualityHint);
        chkSettingsDownloadsDownloadSubtitles.Text = Language.chkSettingsDownloadsDownloadSubtitles;
        tipSettings.SetToolTip(chkSettingsDownloadsDownloadSubtitles, Language.chkSettingsDownloadsDownloadSubtitlesHint);
        chkSettingsDownloadsEmbedSubtitles.Text = Language.chkSettingsDownloadsEmbedSubtitles;
        tipSettings.SetToolTip(chkSettingsDownloadsEmbedSubtitles, Language.chkSettingsDownloadsEmbedSubtitlesHint);
        chkSettingsDownloadsSaveVideoInfo.Text = Language.chkSettingsDownloadsSaveVideoInfo;
        tipSettings.SetToolTip(chkSettingsDownloadsSaveVideoInfo, Language.chkSettingsDownloadsSaveVideoInfoHint);
        chkSettingsDownloadsWriteMetadataToFile.Text = Language.chkSettingsDownloadsWriteMetadataToFile;
        tipSettings.SetToolTip(chkSettingsDownloadsWriteMetadataToFile, Language.chkSettingsDownloadsWriteMetadataToFileHint);
        chkSettingsDownloadsSaveDescription.Text = Language.chkSettingsDownloadsSaveDescription;
        tipSettings.SetToolTip(chkSettingsDownloadsSaveDescription, Language.chkSettingsDownloadsSaveDescriptionHint);
        chkSettingsDownloadsKeepOriginalFiles.Text = Language.chkSettingsDownloadsKeepOriginalFiles;
        tipSettings.SetToolTip(chkSettingsDownloadsKeepOriginalFiles, Language.chkSettingsDownloadsKeepOriginalFilesHint);
        chkSettingsDownloadsSaveAnnotations.Text = Language.chkSettingsDownloadsSaveAnnotations;
        tipSettings.SetToolTip(chkSettingsDownloadsSaveAnnotations, Language.chkSettingsDownloadsSaveAnnotationsHint);
        chkSettingsDownloadsSaveThumbnails.Text = Language.chkSettingsDownloadsSaveThumbnails;
        tipSettings.SetToolTip(chkSettingsDownloadsSaveThumbnails, Language.chkSettingsDownloadsSaveThumbnailsHint);
        chkSettingsDownloadsEmbedThumbnails.Text = Language.chkSettingsDownloadsEmbedThumbnails;
        tipSettings.SetToolTip(chkSettingsDownloadsEmbedThumbnails, Language.chkSettingsDownloadsEmbedThumbnailsHint);
        chkSettingsDownloadsSkipUnavailableFragments.Text = Language.chkSettingsDownloadsSkipUnavailableFragments;
        tipSettings.SetToolTip(chkSettingsDownloadsSkipUnavailableFragments, Language.chkSettingsDownloadsSkipUnavailableFragmentsHint);
        chkSettingsDownloadsAbortOnError.Text = Language.chkSettingsDownloadsAbortOnError;
        tipSettings.SetToolTip(chkSettingsDownloadsAbortOnError, Language.chkSettingsDownloadsAbortOnErrorHint);

        chkSettingsDownloadsSeparateDownloadsToDifferentFolders.Text = Language.chkSettingsDownloadsSeparateDownloadsToDifferentFolders;
        tipSettings.SetToolTip(chkSettingsDownloadsSeparateDownloadsToDifferentFolders, Language.chkSettingsDownloadsSeparateDownloadsToDifferentFoldersHint);
        chkSettingsDownloadsSeparateIntoWebsiteUrl.Text = Language.chkSettingsDownloadsSeparateIntoWebsiteUrl;
        tipSettings.SetToolTip(chkSettingsDownloadsSeparateIntoWebsiteUrl, Language.chkSettingsDownloadsSeparateIntoWebsiteUrlHint);
        chkSettingsDownloadsWebsiteSubdomains.Text = Language.chkSettingsDownloadsWebsiteSubdomains;
        tipSettings.SetToolTip(chkSettingsDownloadsWebsiteSubdomains, Language.chkSettingsDownloadsWebsiteSubdomainsHint);
        chkSettingsDownloadsFixVReddIt.Text = Language.chkSettingsDownloadsFixVReddIt;
        tipSettings.SetToolTip(chkSettingsDownloadsFixVReddIt, Language.chkSettingsDownloadsFixVReddItHint);
        chkSettingsDownloadsPreferFFmpeg.Text = Language.chkSettingsDownloadsPreferFFmpeg;
        tipSettings.SetToolTip(chkSettingsDownloadsPreferFFmpeg, Language.chkSettingsDownloadsPreferFFmpegHint);

        chkSettingsDownloadsLimitDownload.Text = Language.chkSettingsDownloadsLimitDownload;
        tipSettings.SetToolTip(chkSettingsDownloadsLimitDownload, Language.chkSettingsDownloadsLimitDownloadHint);
        tipSettings.SetToolTip(numSettingsDownloadsLimitDownload, Language.numSettingsDownloadsLimitDownloadHint);
        tipSettings.SetToolTip(cbSettingsDownloadsLimitDownload, Language.cbSettingsDownloadsLimitDownloadHint);
        lbSettingsDownloadsRetryAttempts.Text = Language.lbSettingsDownloadsRetryAttempts;
        tipSettings.SetToolTip(lbSettingsDownloadsRetryAttempts, Language.lbSettingsDownloadsRetryAttemptsHint);
        tipSettings.SetToolTip(numSettingsDownloadsRetryAttempts, Language.numSettingsDownloadsRetryAttemptsHint);
        chkSettingsDownloadsForceIpv4.Text = Language.chkSettingsDownloadsForceIpv4;
        tipSettings.SetToolTip(chkSettingsDownloadsForceIpv4, Language.chkSettingsDownloadsForceIpv4Hint);
        chkSettingsDownloadsForceIpv6.Text = Language.chkSettingsDownloadsForceIpv6;
        tipSettings.SetToolTip(chkSettingsDownloadsForceIpv6, Language.chkSettingsDownloadsForceIpv6Hint);
        chkSettingsDownloadsUseProxy.Text = Language.chkSettingsDownloadsUseProxy;
        tipSettings.SetToolTip(chkSettingsDownloadsUseProxy, Language.chkSettingsDownloadsUseProxyHint);
        tipSettings.SetToolTip(cbSettingsDownloadsProxyType, Language.cbSettingsDownloadsProxyTypeHint);
        tipSettings.SetToolTip(txtSettingsDownloadsProxyIp, Language.txtSettingsDownloadsProxyIpHint);
        tipSettings.SetToolTip(txtSettingsDownloadsProxyPort, Language.txtSettingsDownloadsProxyPortHint);
        lbSettingsDownloadsFragmentThreads.Text = Language.lbSettingsDownloadsFragmentThreads;
        tipSettings.SetToolTip(lbSettingsDownloadsFragmentThreads, Language.lbSettingsDownloadsFragmentThreadsHint);
        tipSettings.SetToolTip(numSettingsDownloadsFragmentThreads, Language.lbSettingsDownloadsFragmentThreadsHint);

        chksettingsDownloadsUseYoutubeDlsUpdater.Text = Language.chkSettingsDownloadsUseYoutubeDlsUpdater;
        tipSettings.SetToolTip(chksettingsDownloadsUseYoutubeDlsUpdater, Language.chkSettingsDownloadsUseYoutubeDlsUpdaterHint);
        lbSettingsDownloadsUpdatingYtdlType.Text = Language.lbSettingsDownloadsUpdatingYtdlType;
        tipSettings.SetToolTip(cbSettingsDownloadsUpdatingYtdlType, Language.cbSettingsDownloadsUpdatingYtdlTypeHint);
        llbSettingsDownloadsYtdlTypeViewRepo.Text = Language.llbSettingsDownloadsYtdlTypeViewRepo;
        tipSettings.SetToolTip(llbSettingsDownloadsYtdlTypeViewRepo, Language.llbSettingsDownloadsYtdlTypeViewRepoHint);
        chkSettingsDownloadsAutomaticallyDeleteYoutubeDlWhenClosing.Text = Language.chkSettingsDownloadsAutomaticallyDeleteYoutubeDlWhenClosing;
        tipSettings.SetToolTip(chkSettingsDownloadsAutomaticallyDeleteYoutubeDlWhenClosing, Language.chkSettingsDownloadsAutomaticallyDeleteYoutubeDlWhenClosingHint);

        chkSettingsDownloadsSeparateBatchDownloads.Text = Language.chkSettingsDownloadsSeparateBatchDownloads;
        tipSettings.SetToolTip(chkSettingsDownloadsSeparateBatchDownloads, Language.chkSettingsDownloadsSeparateBatchDownloadsHint);
        chkSettingsDownloadsAddDateToBatchDownloadFolders.Text = Language.chkSettingsDownloadsAddDateToBatchDownloadFolders;
        tipSettings.SetToolTip(chkSettingsDownloadsAddDateToBatchDownloadFolders, Language.chkSettingsDownloadsAddDateToBatchDownloadFoldersHint);

        chkExtendedPreferExtendedDialog.Text = Language.chkExtendedPreferExtendedDialog;
        tipSettings.SetToolTip(chkExtendedPreferExtendedDialog, Language.chkExtendedPreferExtendedDialogHint);
        chkExtendedAutomaticallyDownloadThumbnail.Text = Language.chkExtendedAutomaticallyDownloadThumbnail;
        tipSettings.SetToolTip(chkExtendedAutomaticallyDownloadThumbnail, Language.chkExtendedAutomaticallyDownloadThumbnailHint);
        chkExtendedIncludeCustomArguments.Text = Language.chkExtendedIncludeCustomArguments;
        tipSettings.SetToolTip(chkExtendedIncludeCustomArguments, Language.chkExtendedIncludeCustomArgumentsHint);

        chkSettingsConverterClearOutputAfterConverting.Text = Language.chkSettingsConverterClearOutputAfterConverting;
        tipSettings.SetToolTip(chkSettingsConverterClearOutputAfterConverting, Language.chkSettingsConverterClearOutputAfterConvertingHint);
        chkSettingsConverterDetectOutputFileType.Text = Language.chkSettingsConverterDetectOutputFileType;
        tipSettings.SetToolTip(chkSettingsConverterDetectOutputFileType, Language.chkSettingsConverterDetectOutputFileTypeHint);
        chkSettingsConverterClearInputAfterConverting.Text = Language.chkSettingsConverterClearInputAfterConverting;
        tipSettings.SetToolTip(chkSettingsConverterClearInputAfterConverting, Language.chkSettingsConverterClearInputAfterConvertingHint);
        chkSettingsConverterHideFFmpegCompileInfo.Text = Language.chkSettingsConverterHideFFmpegCompileInfo;
        tipSettings.SetToolTip(chkSettingsConverterHideFFmpegCompileInfo, Language.chkSettingsConverterHideFFmpegCompileInfoHint);

        tcSettingsConverterVideo.Text = Language.tcSettingsConverterVideo;
        tcSettingsConverterAudio.Text = Language.tcSettingsConverterAudio;
        tcSettingsConverterCustom.Text = Language.tcSettingsConverterCustom;

        chkSettingsConverterVideoBitrate.Text = Language.lbSettingsConverterVideoBitrate;
        tipSettings.SetToolTip(chkSettingsConverterVideoBitrate, Language.lbSettingsConverterVideoBitrateHint);
        chkSettingsConverterVideoPreset.Text = Language.lbSettingsConverterVideoPreset;
        tipSettings.SetToolTip(chkSettingsConverterVideoPreset, Language.lbSettingsConverterVideoPresetHint);
        chkSettingsConverterVideoProfile.Text = Language.lbSettingsConverterVideoProfile;
        tipSettings.SetToolTip(chkSettingsConverterVideoProfile, Language.lbSettingsConverterVideoProfileHint);
        chkSettingsConverterVideoCRF.Text = Language.lbSettingsConverterVideoCRF;
        tipSettings.SetToolTip(chkSettingsConverterVideoCRF, Language.lbSettingsConverterVideoCRFHint);
        chkSettingsConverterVideoFastStart.Text = Language.chkSettingsConverterVideoFastStart;
        tipSettings.SetToolTip(chkSettingsConverterVideoFastStart, Language.chkSettingsConverterVideoFastStartHint);
        chkSettingsConverterAudioBitrate.Text = Language.lbSettingsConverterAudioBitrate;
        tipSettings.SetToolTip(chkSettingsConverterAudioBitrate, Language.lbSettingsConverterAudioBitrateHint);
        lbSettingsConverterCustomHeader.Text = Language.lbSettingsConverterCustomHeader;
        tipSettings.SetToolTip(txtSettingsConverterCustomArguments, Language.txtSettingsConverterCustomArgumentsHint);

        lbSettingsExtensionsHeader.Text = Language.lbSettingsExtensionsHeader;
        //tipSettings.SetToolTip(lbSettingsExtensionsHeader, Language.lbSettingsExtensionsHeaderHint);
        lbSettingsExtensionsExtensionFullName.Text = Language.lbSettingsExtensionsExtensionFullName;
        txtSettingsExtensionsExtensionFullName.TextHint = Language.txtSettingsExtensionsExtensionFullName;
        //tipSettings.SetToolTip(lbSettingsExtensionsExtensionFullName, Language.lbSettingsExtensionsExtensionFullNameHint);
        lbSettingsExtensionsExtensionShort.Text = Language.lbSettingsExtensionsExtensionShort;
        txtSettingsExtensionsExtensionShort.TextHint = Language.txtSettingsExtensionsExtensionShort;
        //tipSettings.SetToolTip(lbSettingsExtensionsExtensionShort, Language.lbSettingsExtensionsExtensionShortHint);
        btnSettingsExtensionsAdd.Text = Language.btnSettingsExtensionsAdd;
        //tipSettings.SetToolTip(btnSettingsExtensionsAdd, Language.btnSettingsExtensionsAddHint);
        lbSettingsExtensionsFileName.Text = Language.lbSettingsExtensionsFileName + ".ext";
        //tipSettings.SetToolTip(lbSettingsExtensionsFileName, Language.lbSettingsExtensionsFileNameHint);
        btnSettingsExtensionsRemoveSelected.Text = Language.btnSettingsExtensionsRemoveSelected;
        //tipSettings.SetToolTip(btnSettingsExtensionsRemoveSelected, Language.btnSettingsExtensionsRemoveSelectedHint);

        chkSettingsErrorsShowDetailedErrors.Text = Language.chkSettingsErrorsShowDetailedErrors;
        tipSettings.SetToolTip(chkSettingsErrorsShowDetailedErrors, Language.chkSettingsErrorsShowDetailedErrorsHint);
        chkSettingsErrorsSaveErrorsAsErrorLog.Text = Language.chkSettingsErrorsSaveErrorsAsErrorLog;
        tipSettings.SetToolTip(chkSettingsErrorsSaveErrorsAsErrorLog, Language.chkSettingsErrorsSaveErrorsAsErrorLogHint);
        chkSettingsErrorsSuppressErrors.Text = Language.chkSettingsErrorsSuppressErrors;
        tipSettings.SetToolTip(chkSettingsErrorsSuppressErrors, Language.chkSettingsErrorsSuppressErrorsHint);

        chkSettingsGeneralCheckForUpdatesOnLaunch.Location = new(
            (tabSettingsGeneral.Size.Width - chkSettingsGeneralCheckForUpdatesOnLaunch.Size.Width) / 2,
            chkSettingsGeneralCheckForUpdatesOnLaunch.Location.Y
        );
        chkSettingsGeneralCheckForBetaUpdates.Location = new(
            (tabSettingsGeneral.Size.Width - chkSettingsGeneralCheckForBetaUpdates.Size.Width) / 2,
            chkSettingsGeneralCheckForBetaUpdates.Location.Y
        );
        chkSettingsGeneralDeleteUpdaterAfterUpdating.Location = new(
            (tabSettingsGeneral.Size.Width - chkSettingsGeneralDeleteUpdaterAfterUpdating.Size.Width) / 2,
            chkSettingsGeneralDeleteUpdaterAfterUpdating.Location.Y
        );
        chkDeleteOldVersionAfterUpdating.Location = new(
            (tabSettingsGeneral.Size.Width - chkDeleteOldVersionAfterUpdating.Size.Width) / 2,
            chkDeleteOldVersionAfterUpdating.Location.Y
        );
        chkSettingsGeneralHoverOverUrlToPasteClipboard.Location = new(
            (tabSettingsGeneral.Size.Width - chkSettingsGeneralHoverOverUrlToPasteClipboard.Size.Width) / 2,
            chkSettingsGeneralHoverOverUrlToPasteClipboard.Location.Y
        );
        chkSettingsGeneralClearUrlOnDownload.Location = new(
            (tabSettingsGeneral.Size.Width - chkSettingsGeneralClearUrlOnDownload.Size.Width) / 2,
            chkSettingsGeneralClearUrlOnDownload.Location.Y
        );
        chkSettingsGeneralClearClipboardOnDownload.Location = new(
            (tabSettingsGeneral.Size.Width - chkSettingsGeneralClearClipboardOnDownload.Size.Width) / 2,
            chkSettingsGeneralClearClipboardOnDownload.Location.Y
        );
        chkSettingsGeneralAutoUpdateYoutubeDl.Location = new(
            (tabSettingsGeneral.Size.Width - chkSettingsGeneralAutoUpdateYoutubeDl.Size.Width) / 2,
            chkSettingsGeneralAutoUpdateYoutubeDl.Location.Y
        );
        rbSettingsGeneralCustomArgumentsDontSave.Location = new(
            (gbSettingsGeneralCustomArguments.Size.Width - (rbSettingsGeneralCustomArgumentsDontSave.Size.Width + rbSettingsGeneralCustomArgumentsSaveAsArgsText.Size.Width + rbSettingsGeneralCustomArgumentsSaveInSettings.Size.Width)) / 2,
            rbSettingsGeneralCustomArgumentsDontSave.Location.Y
        );
        rbSettingsGeneralCustomArgumentsSaveAsArgsText.Location = new(
            rbSettingsGeneralCustomArgumentsDontSave.Location.X + rbSettingsGeneralCustomArgumentsDontSave.Size.Width + 2,
            rbSettingsGeneralCustomArgumentsDontSave.Location.Y
        );
        rbSettingsGeneralCustomArgumentsSaveInSettings.Location = new(
            rbSettingsGeneralCustomArgumentsSaveAsArgsText.Location.X + rbSettingsGeneralCustomArgumentsSaveAsArgsText.Size.Width + 2,
            rbSettingsGeneralCustomArgumentsSaveAsArgsText.Location.Y
        );

        llSettingsDownloadsSchemaHelp.Location = new(
            (lbSettingsDownloadsFileNameSchema.Location.X + lbSettingsDownloadsFileNameSchema.Size.Width) - 4,
            lbSettingsDownloadsFileNameSchema.Location.Y
        );
        chkSettingsDownloadsEmbedThumbnails.Location = new(
            chkSettingsDownloadsSaveThumbnails.Location.X + chkSettingsDownloadsSaveThumbnails.Size.Width + 2,
            chkSettingsDownloadsSaveThumbnails.Location.Y
        );
        chkSettingsDownloadsWriteMetadataToFile.Location = new(
            chkSettingsDownloadsSaveVideoInfo.Location.X + chkSettingsDownloadsSaveVideoInfo.Size.Width + 2,
            chkSettingsDownloadsSaveVideoInfo.Location.Y
        );
        chkSettingsDownloadsKeepOriginalFiles.Location = new(
            chkSettingsDownloadsSaveDescription.Location.X + chkSettingsDownloadsSaveDescription.Size.Width + 2,
            chkSettingsDownloadsSaveDescription.Location.Y
        );
        chkSettingsDownloadsEmbedSubtitles.Location = new(
            chkSettingsDownloadsDownloadSubtitles.Location.X + chkSettingsDownloadsDownloadSubtitles.Size.Width + 2,
            chkSettingsDownloadsDownloadSubtitles.Location.Y
        );
        chkSettingsDownloadsAbortOnError.Location = new(
            chkSettingsDownloadsSkipUnavailableFragments.Location.X + chkSettingsDownloadsSkipUnavailableFragments.Size.Width + 2,
            chkSettingsDownloadsSkipUnavailableFragments.Location.Y
        );

        numSettingsDownloadsLimitDownload.Location = new(
            chkSettingsDownloadsLimitDownload.Location.X + chkSettingsDownloadsLimitDownload.Size.Width + 2,
            numSettingsDownloadsLimitDownload.Location.Y
        );
        cbSettingsDownloadsLimitDownload.Location = new(
            numSettingsDownloadsLimitDownload.Location.X + numSettingsDownloadsLimitDownload.Size.Width + 2,
            cbSettingsDownloadsLimitDownload.Location.Y
        );
        numSettingsDownloadsRetryAttempts.Location = new(
            lbSettingsDownloadsRetryAttempts.Location.X + lbSettingsDownloadsRetryAttempts.Size.Width,
            numSettingsDownloadsRetryAttempts.Location.Y
        );
        numSettingsDownloadsFragmentThreads.Location = new(
            lbSettingsDownloadsFragmentThreads.Location.X + lbSettingsDownloadsFragmentThreads.Width + 2,
            numSettingsDownloadsFragmentThreads.Location.Y
        );

        chkSettingsConverterVideoBitrate.Location = new(
            numConvertVideoBitrate.Location.X - chkSettingsConverterVideoBitrate.Width - numConvertVideoBitrate.Margin.Left - chkSettingsConverterVideoBitrate.Margin.Left,
            chkSettingsConverterVideoBitrate.Location.Y);
        chkSettingsConverterVideoPreset.Location = new(
            cbConvertVideoPreset.Location.X - chkSettingsConverterVideoPreset.Width - cbConvertVideoPreset.Margin.Left - chkSettingsConverterVideoPreset.Margin.Left,
            chkSettingsConverterVideoPreset.Location.Y);
        chkSettingsConverterVideoProfile.Location = new(
            cbConvertVideoProfile.Location.X - chkSettingsConverterVideoProfile.Width - cbConvertVideoProfile.Margin.Left - chkSettingsConverterVideoProfile.Margin.Left,
            chkSettingsConverterVideoProfile.Location.Y);
        chkSettingsConverterVideoCRF.Location = new(
            numConvertVideoCRF.Location.X - chkSettingsConverterVideoCRF.Width - numConvertVideoCRF.Margin.Left - chkSettingsConverterVideoCRF.Margin.Left,
            chkSettingsConverterVideoCRF.Location.Y);

        chkSettingsConverterAudioBitrate.Location = new(
            numConvertAudioBitrate.Location.X - chkSettingsConverterAudioBitrate.Width - numConvertAudioBitrate.Margin.Left - chkSettingsConverterAudioBitrate.Margin.Left,
            chkSettingsConverterAudioBitrate.Location.Y);
    }
    private static int RestoreSettingIndex(ComboBox Control, int Index, int Fallback) =>
        Index >= -1 && Index < Control.Items.Count ? Index : Fallback;
    private static decimal RestoreSettingValue(NumericUpDown Control, decimal Value) =>
        Math.Max(Control.Minimum, Math.Min(Control.Maximum, Value));

    private void LoadSettings() {
        txtSettingsGeneralYoutubeDlPath.Text = General.UseStaticYtdl
            ? General.ytdlPath
            : Verification.YoutubeDlPath ?? Verification.GetExpectedYoutubeDlPath();
        chkSettingsGeneralUseStaticYoutubeDl.Checked = General.UseStaticYtdl;

        txtSettingsGeneralFFmpegPath.Text = General.UseStaticFFmpeg
            ? General.ffmpegPath
            : Verification.FFmpegPath ?? Verification.GetExpectedFfmpegPath();
        chkSettingsGeneralUseStaticFFmpeg.Checked = General.UseStaticFFmpeg;

        chkSettingsGeneralCheckForUpdatesOnLaunch.Checked = General.CheckForUpdatesOnLaunch;
        chkSettingsGeneralCheckForBetaUpdates.Checked = General.DownloadBetaVersions;
        chkSettingsGeneralDeleteUpdaterAfterUpdating.Checked = General.DeleteUpdaterOnStartup;
        chkDeleteOldVersionAfterUpdating.Checked = General.DeleteBackupOnStartup;
        chkSettingsGeneralHoverOverUrlToPasteClipboard.Checked = General.HoverOverURLTextBoxToPaste;
        chkSettingsGeneralClearUrlOnDownload.Checked = General.ClearURLOnDownload;
        chkSettingsGeneralClearClipboardOnDownload.Checked = General.ClearClipboardOnDownload;
        chkSettingsGeneralAutoUpdateYoutubeDl.Checked = General.AutoUpdateYoutubeDl;
        switch (General.SaveCustomArgs) {
            case 1:
                rbSettingsGeneralCustomArgumentsSaveAsArgsText.Checked = true;
                break;
            case 2:
                rbSettingsGeneralCustomArgumentsSaveInSettings.Checked = true;
                break;
            default:
                rbSettingsGeneralCustomArgumentsDontSave.Checked = true;
                break;
        }

        if (Downloads.downloadPath.IsNullEmptyWhitespace()) {
            txtSettingsDownloadsSavePath.Text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\Downloads";
        }
        else {
            if (Downloads.downloadPath.StartsWith(".\\") || Downloads.downloadPath.StartsWith("./")) {
                chkSettingsDownloadsDownloadPathUseRelativePath.Checked = true;
            }
            txtSettingsDownloadsSavePath.Text = Downloads.downloadPath;
        }

        if (!Saved.FileNameSchemaHistory.IsNullEmptyWhitespace()) {
            txtSettingsDownloadsFileNameSchema.Items.AddRange(Saved.FileNameSchemaHistory.Split('|'));
        }

        int index = txtSettingsDownloadsFileNameSchema.Items.IndexOf(Downloads.fileNameSchema);
        if (index > -1) {
            txtSettingsDownloadsFileNameSchema.SelectedIndex = index;
        }
        else {
            txtSettingsDownloadsFileNameSchema.Items.Add(Downloads.fileNameSchema);
            txtSettingsDownloadsFileNameSchema.SelectedIndex = txtSettingsDownloadsFileNameSchema.Items.Count - 1;
        }

        chkSettingsDownloadsSaveFormatQuality.Checked = Downloads.SaveFormatQuality;
        chkSettingsDownloadsDownloadSubtitles.Checked = Downloads.SaveSubtitles;
        chkSettingsDownloadsEmbedSubtitles.Enabled = Downloads.SaveSubtitles;
        chkSettingsDownloadsDownloadSubtitles.Checked = Downloads.SaveSubtitles;
        chkSettingsDownloadsEmbedSubtitles.Enabled = Downloads.SaveSubtitles;
        chkSettingsDownloadsEmbedSubtitles.Checked = Downloads.EmbedSubtitles;
        chkSettingsDownloadsSaveVideoInfo.Checked = Downloads.SaveVideoInfo;
        chkSettingsDownloadsWriteMetadataToFile.Checked = Downloads.WriteMetadata;
        chkSettingsDownloadsSaveDescription.Checked = Downloads.SaveDescription;
        chkSettingsDownloadsKeepOriginalFiles.Checked = Downloads.KeepOriginalFiles;
        chkSettingsDownloadsSaveAnnotations.Checked = Downloads.SaveAnnotations;
        chkSettingsDownloadsSaveThumbnails.Checked = Downloads.SaveThumbnail;
        chkSettingsDownloadsEmbedThumbnails.Enabled = Downloads.SaveThumbnail;
        chkSettingsDownloadsSaveThumbnails.Checked = Downloads.SaveThumbnail;
        chkSettingsDownloadsEmbedThumbnails.Enabled = Downloads.SaveThumbnail;
        chkSettingsDownloadsEmbedThumbnails.Checked = Downloads.EmbedThumbnails;
        chkSettingsDownloadsSkipUnavailableFragments.Checked = Downloads.SkipUnavailableFragments;
        chkSettingsDownloadsAbortOnError.Checked = Downloads.AbortOnError;
        chkSettingsDownloadsSeparateDownloadsToDifferentFolders.Checked = Downloads.separateDownloads;
        chkSettingsDownloadsSeparateIntoWebsiteUrl.Checked = Downloads.separateIntoWebsiteURL;
        chkSettingsDownloadsWebsiteSubdomains.Checked = Downloads.SubdomainFolderNames;
        chkSettingsDownloadsFixVReddIt.Checked = Downloads.fixReddit;
        chkSettingsDownloadsPreferFFmpeg.Checked = Downloads.PreferFFmpeg;
        chkSettingsDownloadsLimitDownload.Checked = Downloads.LimitDownloads;
        numSettingsDownloadsLimitDownload.Value = RestoreSettingValue(numSettingsDownloadsLimitDownload, Downloads.DownloadLimit);
        cbSettingsDownloadsLimitDownload.SelectedIndex = RestoreSettingIndex(cbSettingsDownloadsLimitDownload, Downloads.DownloadLimitType, 1);
        numSettingsDownloadsRetryAttempts.Value = RestoreSettingValue(numSettingsDownloadsRetryAttempts, Downloads.RetryAttempts);
        chkSettingsDownloadsForceIpv4.Checked = Downloads.ForceIPv4;
        chkSettingsDownloadsForceIpv6.Checked = Downloads.ForceIPv6;
        chkSettingsDownloadsUseProxy.Checked = Downloads.UseProxy;
        cbSettingsDownloadsProxyType.SelectedIndex = RestoreSettingIndex(cbSettingsDownloadsProxyType, Downloads.ProxyType, -1);
        txtSettingsDownloadsProxyIp.Text = Downloads.ProxyIP;
        txtSettingsDownloadsProxyPort.Text = Downloads.ProxyPort;
        numSettingsDownloadsFragmentThreads.Value = RestoreSettingValue(numSettingsDownloadsFragmentThreads, Downloads.FragmentThreads);
        chksettingsDownloadsUseYoutubeDlsUpdater.Checked = Downloads.useYtdlUpdater;
        cbSettingsDownloadsUpdatingYtdlType.SelectedIndex = Downloads.YtdlType;
        chkSettingsDownloadsAutomaticallyDeleteYoutubeDlWhenClosing.Checked = Downloads.deleteYtdlOnClose;
        chkSettingsDownloadsSeparateBatchDownloads.Checked = Downloads.SeparateBatchDownloads;
        chkSettingsDownloadsAddDateToBatchDownloadFolders.Checked = Downloads.AddDateToBatchDownloadFolders;
        chkExtendedPreferExtendedDialog.Checked = Downloads.ExtendedDownloaderPreferExtendedForm;
        chkExtendedAutomaticallyDownloadThumbnail.Checked = Downloads.ExtendedDownloaderAutoDownloadThumbnail;
        chkExtendedIncludeCustomArguments.Checked = Downloads.ExtendedDownloaderIncludeCustomArguments;

        chkSettingsConverterDetectOutputFileType.Checked = Converts.detectFiletype;
        chkSettingsConverterClearOutputAfterConverting.Checked = Converts.clearOutput;
        chkSettingsConverterClearInputAfterConverting.Checked = Converts.clearInput;
        chkSettingsConverterHideFFmpegCompileInfo.Checked = Converts.hideFFmpegCompile;

        chkSettingsConverterVideoBitrate.Checked = Converts.videoUseBitrate;
        numConvertVideoBitrate.Value = RestoreSettingValue(numConvertVideoBitrate, Converts.videoBitrate);
        chkSettingsConverterVideoPreset.Checked = Converts.videoUsePreset;
        cbConvertVideoPreset.SelectedIndex = RestoreSettingIndex(cbConvertVideoPreset, Converts.videoPreset, 5);
        chkSettingsConverterVideoProfile.Checked = Converts.videoUseProfile;
        cbConvertVideoProfile.SelectedIndex = RestoreSettingIndex(cbConvertVideoProfile, Converts.videoProfile, 1);
        chkSettingsConverterVideoCRF.Checked = Converts.videoUseCRF;
        numConvertVideoCRF.Value = RestoreSettingValue(numConvertVideoCRF, Converts.videoCRF);

        chkSettingsConverterVideoFastStart.Checked = Converts.videoFastStart;

        chkSettingsConverterAudioBitrate.Checked = Converts.audioUseBitrate;
        numConvertAudioBitrate.Value = RestoreSettingValue(numConvertAudioBitrate, Converts.audioBitrate);

        txtSettingsConverterCustomArguments.Text = Saved.convertCustom;

        LoadExtensions();

        chkSettingsErrorsShowDetailedErrors.Checked = Errors.detailedErrors;
        chkSettingsErrorsSaveErrorsAsErrorLog.Checked = Errors.logErrors;
        chkSettingsErrorsSuppressErrors.Checked = Errors.suppressErrors;
    }
    private void SaveSettings() {
        RefreshYtdl = RefreshFFmpeg = false;
        IniProvider.CommitSettings(SaveSettingsCore);
    }

    private void SaveSettingsCore() {
        if (General.UseStaticYtdl != chkSettingsGeneralUseStaticYoutubeDl.Checked) {
            IniProvider.SetSetting(General.UseStaticYtdl, v => General.UseStaticYtdl = v, chkSettingsGeneralUseStaticYoutubeDl.Checked);
            RefreshYtdl = true;
        }
        if (chkSettingsGeneralUseStaticYoutubeDl.Checked && !txtSettingsGeneralYoutubeDlPath.Text.IsNullEmptyWhitespace() && General.ytdlPath != txtSettingsGeneralYoutubeDlPath.Text) {
            IniProvider.SetSetting(General.ytdlPath, v => General.ytdlPath = v, txtSettingsGeneralYoutubeDlPath.Text);
            RefreshYtdl = true;
        }

        if (General.UseStaticFFmpeg != chkSettingsGeneralUseStaticFFmpeg.Checked) {
            IniProvider.SetSetting(General.UseStaticFFmpeg, v => General.UseStaticFFmpeg = v, chkSettingsGeneralUseStaticFFmpeg.Checked);
            RefreshFFmpeg = true;
        }
        if (chkSettingsGeneralUseStaticFFmpeg.Checked && !txtSettingsGeneralFFmpegPath.Text.IsNullEmptyWhitespace() && General.ffmpegPath != txtSettingsGeneralFFmpegPath.Text) {
            IniProvider.SetSetting(General.ffmpegPath, v => General.ffmpegPath = v, txtSettingsGeneralFFmpegPath.Text);
            RefreshFFmpeg = true;
        }

        IniProvider.SetSetting(General.CheckForUpdatesOnLaunch, v => General.CheckForUpdatesOnLaunch = v, chkSettingsGeneralCheckForUpdatesOnLaunch.Checked);
        IniProvider.SetSetting(General.DownloadBetaVersions, v => General.DownloadBetaVersions = v, chkSettingsGeneralCheckForBetaUpdates.Checked);
        IniProvider.SetSetting(General.DeleteUpdaterOnStartup, v => General.DeleteUpdaterOnStartup = v, chkSettingsGeneralDeleteUpdaterAfterUpdating.Checked);
        IniProvider.SetSetting(General.DeleteBackupOnStartup, v => General.DeleteBackupOnStartup = v, chkDeleteOldVersionAfterUpdating.Checked);
        IniProvider.SetSetting(General.HoverOverURLTextBoxToPaste, v => General.HoverOverURLTextBoxToPaste = v, chkSettingsGeneralHoverOverUrlToPasteClipboard.Checked);
        IniProvider.SetSetting(General.ClearURLOnDownload, v => General.ClearURLOnDownload = v, chkSettingsGeneralClearUrlOnDownload.Checked);
        IniProvider.SetSetting(General.ClearClipboardOnDownload, v => General.ClearClipboardOnDownload = v, chkSettingsGeneralClearClipboardOnDownload.Checked);
        IniProvider.SetSetting(General.AutoUpdateYoutubeDl, v => General.AutoUpdateYoutubeDl = v, chkSettingsGeneralAutoUpdateYoutubeDl.Checked);

        // this is hilarious to me
        IniProvider.SetSetting(General.SaveCustomArgs, v => General.SaveCustomArgs = v, 0 switch {
            _ when rbSettingsGeneralCustomArgumentsSaveAsArgsText.Checked => 1,
            _ when rbSettingsGeneralCustomArgumentsSaveInSettings.Checked => 2,
            _ => 0
        });
        //if (rbSettingsGeneralCustomArgumentsSaveAsArgsText.Checked) {
        //    General.SaveCustomArgs = 1;
        //}
        //else if (rbSettingsGeneralCustomArgumentsSaveInSettings.Checked) {
        //    General.SaveCustomArgs = 2;
        //}
        //else {
        //    General.SaveCustomArgs = 0;
        //}

        IniProvider.SetSetting(Downloads.downloadPath, v => Downloads.downloadPath = v, txtSettingsDownloadsSavePath.Text);
        IniProvider.SetSetting(Downloads.fileNameSchema, v => Downloads.fileNameSchema = v, txtSettingsDownloadsFileNameSchema.Text);
        if (!txtSettingsDownloadsFileNameSchema.Items.Contains(txtSettingsDownloadsFileNameSchema.Text)) {
            txtSettingsDownloadsFileNameSchema.Items.Add(txtSettingsDownloadsFileNameSchema.Text);
        }
        string FileNameSchemaHistory = string.Join("|", txtSettingsDownloadsFileNameSchema.Items.Cast<string>());
        if (Saved.FileNameSchemaHistory != FileNameSchemaHistory) {
            IniProvider.SetSetting(Saved.FileNameSchemaHistory, v => Saved.FileNameSchemaHistory = v, FileNameSchemaHistory);
        }
        IniProvider.SetSetting(Downloads.SaveFormatQuality, v => Downloads.SaveFormatQuality = v, chkSettingsDownloadsSaveFormatQuality.Checked);
        IniProvider.SetSetting(Downloads.SaveSubtitles, v => Downloads.SaveSubtitles = v, chkSettingsDownloadsDownloadSubtitles.Checked);
        IniProvider.SetSetting(Downloads.EmbedSubtitles, v => Downloads.EmbedSubtitles = v, chkSettingsDownloadsEmbedSubtitles.Checked);
        IniProvider.SetSetting(Downloads.SaveVideoInfo, v => Downloads.SaveVideoInfo = v, chkSettingsDownloadsSaveVideoInfo.Checked);
        IniProvider.SetSetting(Downloads.WriteMetadata, v => Downloads.WriteMetadata = v, chkSettingsDownloadsWriteMetadataToFile.Checked);
        IniProvider.SetSetting(Downloads.SaveDescription, v => Downloads.SaveDescription = v, chkSettingsDownloadsSaveDescription.Checked);
        IniProvider.SetSetting(Downloads.KeepOriginalFiles, v => Downloads.KeepOriginalFiles = v, chkSettingsDownloadsKeepOriginalFiles.Checked);
        IniProvider.SetSetting(Downloads.SaveAnnotations, v => Downloads.SaveAnnotations = v, chkSettingsDownloadsSaveAnnotations.Checked);
        IniProvider.SetSetting(Downloads.SaveThumbnail, v => Downloads.SaveThumbnail = v, chkSettingsDownloadsSaveThumbnails.Checked);
        IniProvider.SetSetting(Downloads.EmbedThumbnails, v => Downloads.EmbedThumbnails = v, chkSettingsDownloadsEmbedThumbnails.Checked);
        IniProvider.SetSetting(Downloads.SkipUnavailableFragments, v => Downloads.SkipUnavailableFragments = v, chkSettingsDownloadsSkipUnavailableFragments.Checked);
        IniProvider.SetSetting(Downloads.AbortOnError, v => Downloads.AbortOnError = v, chkSettingsDownloadsAbortOnError.Checked);
        IniProvider.SetSetting(Downloads.separateDownloads, v => Downloads.separateDownloads = v, chkSettingsDownloadsSeparateDownloadsToDifferentFolders.Checked);
        IniProvider.SetSetting(Downloads.separateIntoWebsiteURL, v => Downloads.separateIntoWebsiteURL = v, chkSettingsDownloadsSeparateIntoWebsiteUrl.Checked);
        if (chkSettingsDownloadsSeparateIntoWebsiteUrl.Checked) {
            IniProvider.SetSetting(Downloads.SubdomainFolderNames, v => Downloads.SubdomainFolderNames = v, chkSettingsDownloadsWebsiteSubdomains.Checked);
        }
        IniProvider.SetSetting(Downloads.fixReddit, v => Downloads.fixReddit = v, chkSettingsDownloadsFixVReddIt.Checked);
        IniProvider.SetSetting(Downloads.PreferFFmpeg, v => Downloads.PreferFFmpeg = v, chkSettingsDownloadsPreferFFmpeg.Checked);
        IniProvider.SetSetting(Downloads.LimitDownloads, v => Downloads.LimitDownloads = v, chkSettingsDownloadsLimitDownload.Checked);
        IniProvider.SetSetting(Downloads.DownloadLimit, v => Downloads.DownloadLimit = v, (int)numSettingsDownloadsLimitDownload.Value);
        IniProvider.SetSetting(Downloads.DownloadLimitType, v => Downloads.DownloadLimitType = v, cbSettingsDownloadsLimitDownload.SelectedIndex);
        IniProvider.SetSetting(Downloads.RetryAttempts, v => Downloads.RetryAttempts = v, (int)numSettingsDownloadsRetryAttempts.Value);
        IniProvider.SetSetting(Downloads.ForceIPv4, v => Downloads.ForceIPv4 = v, chkSettingsDownloadsForceIpv4.Checked);
        IniProvider.SetSetting(Downloads.ForceIPv6, v => Downloads.ForceIPv6 = v, chkSettingsDownloadsForceIpv6.Checked);
        IniProvider.SetSetting(Downloads.UseProxy, v => Downloads.UseProxy = v, chkSettingsDownloadsUseProxy.Checked);
        IniProvider.SetSetting(Downloads.ProxyType, v => Downloads.ProxyType = v, cbSettingsDownloadsProxyType.SelectedIndex);
        IniProvider.SetSetting(Downloads.ProxyIP, v => Downloads.ProxyIP = v, txtSettingsDownloadsProxyIp.Text);
        IniProvider.SetSetting(Downloads.ProxyPort, v => Downloads.ProxyPort = v, txtSettingsDownloadsProxyPort.Text);
        IniProvider.SetSetting(Downloads.FragmentThreads, v => Downloads.FragmentThreads = v, (int)numSettingsDownloadsFragmentThreads.Value);
        IniProvider.SetSetting(Downloads.useYtdlUpdater, v => Downloads.useYtdlUpdater = v, chksettingsDownloadsUseYoutubeDlsUpdater.Checked);
        if (cbSettingsDownloadsUpdatingYtdlType.SelectedIndex != Downloads.YtdlType) {
            RefreshYtdl = true;
        }
        IniProvider.SetSetting(Downloads.YtdlType, v => Downloads.YtdlType = v, cbSettingsDownloadsUpdatingYtdlType.SelectedIndex);
        IniProvider.SetSetting(Downloads.deleteYtdlOnClose, v => Downloads.deleteYtdlOnClose = v, chkSettingsDownloadsAutomaticallyDeleteYoutubeDlWhenClosing.Checked);
        IniProvider.SetSetting(Downloads.SeparateBatchDownloads, v => Downloads.SeparateBatchDownloads = v, chkSettingsDownloadsSeparateBatchDownloads.Checked);
        IniProvider.SetSetting(Downloads.AddDateToBatchDownloadFolders, v => Downloads.AddDateToBatchDownloadFolders = v, chkSettingsDownloadsAddDateToBatchDownloadFolders.Checked);
        IniProvider.SetSetting(Downloads.ExtendedDownloaderPreferExtendedForm, v => Downloads.ExtendedDownloaderPreferExtendedForm = v, chkExtendedPreferExtendedDialog.Checked);
        IniProvider.SetSetting(Downloads.ExtendedDownloaderAutoDownloadThumbnail, v => Downloads.ExtendedDownloaderAutoDownloadThumbnail = v, chkExtendedAutomaticallyDownloadThumbnail.Checked);
        IniProvider.SetSetting(Downloads.ExtendedDownloaderIncludeCustomArguments, v => Downloads.ExtendedDownloaderIncludeCustomArguments = v, chkExtendedIncludeCustomArguments.Checked);

        IniProvider.SetSetting(Converts.detectFiletype, v => Converts.detectFiletype = v, chkSettingsConverterDetectOutputFileType.Checked);
        IniProvider.SetSetting(Converts.clearOutput, v => Converts.clearOutput = v, chkSettingsConverterClearOutputAfterConverting.Checked);
        IniProvider.SetSetting(Converts.clearInput, v => Converts.clearInput = v, chkSettingsConverterClearInputAfterConverting.Checked);
        IniProvider.SetSetting(Converts.hideFFmpegCompile, v => Converts.hideFFmpegCompile = v, chkSettingsConverterHideFFmpegCompileInfo.Checked);

        IniProvider.SetSetting(Converts.videoUseBitrate, v => Converts.videoUseBitrate = v, chkSettingsConverterVideoBitrate.Checked);
        IniProvider.SetSetting(Converts.videoBitrate, v => Converts.videoBitrate = v, Decimal.ToInt32(numConvertVideoBitrate.Value));
        IniProvider.SetSetting(Converts.videoUsePreset, v => Converts.videoUsePreset = v, chkSettingsConverterVideoPreset.Checked);
        IniProvider.SetSetting(Converts.videoPreset, v => Converts.videoPreset = v, cbConvertVideoPreset.SelectedIndex);
        IniProvider.SetSetting(Converts.videoUseProfile, v => Converts.videoUseProfile = v, chkSettingsConverterVideoProfile.Checked);
        IniProvider.SetSetting(Converts.videoProfile, v => Converts.videoProfile = v, cbConvertVideoProfile.SelectedIndex);
        IniProvider.SetSetting(Converts.videoUseCRF, v => Converts.videoUseCRF = v, chkSettingsConverterVideoCRF.Checked);
        IniProvider.SetSetting(Converts.videoCRF, v => Converts.videoCRF = v, Decimal.ToInt32(numConvertVideoCRF.Value));
        IniProvider.SetSetting(Converts.videoFastStart, v => Converts.videoFastStart = v, chkSettingsConverterVideoFastStart.Checked);

        IniProvider.SetSetting(Converts.audioUseBitrate, v => Converts.audioUseBitrate = v, chkSettingsConverterAudioBitrate.Checked);
        IniProvider.SetSetting(Converts.audioBitrate, v => Converts.audioBitrate = v, Decimal.ToInt32(numConvertAudioBitrate.Value));

        IniProvider.SetSetting(Saved.convertCustom, v => Saved.convertCustom = v, txtSettingsConverterCustomArguments.Text);
        IniProvider.SetSetting(Saved.SettingsFormSize, v => Saved.SettingsFormSize = v, (Size)this.Size);

        SaveExtensions();

        IniProvider.SetSetting(Errors.detailedErrors, v => Errors.detailedErrors = v, chkSettingsErrorsShowDetailedErrors.Checked);
        IniProvider.SetSetting(Errors.logErrors, v => Errors.logErrors = v, chkSettingsErrorsSaveErrorsAsErrorLog.Checked);
        IniProvider.SetSetting(Errors.suppressErrors, v => Errors.suppressErrors = v, chkSettingsErrorsSuppressErrors.Checked);

    }

    private void RefreshSavedSettings() {
        Formats.LoadCustomFormats();
        if (RefreshYtdl) Verification.RefreshYoutubeDlLocation();
        if (RefreshFFmpeg) Verification.RefreshFFmpegLocation();
    }

    private void btnSettingsSave_Click(object sender, EventArgs e) {
        if (DownloadHistory.Enabled &&
            (!DownloadHistory.HasRequiredIdTemplate(txtSettingsDownloadsFileNameSchema.Text) ||
             !DownloadHistory.HasRequiredExtensionTemplate(txtSettingsDownloadsFileNameSchema.Text))) {
            HistoryPrompt(
                "Download History is enabled, so the filename format must contain %(id)s and end in .%(ext)s. Disable Download History first if you want to remove either recovery field.",
                "Recoverable filename required", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            tcMain.SelectedTab = tabSettingsDownloads;
            txtSettingsDownloadsFileNameSchema.Focus();
            return;
        }
        if (!DownloadHistory.Enabled && DownloadHistory.EverEnabled
            && DownloadHistory.HasRequiredIdTemplate(Downloads.fileNameSchema)
            && DownloadHistory.HasRequiredExtensionTemplate(Downloads.fileNameSchema)
            && (!DownloadHistory.HasRequiredIdTemplate(txtSettingsDownloadsFileNameSchema.Text) ||
                !DownloadHistory.HasRequiredExtensionTemplate(txtSettingsDownloadsFileNameSchema.Text))) {
            DialogResult answer = HistoryPrompt(
                "Download History is currently disabled. Files downloaded without %(id)s or without a terminal .%(ext)s may not be safely identifiable if you enable Download History again later. Keeping both recovery fields in filenames is strongly recommended.\r\n\r\nRemove a recovery field anyway?",
                "Keep recoverable filenames while history is disabled", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (answer != DialogResult.Yes) {
                tcMain.SelectedTab = tabSettingsDownloads;
                txtSettingsDownloadsFileNameSchema.Focus();
                return;
            }
        }
        int requestedPersistence = rbSettingsGeneralCustomArgumentsSaveAsArgsText.Checked ? 1 :
            rbSettingsGeneralCustomArgumentsSaveInSettings.Checked ? 2 : 0;
        if (requestedPersistence != 0 && requestedPersistence != General.SaveCustomArgs) {
            DialogResult consent = HistoryPrompt(
                "Saving custom arguments stores unencrypted presets on disk. They may contain passwords, authorization headers, signed URLs or other secrets. Known credential-bearing options are refused, but no automatic check can detect every secret. Do not store secrets in presets. This also enables converter and batch custom argument persistence. Existing files are not automatically erased when saving is disabled. Enable unencrypted persistence?",
                "Custom argument persistence", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (consent != DialogResult.Yes) {
                tcMain.SelectedTab = tabSettingsGeneral;
                return;
            }
        }
        try {
            SaveSettings();
        }
        catch (Exception ex) {
            HistoryPrompt("Settings could not be saved as one complete profile. " + ex.Message,
                "Settings not saved", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try { RefreshSavedSettings(); }
        catch (Exception ex) {
            HistoryPrompt("Settings were saved, but refreshing the runtime tools failed. Restart the application. " + ex.Message,
                "Settings saved; refresh failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        this.Dispose();
    }
    private void btnSettingsCancel_Click(object sender, EventArgs e) {
        this.Dispose();
    }

    #region General
    private void chkSettingsGeneralUseStaticYoutubeDl_CheckedChanged(object sender, EventArgs e) {
    }
    private void btnSettingsGeneralBrowseYoutubeDl_Click(object sender, EventArgs e) =>
        BrowseStaticDownloader(dialog => dialog.ShowDialog(this));

    private static string ExecutableFilter(string description, string fallback) =>
        (string.IsNullOrWhiteSpace(description) || description.IndexOf('|') >= 0 || description.Any(char.IsControl)
            ? fallback : description) + " (*.EXE)|*.exe";

    internal void BrowseStaticDownloader(Func<OpenFileDialog, DialogResult> present) {
        using OpenFileDialog ofd = new() {
            Title = Language.ofdTitleYoutubeDl,
            Filter = ExecutableFilter(Language.ofdFilterYoutubeDl, Language.InternalEnglish.ofdFilterYoutubeDl),
            FileName = Verification.GetYoutubeDlProvider(true)
        };

        if (present(ofd) == DialogResult.OK) {
            txtSettingsGeneralYoutubeDlPath.Text = ofd.FileName;
            chkSettingsGeneralUseStaticYoutubeDl.Checked = true;
        }
    }

    private void chkSettingsGeneralUseStaticFFmpeg_CheckedChanged(object sender, EventArgs e) {
    }
    private void btnSettingsGeneralBrowseFFmpeg_Click(object sender, EventArgs e) =>
        BrowseStaticFfmpeg(dialog => dialog.ShowDialog(this));

    internal void BrowseStaticFfmpeg(Func<OpenFileDialog, DialogResult> present) {
        using OpenFileDialog ofd = new() {
            Title = Language.ofdTitleFFmpeg,
            Filter = ExecutableFilter(Language.ofdFilterFFmpeg, Language.InternalEnglish.ofdFilterFFmpeg),
            FileName = "ffmpeg.exe"
        };

        if (present(ofd) == DialogResult.OK) {
            txtSettingsGeneralFFmpegPath.Text = ofd.FileName;
            chkSettingsGeneralUseStaticFFmpeg.Checked = true;
        }
    }

    private static async Task RunApplicationOwnedToolOperationAsync(Func<Task> Work) {
        if (Work is null) throw new ArgumentNullException(nameof(Work));

        Program.BeginBackgroundAction();
        try {
            await Work().ConfigureAwait(false);
        }
        catch (Exception ex) {
            Log.ReportException(ex);
        }
        finally {
            Program.EndBackgroundAction();
        }
    }

    private void RestoreToolButtonWhenComplete(Task Operation, Button Button, SynchronizationContext? UiContext) {
        _ = Operation.ContinueWith(_ => {
            UiContext?.Post(__ => {
                if (!this.IsDisposed && !Button.IsDisposed) Button.Enabled = true;
            }, null);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void btnSettingsRedownloadYoutubeDl_Click(object sender, EventArgs e) {
        if (cbSettingsDownloadsUpdatingYtdlType.SelectedIndex != Downloads.YtdlType ||
            chkSettingsGeneralUseStaticYoutubeDl.Checked != General.UseStaticYtdl ||
            (General.UseStaticYtdl && txtSettingsGeneralYoutubeDlPath.Text != General.ytdlPath) ||
            chksettingsDownloadsUseYoutubeDlsUpdater.Checked != Downloads.useYtdlUpdater) {
            HistoryPrompt("Save or revert the provider settings before updating the downloader.",
                "Save provider selection first", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        btnSettingsRedownloadYoutubeDl.Enabled = false;
        bool UseInternalUpdater = chksettingsDownloadsUseYoutubeDlsUpdater.Checked;
        System.Drawing.Point UpdateLocation = new(this.Location.X + 8, this.Location.Y + 8);
        SynchronizationContext? UiContext = SynchronizationContext.Current;

        Task Operation = RunApplicationOwnedToolOperationAsync(async () => {
            if (UseInternalUpdater) {
                if (!Updater.UpdateYoutubeDl(true)) System.Media.SystemSounds.Hand.Play();
                return;
            }

            switch (await Updater.RunProviderUpdateAsync(true, false, UpdateLocation, false)) {
                case Updater.ProviderUpdateOutcome.Current:
                    Log.MessageBox(Language.dlgUpateYoutubeDlNoUpdateRequired.Format(Verification.YoutubeDlVersion ?? "Unknown", Updater.LatestYoutubeDl?.VersionTag ?? "unknown"), MessageBoxButtons.OK);
                    break;
                case Updater.ProviderUpdateOutcome.Installed:
                    System.Media.SystemSounds.Asterisk.Play();
                    Log.MessageBox(Language.dlgUpdatedYoutubeDl, MessageBoxButtons.OK);
                    break;
                case Updater.ProviderUpdateOutcome.Busy:
                    Log.Write("Provider update not started: another provider operation is running.");
                    System.Media.SystemSounds.Hand.Play();
                    break;
                case Updater.ProviderUpdateOutcome.SelectionChanged:
                    Log.Write("Provider update not started: the provider selection changed.");
                    System.Media.SystemSounds.Hand.Play();
                    break;
                default:
                    System.Media.SystemSounds.Hand.Play();
                    break;
            }
        });
        RestoreToolButtonWhenComplete(Operation, btnSettingsRedownloadYoutubeDl, UiContext);
    }
    private void btnSettingsRedownloadFfmpeg_Click(object sender, EventArgs e) {
        if (chkSettingsGeneralUseStaticFFmpeg.Checked != General.UseStaticFFmpeg ||
            (General.UseStaticFFmpeg && txtSettingsGeneralFFmpegPath.Text != General.ffmpegPath)) {
            HistoryPrompt("Save or revert the FFmpeg settings before updating.",
                "Save FFmpeg selection first", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        btnSettingsRedownloadFfmpeg.Enabled = false;
        System.Drawing.Point UpdateLocation = new(this.Location.X + 8, this.Location.Y + 8);
        SynchronizationContext? UiContext = SynchronizationContext.Current;

        Task Operation = RunApplicationOwnedToolOperationAsync(async () => {
            if (await Updater.UpdateFfmpeg(UpdateLocation)) {
                System.Media.SystemSounds.Asterisk.Play();
                Log.MessageBox("Placeholder -- ffmpeg downloaded", MessageBoxButtons.OK);
            }
            else {
                System.Media.SystemSounds.Hand.Play();
            }
        });
        RestoreToolButtonWhenComplete(Operation, btnSettingsRedownloadFfmpeg, UiContext);
    }
    #endregion

    #region Downloads
    private void chkSettingsDownloadsDownloadPathUseRelativePath_CheckedChanged(object sender, EventArgs e) {
        if (!LoadingForm) {
            if (chkSettingsDownloadsDownloadPathUseRelativePath.Checked) {
                if (string.Equals(txtSettingsDownloadsSavePath.Text, Program.ProgramPath, StringComparison.InvariantCultureIgnoreCase)) {
                    txtSettingsDownloadsSavePath.Text = ".\\";
                }
                else if (txtSettingsDownloadsSavePath.Text.StartsWith(Program.ProgramPath + "\\", StringComparison.InvariantCultureIgnoreCase)) {
                    txtSettingsDownloadsSavePath.Text = ".\\" + txtSettingsDownloadsSavePath.Text[(Program.ProgramPath.Length + 1)..];
                }
            }
            else if (txtSettingsDownloadsSavePath.Text.StartsWith("./") || txtSettingsDownloadsSavePath.Text.StartsWith(".\\")) {
                txtSettingsDownloadsSavePath.Text = txtSettingsDownloadsSavePath.Text.Length == 2 ?
                    Program.ProgramPath : Program.ProgramPath + "\\" + txtSettingsDownloadsSavePath.Text[2..];
            }
        }
    }
    private void btnSettingsDownloadsBrowseSavePath_Click(object sender, EventArgs e) {
        string GetSelectedPath(string path) {
            if (!chkSettingsDownloadsDownloadPathUseRelativePath.Checked) {
                return path;
            }
            if (string.Equals(path, Program.ProgramPath, StringComparison.InvariantCultureIgnoreCase)) {
                return ".\\";
            }
            return path.StartsWith(Program.ProgramPath + "\\", StringComparison.InvariantCultureIgnoreCase) ?
                ".\\" + path[(Program.ProgramPath.Length + 1)..] : path;
        }

        using BetterFolderBrowserNS.BetterFolderBrowser fbd = new() {
            RootFolder = chkSettingsDownloadsDownloadPathUseRelativePath.Checked ?
                Program.ProgramPath : NativeMethods.GetDownloadsFolderPath(),
            Title = Language.dlgFindDownloadFolder
        };

        if (fbd.ShowDialog() == DialogResult.OK)
            txtSettingsDownloadsSavePath.Text = GetSelectedPath(fbd.SelectedPath);
    }
    private void llSettingsDownloadsSchemaHelp_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e) {
        Program.TryOpenWebUrl("https://github.com/ytdl-org/youtube-dl/blob/master/README.md#output-template");
    }
    private void txtSettingsDownloadsFileNameSchema_KeyPress(object sender, KeyPressEventArgs e) {
        switch (e.KeyChar) {
            case '\\': case '/': case ':':
            case '*': case '?': case '"':
            case '<': case '>': case '|': {
                System.Media.SystemSounds.Beep.Play();
                e.Handled = true;
            } return;
        }
    }
    private void btnSettingsDownloadsFileNameSchemaHistory_Click(object sender, EventArgs e) {
        using frmFileNameSchemaHistory History = new();
        switch (History.ShowDialog(this)) {
            case DialogResult.OK: {
                txtSettingsDownloadsFileNameSchema.Items.Clear();
                if (!History.NewSchema.IsNullEmptyWhitespace()) {
                    txtSettingsDownloadsFileNameSchema.Items.AddRange(History.NewSchema.Split('|'));
                    int index = txtSettingsDownloadsFileNameSchema.Items.IndexOf(Downloads.fileNameSchema);
                    txtSettingsDownloadsFileNameSchema.SelectedIndex = index > -1 ? index : 0;
                }
                else {
                    txtSettingsDownloadsFileNameSchema.Items.Add(Downloads.fileNameSchema);
                    txtSettingsDownloadsFileNameSchema.SelectedIndex = txtSettingsDownloadsFileNameSchema.Items.Count - 1;
                }
            } break;
        }
    }
    private static Task<int> WaitForOwnedInstallerAsync(Process InstallerProcess, int TimeoutMilliseconds, CancellationToken Cancellation) {
        if (InstallerProcess is null) throw new ArgumentNullException(nameof(InstallerProcess));
        if (TimeoutMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(TimeoutMilliseconds));

        return Task.Run(() => {
            using murrty.controls.ProcessOwnership Ownership = new(InstallerProcess);
            Ownership.Attach();
            Stopwatch Timer = Stopwatch.StartNew();
            while (!InstallerProcess.WaitForExit(100)) {
                Cancellation.ThrowIfCancellationRequested();
                if (Timer.ElapsedMilliseconds >= TimeoutMilliseconds)
                    throw new TimeoutException("The protocol installer did not complete within the permitted time.");
            }
            Cancellation.ThrowIfCancellationRequested();
            return InstallerProcess.ExitCode;
        });
    }

    private async void btnSettingsDownloadsInstallProtocol_Click(object sender, EventArgs e) {
        if (!ProtocolAvailable && ProtocolInstallerCancellation is null) {
            int Result;
            if (Program.IsAdmin) {
                Result = SystemRegistry.SetRegistry();
            }
            else {
                using Process InstallerProcess = new() {
                    StartInfo = new() {
                        Arguments = "installprotocol",
                        FileName = Program.FullProgramPath,
                        Verb = "runas",
                        WorkingDirectory = Environment.CurrentDirectory,
                    }
                };
                using CancellationTokenSource Cancellation = new();
                ProtocolInstallerCancellation = Cancellation;
                try {
                    InstallerProcess.Start();
                    Result = await WaitForOwnedInstallerAsync(InstallerProcess, ProtocolInstallerTimeoutMilliseconds, Cancellation.Token);
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) {
                    Result = 2;
                }
                catch (OperationCanceledException) {
                    return;
                }
                catch (Exception ex) {
                    Log.ReportException(ex);
                    Result = 1;
                }
                finally {
                    if (ReferenceEquals(ProtocolInstallerCancellation, Cancellation))
                        ProtocolInstallerCancellation = null;
                }
            }

            switch (Result) {
                case 0: {
                    btnSettingsDownloadsInstallProtocol.Enabled = btnSettingsDownloadsInstallProtocol.ShowUacShield = false;
                    btnSettingsDownloadsInstallProtocol.Text = Language.btnSettingsDownloadsInstallProtocolInstalled;
                } break;

                case 1: {
                    Log.Write("Could not install protocol.");
                } break;

                case 2: {
                    Log.ReportException(new Exception("The process could not gain Administrative permission."));
                } break;
            }
        }
    }
    private void llbSettingsDownloadsInstallProtocolMoreInfo_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e) {
        Program.TryOpenWebUrl("https://github.com/murrty/youtube-dl-gui/blob/master/ARGUMENTS.md#protocol-support");
    }
    private void chkSettingsDownloadsDownloadSubtitles_CheckedChanged(object sender, EventArgs e) {
        chkSettingsDownloadsEmbedSubtitles.Enabled = chkSettingsDownloadsDownloadSubtitles.Checked;
    }
    private void chkSettingsDownloadsSaveThumbnails_CheckedChanged(object sender, EventArgs e) {
        chkSettingsDownloadsEmbedThumbnails.Enabled = chkSettingsDownloadsSaveThumbnails.Checked;
    }
    private void chkSettingsDownloadsSeparateIntoWebsiteUrl_CheckedChanged(object sender, EventArgs e) {
        chkSettingsDownloadsWebsiteSubdomains.Enabled = chkSettingsDownloadsSeparateIntoWebsiteUrl.Checked;
    }
    private void cbSettingsDownloadsUpdatingYtdlType_SelectedIndexChanged(object sender, EventArgs e) {
        if (LoadingForm) {
            return;
        }
        int selectedProvider = cbSettingsDownloadsUpdatingYtdlType.SelectedIndex;
        if (DownloadHistory.Enabled && selectedProvider is not ((int)GitID.YtDlp) and not ((int)GitID.YtDlpNightly)) {
            HistoryPrompt(
                "Download History requires yt-dlp or yt-dlp nightly. Disable Download History before switching to a youtube-dl provider.",
                "Download History requires yt-dlp", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            LoadingForm = true;
            try { cbSettingsDownloadsUpdatingYtdlType.SelectedIndex = Downloads.YtdlType; }
            finally { LoadingForm = false; }
            return;
        }
        if (!chkSettingsGeneralUseStaticYoutubeDl.Checked)
            txtSettingsGeneralYoutubeDlPath.Text = selectedProvider == Downloads.YtdlType
                ? Verification.YoutubeDlPath ?? Verification.GetExpectedYoutubeDlPath()
                : Verification.GetManagedYoutubeDlUpdatePath(selectedProvider);
    }
    private void chkSettingsDownloadsForceIpv4_CheckedChanged(object sender, EventArgs e) {
        if (chkSettingsDownloadsForceIpv4.Checked && chkSettingsDownloadsForceIpv6.Checked) {
            chkSettingsDownloadsForceIpv6.Checked = false;
        }
    }
    private void chkSettingsDownloadsForceIpv6_CheckedChanged(object sender, EventArgs e) {
        if (chkSettingsDownloadsForceIpv6.Checked && chkSettingsDownloadsForceIpv4.Checked) {
            chkSettingsDownloadsForceIpv4.Checked = false;
        }
    }
    private void txtSettingsDownloadsProxyIp_KeyPress(object sender, KeyPressEventArgs e) {
        if (!char.IsDigit(e.KeyChar) && e.KeyChar != (char)46 && e.KeyChar != (char)8) {
            System.Media.SystemSounds.Beep.Play();
            e.Handled = true;
        }
    }
    private void txtSettingsDownloadsProxyPort_KeyPress(object sender, KeyPressEventArgs e) {
        if (!char.IsDigit(e.KeyChar) && e.KeyChar != (char)8) {
            System.Media.SystemSounds.Beep.Play();
            e.Handled = true;
        }
    }
    private void llbSettingsDownloadsYtdlTypeViewRepo_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e) {
        if (cbSettingsDownloadsUpdatingYtdlType.SelectedIndex > -1) {
            Program.TryOpenWebUrl(
                string.Format(
                    GithubLinks.GithubRepoUrl,
                    GithubLinks.ProviderRepos[cbSettingsDownloadsUpdatingYtdlType.SelectedIndex].User,
                    GithubLinks.ProviderRepos[cbSettingsDownloadsUpdatingYtdlType.SelectedIndex].Repo
                )
            );
        }
    }
    #endregion

    #region Converts
    private void lbSettingsConverterVideoBitrate_Click(object sender, EventArgs e) {
        chkSettingsConverterVideoBitrate.Checked ^= true;
    }
    private void lbSettingsConverterVideoPreset_Click(object sender, EventArgs e) {
        chkSettingsConverterVideoPreset.Checked ^= true;
    }
    private void lbSettingsConverterVideoProfile_Click(object sender, EventArgs e) {
        chkSettingsConverterVideoProfile.Checked ^= true;
    }
    private void lbSettingsConverterVideoCRF_Click(object sender, EventArgs e) {
        chkSettingsConverterVideoCRF.Checked ^= true;
    }
    #endregion

    #region Extensions
    private void LoadExtensions() {
        if (!string.IsNullOrEmpty(General.extensionsName) && !string.IsNullOrEmpty(General.extensionsShort)) {
            string[] ShortNames = General.extensionsShort.Split('|');
            string[] FullNames = General.extensionsName.Split('|');
            int ExtensionCount = Math.Min(ShortNames.Length, FullNames.Length);

            for (int i = 0; i < ExtensionCount; i++) {
                extensionsShort.Add(ShortNames[i]);
                extensionsName.Add(FullNames[i]);
                listExtensions.Items.Add(FullNames[i] + " (*." + ShortNames[i] + ")");
            }

            if (ShortNames.Length != FullNames.Length) {
                Log.Write("Ignoring unpaired custom extension configuration entries.");
            }
        }
    }
    private void SaveExtensions() {
        if (extensionsName.Count > 0) {
            string ext = string.Empty;
            string shrt = string.Empty;
            for (int i = 0; i < extensionsName.Count; i++) {
                ext += extensionsName[i] + '|';
                shrt += extensionsShort[i] + '|';
            }
            ext = ext.TrimEnd('|');
            shrt = shrt.TrimEnd('|');

            IniProvider.SetSetting(General.extensionsName, v => General.extensionsName = v, ext);
            IniProvider.SetSetting(General.extensionsShort, v => General.extensionsShort = v, shrt);
        }
        else {
            IniProvider.SetSetting(General.extensionsName, v => General.extensionsName = v, string.Empty);
            IniProvider.SetSetting(General.extensionsShort, v => General.extensionsShort = v, string.Empty);
        }

    }

    private void btnSettingsExtensionsAdd_Click(object sender, EventArgs e) {
        if (txtSettingsExtensionsExtensionFullName.Text.Length == 0) {
            System.Media.SystemSounds.Asterisk.Play();
            txtSettingsExtensionsExtensionFullName.Focus();
            return;
        }

        if (txtSettingsExtensionsExtensionShort.Text.Length == 0) {
            System.Media.SystemSounds.Asterisk.Play();
            txtSettingsExtensionsExtensionShort.Focus();
            return;
        }

        extensionsName.Add(txtSettingsExtensionsExtensionFullName.Text.Replace("|", "/"));
        extensionsShort.Add(txtSettingsExtensionsExtensionShort.Text.Replace("|", "/"));

        listExtensions.Items.Add(txtSettingsExtensionsExtensionFullName.Text + " (*." + txtSettingsExtensionsExtensionShort.Text + ")");
        txtSettingsExtensionsExtensionFullName.Clear();
        txtSettingsExtensionsExtensionShort.Clear();
    }
    private void listExtensions_SelectedIndexChanged(object sender, EventArgs e) {
        if (listExtensions.SelectedIndex > -1) {
            lbSettingsExtensionsFileName.Text = "FileName." + extensionsShort[listExtensions.SelectedIndex];
        }
    }
    private void btnSettingsExtensionsRemoveSelected_Click(object sender, EventArgs e) {
        int index = listExtensions.SelectedIndex;
        if (index < 0 || index >= extensionsName.Count || index >= extensionsShort.Count) {
            return;
        }

        extensionsName.RemoveAt(index);
        extensionsShort.RemoveAt(index);
        listExtensions.Items.RemoveAt(index);
        listExtensions.SelectedIndex = -1;
        lbSettingsExtensionsFileName.Text = "FileName.ext";
    }
    #endregion
}