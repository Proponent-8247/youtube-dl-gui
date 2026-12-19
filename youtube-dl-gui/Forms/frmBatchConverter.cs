#nullable enable
namespace youtube_dl_gui;
using System.Threading;
using System.Windows.Forms;
public partial class frmBatchConverter : LocalizedProcessingForm {
    private readonly List<string> InputFiles = [];
    private readonly List<string> OutputFiles = [];
    private readonly List<string?> Arguments = [];
    private readonly object ConversionQueueSync = new();
    private int QueuedInputCharacters;

    private bool InProgress { get; set; }

    private volatile bool AbortConversions;
    private bool CloseWhenFinished;
    private Thread? ConversionThread;
    private volatile frmConverter? Converter;
    private ConvertInfo? NewInfo;

    public frmBatchConverter() {
        InitializeComponent();
        LoadLanguage();
        lvBatchConvertQueue.SmallImageList = Program.BatchStatusImages;

        this.Load += (s, e) => {
            if (Saved.BatchConverterLocation.Valid) {
                this.StartPosition = FormStartPosition.Manual;
                this.Location = Saved.BatchConverterLocation;
            }
        };
        this.FormClosing += (s, e) => Saved.BatchConverterLocation = this.Location;
    }

    public override void LoadLanguage() {
        btnBatchConverterAdd.Text = Language.GenericAdd;
        btnBatchConverterRemoveSelected.Text = Language.GenericRemoveSelected;
        btnBatchConverterStartStopExit.Text = InProgress ? Language.GenericStop : Language.GenericStart;
        this.Text = Language.frmBatchConverter;
        lbBatchConverterInput.Text = Language.lbBatchConverterInput;
        txtBatchConverterInputFile.TextHint = Language.txtBatchConverterInputFile;
        lbBatchConverterOutput.Text = Language.lbBatchConverterOutput;
        txtBatchConverterOutputFile.TextHint = Language.txtBatchConverterOutputFile;
        txtBatchConverterCustomConversionArguments.TextHint = Language.txtBatchConverterCustomConversionArguments;
        sbBatchConverter.Text = Language.sbBatchConverterIdle;
        chInput.Text = Language.GenericInput;
        chOutput.Text = Language.GenericOutput;
        chArguments.Text = Language.GenericArguments;
        if (AbortConversions) {
            sbBatchConverter.Text = Language.sbBatchConverterAborted;
        }
        else {
            sbBatchConverter.Text = InProgress ? Language.sbBatchConverterConverting : Language.sbBatchConverterIdle;
        }
    }

    private void SelectInput() {
        using OpenFileDialog ofd = new();
        ofd.Title = Language.dlgConvertSelectFileToConvert;
        ofd.AutoUpgradeEnabled = true;
        ofd.Multiselect = false;
        ofd.Filter = Formats.JoinFormats([
            Formats.AllFiles,
            Formats.VideoFormats,
            Formats.AudioFormats,
            !Formats.CustomFormats.IsNullEmptyWhitespace() ? Formats.CustomFormats : ""
        ]);

        if (ofd.ShowDialog() == DialogResult.OK) {
            txtBatchConverterInputFile.Text = ofd.FileName;
            if (string.IsNullOrWhiteSpace(txtBatchConverterOutputFile.Text)) {
                SelectOutput();
            }
            else {
                btnBatchConverterAdd.Enabled = true;
            }
        }
    }
    private void SelectOutput() {
        using SaveFileDialog sfd = new();
        sfd.AutoUpgradeEnabled = true;
        sfd.Title = Language.dlgSaveOutputFileAs;
        sfd.Filter = Formats.JoinFormats([
            Formats.AllFiles,
            Formats.VideoFormats,
            Formats.AudioFormats,
            !Formats.CustomFormats.IsNullEmptyWhitespace() ? Formats.CustomFormats : ""
        ]);

        if (!string.IsNullOrWhiteSpace(txtBatchConverterInputFile.Text)) {
            sfd.FileName = System.IO.Path.GetFileNameWithoutExtension(txtBatchConverterInputFile.Text);
        }

        if (sfd.ShowDialog() == DialogResult.OK) {
            txtBatchConverterOutputFile.Text = sfd.FileName;
            if (string.IsNullOrWhiteSpace(txtBatchConverterInputFile.Text)) {
                SelectInput();
            }
            else {
                btnBatchConverterAdd.Enabled = true;
            }
        }
    }
    private bool AddItem() {
        if (!string.IsNullOrWhiteSpace(txtBatchConverterInputFile.Text) && !string.IsNullOrWhiteSpace(txtBatchConverterOutputFile.Text)) {
            string input = txtBatchConverterInputFile.Text;
            string output = txtBatchConverterOutputFile.Text;
            string argument = txtBatchConverterCustomConversionArguments.Text;
            string? admissionError = BatchHelper.QueueAdmissionError(InputFiles.Count, QueuedInputCharacters, input, argument);
            if (admissionError is null && (output.Length > BatchHelper.QueueMaxLinkCharacters ||
                (long)QueuedInputCharacters + input.Length + output.Length + argument.Length > BatchHelper.QueueMaxInputCharacters))
                admissionError = "Queue output path exceeds the per-item or aggregate character limit.";
            if (admissionError is not null) {
                Log.Write(admissionError);
                Log.MessageBox(admissionError);
                return false;
            }
            ListViewItem NewQueue = new($" {input}");
            NewQueue.SubItems.Add(txtBatchConverterOutputFile.Text);
            string? CustomArgument = null;
            if (string.IsNullOrWhiteSpace(txtBatchConverterCustomConversionArguments.Text)) {
                NewQueue.SubItems.Add("(default)");
            }
            else {
                CustomArgument = txtBatchConverterCustomConversionArguments.Text;
                NewQueue.SubItems.Add(CustomArgument);
            }
            NewQueue.ImageIndex = StatusIcon.Waiting;

            lock (ConversionQueueSync) {
                InputFiles.Add(txtBatchConverterInputFile.Text);
                OutputFiles.Add(txtBatchConverterOutputFile.Text);
                Arguments.Add(CustomArgument);
                QueuedInputCharacters += input.Length + output.Length + (CustomArgument?.Length ?? 0);
                lvBatchConvertQueue.Items.Add(NewQueue);
            }
            btnBatchConverterStartStopExit.Enabled = true;
            return true;
        }
        return false;
    }
    private void RemoveItemsFromList() {
        if (lvBatchConvertQueue.SelectedIndices.Count > 0 && !InProgress) {
            for (int i = lvBatchConvertQueue.Items.Count - 1; i >= 0; i--) {
                if (lvBatchConvertQueue.Items[i].Selected) {
                    lvBatchConvertQueue.Items[i].Remove();
                    QueuedInputCharacters -= InputFiles[i].Length + OutputFiles[i].Length + (Arguments[i]?.Length ?? 0);
                    InputFiles.RemoveAt(i);
                    OutputFiles.RemoveAt(i);
                    Arguments.RemoveAt(i);
                }
            }

            if (lvBatchConvertQueue.Items.Count == 0) {
                btnBatchConverterStartStopExit.Enabled = false;
            }
        }
    }

