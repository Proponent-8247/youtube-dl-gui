#!/usr/bin/env python3
"""Read-only policy preflight from an independently trusted Git object store.

Usage: python Verify-AuditTrustRoot.py --repo /trusted/mirror.git \
    --trusted-sha <40-hex-reviewed-commit> --candidate-sha <40-hex-candidate>
Use -troubleshoot for additional diagnostic logging. Never execute this tool
from a candidate checkout or accept its trusted SHA from candidate evidence.
This is a source policy check, not build/test attestation or authorization.
"""
import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
from pathlib import Path


POLICY_ROOTS = {".github", "tools", "tests"}
POLICY_FILES = {
    ".gitattributes", ".gitmodules", "directory.build.props",
    "directory.build.targets", "directory.packages.props", "global.json",
    "nuget.config",
}


class Rejected(Exception):
    pass


def git(repo, *args, check=True):
    # A trusted local bare repository and Git binary are prerequisites.
    # Ignore ambient repository/alternate/config injection and replace refs.
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}
    env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull,
               GIT_NO_REPLACE_OBJECTS="1", GIT_OPTIONAL_LOCKS="0",
               GIT_TERMINAL_PROMPT="0")
    result = subprocess.run(
        ["git", "--no-replace-objects", "--no-pager", "-C", str(repo), *args],
        env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
        stderr=subprocess.PIPE, timeout=90, check=False,
    )
    if check and result.returncode:
        raise Rejected("git {} failed (exit {})".format(args[0], result.returncode))
    return result


def exact_commit(repo, sha):
    if not re.fullmatch(r"[0-9a-fA-F]{40}", sha):
        raise Rejected("Full 40-hex commit IDs are required; refs and abbreviations are forbidden")
    sha = sha.lower()
    resolved = git(repo, "rev-parse", "--verify", sha + "^{commit}").stdout.strip()
    if resolved != sha.encode("ascii"):
        raise Rejected("Input does not identify the exact commit object")
    return sha


def policy_inventory(repo, sha):
    result = {}
    canonical_paths = set()
    # Include tree entries: a symlink or gitlink replacing an entire policy
    # directory must be detected even when it contains no ordinary child blob.
    data = git(repo, "ls-tree", "-r", "-t", "-z", "--full-tree", sha).stdout
    for row in data.split(b"\0"):
        if not row:
            continue
        meta, raw_path = row.split(b"\t", 1)
        mode, kind, oid = meta.decode("ascii").split(" ")
        path = raw_path.decode("utf-8", "strict")
        parts = path.replace("\\", "/").split("/")
        normal = "/".join(p.rstrip(" .").casefold() for p in parts)
        norm_parts = normal.split("/")
        # Guard against Windows aliases, not just exact POSIX spellings.
        relevant = norm_parts[0] in POLICY_ROOTS or norm_parts[-1] in POLICY_FILES
        if not relevant:
            continue
        if ("\\" in path or any(not p or p != p.rstrip(" .") for p in parts)
                or (norm_parts[0] in POLICY_ROOTS and parts[0] != norm_parts[0])):
            raise Rejected("Ambiguous Windows policy path: " + repr(path))
        if normal in canonical_paths:
            raise Rejected("Case-insensitive policy path collision: " + repr(path))
        canonical_paths.add(normal)
        if kind == "tree" and mode == "040000":
            # Tree object IDs include permitted/non-policy siblings, so retain
            # directory presence, not its aggregate OID. Compare blobs below.
            result[path] = [mode, kind, "-"]
        elif kind == "blob" and mode in {"100644", "100755"}:
            result[path] = [mode, kind, oid]
        else:
            raise Rejected("Policy entry is not a regular file or directory: " + repr(path))
    for root in POLICY_ROOTS:
        if result.get(root) != ["040000", "tree", "-"]:
            raise Rejected("Missing ordinary policy directory: " + root)
    return result


def digest(inventory):
    data = json.dumps(inventory, sort_keys=True, separators=(",", ":"),
                      ensure_ascii=True).encode("ascii")
    return hashlib.sha256(data).hexdigest()


def check_policy(repo, trusted, candidate):
    repo = Path(repo).resolve(strict=True)
    if git(repo, "rev-parse", "--is-bare-repository").stdout.strip() != b"true":
        raise Rejected("Use a trusted bare Git mirror, never a candidate worktree")
    trusted = exact_commit(repo, trusted)
    candidate = exact_commit(repo, candidate)
    ancestor = git(repo, "merge-base", "--is-ancestor", trusted, candidate, check=False)
    if ancestor.returncode:
        raise Rejected("Candidate must descend from the independently approved trust-root commit")
    before = policy_inventory(repo, trusted)
    after = policy_inventory(repo, candidate)
    changed = sorted(p for p in set(before) | set(after) if before.get(p) != after.get(p))
    return {
        "schema": 1,
        "status": "rejected" if changed else "policy-match",
        "trusted_sha": trusted,
        "candidate_sha": candidate,
        "trusted_policy_sha256": digest(before),
        "candidate_policy_sha256": digest(after),
        "policy_entries": len(before),
        "changed_policy_paths": changed,
        "attestation": False,
    }


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", required=True, help="Trusted local bare Git mirror")
    parser.add_argument("--trusted-sha", required=True, help="Independently approved policy commit")
    parser.add_argument("--candidate-sha", required=True, help="Exact candidate commit")
    parser.add_argument("-troubleshoot", "--troubleshoot", action="store_true",
                        help="Include additional diagnostics on stderr")
    args = parser.parse_args(argv)
    try:
        receipt = check_policy(args.repo, args.trusted_sha, args.candidate_sha)
    except (Rejected, OSError, UnicodeError, ValueError, subprocess.SubprocessError) as error:
        receipt = {"schema": 1, "status": "rejected", "reason": str(error), "attestation": False}
    print(json.dumps(receipt, indent=2, sort_keys=True))
    print("Trust-root preflight: " + receipt["status"], file=sys.stderr)
    if args.troubleshoot:
        print("Policy roots: " + ", ".join(sorted(POLICY_ROOTS)), file=sys.stderr)
        for path in receipt.get("changed_policy_paths", []):
            print("Changed policy input: " + repr(path), file=sys.stderr)
    return 0 if receipt["status"] == "policy-match" else 1


if __name__ == "__main__":
    sys.exit(main())
