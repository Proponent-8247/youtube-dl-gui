#!/usr/bin/env python3
"""Verify a detached OpenPGP approval before any separate publication step.

Run from independently reviewed tools in a trusted environment. This command
never pushes, imports candidate bundles, executes candidate code, or signs
anything. Supply the live remote head from an independent exact-ref read-back.
Usage: python -I Verify-AuditPromotion.py --help
Use -troubleshoot for additional diagnostic logging to stderr.
"""
import argparse
import hashlib
import importlib.util
import json
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path


REPOSITORY = "Proponent-8247/youtube-dl-gui"
FIELDS = {"schema", "decision", "repository", "target_ref", "expected_head",
          "candidate_sha", "trusted_policy_sha", "trusted_policy_sha256",
          "verifier_sha", "evidence_sha256"}
BAD_STATUS = {"BADSIG", "ERRSIG", "NO_PUBKEY", "EXPSIG", "EXPKEYSIG", "REVKEYSIG",
              "KEYEXPIRED", "SIGEXPIRED", "FAILURE", "NODATA"}


def load_policy():
    path = Path(__file__).resolve().with_name("Verify-AuditTrustRoot.py")
    spec = importlib.util.spec_from_file_location("reviewed_policy", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


policy = load_policy()


def reject(message):
    raise policy.Rejected(message)


def read_limited(path, maximum):
    with open(path, "rb") as stream:
        value = stream.read(maximum + 1)
    if not value or len(value) > maximum:
        reject("Empty or oversized approval input")
    return value


def unique_json(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            reject("Duplicate approval field: " + key)
        result[key] = value
    return result


def verify_signature(receipt, signature, keyring, fingerprint):
    if not re.fullmatch(r"[0-9A-Fa-f]{40}|[0-9A-Fa-f]{64}", fingerprint):
        reject("A full independently pinned OpenPGP fingerprint is required")
    # Verify exactly the bytes later parsed, in a private directory, with only
    # the independently provisioned keyring. No automatic key retrieval.
    with tempfile.TemporaryDirectory(prefix="audit-approval-") as tmp:
        root = Path(tmp)
        (root / "receipt.json").write_bytes(receipt)
        (root / "receipt.sig").write_bytes(signature)
        (root / "reviewers.gpg").write_bytes(keyring)
        env = {k: v for k, v in os.environ.items() if k.upper() != "GNUPGHOME"}
        result = subprocess.run(
            ["gpgv", "--homedir", str(root), "--keyring", str(root / "reviewers.gpg"),
             "--status-fd", "1", str(root / "receipt.sig"), str(root / "receipt.json")],
            env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
            stderr=subprocess.PIPE, timeout=30, check=False,
        )
    rows = [line.split() for line in result.stdout.decode("ascii", "replace").splitlines()
            if line.startswith("[GNUPG:] ")]
    if result.returncode or any(len(row) > 1 and row[1] in BAD_STATUS for row in rows):
        reject("Detached approval signature is invalid, unknown, expired or revoked")
    valid = [row for row in rows if len(row) >= 11 and row[1] == "VALIDSIG"]
    if len(valid) != 1:
        reject("Exactly one valid approval signature is required")
    row = valid[0]
    primary = row[11] if len(row) >= 12 else row[2]
    if primary.upper() != fingerprint.upper():
        reject("Approval signature does not match the pinned reviewer fingerprint")
    if row[9] not in {"8", "9", "10", "11"} or row[10] != "00":
        reject("Approval requires a binary-document signature using SHA-2")
    return primary.upper()


def evidence_digest(path):
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def verify(args):
    receipt = read_limited(args.receipt, 1024 * 1024)
    signer = verify_signature(receipt, read_limited(args.signature, 1024 * 1024),
                              read_limited(args.keyring, 16 * 1024 * 1024), args.signer)
    approval = json.loads(receipt.decode("utf-8", "strict"), object_pairs_hook=unique_json)
    if (not isinstance(approval, dict) or set(approval) != FIELDS
            or type(approval["schema"]) is not int or approval["schema"] != 1
            or approval["decision"] != "approved"):
        reject("Unknown or unapproved signed receipt schema")
    if not args.target_ref.startswith("refs/heads/"):
        reject("Only an explicit branch ref may be considered for promotion")
    repo = Path(args.repo).resolve(strict=True)
    policy.git(repo, "check-ref-format", args.target_ref)
    for value in (args.verifier_sha, args.trusted_sha, args.candidate_sha, args.live_head):
        if not re.fullmatch(r"[0-9a-f]{40}", value):
            reject("Exact lowercase commit SHAs are required")
    expected = {"repository": REPOSITORY, "target_ref": args.target_ref,
                "expected_head": args.live_head, "candidate_sha": args.candidate_sha,
                "trusted_policy_sha": args.trusted_sha, "verifier_sha": args.verifier_sha}
    for field, value in expected.items():
        if approval[field] != value:
            reject("Signed approval does not match independently supplied " + field)
    if not isinstance(approval["evidence_sha256"], str) or approval["evidence_sha256"] != evidence_digest(args.evidence):
        reject("Independent evidence archive SHA-256 mismatch")
    preflight = policy.check_policy(repo, args.trusted_sha, args.candidate_sha)
    if preflight["status"] != "policy-match" or approval["trusted_policy_sha256"] != preflight["trusted_policy_sha256"]:
        reject("Approved policy inventory does not match candidate")
    live = policy.exact_commit(repo, args.live_head)
    if live == args.candidate_sha or policy.git(repo, "merge-base", "--is-ancestor", live,
                                                  args.candidate_sha, check=False).returncode:
        reject("Promotion must be a nonempty fast-forward of the observed live head")
    return {"schema": 1, "status": "approval-verified", "repository": REPOSITORY,
            "target_ref": args.target_ref, "expected_head": live,
            "candidate_sha": args.candidate_sha, "verifier_sha": args.verifier_sha,
            "trusted_policy_sha": args.trusted_sha, "reviewer_fingerprint": signer,
            "approval_sha256": hashlib.sha256(receipt).hexdigest(),
            "evidence_sha256": approval["evidence_sha256"],
            "publication_performed": False}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("repo", "receipt", "signature", "keyring", "signer", "evidence",
                 "trusted-sha", "verifier-sha", "candidate-sha", "live-head", "target-ref"):
        parser.add_argument("--" + name, required=True)
    parser.add_argument("-troubleshoot", "--troubleshoot", action="store_true")
    args = parser.parse_args(argv)
    try:
        result = verify(args)
    except (policy.Rejected, OSError, UnicodeError, ValueError, subprocess.SubprocessError) as error:
        result = {"schema": 1, "status": "rejected", "reason": str(error), "publication_performed": False}
    print(json.dumps(result, indent=2, sort_keys=True))
    print("Promotion preflight: " + result["status"], file=sys.stderr)
    if args.troubleshoot:
        print("No repository ref was updated.", file=sys.stderr)
    return 0 if result["status"] == "approval-verified" else 1


if __name__ == "__main__":
    sys.exit(main())
