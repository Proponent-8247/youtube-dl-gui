using System;
using System.IO;
using System.Reflection;
using System.Text;

internal static partial class AuditRegression {
    private static void AuthenticodeTrustChecksWholeSignerChainRevocation() {
        Type verifier = T("youtube_dl_gui.ExecutableTrust");
        object policy = Call(verifier, null, "CreateTrustData", IntPtr.Zero);
        Type type = policy.GetType();
        FieldInfo revocation = type.GetField("fdwRevocationChecks", All);
        FieldInfo provider = type.GetField("dwProvFlags", All);
        Require(revocation != null && provider != null, "WinVerifyTrust revocation policy fields are inaccessible");
        Equal(1U, (uint)revocation.GetValue(policy));
        uint flags = (uint)provider.GetValue(policy);
        const uint chainWithoutRoot = 0x00000080;
        const uint disabled = 0x00000010;
        Require((flags & chainWithoutRoot) == chainWithoutRoot,
            "Signer/certificate-chain revocation is not enabled for Authenticode and catalog signatures");
        Require((flags & disabled) == 0, "Authenticode revocation was explicitly disabled");

        string unsigned = Path.Combine(Path.GetTempPath(), "audit-unsigned-" + Guid.NewGuid().ToString("N") + ".exe");
        try {
            File.Copy(Path.Combine(Path.GetDirectoryName(Self), "ThumbnailFixture.exe"), unsigned);
            Equal("Unsigned", Call(verifier, null, "GetStatus", unsigned).ToString());
            Equal("Invalid", Call(verifier, null, "GetStatus", unsigned + ".missing").ToString());
            File.WriteAllText(unsigned, "NOT-A-PE-FIXTURE", new UTF8Encoding(false));
            Equal("Invalid", Call(verifier, null, "GetStatus", unsigned).ToString());
            string systemExecutable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            Require(File.Exists(systemExecutable), "Windows signed-executable fixture is unavailable");
            // With unavailable CRL/OCSP transport a signed binary must fail closed
            // as Invalid; a fully verified chain may be Valid. Never downgrade an
            // existing signed binary to the unsigned compatibility branch.
            string signedStatus = Call(verifier, null, "GetStatus", systemExecutable).ToString();
            Require(signedStatus == "Valid" || signedStatus == "Invalid",
                "Catalog/embedded signed Windows executable was classified as Unsigned");
        }
        finally { try { File.Delete(unsigned); } catch { } }
    }

    private static void ApplicationSignaturePolicyRequiresIndependentPublisherAndRejectsDowngrade() {
        Type verifier = LoadUpdaterAssembly().GetType("youtube_dl_gui.ExecutableTrust", true);
        Type status = verifier.GetNestedType("SignatureStatus", All);
        object unsigned = Enum.Parse(status, "Unsigned"), valid = Enum.Parse(status, "Valid"),
            invalid = Enum.Parse(status, "Invalid");
        string wanted = new string('a', 64), unexpected = new string('b', 64);
        string[] enrolled = { wanted };
        // Nullable enum reflection accepts the boxed underlying enum.
        Action<bool, object, string, object, string[], bool> check =
            (expected, candidate, fingerprint, installed, pins, legacy) => {
                object[] args = { candidate, fingerprint, installed, pins, legacy, null };
                Equal(expected, Call(verifier, null, "IsApplicationSignatureAllowed", args));
                Require(!string.IsNullOrWhiteSpace((string)args[5]), "No policy decision detail");
            };
        check(true, unsigned, null, unsigned, new string[0], true);
        check(true, unsigned, null, null, new string[0], true);
        check(false, unsigned, null, valid, enrolled, true);
        check(false, unsigned, null, invalid, enrolled, true);
        check(false, unsigned, null, unsigned, enrolled, false);
        check(false, unsigned, wanted, unsigned, enrolled, true);
        check(true, valid, wanted.ToUpperInvariant(), unsigned, enrolled, true);
        check(false, valid, unexpected, unsigned, enrolled, true);
        check(false, valid, wanted, unsigned, new string[0], true);
        check(false, valid, wanted, unsigned, new[] { wanted, "malformed" }, true);
        check(false, valid, null, unsigned, enrolled, true);
        check(false, invalid, wanted, unsigned, enrolled, true);
    }

    private static void ApplicationAuthenticityInspectsExactUnsignedPeAndRejectsMalformedSignatureTable() {
        Type verifier = LoadUpdaterAssembly().GetType("youtube_dl_gui.ExecutableTrust", true);
        string root = Path.Combine(Path.GetTempPath(), "app-authenticity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string live = Path.Combine(root, "old.exe"), staged = Path.Combine(root, "update.part");
        try {
            File.Copy(App.Location, live);
            File.Copy(App.Location, staged);
            string original = FileSha256(staged);
            object[] valid = { staged, live, original, null };
            Equal(true, Call(verifier, null, "VerifyApplicationRelease", valid));
            Require(((string)valid[3]).Contains("publisher not authenticated"), "Legacy assurance mislabeled");
            object[] mismatch = { staged, live, new string('0', 64), null };
            Equal(false, Call(verifier, null, "VerifyApplicationRelease", mismatch));

            // Nonzero, invalid certificate table entries must never downgrade
            // to unsigned, even when a hash of these exact bytes is supplied.
            using (FileStream file = new FileStream(staged, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (BinaryReader reader = new BinaryReader(file, Encoding.UTF8, true))
            using (BinaryWriter writer = new BinaryWriter(file, Encoding.UTF8, true)) {
                file.Position = 0x3C;
                long pe = reader.ReadUInt32();
                long optional = pe + 24;
                file.Position = optional;
                int dirs = reader.ReadUInt16() == 0x10B ? 96 : 112;
                file.Position = optional + dirs + 4 * 8;
                writer.Write(uint.MaxValue);
                writer.Write(16U);
            }
            Equal("Invalid", Call(verifier, null, "GetStatus", staged).ToString());
            object[] malformed = { staged, live, FileSha256(staged), null };
            Equal(false, Call(verifier, null, "VerifyApplicationRelease", malformed));
            File.Copy(live, staged, true);
            File.WriteAllText(live, "corrupt installed file");
            object[] downgrade = { staged, live, FileSha256(staged), null };
            Equal(false, Call(verifier, null, "VerifyApplicationRelease", downgrade));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

}