    private void txtBatchDownloadLink_ButtonClick(object sender, EventArgs e) {
        SelectInput();
    }

    private void txtBatchConverterOutput_ButtonClick(object sender, EventArgs e) {
        SelectOutput();
    }

    private void btnBatchConverterStartStopExit_Click(object sender, EventArgs e) {
        if (InProgress) {
            RequestBatchStop();
        }
        else if (lvBatchConvertQueue.Items.Count > 0) {
            Log.Write($"Starting batch conversion with {lvBatchConvertQueue.Items.Count} links to download.");
            InProgress = true;
            AbortConversions = false;
            CloseWhenFinished = false;
            int WorkCount = InputFiles.Count;
            // Entries appended during this run are queued for the next Start.
            Log.Write("Batch workset captured; new entries will wait for the next run.");
            btnBatchConverterRemoveSelected.Enabled = false;
            btnBatchConverterStartStopExit.Text = Language.GenericStop;
            sbBatchConverter.Text = Language.sbBatchConverterConverting;
            ConversionThread = new(() => {
                int CurrentIndex = -1;
                try {
                    for (int i = 0; i < WorkCount && !AbortConversions; i++) {
                        CurrentIndex = i;
                        string InputFile;
                        string OutputFile;
                        string? CustomArgument;
                        lock (ConversionQueueSync) {
                            InputFile = InputFiles[i];
                            OutputFile = OutputFiles[i];
                            CustomArgument = Arguments[i];
                        }

                        lvBatchConvertQueue.Invoke((Action)delegate {
                            lvBatchConvertQueue.Items[i].ImageIndex = StatusIcon.Processing;
                        });
                        NewInfo = new(InputFile, OutputFile) {
                            BatchConversion = true,
                        };

                        if (CustomArgument.IsNullEmptyWhitespace()) {
                            NewInfo.Type = ConversionType.FfmpegDefault;
                        }
                        else {
                            NewInfo.Type = ConversionType.Custom;
                            NewInfo.CustomArguments = CustomArgument;
                        }

                        if (AbortConversions) {
                            lvBatchConvertQueue.Invoke((Action)(() => lvBatchConvertQueue.Items[i].ImageIndex = (int)StatusIcon.Waiting));
                            break;
                        }
                        using frmConverter current = new(NewInfo) {
                            BatchCancellationRequested = () => AbortConversions
                        };
                        Converter = current;
                        DialogResult ConversionResult;
                        try { ConversionResult = current.ShowDialog(); }
                        finally { Converter = null; }
                        switch (ConversionResult) {
                            case DialogResult.Yes: {
                                lvBatchConvertQueue.Invoke((Action)delegate {
                                    lvBatchConvertQueue.Items[i].ImageIndex = StatusIcon.Finished;
                                });
                            } break;

                            case DialogResult.No: {
                                lvBatchConvertQueue.Invoke((Action)delegate {
                                    lvBatchConvertQueue.Items[i].ImageIndex = StatusIcon.Errored;
                                });
                            } break;

                            case DialogResult.Abort: {
                                lvBatchConvertQueue.Invoke((Action)delegate {
                                    lvBatchConvertQueue.Items[i].ImageIndex = StatusIcon.Waiting;
                                });
                                Log.Write($"Batch conversion aborted, {i} conversion finished.");
                                AbortConversions = true;
                            } break;

                            case DialogResult.Ignore: {
                                lvBatchConvertQueue.Invoke((Action)delegate {
                                    lvBatchConvertQueue.Items[i].ImageIndex = StatusIcon.Waiting;
                                });
                            } break;

                            default: {
                                lvBatchConvertQueue.Invoke((Action)delegate {
                                    lvBatchConvertQueue.Items[i].ImageIndex = (int)(AbortConversions ? StatusIcon.Waiting : StatusIcon.Errored);
                                });
                            } break;
                        }

                        if (AbortConversions)
                            break;
                    }
                }
                catch (Exception ex) {
                    AbortConversions = true;
                    Log.Write("Batch conversion worker failed: " + ex.GetType().Name);
                    if (CurrentIndex >= 0 && !this.IsDisposed && this.IsHandleCreated)
                        lvBatchConvertQueue.Invoke((Action)(() => lvBatchConvertQueue.Items[CurrentIndex].ImageIndex = (int)StatusIcon.Errored));
                }
                finally {
                    if (!this.IsDisposed && this.IsHandleCreated) {
                        try {
                            this.BeginInvoke((Action)(() => {
                                if (this.IsDisposed) return;
                                InProgress = false;
                                sbBatchConverter.Text = AbortConversions ? Language.sbBatchConverterAborted : Language.sbBatchConverterFinished;
                                btnBatchConverterStartStopExit.Text = Language.GenericStart;
                                btnBatchConverterRemoveSelected.Enabled = lvBatchConvertQueue.SelectedItems.Count > 0;
                                System.Media.SystemSounds.Exclamation.Play();
                                if (CloseWhenFinished) Close();
                            }));
                        }
                        catch (InvalidOperationException) { }
                    }
                }
            }) {
                Name = "Conversion thread",
            };
            ConversionThread.SetApartmentState(ApartmentState.STA);
            ConversionThread.Start();
        }
    }

