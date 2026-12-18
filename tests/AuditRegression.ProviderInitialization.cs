using System;
using System.IO;
using System.Text;

internal static partial class AuditRegression {
    private static void ProviderDiscoveryUsesFullyInitializedPersistedType() {
        string app = App.Location;
        string fixture = Path.Combine(Path.GetTempPath(), "audit-provider-init-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        try {
            string probeSource = Path.Combine(fixture, "ProviderInitProbe.cs");
            string probeExe = Path.Combine(fixture, "ProviderInitProbe.exe");
            const string source = @"
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
class ProviderInitProbe {
  static BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
  static string[] names = { ""yt-dlp.exe"", ""yt-dlp-nightly.exe"", ""youtube-dl.exe"", ""youtube-dl-nightly.exe"" };
  static void Check(Type verification, Type downloads, int expected) {
      string expectedPath = Path.Combine(Environment.CurrentDirectory, names[expected]);
      string discovered = (string)verification.GetProperty(""YoutubeDlPath"", flags).GetValue(null, null);
      int type = (int)downloads.GetProperty(""YtdlType"", flags).GetValue(null, null);
      string version = (string)verification.GetProperty(""YoutubeDlVersion"", flags).GetValue(null, null);
      string expectedVersion = FileVersionInfo.GetVersionInfo(expectedPath).FileVersion;
      bool available = (bool)verification.GetProperty(""YoutubeDlAvailable"", flags).GetValue(null, null);
      string managed = (string)verification.GetMethod(""GetManagedYoutubeDlUpdatePath"", flags, null, Type.EmptyTypes, null).Invoke(null, null);
      if (type != expected || !available || !String.Equals(expectedPath, discovered, StringComparison.OrdinalIgnoreCase)
          || version != expectedVersion || !String.Equals(expectedPath, managed, StringComparison.OrdinalIgnoreCase)) {
        throw new Exception(""STALE_PROVIDER requested="" + expected + "", type="" + type + "", path="" + discovered + "", version="" + version + "", managed="" + managed);
      }
      // Execute the actual selected PE, not a simulated pathname.
      using (Process process = Process.Start(new ProcessStartInfo(discovered, ""--audit-provider-identity"") {
          UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
      })) {
        if (!process.WaitForExit(5000)) { try { process.Kill(); } catch {} throw new Exception(""Provider fixture timed out""); }
        string output = process.StandardOutput.ReadToEnd().Trim();
        if (process.ExitCode != 0 || output != names[expected] + ""|"" + expectedVersion)
            throw new Exception(""WRONG_EXECUTABLE "" + output);
      }
  }
  static int Main(string[] args) {
    try {
      Assembly app = Assembly.LoadFrom(args[0]);
      Type verification = app.GetType(""youtube_dl_gui.Verification"", true);
      Type downloads = app.GetType(""youtube_dl_gui.Downloads"", true);
      int expected = int.Parse(args[1]);
      // Exercise both original startup ordering and reversed CLR initialization.
      if (args[2] == ""configuration-first"")
          downloads.GetProperty(""YtdlType"", flags).GetValue(null, null);
      Check(verification, downloads, expected);
      int changed = (expected + 1) % names.Length;
      downloads.GetProperty(""YtdlType"", flags).SetValue(null, changed, null);
      Check(verification, downloads, changed);
      Console.WriteLine(""PROVIDER_DISCOVERY_OK"");
      return 0;
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); return 5; }
  }
}
";
            File.WriteAllText(probeSource, source, new UTF8Encoding(false));
            string windir = Environment.GetEnvironmentVariable("WINDIR") ?? @"C:\Windows";
            string csc = Path.Combine(windir, "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
            if (!File.Exists(csc)) csc = Path.Combine(windir, "Microsoft.NET", "Framework", "v4.0.30319", "csc.exe");
            Require(File.Exists(csc), "Windows C# compiler unavailable for fresh-process provider test");
            int compiled;
            string result = GuardRunCli(csc, "/nologo /target:exe /out:\"" + probeExe + "\" \"" + probeSource + "\"", fixture, out compiled);
            Require(compiled == 0, "Fresh provider probe compilation failed: " + result);
            string[] names = { "yt-dlp.exe", "yt-dlp-nightly.exe", "youtube-dl.exe", "youtube-dl-nightly.exe" };
            string providerSource = Path.Combine(fixture, "ProviderIdentity.cs");
            for (int index = 0; index < names.Length; index++) {
                string fixtureSource = @"using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
[assembly: AssemblyFileVersion(""1.2.3." + index + @""")]
class Identity {
  static int Main(string[] args) {
    if (args.Length != 1 || args[0] != ""--audit-provider-identity"") return 7;
    string path = Assembly.GetExecutingAssembly().Location;
    Console.WriteLine(Path.GetFileName(path) + ""|"" + FileVersionInfo.GetVersionInfo(path).FileVersion);
    return 0;
  }
}";
                File.WriteAllText(providerSource, fixtureSource, new UTF8Encoding(false));
                result = GuardRunCli(csc, "/nologo /target:exe /out:\"" + Path.Combine(fixture, names[index]) + "\" \"" + providerSource + "\"", fixture, out compiled);
                Require(compiled == 0, "Versioned provider fixture compilation failed: " + result);
            }
            foreach (int configured in new[] { 0, 1, 2, 3, 999 }) {
                foreach (string order in new[] { "verification-first", "configuration-first" }) {
                    // Each case uses a fresh CLR and a private INI. No live tool
                    // executables or application installation files are touched.
                    File.WriteAllText(Path.Combine(fixture, "youtube-dl-gui.ini"),
                        "[Downloads]\r\nYtdlType=" + configured + "\r\n[General]\r\nUseStaticYtdl=False\r\n",
                        new UTF8Encoding(false));
                    int expected = configured >= 0 && configured <= 3 ? configured : 0;
                    int exit;
                    string output = GuardRunCli(probeExe, "\"" + app + "\" " + expected + " " + order, fixture, out exit);
                    Require(exit == 0 && output.Contains("PROVIDER_DISCOVERY_OK"),
                        "Fresh-process provider discovery was stale for " + configured + "/" + order + ": " + output);
                }
            }
        }
        finally { try { Directory.Delete(fixture, true); } catch { } }
    }
}
