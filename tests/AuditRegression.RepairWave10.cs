using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static Task RunMiscProcess(Type formType, ProcessStartInfo info, CancellationToken cancellation) {
        object task = Call(formType, null, "RunOwnedProcessAsync", info, cancellation);
        Require(task is Task, "Misc process helper did not return a Task");
        return (Task)task;
    }

    private static object MiscProcessResult(Task task) {
        task.GetAwaiter().GetResult();
        PropertyInfo result = task.GetType().GetProperty("Result", All);
        Require(result != null, "Misc process helper task has no result");
        return result.GetValue(task, null);
    }

    private static void MiscProcessCloseCancelsOwnedTree() {
        Type formType = T("youtube_dl_gui.frmMiscTools");
        object form = Activator.CreateInstance(formType);
        FieldInfo cancellationField = formType.GetField("MiscOperationCancellation", All);
        Require(cancellationField != null, "Misc Tools has no owner-lifetime cancellation source");
        CancellationTokenSource cancellation = cancellationField.GetValue(form) as CancellationTokenSource;
        Require(cancellation != null, "Misc Tools cancellation source was not initialized");

        string pid = Path.Combine(Environment.CurrentDirectory, "misc-tree-" + Guid.NewGuid().ToString("N") + ".pid");
        Task task = null;
        try {
            task = RunMiscProcess(formType, Fixture("tree", pid), cancellation.Token);
            PumpUntil(() => File.Exists(pid), 5000, "Misc Tools process fixture did not start");
            PumpUntil(() => File.Exists(pid + ".child"), 5000, "Misc Tools process fixture did not create its descendant");

            Call(formType, form, "frmTools_FormClosing", form,
                new FormClosingEventArgs(CloseReason.UserClosing, false));
            Throws<OperationCanceledException>(() => task.GetAwaiter().GetResult());
            AssertGone(pid);
            AssertGone(pid + ".child");
        }
        finally {
            KillFixture(pid + ".child");
            KillFixture(pid);
            IDisposable disposable = form as IDisposable;
            if (disposable != null) disposable.Dispose();
        }
    }

    private static void MiscProcessStartFailureIsContained() {
        Type formType = T("youtube_dl_gui.frmMiscTools");
        ProcessStartInfo missing = new ProcessStartInfo(
            Path.Combine(Environment.CurrentDirectory, "definitely-not-installed-" + Guid.NewGuid().ToString("N") + ".exe")) {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        Task task = RunMiscProcess(formType, missing, CancellationToken.None);
        Equal(null, MiscProcessResult(task));
    }

    private static Task RunGif(string input, string output, string ffmpeg, CancellationToken cancellation) {
        return (Task)Call(T("youtube_dl_gui.frmMiscTools"), null, "ConvertVideoToGifAsync",
            input, output, ffmpeg, cancellation);
    }

    private static void GifPublicationPreservesInputAndDestinations() {
        string root = Path.Combine(Path.GetTempPath(), "ytdl-gif-" + Guid.NewGuid().ToString("N"));
        string oldDirectory = Environment.CurrentDirectory;
        string oldMode = Environment.GetEnvironmentVariable("YTDL_AUDIT_GIF_MODE");
        string oldOutput = Environment.GetEnvironmentVariable("YTDL_AUDIT_GIF_OUTPUT");
        string oldPid = Environment.GetEnvironmentVariable("YTDL_AUDIT_PID_FILE");
        Directory.CreateDirectory(root);
        string marker = Path.Combine(root, "probe.pid");
        try {
            Environment.CurrentDirectory = root;
            string executable = Path.Combine(root, "magick.exe");
            File.Copy(Path.Combine(Path.GetDirectoryName(Self), "ThumbnailFixture.exe"), executable);
            string input = Path.Combine(root, "original.gif");
            string output = Path.Combine(root, "output.gif");
            File.WriteAllText(input, "original bytes");
            Environment.SetEnvironmentVariable("YTDL_AUDIT_GIF_MODE", "success");
            Environment.SetEnvironmentVariable("YTDL_AUDIT_GIF_OUTPUT", output);

            Throws<IOException>(() => RunGif(input, input, executable, CancellationToken.None).GetAwaiter().GetResult());
            DownloadHistoryCreateHardLink(output, input);
            Throws<IOException>(() => RunGif(input, output, executable, CancellationToken.None).GetAwaiter().GetResult());
            Equal("original bytes", File.ReadAllText(input));
            File.Delete(output);
            File.WriteAllText(output, "existing sentinel");
            Throws<IOException>(() => RunGif(input, output, executable, CancellationToken.None).GetAwaiter().GetResult());
            Equal("existing sentinel", File.ReadAllText(output));
            File.Delete(output);

            Environment.SetEnvironmentVariable("YTDL_AUDIT_GIF_MODE", "fail");
            Throws<IOException>(() => RunGif(input, output, executable, CancellationToken.None).GetAwaiter().GetResult());
            Require(!File.Exists(output), "Failed GIF was published");
            Equal(1, Directory.GetFiles(root, "*.gif").Length);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_GIF_MODE", "late-output");
            Throws<IOException>(() => RunGif(input, output, executable, CancellationToken.None).GetAwaiter().GetResult());
            Equal("late sentinel", File.ReadAllText(output));
            Equal(2, Directory.GetFiles(root, "*.gif").Length);
            File.Delete(output);

            Environment.SetEnvironmentVariable("YTDL_AUDIT_GIF_MODE", "success");
            RunGif(input, output, executable, CancellationToken.None).GetAwaiter().GetResult();
            Equal("GIF fixture", File.ReadAllText(output));
            Equal("original bytes", File.ReadAllText(input));
            Equal(2, Directory.GetFiles(root, "*.gif").Length);
            File.Delete(output);

            Environment.SetEnvironmentVariable("YTDL_AUDIT_GIF_MODE", "probe-hold");
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", marker);
            using (Form form = (Form)Activator.CreateInstance(T("youtube_dl_gui.frmMiscTools"))) {
                var cancellation = (CancellationTokenSource)form.GetType().GetField("MiscOperationCancellation", All).GetValue(form);
                Task task = RunGif(input, output, executable, cancellation.Token);
                PumpUntil(() => File.Exists(marker), 4000, "GIF discovery did not return control to its caller");
                Call(form.GetType(), form, "frmTools_FormClosing", form, new FormClosingEventArgs(CloseReason.UserClosing, false));
                Throws<OperationCanceledException>(() => task.GetAwaiter().GetResult());
                AssertGone(marker);
            }
            Require(!File.Exists(output), "Cancelled GIF was published");
            Equal("original bytes", File.ReadAllText(input));
        }
        finally {
            KillFixture(marker);
            Environment.CurrentDirectory = oldDirectory;
            Environment.SetEnvironmentVariable("YTDL_AUDIT_GIF_MODE", oldMode);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_GIF_OUTPUT", oldOutput);
            Environment.SetEnvironmentVariable("YTDL_AUDIT_PID_FILE", oldPid);
            Directory.Delete(root, true);
        }
    }

    private static void ConversionPublicationPreservesInputAndExistingOutput() {
        string root = Path.Combine(Path.GetTempPath(), "ytdl-convert-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string input = Path.Combine(root, "source.wav");
        string output = Path.Combine(root, "destination.wav");
        string stage = Path.Combine(root, "stage.wav");
        try {
            File.WriteAllText(input, "input bytes");
            Throws<IOException>(() => New("youtube_dl_gui.ConversionOutput", input, input, stage));
            DownloadHistoryCreateHardLink(output, input);
            Throws<IOException>(() => New("youtube_dl_gui.ConversionOutput", input, output, stage));
            Equal("input bytes", File.ReadAllText(input));
            Require(!File.Exists(stage), "Alias rejection created a staging file");
            File.Delete(output);

            // A missing output must not be replaced if another process creates it.
            using (IDisposable transaction = (IDisposable)New("youtube_dl_gui.ConversionOutput", input, output, stage)) {
                File.WriteAllText(stage, "conversion");
                File.WriteAllText(output, "late output");
                Throws<IOException>(() => Call(transaction.GetType(), transaction, "Publish"));
            }
            Equal("late output", File.ReadAllText(output));
            Require(!File.Exists(stage), "Failed publication leaked stage");

            using (IDisposable transaction = (IDisposable)New("youtube_dl_gui.ConversionOutput", input, output, stage)) {
                File.WriteAllText(stage, "partial output");
                // Simulate a failed or cancelled FFmpeg invocation.
            }
            Equal("late output", File.ReadAllText(output));
            Require(!File.Exists(stage), "Cancelled conversion leaked stage");

            using (IDisposable transaction = (IDisposable)New("youtube_dl_gui.ConversionOutput", input, output, stage)) {
                File.WriteAllText(stage, "successful replacement");
                Call(transaction.GetType(), transaction, "Publish");
            }
            Equal("successful replacement", File.ReadAllText(output));
            File.Delete(output);
            using (IDisposable transaction = (IDisposable)New("youtube_dl_gui.ConversionOutput", input, output, stage)) {
                File.WriteAllText(stage, "successful new file");
                Call(transaction.GetType(), transaction, "Publish");
            }
            Equal("successful new file", File.ReadAllText(output));
            Equal("input bytes", File.ReadAllText(input));
            Equal(2, Directory.GetFiles(root).Length);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void RunRepairWave10Tests() {
        Test("C45.ConversionPublicationPreservesInputAndExistingOutput", ConversionPublicationPreservesInputAndExistingOutput);
        Test("C43_C44.GifPublicationPreservesInputAndDestinations", GifPublicationPreservesInputAndDestinations);
        Test("CURRENT_O006.MiscProcessCloseCancelsOwnedTree", MiscProcessCloseCancelsOwnedTree);
        Test("CURRENT_O036.MiscProcessStartFailureIsContained", MiscProcessStartFailureIsContained);
        RunRepairWave11Tests();
    }
}
