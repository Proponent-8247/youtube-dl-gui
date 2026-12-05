"""Real Git and ZIP fixtures for the independent package verifier."""
import io
import json
from pathlib import Path
import stat
import struct
import subprocess
import tempfile
import unittest
import warnings
import zipfile

import verify_release as v


def pack(files, inner=False, extra=None):
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, 'w', compression=zipfile.ZIP_DEFLATED) as archive:
        for name, data in sorted(files.items()):
            info = zipfile.ZipInfo(name, (2000, 1, 1, 0, 0, 0) if inner else (2026, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            archive.writestr(info, data)
        if extra is not None:
            with warnings.catch_warnings():
                warnings.simplefilter('ignore', UserWarning)
                archive.writestr(extra[0], extra[1])
    raw = bytearray(buffer.getvalue())
    if inner:
        # Python's ZIP writer inserts permissions when zero; .NET sets zero.
        end = raw.rfind(b'PK\x05\x06')
        pos = struct.unpack_from('<I', raw, end + 16)[0]
        while raw[pos:pos + 4] == b'PK\x01\x02':
            struct.pack_into('<I', raw, pos + 38, 0)
            pos += 46 + sum(struct.unpack_from('<HHH', raw, pos + 28))
    return bytes(raw)


class ReleaseVerificationTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.work = self.root / 'work'
        self.work.mkdir()
        self.mirror = self.root / 'mirror.git'
        self.artifact = self.root / 'artifact.zip'
        self.git('init', '-q')
        self.git('config', 'user.name', 'Fixture')
        self.git('config', 'user.email', 'fixture@example.invalid')
        self.notes = 'Release-notes-3.3.0-2.md'
        self.source = {'lang/English.ini': b'key=value\r\n', 'lang/Simplified Chinese.ini': b'x=y\n',
                       self.notes: b'# Release notes\n'}
        for name, data in self.source.items():
            path = self.work / (name.replace('lang/', 'Languages/', 1) if name.startswith('lang/')
                                else 'release-notes/3.3.0-2.md')
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
        self.git('add', '-A')
        self.git('commit', '-qm', 'reviewed candidate')
        self.commit = self.git('rev-parse', 'HEAD').decode().strip()
        self.git('clone', '-q', '--bare', str(self.work), str(self.mirror))
        self.payload = dict(self.source)
        self.payload[v.EXE] = b'MZ synthetic fixture only'
        self.payload[v.INNER] = pack({k: d for k, d in self.payload.items() if k.startswith('lang/') or k == v.EXE}, inner=True)

    def git(self, *args):
        return subprocess.check_output(['git', '-C', str(self.work), *args])

    def make(self, payload=None, mutate=None, extra=None):
        files = dict(self.payload if payload is None else payload)
        hashes = 'exe sha256: ' + v.sha256(files[v.EXE]) + '\nzip sha256: ' + v.sha256(files[v.INNER])
        files['Release-hashes.md'] = (hashes.upper().replace('EXE SHA256:', 'exe sha256:').replace('ZIP SHA256:', 'zip sha256:') + '\r\n').encode()
        files['Release-body.md'] = self.source[self.notes].rstrip() + b'\n\n' + hashes.encode() + b'\n'
        manifest = {'commit': self.commit, 'version': '3.3.0-2', 'exe_sha256': v.sha256(files[v.EXE]),
                    'zip_sha256': v.sha256(files[v.INNER]), 'artifacts': [
                        {'path': k, 'bytes': len(d), 'sha256': v.sha256(d)} for k, d in files.items()]}
        if mutate:
            mutate(manifest, files)
        files[v.MANIFEST] = json.dumps(manifest).encode()
        self.artifact.write_bytes(pack(files, extra=extra))

    def verify(self):
        return v.verify(self.mirror, self.commit, '3.3.0-2', self.artifact)

    def test_valid(self):
        self.make()
        receipt = self.verify()
        self.assertEqual('package-verified', receipt['status'])
        self.assertFalse(receipt['runtime_attestation'])
        self.assertFalse(receipt['publication_performed'])
        self.assertEqual(v.sha256(self.artifact.read_bytes()), receipt['artifact_sha256'])

    def test_self_consistent_modified_locale_rejected(self):
        p = dict(self.payload)
        p['lang/English.ini'] = b'changed'
        p[v.INNER] = pack({k: d for k, d in p.items() if k.startswith('lang/') or k == v.EXE}, inner=True)
        self.make(p)
        with self.assertRaisesRegex(ValueError, 'source bytes'):
            self.verify()

    def test_self_consistent_modified_notes_rejected(self):
        p = dict(self.payload)
        p[self.notes] = b'changed'
        self.make(p)
        with self.assertRaisesRegex(ValueError, 'source bytes'):
            self.verify()

    def test_inner_bytes_drift_rejected(self):
        p = dict(self.payload)
        inner = {k: d for k, d in p.items() if k.startswith('lang/') or k == v.EXE}
        inner[v.EXE] = b'different executable'
        p[v.INNER] = pack(inner, inner=True)
        self.make(p)
        with self.assertRaisesRegex(ValueError, 'Inner and outer'):
            self.verify()

    def test_metadata_drift_rejected(self):
        p = dict(self.payload)
        p[v.INNER] = pack({k: d for k, d in p.items() if k.startswith('lang/') or k == v.EXE})
        self.make(p)
        with self.assertRaisesRegex(ValueError, 'Inner ZIP metadata'):
            self.verify()

    def test_duplicate_extra_traversal_and_alias_rejected(self):
        for name in (v.EXE, '../outside', 'lang/english.ini', 'unapproved.txt'):
            with self.subTest(name=name):
                self.make(extra=(name, b'extra'))
                with self.assertRaises(ValueError):
                    self.verify()

    def test_manifest_wrong_commit_digest_duplicate_and_body_rejected(self):
        for mutate in (lambda m, f: m.update(commit='0' * 40),
                       lambda m, f: m['artifacts'][0].update(sha256='0' * 64),
                       lambda m, f: m['artifacts'].__setitem__(1, m['artifacts'][0]),
                       lambda m, f: f.update({'Release-body.md': b'forged body'})):
            with self.subTest(mutate=mutate):
                self.make(mutate=mutate)
                with self.assertRaises(ValueError):
                    self.verify()

    def test_symlink_rejected(self):
        self.make()
        with zipfile.ZipFile(self.artifact) as a:
            raw = bytearray(self.artifact.read_bytes())
            end = raw.rfind(b'PK\x05\x06')
            pos = struct.unpack_from('<I', raw, end + 16)[0]
            struct.pack_into('<I', raw, pos + 38, (stat.S_IFLNK | 0o777) << 16)
        self.artifact.write_bytes(raw)
        with self.assertRaisesRegex(ValueError, 'Nonordinary'):
            self.verify()

    def test_resource_bound_and_wrong_ref(self):
        self.make()
        original = v.MAX_ENTRY
        try:
            v.MAX_ENTRY = 5
            with self.assertRaisesRegex(ValueError, 'Oversized'):
                self.verify()
        finally:
            v.MAX_ENTRY = original
        with self.assertRaisesRegex(ValueError, 'exact commit'):
            v.verify(self.mirror, 'HEAD', '3.3.0-2', self.artifact)


if __name__ == '__main__':
    unittest.main()
