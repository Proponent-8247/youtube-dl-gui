# Product policy decisions P001–P006

**Owner decision recorded 2026-12-05:** the repository owner explicitly approved all six recommended product-policy defaults, comprehensive validation (including dependency/SBOM, fault and soak testing), a protected independent verification/publication architecture, reviewed CI-only default-branch changes and eventual integration after all acceptance gates. Release publication remains unauthorized. This record resolves the six *decisions*, not the related implementation or validation findings. The original historical checklist remains immutable at `7e369eb4afa6477e81f3e185ce9754bfd91982a6`.

| ID | Approved decision | Implementation/acceptance status |
| --- | --- | --- |
| P001 | Application updates come only from the owner-authorized fork `Proponent-8247/youtube-dl-gui`. Do not silently fall back to upstream application executables or replace the fork with a different product. Provider tool updates retain their independently selected repositories. | Application metadata in `GithubLinks.cs` and standalone updater `Classes/Github.cs` / `frmUpdater.cs` already reference the fork at recovery SHA `b0a72d9`; verify all stable/beta/manual/IPC paths, no-release/empty feeds and absence of cross-source fallbacks before signoff. |
| P002 | Configurable, bounded console/session history and queue retention, with explicit truncation/rejection notices and useful recent diagnostics/export. Preserve active work, never silently evict pending downloads or corrupt parallel queue state. | Partial: existing session quota 16 MiB with 8 MiB recent window; visible main log now has a configurable 1 Mi-character default and explicit rotation, with Windows acceptance pending; exception detail retention, session configurability and import/queue resource budgets remain. Related #110, #109, #69 and batch/concurrency findings stay open. |
| P003 | SHA-256 integrity is mandatory for every application update. Signed application releases require valid Authenticode/catalog verification, whole-chain revocation checking and independently approved publisher identity. Existing genuinely unsigned fork releases may remain compatible through explicit, documented hash-only legacy policy; do not claim publisher authenticity for them. Invalid, revoked, unexpected-publisher or indeterminate signed artifacts fail closed; no downgrade to unsigned on trust failure. Move to mandatory signing only after an owner-reviewed key/publisher enrollment and migration plan. External provider authenticity follows its own documented source/digest/signature policy. | #26/#27 open; signing identity and signed fixture evidence require independently provisioned credentials, not chat-provided secrets. Git/OpenPGP approval is independent CI evidence, not Authenticode signing. |
| P004 | When Windows job attachment is unavailable, use conservative identity/ownership-verified fallback, best-effort cleanup, bounded waits and transparent warnings; never kill an unrelated process or active user work solely because a PID matches. | #19/#45/#85/#140 and historical process/ownership validation open. Test PID reuse, root-exited descendants, nested-job failures and cancellation with sentinel unrelated processes. |
| P005 | Isolate native image decoding where practical; enforce input byte/pixel/dimension/time and network restrictions. Byte/pixel validation is defense in depth, not a sandbox or decoder exploit guarantee. | #108/#114 and V009 open; select supported isolated decoder/worker design and test hostile image and resource limits. |
| P006 | Experimental features stay separate from the whole-repo remediation. Correct security/correctness of supported shipping functionality; do not promote Debug-only or excluded copies merely to claim a complete feature. Preserve intended Download History functionality and its distinct acceptance ledger. | Scope policy decided; V010 and related feature evidence still require reconciliation. |

## Operating constraints

- Preserve compatibility where safe. Record explicit policy changes, scope and migration effects, and re-audit all affected callers.
- P002 numeric implementation defaults are engineering choices, not owner-approved fixed product limits. Use defensible finite defaults, bounded configuration, and describe how an operator can tune them; preserve active/pending work and explicit refusal at capacity. A retained session export may also be truncated; do not promise full unlimited history.
- For P003, no actual certificate, publisher fingerprint, OpenPGP private key or signing credential has been supplied or provisioned. The legacy unsigned exception must be explicit and must never turn signature failure into permission to proceed.
- Keep verification, authenticated approval and publication separate. Default-branch CI infrastructure authorization is not authorization to merge unaccepted application code; final integration only after all acceptance criteria. No release publication.
- Keep all original finding IDs and historical verification tasks open until their own implementation and acceptance conditions are met. Owner acceptance of a policy is not acceptance of a known defect.

## Acceptance gates

Reconcile each policy to current source, specific tests, Windows integration and fault/soak evidence, and applicable PAR/DH issues. Record decisions here and evidence in the issue ledger/recovery journal. Do not edit the original pinned historical evidence.

### P002 first implementation: visible main log

Optional INI key (read at log-form initialization; reopen/restart to apply):

```ini
[Errors]
VisibleLogMaxCharacters=1048576
```

