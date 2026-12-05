# Independent audit trust-root preflight

**Partial remediation for #94 and #116; prerequisites for #93 and #124.** This tool is read-only and is not an attestation, publisher, or replacement for protected CI. Keep all four findings open until their separate acceptance requirements pass.

## Trust boundaries

- A candidate cannot decide its own workflow, verifier, parser or regression policy. The operator obtains a reviewed full commit SHA through an independently controlled channel, not through a candidate artifact or workflow variable.
- At the 2026-12-05 recovery read-back, all four retained GitHub branches reported `protected: false` and the repository ruleset list was empty. Merely adding a validator to an unprotected candidate workflow cannot establish independent enforcement.
- Obtain and review the preflight script from the approved trust root; use it from a separate trusted working directory with a trusted Git binary and independently managed bare mirror. Do not execute a candidate's copy. The script only reads Git objects, requires exact commit IDs and ancestry, rejects changes/additions/deletions to `.github`, `tools`, `tests`, and selected MSBuild/NuGet/Git configuration filenames, rejects policy symlinks/gitlinks and common Windows path aliases, and emits a deterministic SHA-256 policy-inventory receipt.
- An intentional verifier/test/tooling change must be reviewed and promoted as policy first. Do not automatically select the current candidate as the trusted commit. The trust-root update must itself have independent approval. Only later descendants with identical policy inputs may be verified against that new root.

## Run in the trusted environment

```text
python /trusted/reviewed-tools/Verify-AuditTrustRoot.py --repo /trusted/mirror.git --trusted-sha <reviewed-full-SHA> --candidate-sha <candidate-full-SHA> -troubleshoot
python -m unittest discover -s tests -p test_verify_audit_trust_root.py -v
```

Run the tests from reviewed tool source. A zero exit code means the policy inventory matches; it does not approve the candidate, prove its build is safe, or authorize release. Store the JSON receipt with both full commit IDs, inventory digests, and changed paths in evidence controlled by the independent verifier. A nonzero exit means reject, never bypass. The ten real-Git tests include source-only changes, changes to verifier/test/workflow/config files, adding/deleting tests, missing policy root, explicit policy promotion, abbreviated/ref input, unrelated ancestry, Git replace refs, case aliases and symlinks.

## Remaining enforcement and publication gates

1. Provision an independent protected verifier (or an operator-controlled external trusted environment) which the candidate cannot redefine; required checks must originate from that trust root. Pin the reviewed workflow/tool/test policy outside the candidate, and reject policy changes using this preflight before any candidate code runs. No new branch or privileged workflow is authorized merely by this document.
2. Run candidate builds in disposable credential-free workers. A policy inventory comparison does not prevent a project target from mutating the runtime test oracle: use separate writable candidate and independently controlled verifier/oracle environments, with no repository write token and no writable shared trust inputs. Protect the evidence producer itself; a candidate's assertion file or green job cannot authenticate its own success. #124 remains open.
3. Independently verify exact candidate commit, expected branch head, reviewed request paths and exact changes, full positive/adversarial tests, packaged artifacts and digests. Bind evidence to the trusted verifier revision, policy inventory digest, candidate SHA, test inventory and run identifiers. Do not regard an uploaded candidate-generated bundle or self-reported manifest as independently authenticated evidence.
4. Keep guarded repairs read-only. Only after independently authenticated acceptance and explicit reviewed promotion may a separate trusted publisher receive write authority. It must not execute candidate code, must validate the reviewed commit and target-head precondition, and must publish only a fast-forward of the reviewed commit without rewriting history. Ref drift or unverifiable evidence aborts promotion. An operator-controlled exact-head review without a protected, enforceable publisher is an interim manual boundary, not closure of #93.
5. Before closing #94/#116, demonstrate the protected/external gate actually rejects unpromoted modified workflow, guard and release-verifier candidates and accepts a separately reviewed policy update. Before closing #93/#124, prove the independent credential and runtime-oracle separation with hostile-build fixtures. Obtain Windows acceptance at the final candidate SHA; this Linux Git-object test suite alone cannot establish those properties.

## Scope limits

The preflight checks tracked Git policy entries, not arbitrary build behavior, compiler provenance, working-tree reparse/alias behavior, all possible build inputs, or artifact authentication. Application/project changes can execute code even when this policy matches. Git object identity and a SHA-256 inventory are not signatures or proof of reviewer identity. No publisher or GitHub ruleset is installed by these files.
