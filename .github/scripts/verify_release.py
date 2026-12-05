#!/usr/bin/env python3
"""Inspect an untrusted release ZIP using reviewed code and exact Git source.

No extraction, candidate execution, signing, or publication. Run from the
protected verifier, never from a candidate checkout. Use -troubleshoot for
additional diagnostic output. The receipt is a package check, not attestation.
"""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import zipfile

MAX_ARCHIVE = 64 * 1024 * 1024
MAX_ENTRY = 32 * 1024 * 1024
MAX_TOTAL = 128 * 1024 * 1024
MAX_ENTRIES = 256
EXE = 'youtube-dl-gui.exe'
INNER = 'youtube-dl-gui.zip'
MANIFEST = 'Release-manifest.json'


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, 'Duplicate manifest field')
        result[key] = value
    return result


def git(repo, *args):
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith('GIT_')}
    env.update(GIT_CONFIG_NOSYSTEM='1', GIT_CONFIG_GLOBAL=os.devnull,
               GIT_NO_REPLACE_OBJECTS='1', GIT_TERMINAL_PROMPT='0')
    return subprocess.run(['git', '--no-replace-objects', '-C', str(repo), *args],
                          env=env, check=True, stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE, timeout=60).stdout


def source_files(repo, commit, version):
    require(re.fullmatch('[0-9a-f]{40}', commit), 'Full exact commit SHA required')
    require(re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9]+)?', version), 'Invalid release version')
    require(git(repo, 'rev-parse', '--is-bare-repository').strip() == b'true', 'Use an independent bare mirror')
    require(git(repo, 'rev-parse', '--verify', commit + '^{commit}').strip().decode() == commit,
            'Candidate must identify an exact commit object')
    notes = 'release-notes/' + version + '.md'
    rows = git(repo, 'ls-tree', '-r', '-z', commit, '--', 'Languages', notes).split(b'\0')
    result = {}
    aliases = set()
    total = 0
    for row in filter(None, rows):
        meta, path = row.split(b'\t', 1)
        mode, kind, blob = meta.decode('ascii').split(' ')
        path = path.decode('utf-8', 'strict')
        require(mode in ('100644', '100755') and kind == 'blob', 'Nonordinary source input')
        if path == notes:
            dest = 'Release-notes-' + version + '.md'
        else:
            require(re.fullmatch(r'Languages/[A-Za-z0-9 _.-]+\.ini', path), 'Unexpected language input')
            dest = 'lang/' + path.split('/')[1]
        require(dest.casefold() not in aliases, 'Case-aliased source input')
        aliases.add(dest.casefold())
        size = int(git(repo, 'cat-file', '-s', blob))
        total += size
        require(size <= MAX_ENTRY and total <= MAX_TOTAL and len(result) < MAX_ENTRIES - 7,
                'Oversized source inventory')
        result[dest] = git(repo, 'cat-file', 'blob', blob)
        require(len(result[dest]) == size, 'Git blob size mismatch')
    require('Release-notes-' + version + '.md' in result and len(result) > 1, 'Missing notes or locales')
    require(len(result) < MAX_ENTRIES - 6 and sum(map(len, result.values())) <= MAX_TOTAL, 'Oversized source inventory')
    return result


def zip_entries(data, expected, *, inner=False):
    require(len(data) <= MAX_ARCHIVE, 'Compressed archive exceeds bound')
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        entries = archive.infolist()
        require(len(entries) <= MAX_ENTRIES, 'Too many archive entries')
        seen = set()
        files = []
        total = 0
        for info in entries:
            name = info.filename
            require(info.orig_filename == name and name not in seen, 'Duplicate or NUL archive entry')
            seen.add(name)
            mode = stat.S_IFMT(info.external_attr >> 16)
            require(not (info.flag_bits & 1), 'Encrypted archive entry')
            if info.is_dir():
                require(not inner and name == 'lang/' and mode in (0, stat.S_IFDIR) and info.file_size == 0,
                        'Unexpected directory entry')
                continue
            require(name in expected, 'Unexpected archive file: ' + repr(name))
            require(mode in (0, stat.S_IFREG) and not (info.external_attr & 0x400), 'Nonordinary archive file')
            require(info.compress_type in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED), 'Unsupported compression')
            require(0 <= info.file_size <= MAX_ENTRY, 'Oversized archive file')
            total += info.file_size
            require(total <= MAX_TOTAL, 'Expanded archive exceeds bound')
            if inner:
                require(info.date_time == (2000, 1, 1, 0, 0, 0) and info.external_attr == 0,
                        'Inner ZIP metadata differs from deterministic policy')
            files.append(info)
        require({i.filename for i in files} == expected, 'Missing archive files')
        if inner:
            require([i.filename for i in files] == sorted(expected), 'Inner ZIP order differs from policy')
        result = {}
        for info in files:
            with archive.open(info) as stream:
                data = stream.read(info.file_size + 1)
                require(len(data) == info.file_size and not stream.read(1), 'Archive size mismatch')
                result[info.filename] = data
        return result