Allowed range: 16,384 to 4,194,304 UTF-16 characters; invalid, absent or out-of-range values use 1,048,576. Overflow retains recent entries and the newest message, rotates to a smaller recent window, and displays a clear truncation notice. A single oversized message is clipped before appending to the WinForms control. Overflow scrolls to the newest retained entry. The separately bounded session export remains available; it is not unlimited. This change does not modify active download queues or cap exception tabs, which remain separate work. Regression RESOURCE.VisibleLogRetentionIsBoundedAndPreservesNewestDiagnostics exercises the actual log form as well as the helper; exact-source Windows execution remains required.

### P002 batch import budgets

All three link-file entrypoints (main form worker, Batch Downloader, Extended Downloader) validate a bounded input before adding or starting any download. Explicit argument-file imports and saved args.txt reads also use the bounded helpers. Physical lines, including blank lines, count toward the line limit; normal CR/LF/CRLF and BOM encoding detection are preserved. Rejections display a reason rather than silently truncating. The legacy queue remains unchanged for a rejected file, including a file with valid entries before an over-limit entry. Input is opened read-only with FileShare.Read and actual bytes read are bounded even if the file size changes.

Optional INI settings:

```ini
[Batch]
ImportMaxBytes=2097152
ImportMaxLines=2000
ImportMaxLineCharacters=8192
ArgumentImportMaxBytes=65536
ArgumentImportMaxCharacters=16384
```

Valid ranges respectively: 4096–8388608 bytes, 1–10000 lines, 256–32768 characters per link line, 4096–131072 bytes for a single argument file, 256–32768 characters for an argument string/line. Out-of-range values use the corresponding default. Saved argument lists use the shared byte/line limits and argument-character limit. These are per-import budgets, not yet a global queue capacity policy; repeated imports can still accumulate pending work. No pending downloads are silently evicted. The existing session queue history uses a bounded recent export. Network/slow-file responsiveness, all three UI execution paths, queue soak, overall queue limits and exact Windows acceptance remain open under #109/P002.

Regression RESOURCE.BatchImportsBoundBytesLinesAndCharactersBeforeQueueMutation exercises the compiled helper and actual legacy queue import, normal BOM/line endings, exact boundaries, atomic rejection and argument flattening/refusal. Actual Windows execution pending.

The saved args.txt writer uses the same encoded UTF-8 byte, physical-line and argument-character budgets. It writes a newly owned temporary file, flushes it and only then replaces the existing history. An oversized or multiline saved entry is refused explicitly, preserving the previous file. This is intentional: the one-entry-per-line file format cannot round-trip a literal newline as one argument entry. Existing over-limit files are not deleted or silently rewritten; the owner can raise the bounded configuration or reduce the file. Added RESOURCE.SavedArgumentWriterMatchesReaderLimits (exact UTF-8 byte round-trip, multibyte input, line/size rejection and literal newline refusal), pending Windows CI.

### P002 / #104: Download History metadata input limits

All four `.info.json` recovery/classification paths share an 8 MiB UTF-8 byte cap (optional UTF-8 BOM), fixed serializer character ceiling, 256 nesting depth and 200,000 structural-token ceiling. Read-only sharing, length preflight and bounded actual reads prevent unbounded file materialization; the token/depth checks run before object-graph construction. Oversized, invalid, non-UTF-8, or excessively complex metadata supplies no recovery identity, and a missing archive with unresolved media cannot be rewritten. Existing authoritative native archive identities may still be retained; limits do not delete or modify media or metadata. This is a conservative engineering budget; exceptionally large metadata may require operator review or an alternate bounded streaming design. Windows acceptance pending.

### #36 updater crash recovery and backup retention

A same-directory transaction receipt `<application>.update-state` is created exclusively and flushed before replacement. It binds the exact application path, owned unique staged filename, prior application SHA-256 (or absent marker), and verified new SHA-256. Recovery/rollback validates the receipt and executable identity/hashes before touching the live or backup path. Unknown legacy `.old`, inconsistent receipt, corrupt/unexpected files, and both-live-and-backup crash states are preserved for manual review. The receipt is local crash-consistency evidence, not proof against a same-user attacker able to alter the installation directory. Actual power-loss ordering, directory metadata durability and path-race boundaries require further validation.

The main app no longer unconditionally deletes `.old` during Load. At normal main-form Shown after initialization, the shared recovery code confirms the exact new executable hash, then deletes only the matching old backup if DeleteBackupOnStartup is enabled; otherwise it preserves it under a unique `.old.retained.<guid>` filename. The receipt is removed last. Older applications without this startup confirmation or ambiguous transactions require operator review rather than blind cleanup. Startup confirmation is not comprehensive feature/provider health. Retained backup rotation is a conservative engineering decision preserving the existing default retention preference; no automatic retention purge is introduced. New live crash/cancellation and startup recovery fixtures pending Windows acceptance.
