using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

internal static partial class AuditRegression {
    private static object Wave14UpdateData(Assembly updater, string fileName, string hash) {
        Type dataType = updater.GetType("youtube_dl_gui_updater.UpdateData", false);
        if (dataType == null) {
            foreach (Type candidate in updater.GetTypes()) {
                if (candidate.Name == "UpdateData") { dataType = candidate; break; }
            }
        }
        Require(dataType != null, "Updater UpdateData type was not found");
        object data = Activator.CreateInstance(dataType);
        Set(dataType, data, "FileName", fileName);
        Set(dataType, data, "UpdateHash", hash);
        Type versionType = updater.GetType("murrty.updater.Version", true);
        Set(dataType, data, "NewVersion", Activator.CreateInstance(versionType, new object[] { (byte)99, (byte)0 }));
        return data;
    }

    private static Form Wave14UpdaterForm(Assembly updater, int expectedProcessId, Process parent) {
        Type formType = updater.GetType("youtube_dl_gui_updater.frmUpdater", true);
        Type handlesType = updater.GetType("youtube_dl_gui_shared.ApplicationHandles", true);
        Form form = (Form)Activator.CreateInstance(formType, true);
        string name = (string)Call(T("youtube_dl_gui_shared.LocalPipe"), null, "NewUpdateName");
        object handles = Activator.CreateInstance(handlesType, All, null,
            new object[] { name, expectedProcessId }, System.Globalization.CultureInfo.InvariantCulture);
        Field(form, "ApplicationData", handles);
        Field(form, "ProgramProcess", parent);
        return form;
    }

    private static void UpdaterCloseCancelsEveryPhase() {
        Assembly updater = LoadUpdaterAssembly();
        Type program = updater.GetType("youtube_dl_gui_updater.Program", true);
        object previous = program.GetProperty("CancelToken", All).GetValue(null, null);
        using (CancellationTokenSource cancellation = new CancellationTokenSource())
        using (Form form = (Form)Activator.CreateInstance(updater.GetType("youtube_dl_gui_updater.frmUpdater", true), true)) {
            try {
                Set(program, null, "CancelToken", cancellation);
                Field(form, "WaitingForApplication", false);
                Call(form.GetType(), form, "OnFormClosing", new FormClosingEventArgs(CloseReason.UserClosing, false));
                Require(cancellation.IsCancellationRequested,
                    "Closing the updater outside the parent-wait phase did not cancel the update operation");
            }
            finally { Set(program, null, "CancelToken", previous); }
        }
    }

    private static void UpdaterUpdateDataIsOneShotAndTargetIsFrozen() {
        Assembly updater = LoadUpdaterAssembly();
        using (Process parent = Process.GetCurrentProcess())
        using (Form form = Wave14UpdaterForm(updater, parent.Id, parent)) {
            string firstHash = new string('a', 64);
            string secondHash = new string('b', 64);
            // Validate the data-freeze operation separately from transport;
            // the real pipe and forged-message rejection are exercised in V011.
            Equal(true, Call(form.GetType(), form, "TryAcceptUpdateData", Wave14UpdateData(updater, "custom.exe", firstHash)));
            object accepted = Field(form, "UpdateData");
            string frozenTarget = (string)Get(accepted, "FileName");
            string frozenHash = (string)Get(accepted, "UpdateHash");
            Equal(firstHash, frozenHash);
            Require(Path.GetFullPath(frozenTarget) == Path.GetFullPath(parent.MainModule.FileName),
                "Updater did not freeze replacement to the expected parent executable: " + frozenTarget);
            Equal(false, Call(form.GetType(), form, "TryAcceptUpdateData", Wave14UpdateData(updater, "other.exe", secondHash)));
            accepted = Field(form, "UpdateData");
            Equal(frozenTarget, Get(accepted, "FileName"));
            Equal(frozenHash, Get(accepted, "UpdateHash"));
        }
    }

    private static void UpdaterRejectsPathLikeAndWrongProcessPackets() {
        Assembly updater = LoadUpdaterAssembly();
        using (Process parent = Process.GetCurrentProcess()) {
            using (Form wrongProcess = Wave14UpdaterForm(updater, int.MaxValue, parent)) {
                Equal(false, Call(wrongProcess.GetType(), wrongProcess, "TryAcceptUpdateData",
                    Wave14UpdateData(updater, "custom.exe", new string('c', 64))));
            }
            using (Form pathLike = Wave14UpdaterForm(updater, parent.Id, parent)) {
                foreach (string name in new[] { "..\\other.exe", "C:\\temp\\other.exe", "nested/other.exe" })
                    Equal(false, Call(pathLike.GetType(), pathLike, "TryAcceptUpdateData",
                        Wave14UpdateData(updater, name, new string('d', 64))));
                Equal(false, Call(pathLike.GetType(), pathLike, "TryAcceptUpdateData",
                    Wave14UpdateData(updater, "valid.exe", "not-a-hash")));
                Equal(false, Field(pathLike, "UpdateDataAccepted"));
            }
        }
    }

    private static void RunRepairWave14Tests() {
        Test("CURRENT_O011.UpdaterCloseCancelsEveryPhase", UpdaterCloseCancelsEveryPhase);
        Test("CURRENT_O021.UpdaterUpdateDataIsOneShotAndTargetIsFrozen", UpdaterUpdateDataIsOneShotAndTargetIsFrozen);
        Test("CURRENT_O021.UpdaterRejectsPathLikeAndWrongProcessPackets", UpdaterRejectsPathLikeAndWrongProcessPackets);
        RunRepairWave15Tests();
    }
}
