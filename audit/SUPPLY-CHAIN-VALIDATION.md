# Supply-chain inventory and SBOM validation (V008, partial)

Owner authorized comprehensive dependency, SBOM, vulnerability, fault and soak validation on 2026-12-05. This first step is deliberately a static, exact-source inventory. No vulnerability scan has been performed and no complete runtime SBOM is claimed.

## Observed candidate source

At `56fbcca9e8848fc98a5af4eefab83ec487ec6932`, the exact Git tree contained two compiled C# projects targeting .NET Framework 4.7.2, a shared Controls project/projitems, no tracked packages.config or PackageReference in the two C# projects, and one tracked executable `youtube-dl-gui/Resources/youtube-dl-gui-updater.exe` (909,312 bytes, Git blob e8e045ecc48b587976523832362c996ab1e48b59). That Git blob ID is not the SHA-256 of the raw executable. The release build regenerates the updater resource; the tracked copy is not proof of the shipped version. The project references Windows and .NET framework libraries, including System.Windows.Forms, System.Net.Http and System.Drawing. Actual resolved and loaded assembly versions and native libraries must be inspected on the Windows test environment. The provider, FFmpeg/FFprobe and ImageMagick binaries are selected/downloaded separately; source declarations cannot establish their deployed versions or license notices.

## Reproducible independent source inventory

From reviewed tool source and an independently controlled bare Git mirror (Python 3.10+ and Git):

```text
python -I Generate-SourceInventory.py --repo /trusted/mirror.git --sha <exact-40-hex-commit> --output-directory /trusted/evidence/unique-run -troubleshoot
python -m unittest discover -s tests -p test_generate_source_inventory.py -v
```

Use a fresh output directory per run, require exit code zero and check that the report revision equals the requested exact source before using the files. The tool does not build or execute candidate code. It records declared project framework/package/assembly/project references and imports, SHA-256 of exact tracked binary bytes, and lexical workflow action references. LFS pointers, symlinks, submodules and unpinned/local/dynamic action references are recorded as unresolved rather than followed. The partial CycloneDX 1.5 source-input SBOM marks composition incomplete, CI-only components excluded, and runtime/vendor tool versions unverified. It is not an evaluated dependency graph. Schema validation and actual candidate execution remain pending. No scanner is installed locally.

## Required next validation

1. Execute the reviewed tool on the actual exact candidate and default-branch CI policy revisions, validate the CycloneDX schema, retain output digests and independently review all unresolved inputs.
2. On clean Windows build workers, inventory resolved managed/native references, shipped nested ZIP and embedded resources, exact runtime/external provider binaries, hashes, signatures, versions, source and license/notice obligations. Produce complete artifact-specific SBOMs rather than copying source inventory.
3. Qualify a pinned SBOM scanner and vulnerability scanner version in the independent verifier. Record verified tool distribution hashes, scanner/database versions and timestamps, raw results and applicability decisions. Run against actual supported deployed binaries and release artifact. Distinguish no match from no vulnerability and from absent package recognition. Retain baseline and updated database results where relevant.
4. Reconcile all findings, applicable upstream advisories, license compliance and manual unsupported-package investigations. Add regression/fault/soak evidence under V003–V009 and close V008 only when complete.

No production key, scanner credentials, publication, or repository ruleset is provided by this tool.
