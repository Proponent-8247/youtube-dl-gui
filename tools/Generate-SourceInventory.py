#!/usr/bin/env python3
"""Inventory exact Git source objects without building candidate code.
Usage: python -I Generate-SourceInventory.py --repo /trusted/mirror.git
       --sha FULL_COMMIT --output-directory /trusted/evidence [-troubleshoot]
The CycloneDX document is a partial source-input SBOM, not a deployed SBOM.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import xml.etree.ElementTree as ET


MAX_XML = 4 * 1024 * 1024
MAX_BINARY = 256 * 1024 * 1024
REPO_NAME = "Proponent-8247/youtube-dl-gui"
BINARY_SUFFIXES = {".exe", ".dll", ".msi", ".nupkg", ".sys", ".so", ".dylib"}
DYNAMIC_TOOLS = ["yt-dlp", "yt-dlp-nightly", "youtube-dl", "youtube-dl-nightly", "FFmpeg", "FFprobe", "ImageMagick"]


def git(repo, *args):
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith("GIT_")}
    env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull,
               GIT_NO_REPLACE_OBJECTS="1", GIT_OPTIONAL_LOCKS="0", GIT_TERMINAL_PROMPT="0")
    return subprocess.run(["git", "--no-replace-objects", "--no-pager", "-C", str(repo), *args],
                          env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE, timeout=120, check=True).stdout


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def read_blob(repo, oid, size, limit):
    if size > limit:
        raise ValueError("Source inventory input exceeds its read budget: " + oid)
    data = git(repo, "cat-file", "blob", oid)
    if len(data) != size:
        raise ValueError("Git blob size mismatch: " + oid)
    return data


def xml_inventory(data):
    # No MSBuild evaluation, imports, assembly loading or package restore.
    # Require UTF-8 (including BOM); UTF-16 must not bypass the DTD check.
    text = data.decode("utf-8-sig", "strict")
    if "<!DOCTYPE" in text.upper() or "<!ENTITY" in text.upper():
        raise ValueError("XML DTD/entity declarations are not accepted")
    root = ET.fromstring(data)
    rows = {"frameworks": [], "references": [], "package_references": [], "project_references": [], "imports": []}
    for node in root.iter():
        name = node.tag.rsplit("}", 1)[-1]
        if name in {"TargetFrameworkVersion", "TargetFramework", "TargetFrameworks"}:
            if node.text:
                rows["frameworks"].extend(v.strip() for v in node.text.split(";") if v.strip())
        elif name in {"Reference", "PackageReference", "ProjectReference", "Import", "package"}:
            value = node.get("Include") or node.get("Update") or node.get("Project") or node.get("id")
            if not value:
                continue
            target = {"Reference": "references", "PackageReference": "package_references",
                      "package": "package_references", "ProjectReference": "project_references", "Import": "imports"}[name]
            row = {"name": value}
            for child in node:
                key = child.tag.rsplit("}", 1)[-1]
                if key in {"Version", "HintPath"} and child.text:
                    row[key.lower()] = child.text.strip()
            if node.get("Version") or node.get("version"):
                row["version"] = node.get("Version") or node.get("version")
            if node.get("Condition"):
                row["condition"] = node.get("Condition")
            rows[target].append(row)
    rows["frameworks"] = sorted(set(rows["frameworks"]))
    for key in rows:
        if key != "frameworks":
            rows[key] = sorted(rows[key], key=lambda value: json.dumps(value, sort_keys=True))
    return rows


def inventory(repo, revision):
    repo = Path(repo).resolve(strict=True)
    if git(repo, "rev-parse", "--is-bare-repository").strip() != b"true":
        raise ValueError("Use an independently controlled bare Git mirror")
    if not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise ValueError("Exact lowercase 40-hex commit SHA required")
    if git(repo, "rev-parse", "--verify", revision + "^{commit}").strip().decode("ascii") != revision:
        raise ValueError("Revision must be an exact commit object")
    projects, binaries, actions, unresolved = [], [], [], []
    for row in git(repo, "ls-tree", "-r", "-l", "-z", "--full-tree", revision).split(b"\0"):
        if not row:
            continue
        metadata, raw_path = row.split(b"\t", 1)
        mode, kind, oid, size_text = metadata.decode("ascii").split()
        path = raw_path.decode("utf-8", "strict")
        lower = path.lower()
        xml = lower.endswith((".csproj", ".vbproj", ".fsproj", ".projitems", ".shproj", "/packages.config", ".props", ".targets")) or lower == "packages.config"
        binary = Path(lower).suffix in BINARY_SUFFIXES
        workflow = lower.startswith(".github/workflows/") and lower.endswith((".yml", ".yaml"))
        if kind == "commit" or mode == "120000":
            unresolved.append({"path": path, "reason": "submodule or symlink is not followed", "git_object": oid})
            continue
        if not (xml or binary or workflow):
            continue
        if kind != "blob" or mode not in {"100644", "100755"}:
            raise ValueError("Unsupported source inventory entry: " + path)
        size = int(size_text)
        data = read_blob(repo, oid, size, MAX_BINARY if binary else MAX_XML)
        identity = {"path": path, "git_blob": oid, "bytes": size, "sha256": sha256(data)}
        if xml:
            projects.append(dict(identity, **xml_inventory(data)))
        elif binary:
            if data.startswith(b"version https://git-lfs.github.com/spec/v1"):
                unresolved.append(dict(identity, reason="Git LFS pointer; actual binary not present in Git object"))
            else:
                binaries.append(identity)
        else:
            # Lexical action inventory; not a full YAML/workflow evaluator.
            for line in data.decode("utf-8-sig").splitlines():
                match = re.match(r"^\s*(?:-\s*)?uses:\s*[\"']?([^\s\"'#]+)", line)
                if not match:
                    continue
                ref = match.group(1)
                name, marker, version = ref.rpartition("@")
                pinned = bool(marker and re.fullmatch(r"[0-9a-f]{40}", version))
                actions.append({"workflow": path, "uses": ref, "name": name if marker else ref,
                                "version": version if marker else None, "immutable_commit_pin": pinned})
                if not pinned:
                    unresolved.append({"path": path, "reason": "action is local, floating, dynamic or not a full commit pin", "uses": ref})
    return {"schema": 1, "repository": REPO_NAME, "revision": revision,
            "scope": "partial static source-input inventory; not evaluated runtime dependencies",
            "projects": projects, "tracked_binaries": binaries, "workflow_actions": actions,
            "dynamic_tools_unversioned": DYNAMIC_TOOLS, "unresolved": unresolved,
            "vulnerability_scan_performed": False, "runtime_sbom_complete": False}


def cyclonedx(report):
    root_ref = "source:" + report["revision"]
    components = {}
    for project in report["projects"]:
        for framework in project["frameworks"]:
            key = "framework:" + framework
            components[key] = {"type": "framework", "bom-ref": key, "name": ".NET target framework",
                               "version": framework, "properties": [{"name": "audit:scope", "value": "declared target; installed runtime version unverified"}]}
        for package in project["package_references"]:
            name, version = package["name"], package.get("version", "")
            key = "package:" + name + "@" + version
            component = {"type": "library", "bom-ref": key, "name": name,
                         "properties": [{"name": "audit:scope", "value": "declared package reference; resolved transitive graph unverified"}]}
            if version:
                component["version"] = version
            components[key] = component
    for binary in report["tracked_binaries"]:
        key = "file:" + binary["path"]
        components[key] = {"type": "file", "bom-ref": key, "name": binary["path"],
                           "hashes": [{"alg": "SHA-256", "content": binary["sha256"]}],
                           "properties": [{"name": "audit:git_blob", "value": binary["git_blob"]}]}
    for action in report["workflow_actions"]:
        key = "action:" + action["uses"]
        component = {"type": "library", "bom-ref": key, "name": action["name"], "scope": "excluded",
                     "properties": [{"name": "audit:scope", "value": "CI action; not distributed runtime dependency"}]}
        if action["version"]:
            component["version"] = action["version"]
        components[key] = component
    return {"bomFormat": "CycloneDX", "specVersion": "1.5", "version": 1,
            "metadata": {"component": {"type": "application", "bom-ref": root_ref,
                                       "name": REPO_NAME, "version": report["revision"]},
                         "properties": [{"name": "audit:scope", "value": report["scope"]},
                                        {"name": "audit:vulnerability_scan_performed", "value": "false"},
                                        {"name": "audit:dynamic_tools_unversioned", "value": ", ".join(DYNAMIC_TOOLS)}]},
            "components": [components[key] for key in sorted(components)],
            "compositions": [{"aggregate": "incomplete", "assemblies": [root_ref]}]}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", required=True)
    parser.add_argument("--sha", required=True)
    parser.add_argument("--output-directory", required=True)
    parser.add_argument("-troubleshoot", "--troubleshoot", action="store_true")
    args = parser.parse_args(argv)
    try:
        report = inventory(args.repo, args.sha)
        output = Path(args.output_directory)
        output.mkdir(parents=True, exist_ok=True)
        for name, value in (("source-inventory.json", report), ("source-input-sbom.cdx.json", cyclonedx(report))):
            (output / name).write_text(json.dumps(value, indent=2, sort_keys=True, ensure_ascii=True) + "\n", encoding="utf-8", newline="\n")
        print("Partial source inventory generated for " + args.sha, file=sys.stderr)
        if args.troubleshoot:
            print("Projects: {}; tracked binaries: {}; action references: {}; unresolved: {}".format(
                len(report["projects"]), len(report["tracked_binaries"]), len(report["workflow_actions"]), len(report["unresolved"])), file=sys.stderr)
        return 0
    except (OSError, ValueError, ET.ParseError, subprocess.SubprocessError) as error:
        print("Source inventory failed: " + str(error), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
