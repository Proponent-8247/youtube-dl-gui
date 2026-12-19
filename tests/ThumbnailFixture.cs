using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
internal static class ThumbnailFixture {
    private static void WriteFixtureIdentity(string path) {
        // Keep the temporary component short for deeply nested fixture roots.
        string temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetRandomFileName());
        bool owned = false;
        try {
            using (Process current = Process.GetCurrentProcess())
            using (FileStream stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                owned = true;
                string image = System.Reflection.Assembly.GetExecutingAssembly().Location;
                using (StreamWriter writer = new StreamWriter(stream))
                    writer.Write(current.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" +
                        current.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + image);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
            owned = false;
        }
        catch (Exception ex) {
            Console.Error.WriteLine("Fixture identity publication failed: " + ex);
            throw;
        }
        finally { if (owned && File.Exists(temp)) File.Delete(temp); }
    }

    [STAThread]
    private static int Main(string[] args) {
        if (args.Length == 2 && args[0] == "--log-probe") {
            var app = System.Reflection.Assembly.LoadFrom(args[1]);
            var infoType = app.GetType("murrty.logging.ExceptionInfo", true);
            var info = infoType.GetConstructor(new[] { typeof(Exception) }).Invoke(new object[] { new InvalidOperationException("audit-log-fixture") });
            infoType.GetProperty("ExceptionTime").SetValue(info, new DateTime(2026, 1, 2, 3, 4, 5), null);
            var log = app.GetType("murrty.logging.Log", true);
            log.GetProperty("AllowWritingToFile").SetValue(null, true, null);
            var write = log.GetMethod("WriteToFile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            write.Invoke(null, new[] { info });
            if (app.GetName().Name.Equals("youtube-dl-gui", StringComparison.OrdinalIgnoreCase)) {
                var latest = infoType.GetConstructor(new[] { typeof(Exception) }).Invoke(new object[] { new InvalidOperationException("audit-log-latest") });
                write.Invoke(null, new[] { latest });
                log.GetProperty("AllowWritingToFile").SetValue(null, false, null);
                write.Invoke(null, new[] { info });
            }
            Console.Write("written");
            return 0;
        }
        if (args.Length == 2 && args[0] == "--url-probe") {
            var app = System.Reflection.Assembly.LoadFrom(args[1]);
            var method = app.GetType("youtube_dl_gui.DownloadHelper", true).GetMethod("SupportedDownloadLink");
            Console.Write(method.Invoke(null, new object[] { new string('a', 100000) }));
            return 0;
        }
        string pid = Environment.GetEnvironmentVariable("YTDL_AUDIT_PID_FILE");
        string gifMode = Environment.GetEnvironmentVariable("YTDL_AUDIT_GIF_MODE");
        if (!string.IsNullOrEmpty(gifMode)) {
            if (Array.IndexOf(args, "-version") >= 0) {
                if (gifMode == "probe-hold") {
                    WriteFixtureIdentity(pid);
                    Thread.Sleep(Timeout.Infinite);
                }
                Console.Write("ImageMagick fixture");
                return 0;
            }
            if (Array.IndexOf(args, "-vf") >= 0) {
                File.WriteAllText("outframes001.png", "frame fixture");
                if (gifMode == "late-output")
                    File.WriteAllText(Environment.GetEnvironmentVariable("YTDL_AUDIT_GIF_OUTPUT"), "late sentinel");
                return 0;
            }
            if (Array.IndexOf(args, "-delay") >= 0) {
                File.WriteAllText(args[args.Length - 1], "GIF fixture");
                return gifMode == "fail" ? 9 : 0;
            }
            return 10;
        }
        if (Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE") == "conversion-publish") {
            int source = Array.IndexOf(args, "-i") + 1;
            if (source == 0 || source >= args.Length || !File.Exists(args[source])) return 3;
            File.WriteAllText(args[args.Length - 1], "converted fixture");
            return 0;
        }
        if (Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE") == "conversion-launch-probe") {
            if (string.IsNullOrEmpty(pid)) return 2;
            string temporary = pid + ".tmp";
            File.WriteAllText(temporary, string.Join("\n", args));
            File.Move(temporary, pid);
            return 0;
        }
        if (Array.IndexOf(args, "--simulate") >= 0 && Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE") == "flood") {
            WriteFixtureIdentity(pid);
            Thread errors = new Thread(() => {
                for (int i = 0; i < 2000; i++) { Console.Error.WriteLine("audit stress stderr " + i); Thread.Sleep(1); }
            });
            errors.IsBackground = true;
            errors.Start();
            for (int i = 0; i < 2000; i++) {
                Console.WriteLine(i % 3 == 0 ? "[download] 12.5% of 10MiB at 1MiB/s ETA 00:10" : "audit stress stdout " + i);
                Thread.Sleep(1);
            }
            errors.Join();
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        if (args.Length != 0 && args[0] == "--tool-hold") {
            WriteFixtureIdentity(pid + ".child");
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        if (Array.IndexOf(args, "-version") >= 0) {
            if (string.IsNullOrEmpty(pid)) return 2;
            WriteFixtureIdentity(pid);
            if (Environment.GetEnvironmentVariable("YTDL_AUDIT_TOOL_MODE") == "large") {
                Console.Write(new string('x', 50000));
                Console.Write("ImageMagick fixture");
                return 0;
            }
            Thread.Sleep(250);
            using (Process child = Process.Start(new ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location, "--tool-hold") {
                UseShellExecute = false, CreateNoWindow = true
            })) {
                Thread.Sleep(250);
                Console.Write("ImageMagick fixture");
            }
            return 0;
        }
        string record = Environment.GetEnvironmentVariable("YTDL_AUDIT_THUMB_INPUT");
        int input = Array.IndexOf(args, "-i") + 1;
        if (string.IsNullOrEmpty(pid) || string.IsNullOrEmpty(record) || input == 0 || input >= args.Length) return 2;
        if (args[input] == "pipe:0") {
            string output = args[args.Length - 1];
            File.WriteAllText(record, output);
            WriteFixtureIdentity(pid);
            if (Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE") == "thumbnail-normalize") {
                using (Stream stream = Console.OpenStandardInput())
                using (FileStream file = File.Create(output))
                    stream.CopyTo(file);
                return 0;
            }
            if (Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE") == "thumbnail-oversized-output") {
                using (Stream stream = Console.OpenStandardInput()) stream.CopyTo(Stream.Null);
                // PNG header claiming a huge frame; no need to allocate the frame.
                byte[] png = { 137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82,
                    0,1,0,0,0,1,0,0,8,2,0,0,0,0,0,0,0 };
                File.WriteAllBytes(output, png);
                return 0;
            }
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        File.WriteAllText(record, args[input]);
        WriteFixtureIdentity(pid);
        if (Environment.GetEnvironmentVariable("YTDL_AUDIT_PROVIDER_MODE") == "thumbnail-normalize") {
            if (args.Length < 2) return 3;
            string output = args[args.Length - 1];
            File.Copy(args[input], output, true);
            return 0;
        }
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }
}
