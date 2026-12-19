#nullable enable
namespace youtube_dl_gui;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;

internal static class SensitiveTemp {
    private const string Prefix = "youtube-dl-gui-private-v2-";
    private static readonly Regex OwnedName = new(@"\Ayoutube-dl-gui-private-v2-(\d+)-(\d+)-[a-f0-9]{32}\z", RegexOptions.CultureInvariant);
    private static SecurityIdentifier CurrentUser {
        get {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.User ?? throw new InvalidOperationException("No current Windows user SID.");
        }
    }
    private static readonly SecurityIdentifier SystemUser = new(WellKnownSidType.LocalSystemSid, null);

    private static bool KnownFile(string name) => name is "provider.conf" or "session.log";

    private static bool IsPrivate(FileSystemSecurity security, SecurityIdentifier user) {
        if (!security.AreAccessRulesProtected || !user.Equals(security.GetOwner(typeof(SecurityIdentifier)))) return false;
        bool hasOwner = false;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier))) {
            if (!rule.IdentityReference.Equals(user) && !rule.IdentityReference.Equals(SystemUser)) return false;
            if (rule.IdentityReference.Equals(user) && rule.AccessControlType == AccessControlType.Allow) hasOwner = true;
        }
        return hasOwner;
    }

    internal static string Create(string name, string content) {
        if (!KnownFile(name)) throw new ArgumentException("Unknown private temporary file.", nameof(name));
        SecurityIdentifier user = CurrentUser;
        using Process process = Process.GetCurrentProcess();
        string directory = Path.Combine(Path.GetTempPath(),
            $"{Prefix}{process.Id}-{process.StartTime.ToUniversalTime().Ticks}-{Guid.NewGuid():N}");
        string path = Path.Combine(directory, name);
        DirectorySecurity directorySecurity = new();
        directorySecurity.SetOwner(user);
        directorySecurity.SetAccessRuleProtection(true, false);
        foreach (SecurityIdentifier sid in new[] { user, SystemUser })
            directorySecurity.AddAccessRule(new(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        FileSecurity fileSecurity = new();
        fileSecurity.SetOwner(user);
        fileSecurity.SetAccessRuleProtection(true, false);
        foreach (SecurityIdentifier sid in new[] { user, SystemUser })
            fileSecurity.AddAccessRule(new(sid, FileSystemRights.FullControl, AccessControlType.Allow));

        bool created = false;
        try {
            if (Directory.Exists(directory) || File.Exists(directory))
                throw new IOException("Private temporary directory is already occupied.");
            Directory.CreateDirectory(directory, directorySecurity);
            created = true;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                !IsPrivate(Directory.GetAccessControl(directory), user))
                throw new IOException("Private temporary directory ownership could not be verified.");
            using FileStream file = new(path, FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                4096, FileOptions.None, fileSecurity);
            using StreamWriter writer = new(file, new UTF8Encoding(false));
            writer.Write(content);
            return path;
        }
        catch {
            if (created) TryRemoveDirectory(directory, user);
            throw;
        }
    }

    // Inaccessible processes are not assumed dead. PID reuse is distinguished
    // by the creation time of the process that owns the directory.
    private static bool IsDefinitelyStale(int pid, long started) {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return true; }
        using (process) {
            try {
                _ = process.Handle;
                return process.HasExited || process.StartTime.ToUniversalTime().Ticks != started;
            }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }
    }

    private static bool TryRemoveDirectory(string directory, SecurityIdentifier user) {
        try {
            if (!OwnedName.IsMatch(Path.GetFileName(directory)) ||
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                !IsPrivate(Directory.GetAccessControl(directory), user)) return false;
            // Never recursively remove a directory or accept unknown contents.
            string[] entries = Directory.GetFileSystemEntries(directory);
            if (entries.Length > 1) return false;
            if (entries.Length == 1) {
                string file = entries[0];
                if (!KnownFile(Path.GetFileName(file)) ||
                    (File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                    !IsPrivate(File.GetAccessControl(file), user)) return false;
                using (FileStream guard = new(file, FileMode.Open, FileAccess.Read, FileShare.None)) {
                    if (NativeMethods.GetFileIdentity(guard).LinkCount != 1) return false;
                }
                File.Delete(file);
            }
            Directory.Delete(directory, false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { return false; }
    }

    internal static bool Remove(string path) {
        if (string.IsNullOrEmpty(path) || !KnownFile(Path.GetFileName(path))) return false;
        string? directory = Path.GetDirectoryName(path);
        if (directory is null || !string.Equals(Path.GetDirectoryName(directory),
            Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) return false;
        return TryRemoveDirectory(directory, CurrentUser);
    }

    internal static int Scavenge() {
        int removed = 0;
        SecurityIdentifier user = CurrentUser;
        try {
            foreach (string directory in Directory.EnumerateDirectories(Path.GetTempPath(), Prefix + "*")) {
                Match match = OwnedName.Match(Path.GetFileName(directory));
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out int pid) || pid <= 0 ||
                    !long.TryParse(match.Groups[2].Value, out long started) || started <= 0 ||
                    !IsDefinitelyStale(pid, started)) continue;
                if (TryRemoveDirectory(directory, user)) removed++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
        return removed;
    }
}