def verify(repo, commit, version, artifact):
    source = source_files(repo, commit, version)
    expected = set(source) | {EXE, INNER, MANIFEST, 'Release-hashes.md', 'Release-body.md'}
    with open(artifact, 'rb') as stream:
        raw = stream.read(MAX_ARCHIVE + 1)
    files = zip_entries(raw, expected)
    require(all(files[name] == value for name, value in source.items()), 'Packaged source bytes differ from Git')
    manifest = json.loads(files[MANIFEST].decode('utf-8-sig'), object_pairs_hook=unique_object)
    require(isinstance(manifest, dict) and manifest.get('commit') == commit and manifest.get('version') == version,
            'Manifest identity mismatch')
    records = manifest.get('artifacts')
    require(isinstance(records, list) and len(records) == len(expected) - 1, 'Invalid manifest inventory')
    seen = set()
    for row in records:
        require(isinstance(row, dict) and set(row) == {'path', 'sha256', 'bytes'}, 'Invalid manifest record')
        name = row['path']
        require(isinstance(name, str) and name in expected - {MANIFEST} and name not in seen, 'Unexpected manifest path')
        seen.add(name)
        require(type(row['bytes']) is int and row['bytes'] == len(files[name]) and row['sha256'] == sha256(files[name]),
                'Manifest digest or size mismatch: ' + repr(name))
    exe_hash, zip_hash = sha256(files[EXE]), sha256(files[INNER])
    require(manifest.get('exe_sha256') == exe_hash and manifest.get('zip_sha256') == zip_hash, 'Legacy manifest digest mismatch')
    hashes = 'exe sha256: ' + exe_hash + '\nzip sha256: ' + zip_hash
    require(files['Release-hashes.md'].decode('utf-8-sig').replace('\r\n', '\n').strip().lower() == hashes,
            'Published hash text mismatch')
    notes = source['Release-notes-' + version + '.md'].decode('utf-8-sig').replace('\r\n', '\n').rstrip()
    body = files['Release-body.md'].decode('utf-8-sig').replace('\r\n', '\n').rstrip()
    require(body == notes + '\n\n' + hashes, 'Release body differs from notes and digests')
    inner_names = {name for name in source if name.startswith('lang/')} | {EXE}
    inner = zip_entries(files[INNER], inner_names, inner=True)
    require(all(inner[name] == files[name] for name in inner_names), 'Inner and outer package bytes differ')
    return {'schema': 1, 'status': 'package-verified', 'candidate_sha': commit, 'version': version,
            'artifact_sha256': sha256(raw), 'files': {name: sha256(data) for name, data in sorted(files.items())},
            'source_bytes_match': True, 'inner_zip_matches': True, 'runtime_attestation': False,
            'publication_performed': False}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('repo', 'candidate-sha', 'version', 'artifact'):
        parser.add_argument('--' + name, required=True)
    parser.add_argument('-troubleshoot', '--troubleshoot', action='store_true')
    args = parser.parse_args()
    try:
        result = verify(Path(args.repo), args.candidate_sha, args.version, args.artifact)
    except (ValueError, TypeError, KeyError, OSError, RuntimeError, EOFError,
            zipfile.BadZipFile, subprocess.SubprocessError) as error:
        result = {'schema': 1, 'status': 'rejected', 'reason': str(error), 'runtime_attestation': False,
                  'publication_performed': False}
    print(json.dumps(result, indent=2, sort_keys=True))
    print('Independent package check: ' + result['status'], file=sys.stderr)
    if args.troubleshoot:
        print('No candidate file was extracted or executed.', file=sys.stderr)
    return 0 if result['status'] == 'package-verified' else 1


if __name__ == '__main__':
    sys.exit(main())
