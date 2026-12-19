#!/usr/bin/env python3
"""Packages the plugin for Jellyfin and (optionally) adds the release to manifest.json.

    python3 scripts/package.py --version 1.0.0.0 --publish-dir publish --out dist \
        [--source-url https://github.com/OWNER/REPO/releases/download/v1.0.0/clipper_1.0.0.0.zip] \
        [--manifest manifest.json] [--changelog "What changed"]

Writes dist/clipper_<version>.zip containing the plugin DLL and a meta.json, prints its MD5, and when
--manifest and --source-url are given, inserts the version into the plugin repository manifest.
"""
import argparse
import datetime
import hashlib
import json
import os
import re
import sys
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def read_build_yaml():
    """Minimal reader for the flat build.yaml (avoids a PyYAML dependency)."""
    data, key, folded, items = {}, None, [], None
    with open(os.path.join(ROOT, "build.yaml"), encoding="utf-8") as f:
        for raw in f:
            line = raw.rstrip("\n")
            if not line.strip() or line.strip() == "---":
                continue
            if line.startswith("  ") and key:
                text = line.strip()
                if items is not None and text.startswith("- "):
                    items.append(text[2:].strip().strip('"'))
                else:
                    folded.append(text)
                data[key] = items if items is not None else " ".join(folded)
                continue
            m = re.match(r'^([A-Za-z]+):\s*(.*)$', line)
            if not m:
                continue
            key, value = m.group(1), m.group(2).strip()
            folded, items = [], None
            if value == ">":
                data[key] = ""
            elif value == "":
                items = []
                data[key] = items
            else:
                data[key] = value.strip('"')
    return data


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--version", required=True, help="Four part version, e.g. 1.0.0.0")
    p.add_argument("--publish-dir", default="publish")
    p.add_argument("--out", default="dist")
    p.add_argument("--source-url")
    p.add_argument("--manifest")
    p.add_argument("--changelog", default="")
    p.add_argument("--owner", default=os.environ.get("GITHUB_REPOSITORY_OWNER", ""))
    args = p.parse_args()

    if not re.fullmatch(r"\d+\.\d+\.\d+\.\d+", args.version):
        sys.exit(f"version must have four parts, got {args.version!r}")

    meta = read_build_yaml()
    timestamp = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    os.makedirs(args.out, exist_ok=True)

    plugin_meta = {
        "category": meta["category"],
        "changelog": args.changelog,
        "description": meta["description"],
        "guid": meta["guid"],
        "name": meta["name"],
        "overview": meta["overview"],
        "owner": args.owner,
        "targetAbi": meta["targetAbi"],
        "timestamp": timestamp,
        "version": args.version,
        "status": "Active",
        "autoUpdate": True,
        "imagePath": "",
        "assemblies": [],
    }

    zip_path = os.path.join(args.out, f"clipper_{args.version}.zip")
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as z:
        for artifact in meta["artifacts"]:
            src = os.path.join(args.publish_dir, artifact)
            if not os.path.isfile(src):
                sys.exit(f"missing {src}; run dotnet publish first")
            z.write(src, artifact)
        z.writestr("meta.json", json.dumps(plugin_meta, indent=2))

    with open(zip_path, "rb") as f:
        checksum = hashlib.md5(f.read()).hexdigest()
    print(f"{zip_path} md5={checksum}")

    if args.manifest and args.source_url:
        manifest = []
        if os.path.exists(args.manifest):
            with open(args.manifest, encoding="utf-8") as f:
                manifest = json.load(f)
        entry = next((e for e in manifest if e.get("guid") == meta["guid"]), None)
        if entry is None:
            entry = {"guid": meta["guid"], "versions": []}
            manifest.append(entry)
        entry.update({
            "name": meta["name"],
            "description": meta["description"],
            "overview": meta["overview"],
            "owner": args.owner,
            "category": meta["category"],
        })
        versions = [v for v in entry.get("versions", []) if v.get("version") != args.version]
        versions.insert(0, {
            "version": args.version,
            "changelog": args.changelog,
            "targetAbi": meta["targetAbi"],
            "sourceUrl": args.source_url,
            "checksum": checksum,
            "timestamp": timestamp,
        })
        entry["versions"] = versions
        with open(args.manifest, "w", encoding="utf-8") as f:
            json.dump(manifest, f, indent=2)
            f.write("\n")
        print(f"updated {args.manifest}")


if __name__ == "__main__":
    main()
