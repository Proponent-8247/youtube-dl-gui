#!/usr/bin/env python3
"""Manual, independently controlled exact-head publisher. Dry-run by default.

Requires reviewed verifier copies, independently pinned policy and signer, and
complete signed acceptance evidence. Never use inside a candidate worker.
Only the remediation ref is allowed. This command does not publish releases.
Use -troubleshoot for additional diagnostic output. Requires POSIX, Git, gpgv.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import subprocess
import sys
import tempfile

REMOTE = 'ssh://git@github.com/Proponent-8247/youtube-dl-gui.git'
TARGET = 'refs/heads/remediation/whole-repo-20261016'
VERIFIERS = {
    'Verify-AuditTrustRoot.py': '8967a236bdd71ff6b27d2b022b9073c87a9f5a99',
    'Verify-AuditPromotion.py': '876cf2d4a6565627917d5ac443e2e93675bc096f',
}


class Rejected(Exception):
    pass


def require(condition, message):
    if not condition:
        raise Rejected(message)


def git(repo, *args, fixture=False, check=True):
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith('GIT_')}
    env.update(GIT_CONFIG_NOSYSTEM='1', GIT_CONFIG_GLOBAL=os.devnull,
               GIT_NO_REPLACE_OBJECTS='1', GIT_TERMINAL_PROMPT='0',
               GIT_SSH_COMMAND='ssh -oBatchMode=yes -oStrictHostKeyChecking=yes')
    protocol = 'file' if fixture else 'ssh'
    result = subprocess.run(['git', '--no-replace-objects', '-C', str(repo),
                             '-c', 'protocol.allow=never', '-c', 'protocol.' + protocol + '.allow=always',
                             '-c', 'push.followTags=false', *args], env=env, stdin=subprocess.DEVNULL,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=120, check=False, text=True)
    if check and result.returncode:
        raise Rejected('Git ' + args[0] + ' failed (exit ' + str(result.returncode) + ')')
    return result


def exact_ref(repo, remote, ref, fixture=False):
    rows = git(repo, 'ls-remote', '--exit-code', '--refs', remote, ref, fixture=fixture).stdout.splitlines()
    require(len(rows) == 1, 'Expected exactly one remote branch')
    oid, name = rows[0].split('\t')
    require(name == ref and re.fullmatch('[0-9a-f]{40}', oid), 'Unexpected remote branch response')
    return oid


def validated_pair(repo, ref, expected, candidate, fixture=False):
    require(re.fullmatch('[0-9a-f]{40}', expected) and re.fullmatch('[0-9a-f]{40}', candidate), 'Exact commit IDs required')
    require(ref.startswith('refs/heads/') and expected != candidate, 'Nonempty branch promotion required')
    require(git(repo, 'rev-parse', '--is-bare-repository', fixture=fixture).stdout.strip() == 'true', 'Trusted bare mirror required')
    git(repo, 'check-ref-format', ref, fixture=fixture)
    for sha in (expected, candidate):
        require(git(repo, 'rev-parse', '--verify', sha + '^{commit}', fixture=fixture).stdout.strip() == sha,
                'Exact commit object required')
    require(git(repo, 'merge-base', '--is-ancestor', expected, candidate, fixture=fixture, check=False).returncode == 0,
            'Candidate is not a fast-forward of the approved head')
    # A separately managed bare mirror is trusted, but prevent URL rewrites
    # and custom SSH command configuration from silently changing the target.
    cfg = git(repo, 'config', '--local', '--list', fixture=fixture).stdout.splitlines()
    require(not any(row.lower().split('=', 1)[0].startswith(('url.', 'include.', 'includeif.'))
                    or row.lower().split('=', 1)[0] == 'core.sshcommand' for row in cfg),
            'Unexpected mirror URL/include/SSH configuration')


def push_exact(repo, remote, ref, expected, candidate, *, dry_run, fixture=False):
    """Internal operation; production CLI always verifies signed approval first."""
    validated_pair(repo, ref, expected, candidate, fixture=fixture)
    require(fixture or (remote == REMOTE and ref == TARGET), 'Remote or branch not allowlisted')
    with tempfile.TemporaryDirectory(prefix='audit-push-hook-') as folder:
        hook = Path(folder) / 'pre-push'
        # Git supplies the advertised remote OLD object in hook stdin. A
        # normal non-force push also uses the receive-pack old-object check,
        # preventing a ref race after this hook completes.
        hook.write_text('#!/bin/sh\nset -eu\n'
                        'test "$#" = 2\n'
                        'test "$2" = ' + shlex.quote(remote) + '\n'
                        'IFS=" " read -r local_ref local_oid remote_ref remote_oid\n'
                        'test "$local_oid" = ' + shlex.quote(candidate) + '\n'
                        'test "$remote_ref" = ' + shlex.quote(ref) + '\n'
                        'test "$remote_oid" = ' + shlex.quote(expected) + '\n'
                        'if IFS= read -r extra; then exit 1; fi\n', encoding='utf-8')
        hook.chmod(0o700)
        cmd = ['-c', 'core.hooksPath=' + folder, 'push', '--porcelain', '--atomic', '--no-follow-tags', '--no-force']
        if dry_run:
            cmd.append('--dry-run')
        cmd.extend((remote, candidate + ':' + ref))
        result = git(repo, *cmd, fixture=fixture, check=False)
        if result.returncode:
            raise Rejected('Expected-head Git push refused; independently re-read the remote ref')
        # A successful no-op is not a publication or a successful dry-run
        # of the requested transition. Porcelain space flag is fast-forward.
        lines = [line for line in result.stdout.splitlines() if '\t' in line]
        require(len(lines) == 1 and lines[0].startswith(' \t') and lines[0].split('\t')[1].endswith(':' + ref),
                'Git did not report the one approved fast-forward')
    actual = exact_ref(repo, remote, ref, fixture=fixture)
    require(actual == (expected if dry_run else candidate), 'Remote head differs after the push attempt')
    return actual


def verify_approval(args, live_head):
    with tempfile.TemporaryDirectory(prefix='audit-reviewed-verifier-') as folder:
        for name, expected_blob in VERIFIERS.items():
            source = Path(args.verifier_directory) / name
            with source.open('rb') as stream:
                data = stream.read(256 * 1024 + 1)
            require(len(data) <= 256 * 1024, 'Oversized verifier input')
            blob = hashlib.sha1(b'blob ' + str(len(data)).encode('ascii') + b'\0' + data).hexdigest()
            require(blob == expected_blob, 'Unreviewed verifier source: ' + name)
            (Path(folder) / name).write_bytes(data)
        command = [sys.executable, '-I', str(Path(folder) / 'Verify-AuditPromotion.py')]
        for key, value in [('repo', args.repo), ('receipt', args.receipt), ('signature', args.signature),
                           ('keyring', args.keyring), ('signer', args.signer), ('evidence', args.evidence),
                           ('trusted-sha', args.trusted_sha), ('verifier-sha', args.verifier_sha),
                           ('candidate-sha', args.candidate_sha), ('live-head', live_head), ('target-ref', TARGET)]:
            command.extend(('--' + key, value))
        result = subprocess.run(command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                text=True, timeout=180, check=False)
        receipt = json.loads(result.stdout)
        require(result.returncode == 0 and receipt.get('status') == 'approval-verified'
                and receipt.get('expected_head') == live_head and receipt.get('candidate_sha') == args.candidate_sha
                and receipt.get('target_ref') == TARGET and receipt.get('publication_performed') is False,
                'Independent signed approval verification failed')
        return receipt


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('repo', 'receipt', 'signature', 'keyring', 'signer', 'evidence', 'trusted-sha',
                 'verifier-sha', 'candidate-sha', 'expected-head', 'verifier-directory'):
        parser.add_argument('--' + name, required=True)
    parser.add_argument('--execute', action='store_true', help='Execute only the signed non-force remediation ref update')
    parser.add_argument('-troubleshoot', '--troubleshoot', action='store_true')
    args = parser.parse_args(argv)
    attempted = False
    try:
        repo = Path(args.repo).resolve(strict=True)
        validated_pair(repo, TARGET, args.expected_head, args.candidate_sha)
        live = exact_ref(repo, REMOTE, TARGET)
        require(live == args.expected_head, 'Observed remote head differs from independently approved head')
        receipt = verify_approval(args, live)
        attempted = args.execute
        observed = push_exact(repo, REMOTE, TARGET, live, args.candidate_sha, dry_run=not args.execute)
        receipt.update(status='published-reviewed-ref' if args.execute else 'dry-run-verified',
                       publication_performed=args.execute, observed_post_head=observed, release_published=False)
        code = 0
    except (Rejected, OSError, UnicodeError, ValueError, subprocess.SubprocessError) as error:
        # If a transport failure happened after sending the update, do not
        # assert no mutation: authoritative read-back is required before retry.
        receipt = {'schema': 1, 'status': 'rejected-or-uncertain' if attempted else 'rejected',
                   'reason': str(error), 'publication_performed': None if attempted else False,
                   'release_published': False}
        code = 1
    print(json.dumps(receipt, sort_keys=True, indent=2))
    print('Approved ref publisher: ' + receipt['status'], file=sys.stderr)
    if args.troubleshoot:
        print('Only a non-force, single-ref remediation fast-forward is supported.', file=sys.stderr)
    return code


if __name__ == '__main__':
    sys.exit(main())