    private void lvBatchConvertQueue_SelectedIndexChanged(object sender, EventArgs e) {
        btnBatchConverterRemoveSelected.Enabled = !InProgress && lvBatchConvertQueue.SelectedItems.Count > 0;
    }

    private void btnBatchConverterAdd_Click(object sender, EventArgs e) {
        if (AddItem() && !Program.DebugMode) {
            txtBatchConverterInputFile.Clear();
            txtBatchConverterOutputFile.Clear();
        }
    }

    private void txtBatchConverterOutputFile_TextChanged(object sender, EventArgs e) {
        btnBatchConverterAdd.Enabled = !string.IsNullOrWhiteSpace(txtBatchConverterInputFile.Text) && !string.IsNullOrWhiteSpace(txtBatchConverterOutputFile.Text);
    }

    private void txtBatchConverterInputFile_TextChanged(object sender, EventArgs e) {
        btnBatchConverterAdd.Enabled = !string.IsNullOrWhiteSpace(txtBatchConverterInputFile.Text) && !string.IsNullOrWhiteSpace(txtBatchConverterOutputFile.Text);
    }

    private void btnBatchConverterRemoveSelected_Click(object sender, EventArgs e) {
        RemoveItemsFromList();
    }

    private void lvBatchConvertQueue_KeyDown(object sender, KeyEventArgs e) {
        if (e.Control && e.KeyCode == Keys.A) {
            for (int i = 0; i < lvBatchConvertQueue.Items.Count; i++) {
                lvBatchConvertQueue.Items[i].Selected = true;
            }
        }
    }

    private void lvBatchConvertQueue_KeyUp(object sender, KeyEventArgs e) {
        if (e.KeyCode == Keys.Delete) {
            RemoveItemsFromList();
        }
    }

    private void RequestBatchStop() {
        AbortConversions = true;
        frmConverter? current = Converter;
        if (current is null || current.IsDisposed || !current.IsHandleCreated) return;
        try {
            current.BeginInvoke((Action)(() => {
                if (!current.IsDisposed) current.Close();
            }));
        }
        catch (InvalidOperationException) {
            // Child closed or has not created its handle. The sticky flag still stops the batch.
        }
    }

    private void frmBatchConverter_FormClosing(object sender, FormClosingEventArgs e) {
        if (InProgress) {
            e.Cancel = true;
            CloseWhenFinished = true;
            RequestBatchStop();
        }
        else {
            this.Dispose();
        }
    }
}