"""Exercise the partial inventory against real disposable Git object stores."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


TOOL = Path(__file__).resolve().parents[1] / "tools" / "Generate-SourceInventory.py"


class InventoryTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.work = self.root / "work"
        self.work.mkdir()
        self.bare = self.root / "mirror.git"
        self.output = self.root / "evidence"
        self.git(self.work, "init", "-q")
        self.git(self.work, "config", "user.email", "fixture@example.invalid")
        self.git(self.work, "config", "user.name", "Fixture")
        self.write("app.csproj", b'<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003"><PropertyGroup><TargetFrameworkVersion>v4.7.2</TargetFrameworkVersion></PropertyGroup><ItemGroup><Reference Include="System.Windows.Forms"/><PackageReference Include="Example" Version="1.2.3"/><ProjectReference Include="Other.csproj"/></ItemGroup><Import Project="Example.targets"/></Project>')
        self.write("lib/helper.exe", b"MZ\x00\x01fixture")
        self.write(".github/workflows/build.yml", b"steps:\n  - uses: actions/checkout@1111111111111111111111111111111111111111\n  - uses: example/action@main\n")
        self.sha = self.commit()
        self.git(self.work, "clone", "-q", "--bare", str(self.work), str(self.bare))

    def git(self, repo, *args):
        return subprocess.check_output(["git", "-C", str(repo), *args], text=True).strip()

    def write(self, path, content):
        target = self.work / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(content)

    def commit(self):
        self.git(self.work, "add", "-A")
        self.git(self.work, "commit", "-qm", "fixture")
        return self.git(self.work, "rev-parse", "HEAD")

    def run_inventory(self, sha=None, repo=None):
        return subprocess.run([sys.executable, "-I", str(TOOL), "--repo", str(repo or self.bare),
                               "--sha", sha or self.sha, "--output-directory", str(self.output), "-troubleshoot"],
                              capture_output=True, text=True)

    def test_real_input_inventory_and_partial_sbom(self):
        result = self.run_inventory()
        self.assertEqual(0, result.returncode, result.stderr)
        report = json.loads((self.output / "source-inventory.json").read_text())
        bom = json.loads((self.output / "source-input-sbom.cdx.json").read_text())
        self.assertEqual(self.sha, report["revision"])
        self.assertEqual(["v4.7.2"], report["projects"][0]["frameworks"])
        self.assertEqual("Example", report["projects"][0]["package_references"][0]["name"])
        self.assertEqual(hashlib.sha256(b"MZ\x00\x01fixture").hexdigest(), report["tracked_binaries"][0]["sha256"])
        self.assertTrue(report["workflow_actions"][0]["immutable_commit_pin"])
        self.assertFalse(report["workflow_actions"][1]["immutable_commit_pin"])
        self.assertFalse(report["vulnerability_scan_performed"])
        self.assertFalse(report["runtime_sbom_complete"])
        self.assertEqual("incomplete", bom["compositions"][0]["aggregate"])
        self.assertTrue(any(c["name"] == "lib/helper.exe" for c in bom["components"]))

    def test_exact_revision_and_determinism(self):
        self.assertEqual(0, self.run_inventory().returncode)
        first = {p.name: p.read_bytes() for p in self.output.iterdir()}
        self.write("app.csproj", b"<Project/>")
        new = self.commit()
        self.git(self.bare, "fetch", "-q", str(self.work), "HEAD")
        self.assertEqual(0, self.run_inventory().returncode)
        self.assertEqual(first, {p.name: p.read_bytes() for p in self.output.iterdir()})
        self.assertEqual(0, self.run_inventory(new).returncode)
        self.assertNotEqual(first["source-inventory.json"], (self.output / "source-inventory.json").read_bytes())

    def test_refs_and_worktrees_reject(self):
        self.assertNotEqual(0, self.run_inventory("HEAD").returncode)
        self.assertNotEqual(0, self.run_inventory(self.sha[:8]).returncode)
        self.assertNotEqual(0, self.run_inventory(repo=self.work).returncode)

    def test_lfs_pointer_not_claimed_as_binary(self):
        self.write("lib/pointer.exe", b"version https://git-lfs.github.com/spec/v1\noid sha256:123\nsize 123\n")
        new = self.commit()
        self.git(self.bare, "fetch", "-q", str(self.work), "HEAD")
        self.assertEqual(0, self.run_inventory(new).returncode)
        report = json.loads((self.output / "source-inventory.json").read_text())
        self.assertEqual(1, len(report["tracked_binaries"]))
        self.assertTrue(any(x["path"] == "lib/pointer.exe" for x in report["unresolved"]))

    def test_dtd_rejected(self):
        self.write("app.csproj", b'<!DOCTYPE Project [<!ENTITY x "expanded">]><Project>&x;</Project>')
        new = self.commit()
        self.git(self.bare, "fetch", "-q", str(self.work), "HEAD")
        result = self.run_inventory(new)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("DTD/entity", result.stderr)

    def test_non_utf8_xml_does_not_bypass_dtd_guard(self):
        self.write("app.csproj", '<!DOCTYPE Project [<!ENTITY x "expanded">]><Project>&x;</Project>'.encode("utf-16"))
        new = self.commit()
        self.git(self.bare, "fetch", "-q", str(self.work), "HEAD")
        self.assertNotEqual(0, self.run_inventory(new).returncode)
        self.assertFalse(self.output.exists())


if __name__ == "__main__":
    unittest.main()
