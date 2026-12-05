# Independent audit infrastructure bootstrap

Authorized by the repository owner on 2026-12-05. This is CI infrastructure only; no production application merge or release publication.

## Run the ordinary audit workflows

The existing reviewed `audit-build.yml`, `audit-verify.yml`, and `release-candidate-smoke.yml` are restored on the default branch to register workflow_dispatch. Select `remediation/whole-repo-20261016` when manually dispatching them. They remain read-only candidate-side diagnostics. Do not treat them as independent security attestation.

## Run the master-controlled preflight

Dispatch `Independent audit preflight (read-only)` on **master**, supplying the exact current full remediation commit SHA; optionally run the Windows worker. The policy job clones a bare repository, reads a pinned verifier blob from the policy revision, checks its object ID, verifies policy inventory, and rechecks the remote candidate head. It never runs candidate code. The Windows job is separate, has read-only contents permission, no environment secrets or persisted checkout credential, and never publishes. Its outputs are labeled `untrusted-candidate-worker-*` deliberately. A successful policy job proves policy correspondence at the observed commit, not that the candidate is safe or that its runtime tests cannot be forged.

Initial bootstrap pin: `8f5e516614521e55308bb841d46a6fe1a33bf1be`; verifier blob `8967a236bdd71ff6b27d2b022b9073c87a9f5a99`. This is a proposed reviewed bootstrap reference based on the retained local component test evidence, not an independent reviewer signature. The owner must review/approve it and enforce protection of master before treating the gate as independent. Changes to tests, tools or workflow policy intentionally fail the preflight until a separately reviewed master-only pin update is authorized. Do not automatically advance the pin to a candidate.

## Required administrator controls (not installed by workflow files)

1. Settings > Actions > General: enable approved actions and set default workflow token permissions to read-only. Do not grant candidate workflows access to deployment or signing secrets. Keep checkout persist-credentials false. Scope any future external publisher separately.
2. Settings > Rules > Rulesets: create active rulesets for master and release branches, block force pushes and deletion, require reviewed pull requests and restrict update/bypass permissions to independently trusted maintainers. Keep the remediation development branch writable for focused fixes; protect its history against force pushes/deletion. Do not give the candidate execution identity permission to edit the protected verifier.
3. A sole owner needs a genuinely independent review process (e.g. second trusted reviewer or separately controlled external verifier); do not impose a required approval count that permanently prevents the owner from maintaining the repository. Select a real trusted source for any required status check. A similarly named job originating in a candidate branch is not equivalent.
4. Review the master workflow run's actual workflow ref and exact master SHA, candidate SHA and policy receipt. Neither an artifact label nor success status from a candidate is approval. This dispatch runs on master, so GitHub check attribution alone does not bind its success to the candidate's commit.
5. Complete independent runtime oracle isolation outside candidate write control: disposable candidate build worker and independent test/evidence controller, protected trusted fixtures, restricted child execution and hostile mutation/restore/forgery tests. The existing reflection-based WinForms tests load candidate code in the harness and cannot serve as a hostile-code security boundary by themselves. Retain the functional suite; add independently observed black-box acceptance where necessary.
6. Only after full exact-source acceptance, provision a separately managed reviewer public keyring and signing key outside candidate jobs, verify signed approval with the reviewed Verify-AuditPromotion.py, and exercise a distinct trusted non-force exact-head publisher. Do not store the signing key in a candidate workflow or repository. No privileged publisher is enabled by this bootstrap. No release publication is authorized.

## Completion

Keep #93/#94/#116/#124 open until the actual protected workflow/independent environment, trusted approval and publisher, and adversarial isolation tests are deployed and proven. This bootstrap is intentionally read-only. It cannot create repository rulesets or assert that any GitHub configuration is active.

## Independent package-byte inspection

The master-controlled workflow now uploads a separate release-only archive from the candidate Windows worker and inspects it in a different Ubuntu job which checks out only the exact dispatched master SHA. The independently reviewed checker `.github/scripts/verify_release.py` verifies the archive without extraction or candidate execution. The GitHub Actions read token is scoped to the separate archive retrieval step. The verifier compares exact Git blob bytes for all locales and release notes, complete manifest inventory and SHA-256/length records, legacy hashes, release body, nested ZIP equality, and deterministic inner ZIP ordering/timestamp/attributes. It rejects duplicate, unexpected, aliased, nonordinary or oversized archive entries. The Windows checkout preserves Git source bytes by disabling automatic line-ending conversion. If source or packaging differs, investigate rather than bypass the byte check.

The master workflow pins the two reviewed Python blob IDs. Its test suite uses real Git repositories and ZIP archives and runs before inspecting a candidate. Local fixture results: 9/9 tests pass, including a positive control, self-consistent locale/notes tampering, inner byte/metadata drift, manifest mismatch, duplicate/traversal/alias/extra entries, symlink and resource bounds. Inspect the separately uploaded `independent-package-<run>-<attempt>` receipt, exact master verifier SHA, run ID and artifact ID. The receipt explicitly states `runtime_attestation: false` and `publication_performed: false`.

This is a separate package-byte oracle, **not** proof of executable provenance or runtime acceptance. The worker can still fabricate executable bytes, manifest claims or runtime results; independently protected build/runtime verification and signed approval are still required. No signing key, publisher or ruleset is installed. The new GitHub job has not executed until a real workflow dispatch succeeds. The initial policy pin remains unchanged; unpromoted policy mutations still block the worker. Do not infer full acceptance of #93/#94/#116/#124 from a package receipt.
