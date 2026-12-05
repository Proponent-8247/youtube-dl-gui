"""Real Git-object tests; no candidate checkout or build in the verifier."""
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


TOOL = Path(__file__).resolve().parents[1] / "tools" / "Verify-AuditTrustRoot.py"


class TrustRootTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.work = Path(self.temp.name) / "work"
        self.bare = Path(self.temp.name) / "mirror.git"
        self.work.mkdir()
        self.git(self.work, "init", "-q")
        self.git(self.work, "config", "user.email", "fixture@example.invalid")
        self.git(self.work, "config", "user.name", "Fixture")
        for path in (".github/workflows/verify.yml", "tools/runner.ps1", "tests/test.cs", "tests/control.cs", "app.cs"):
            self.write(path, "original\n")
        self.trusted = self.commit("reviewed trust root")
        self.git(self.work, "clone", "-q", "--bare", str(self.work), str(self.bare))

    def git(self, repo, *args):
        return subprocess.check_output(["git", "-C", str(repo), *args], text=True).strip()

    def write(self, path, content):
        target = self.work / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content, encoding="utf-8")

    def commit(self, message):
        self.git(self.work, "add", "-A")
        self.git(self.work, "commit", "-qm", message)
        return self.git(self.work, "rev-parse", "HEAD")

    def candidate(self, path, content="changed\n"):
        self.write(path, content)
        return self.commit("candidate change")

    def verify(self, candidate, trusted=None, repo=None):
        self.git(self.bare, "fetch", "-q", str(self.work), "HEAD")
        result = subprocess.run([sys.executable, str(TOOL), "--repo", str(repo or self.bare),
                                 "--trusted-sha", trusted or self.trusted,
                                 "--candidate-sha", candidate], capture_output=True, text=True)
        return result.returncode, json.loads(result.stdout)

    def test_ordinary_source_passes(self):
        code, receipt = self.verify(self.candidate("app.cs"))
        self.assertEqual(0, code)
        self.assertEqual("policy-match", receipt["status"])
        self.assertFalse(receipt["attestation"])
        self.assertEqual(receipt["trusted_policy_sha256"], receipt["candidate_policy_sha256"])

    def test_each_policy_class_rejects(self):
        for path in (".github/workflows/verify.yml", "tools/runner.ps1", "tests/test.cs",
                     "Directory.Build.targets", ".gitattributes", "nested/NuGet.config"):
            with self.subTest(path=path):
                self.git(self.work, "reset", "--hard", self.trusted)
                code, receipt = self.verify(self.candidate(path))
                self.assertEqual(1, code)
                self.assertIn(path, receipt["changed_policy_paths"])

    def test_added_and_deleted_test_reject(self):
        code, receipt = self.verify(self.candidate("tests/unreviewed.cs"))
        self.assertEqual(1, code)
        self.assertIn("tests/unreviewed.cs", receipt["changed_policy_paths"])
        self.git(self.work, "reset", "--hard", self.trusted)
        (self.work / "tests/test.cs").unlink()
        code, receipt = self.verify(self.commit("remove reviewed test"))
        self.assertEqual(1, code)
        self.assertIn("tests/test.cs", receipt["changed_policy_paths"])

    def test_missing_policy_directory_rejects(self):
        for path in (self.work / "tests").iterdir():
            path.unlink()
        code, receipt = self.verify(self.commit("remove policy directory"))
        self.assertEqual(1, code)
        self.assertIn("Missing ordinary policy directory: tests", receipt["reason"])

    def test_promoted_policy_may_verify_later_candidate(self):
        promoted = self.candidate("tools/runner.ps1")
        code, receipt = self.verify(self.candidate("app.cs"), trusted=promoted)
        self.assertEqual(0, code)
        self.assertEqual(promoted, receipt["trusted_sha"])

    def test_abbreviation_ref_and_nonbare_reject(self):
        candidate = self.candidate("app.cs")
        for value in ("HEAD", candidate[:8]):
            code, receipt = self.verify(value)
            self.assertEqual(1, code)
            self.assertIn("40-hex", receipt["reason"])
        code, receipt = self.verify(candidate, repo=self.work)
        self.assertEqual(1, code)
        self.assertIn("bare", receipt["reason"])

    def test_unrelated_history_rejects(self):
        candidate = self.candidate("app.cs")
        tree = self.git(self.work, "rev-parse", candidate + "^{tree}")
        unrelated = self.git(self.work, "commit-tree", tree, "-m", "unrelated")
        self.git(self.work, "update-ref", "refs/heads/unrelated", unrelated)
        self.git(self.bare, "fetch", "-q", str(self.work), "refs/heads/unrelated")
        code, receipt = self.verify(unrelated)
        self.assertEqual(1, code)
        self.assertIn("descend", receipt["reason"])

    def test_replace_ref_cannot_hide_policy_mutation(self):
        candidate = self.candidate("tools/runner.ps1")
        self.git(self.bare, "fetch", "-q", str(self.work), "HEAD")
        self.git(self.bare, "replace", candidate, self.trusted)
        code, receipt = self.verify(candidate)
        self.assertEqual(1, code)
        self.assertIn("tools/runner.ps1", receipt["changed_policy_paths"])

    @unittest.skipIf(os.name == "nt", "POSIX permits Windows-incompatible path aliases")
    def test_case_alias_rejects(self):
        code, receipt = self.verify(self.candidate("Tools/runner.ps1"))
        self.assertEqual(1, code)
        self.assertIn("Windows policy path", receipt["reason"])

    @unittest.skipIf(os.name == "nt", "Windows symlink creation may require elevated rights")
    def test_symlink_rejects(self):
        path = self.work / "tools/runner.ps1"
        path.unlink()
        path.symlink_to("../app.cs")
        code, receipt = self.verify(self.commit("symlink policy file"))
        self.assertEqual(1, code)
        self.assertIn("not a regular file", receipt["reason"])


if __name__ == "__main__":
    unittest.main()
