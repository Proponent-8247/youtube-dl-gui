"""Exercise the exact advertised old-OID and receive-pack race checks locally."""
from pathlib import Path
import subprocess
import shlex
import tempfile
import unittest

import publish_approved as p


class ExactPushTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        root = Path(folder.name)
        self.work = root / 'work'
        self.work.mkdir()
        self.remote = root / 'remote.git'
        self.mirror = root / 'mirror.git'
        self.ref = 'refs/heads/remediation/fixture'
        self.git(self.work, 'init', '-q')
        self.git(self.work, 'config', 'user.name', 'Fixture')
        self.git(self.work, 'config', 'user.email', 'fixture@example.invalid')
        self.old = self.commit('baseline')
        self.middle = self.commit('intervening ancestor')
        self.new = self.commit('approved candidate')
        self.git(self.work, 'clone', '-q', '--bare', str(self.work), str(self.remote))
        self.git(self.remote, 'update-ref', self.ref, self.old)
        self.git(self.work, 'clone', '-q', '--bare', str(self.work), str(self.mirror))
        self.git(self.remote, 'update-ref', 'refs/heads/unrelated', self.middle)

    def git(self, repo, *args):
        return subprocess.check_output(['git', '-C', str(repo), *args], text=True).strip()

    def commit(self, value):
        (self.work / 'file').write_text(value, encoding='utf-8')
        self.git(self.work, 'add', 'file')
        self.git(self.work, 'commit', '-qm', value)
        return self.git(self.work, 'rev-parse', 'HEAD')

    def head(self):
        return self.git(self.remote, 'rev-parse', self.ref)

    def push(self, expected=None, candidate=None, dry_run=False):
        return p.push_exact(self.mirror, str(self.remote), self.ref, expected or self.old,
                            candidate or self.new, dry_run=dry_run, fixture=True)

    def test_dry_run_no_mutation_then_exact_fast_forward(self):
        self.assertEqual(self.old, self.push(dry_run=True))
        self.assertEqual(self.old, self.head())
        self.assertEqual(self.new, self.push())
        self.assertEqual(self.new, self.head())
        self.assertEqual(self.middle, self.git(self.remote, 'rev-parse', 'refs/heads/unrelated'))

    def test_stale_head_even_when_still_fast_forward_rejects(self):
        self.git(self.remote, 'update-ref', self.ref, self.middle)
        with self.assertRaises(p.Rejected):
            self.push()
        self.assertEqual(self.middle, self.head())

    def test_noop_and_non_fast_forward_rejected(self):
        for expected, candidate in ((self.old, self.old), (self.new, self.old)):
            with self.subTest(candidate=candidate), self.assertRaises(p.Rejected):
                self.push(expected=expected, candidate=candidate)
        self.assertEqual(self.old, self.head())

    def test_server_ref_race_rejected(self):
        hook = self.remote / 'hooks' / 'pre-receive'
        hook.write_text('#!/bin/sh\nset -eu\n'
                        'env -i PATH="$PATH" git --git-dir=' + shlex.quote(str(self.remote))
                        + ' update-ref ' + self.ref + ' ' + self.middle + ' ' + self.old + '\n', encoding='utf-8')
        hook.chmod(0o700)
        with self.assertRaises(p.Rejected):
            self.push()
        self.assertEqual(self.middle, self.head())

    def test_production_cannot_target_fixture_or_other_branch(self):
        with self.assertRaises(p.Rejected):
            p.push_exact(self.mirror, str(self.remote), self.ref, self.old, self.new, dry_run=True)
        self.assertEqual(self.old, self.head())

    def test_mirror_url_rewrite_rejected(self):
        self.git(self.mirror, 'config', 'url.file:///invalid.insteadOf', 'ssh://git@github.com/')
        with self.assertRaisesRegex(p.Rejected, 'configuration'):
            self.push()
        self.assertEqual(self.old, self.head())


if __name__ == '__main__':
    unittest.main()
