# Authenticode and catalog signature revocation policy

This policy covers **PAR-05-001 / issue #26**, the security check performed by
`youtube-dl-gui/Updater/Updater.cs` (`ExecutableTrust`) when downloaded provider
or updater executables carry an Authenticode signature, or when they are members
of a Windows catalog signed by a certificate chain.

## Chain validation and revocation

Windows `WinVerifyTrust` is configured for no interactive UI, with
`WTD_REVOKE_WHOLECHAIN` and `WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT`.
This requires signer and intermediate certificate revocation checking; the
locally trusted root is not individually queried for revocation. The same
policy is used to validate a discovered signed catalog file.

* **Trusted, unrevoked chain whose revocation status is established:** the
  native trust operation may return success, subject to all other applicable
  Windows Authenticode/policy requirements.
* **Revoked signer/intermediate, invalid signature, untrusted chain:** not
  `Valid`. The update must not use such a signature as authenticity proof.
* **No network, unavailable CRL/OCSP, unknown revocation status:** fail
  closed for the signed authenticity path. Do not silently turn revocation
  checks off or classify a known signature as authenticated.
* **Unsigned file:** a separate, explicitly weaker compatibility policy.
  The required SHA-256 remains mandatory; a present but invalid/revoked signed
  chain must *not* be reinterpreted as unsigned to bypass verification.

No fallback to `WTD_REVOCATION_CHECK_NONE` or local-only authorization is
permitted when online revocation cannot be established. Offline installations
may require users to update their Windows revocation cache or regain access
to the certificate authority endpoints. A signed update may be refused when
Windows is unable to establish its trust status; this is preferable to
accepting a revoked signer.

## Known limitations and required acceptance

The cryptographic trust decision relies on Windows certificate policy and
its time-of-signing/timestamp interpretation. SHA-256 verifies bytes against
release metadata but is not independent signer authentication. Publisher
identity restrictions and standalone application replacement are separately
tracked under issue #27. Changes to this policy must be reviewed separately.

Before closing #26, run a controlled signed binary and signed catalog
matrix that covers trusted/nonrevoked, revoked, unsigned, tampered, and
revocation-endpoint-unavailable fixtures; verify revoked or indeterminate
signed objects cannot return `Valid`. Normal CI also exercises exact
WinVerifyTrust configuration through reflection, signed native system
executables, unsigned fixtures and all application regressions. An ordinary
green CI run by itself does not prove the revoked-certificate negative case.

## Shared verifier and standalone application policy (P003 / #27)

The verifier is now compiled from one source in both executables. An ordinary PE must have a structurally valid security-directory header. Embedded signature failures, including malformed security-directory data and indeterminate native results, are invalid rather than unsigned. A genuinely unsigned result requires explicit native no-signature evidence, no embedded certificate table and successful SHA-256/SHA-1 catalog absence checks; catalog lookup errors fail closed. A discovered catalog is verified using Windows' member-file trust operation with the actual file handle, member tag, computed hash and catalog administrator context. The leaf signer SHA-256 certificate fingerprint comes from the same successful native trust state (not a separately parsed signature). The state is closed in every verification path. Windows versions without the required catalog APIs fail closed.

Standalone replacement verifies mandatory SHA-256 and trust using one read-locked staged PE, checks the managed application assembly identity, and refuses before any live/backup move on failure. The legacy unsigned compatibility decision is explicit and restricted to an unsigned or absent installed executable; a signed or indeterminate installed executable cannot downgrade to an unsigned release. The compatibility message states that publisher identity is not authenticated. A valid signed candidate additionally requires a compiled-in independently approved leaf certificate DER SHA-256 pin. The list is intentionally empty pending owner enrollment, so signed candidates are refused for now. Enrollment or rotation requires reviewed code and a genuine signing certificate; the updater never obtains its allowed publisher from candidate metadata, candidate certificates, mutable INI settings, or an environment variable. Disabling the legacy path is a separate reviewed migration step. No signing credentials are installed or stored in this repository.

This is a conservative policy: an otherwise valid but unknown catalog, inaccessible catalog database, unavailable revocation evidence or invalid first catalog causes refusal rather than searching for a permissive alternate trust result. A text file is not an executable and is not an unsigned compatibility fixture. Provider test positives now use an actual unsigned PE. The previously hash-only standalone live IPC fixtures now download a real unsigned application PE, exercise the gate, and require explicit legacy classification. The wrong-assembly live negative must preserve the original bytes and leave no replacement/backup/partial. A separate policy matrix covers expected/unexpected pins, invalid/unknown signers, signed-to-unsigned downgrade, and disabled legacy behavior; real malformed certificate-directory and digest mismatch cases are also tested.

The native calls rely on Windows certificate policy, including timestamps, and only one verified signer selected by the OS is inspected. A controlled CA/CRL/catalog matrix, actual enrolled signed application fixture, revoked signer, offline behavior, time-of-signing scenarios, native trust cancellation latency, adversarial local staging-path mutation after the locked verification returns, and end-to-end Windows acceptance remain explicit OPEN gates. No claim of complete #26 or #27 acceptance is made. 
