"""Real Git and detached-signature tests using ephemeral, nonproduction keys."""
import hashlib
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


TOOLS = Path(__file__).resolve().parents[1] / "tools"


class PromotionTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.temp.cleanup)
        cls.root = Path(cls.temp.name)
        cls.gpg_home = cls.root / "gpg"
        cls.gpg_home.mkdir(mode=0o700)
        cls.addClassCleanup(lambda: subprocess.run(
            ["gpgconf", "--homedir", str(cls.gpg_home), "--kill", "gpg-agent"],
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False))
        cls.gpg = ["gpg", "--homedir", str(cls.gpg_home), "--batch", "--yes"]
        for name in ("Independent reviewer <reviewer@example.invalid>", "Other reviewer <other@example.invalid>"):
            subprocess.run(cls.gpg + ["--pinentry-mode", "loopback", "--passphrase", "",
                                      "--quick-generate-key", name, "ed25519", "sign", "0"],
                           check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        cls.fingerprints = [line.split(":")[9] for line in subprocess.check_output(
            cls.gpg + ["--with-colons", "--list-keys"], text=True).splitlines() if line.startswith("fpr:")]
        cls.keyring = cls.root / "reviewers.gpg"
        cls.keyring.write_bytes(subprocess.check_output(cls.gpg + ["--export"]))

    def setUp(self):
        temp = tempfile.TemporaryDirectory(dir=self.root)
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)
        self.work = self.folder / "work"
        self.bare = self.folder / "mirror.git"
        self.work.mkdir()
        self.git(self.work, "init", "-q")
        self.git(self.work, "config", "user.email", "fixture@example.invalid")
        self.git(self.work, "config", "user.name", "Fixture")
        for name in (".github/workflows/verify.yml", "tools/guard.py", "tests/oracle.cs", "app.cs"):
            p = self.work / name
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text("reviewed\n", encoding="utf-8")
        self.trusted = self.commit("reviewed baseline")
        (self.work / "app.cs").write_text("candidate\n", encoding="utf-8")
        self.candidate = self.commit("ordinary repair")
        self.git(self.work, "clone", "-q", "--bare", str(self.work), str(self.bare))
        result = subprocess.check_output([sys.executable, "-I", str(TOOLS / "Verify-AuditTrustRoot.py"),
                                          "--repo", str(self.bare), "--trusted-sha", self.trusted,
                                          "--candidate-sha", self.candidate], text=True)
        self.evidence = self.folder / "independent-evidence.zip"
        self.evidence.write_bytes(b"fixture independent evidence")
        self.receipt = self.folder / "approval.json"
        self.signature = self.folder / "approval.sig"
        self.approval = {"schema": 1, "decision": "approved", "repository": "Proponent-8247/youtube-dl-gui",
                         "target_ref": "refs/heads/remediation/whole-repo-20261016", "expected_head": self.trusted,
                         "candidate_sha": self.candidate, "trusted_policy_sha": self.trusted,
                         "trusted_policy_sha256": json.loads(result)["trusted_policy_sha256"],
                         "verifier_sha": self.trusted, "evidence_sha256": hashlib.sha256(self.evidence.read_bytes()).hexdigest()}

    def git(self, repo, *args):
        return subprocess.check_output(["git", "-C", str(repo), *args], text=True).strip()

    def commit(self, message):
        self.git(self.work, "add", "-A")
        self.git(self.work, "commit", "-qm", message)
        return self.git(self.work, "rev-parse", "HEAD")

    def sign(self, signer=0, raw=None):
        self.receipt.write_bytes(raw if raw is not None else json.dumps(self.approval).encode("utf-8"))
        subprocess.run(self.gpg + ["--pinentry-mode", "loopback", "--passphrase", "", "--local-user",
                                  self.fingerprints[signer], "--digest-algo", "SHA256", "--output",
                                  str(self.signature), "--detach-sign", str(self.receipt)], check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    def verify(self, **overrides):
        args = {"repo": str(self.bare), "receipt": str(self.receipt), "signature": str(self.signature),
                "keyring": str(self.keyring), "signer": self.fingerprints[0], "evidence": str(self.evidence),
                "trusted-sha": self.trusted, "verifier-sha": self.trusted, "candidate-sha": self.candidate,
                "live-head": self.trusted, "target-ref": self.approval["target_ref"]}
        args.update(overrides)
        command = [sys.executable, "-I", str(TOOLS / "Verify-AuditPromotion.py")]
        for key, value in args.items():
            command.extend(["--" + key, value])
        result = subprocess.run(command, capture_output=True, text=True)
        return result.returncode, json.loads(result.stdout)

    def assert_rejected(self, text, **overrides):
        code, result = self.verify(**overrides)
        self.assertEqual(1, code)
        self.assertIn(text, result["reason"])
        self.assertFalse(result["publication_performed"])

    def test_valid_exact_approval(self):
        self.sign()
        code, result = self.verify()
        self.assertEqual(0, code)
        self.assertEqual("approval-verified", result["status"])
        self.assertFalse(result["publication_performed"])

    def test_tampered_receipt_rejects(self):
        self.sign()
        self.receipt.write_bytes(self.receipt.read_bytes() + b" ")
        self.assert_rejected("signature")

    def test_other_known_key_is_not_pinned_signer(self):
        self.sign(signer=1)
        self.assert_rejected("pinned reviewer fingerprint")

    def test_stale_head_wrong_ref_and_wrong_verifier(self):
        self.sign()
        self.assert_rejected("expected_head", **{"live-head": self.candidate})
        self.assert_rejected("target_ref", **{"target-ref": "refs/heads/master"})
        self.assert_rejected("verifier_sha", **{"verifier-sha": self.candidate})

    def test_modified_evidence_rejects(self):
        self.sign()
        self.evidence.write_bytes(b"different evidence")
        self.assert_rejected("SHA-256 mismatch")

    def test_even_signed_duplicate_fields_reject(self):
        raw = json.dumps(self.approval).encode("utf-8")[:-1] + b',"decision":"approved"}'
        self.sign(raw=raw)
        self.assert_rejected("Duplicate approval field")

    def test_policy_mutation_rejects_even_with_signature(self):
        (self.work / "tools/guard.py").write_text("weakened", encoding="utf-8")
        self.candidate = self.commit("mutate policy")
        self.git(self.bare, "fetch", "-q", str(self.work), "HEAD")
        self.approval["candidate_sha"] = self.candidate
        self.sign()
        self.assert_rejected("policy inventory")

    def test_signed_nonfastforward_rejects(self):
        self.git(self.work, "reset", "--hard", self.trusted)
        (self.work / "app.cs").write_text("diverged branch", encoding="utf-8")
        diverged = self.commit("unrelated change on live branch")
        self.git(self.bare, "fetch", "-q", str(self.work), "HEAD")
        self.approval["expected_head"] = diverged
        self.sign()
        self.assert_rejected("nonempty fast-forward", **{"live-head": diverged})

    def test_noop_cannot_be_promoted(self):
        self.approval["expected_head"] = self.candidate
        self.sign()
        self.assert_rejected("nonempty fast-forward", **{"live-head": self.candidate})


if __name__ == "__main__":
    unittest.main()
