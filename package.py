#!/usr/bin/env python3
"""Build the plugin and publish it in this folder's plugin repository.

A Jellyfin plugin repository is a manifest (manifest.json) that lists, per
version, a zip to download and its MD5 checksum. This script, at the root of
the repository,

  1. builds the plugin in Release mode,
  2. writes dist/holotype_<version>.zip containing the plugin's DLL,
  3. adds that version to manifest.json, or refreshes it if already listed,
     with the plugin's image (images/holotype.jpg) as the catalog's picture.

Version, target ABI and changelog come from build.yaml. Commit the zip and the
manifest together: the manifest's checksum must match the zip that is served.

    python3 package.py [--base-url URL] [--no-build]

--base-url is where this folder is served from; the default is the main branch
of the GitHub repository.
"""
import argparse
import datetime
import hashlib
import json
import pathlib
import re
import subprocess
import sys
import zipfile

HERE = pathlib.Path(__file__).resolve().parent
PROJECT = "Jellyfin.Plugin.Holotype"
DEFAULT_BASE_URL = "https://raw.githubusercontent.com/HolotypeDB/holotype-jellyfin-plugin/main"
# Jellyfin downloads the image once into the plugin's folder, under the URL's file name, and
# does not fetch it again while that file exists: a new image needs a new file name.
IMAGE = "images/holotype.jpg"


def read_build_yaml():
    """Reads the handful of fields needed; build.yaml is simple enough for this."""
    text = (HERE / "build.yaml").read_text(encoding="utf-8")
    meta = dict(re.findall(r'^(\w+):\s*"(.*)"\s*$', text, flags=re.M))
    for key in ("description", "changelog"):
        block = re.search(rf"^{key}:\s*>\s*\n((?:[ \t]+.*\n?)+)", text, flags=re.M)
        if block:
            meta[key] = " ".join(line.strip() for line in block.group(1).splitlines()).strip()
    missing = [k for k in ("name", "guid", "version", "targetAbi", "framework", "overview", "description", "category", "owner", "changelog") if not meta.get(k)]
    if missing:
        sys.exit(f"build.yaml: missing {', '.join(missing)}")
    return meta


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--base-url", default=DEFAULT_BASE_URL, help="URL this folder is served from")
    parser.add_argument("--no-build", action="store_true", help="package the existing Release build")
    args = parser.parse_args()
    meta = read_build_yaml()
    version = meta["version"]

    project_file = (HERE / PROJECT / f"{PROJECT}.csproj").read_text(encoding="utf-8")
    if f"<Version>{version}</Version>" not in project_file:
        sys.exit(f"build.yaml says version {version}, {PROJECT}.csproj says otherwise; Jellyfin needs them equal")

    if not args.no_build:
        subprocess.run(["dotnet", "build", PROJECT, "-c", "Release", "--nologo", "-v", "quiet"], cwd=HERE, check=True)
    dll = HERE / PROJECT / "bin" / "Release" / meta["framework"] / f"{PROJECT}.dll"
    if not dll.is_file():
        sys.exit(f"{dll} not found; build the plugin first")

    # A fixed timestamp keeps the zip, and so its checksum, the same for the same DLL.
    zip_name = f"holotype_{version}.zip"
    zip_path = HERE / "dist" / zip_name
    zip_path.parent.mkdir(exist_ok=True)
    entry = zipfile.ZipInfo(dll.name, date_time=(2000, 1, 1, 0, 0, 0))
    entry.compress_type = zipfile.ZIP_DEFLATED
    entry.external_attr = 0o644 << 16
    with zipfile.ZipFile(zip_path, "w") as archive:
        archive.writestr(entry, dll.read_bytes(), compresslevel=9)
    checksum = hashlib.md5(zip_path.read_bytes()).hexdigest()  # the algorithm Jellyfin checks

    manifest_path = HERE / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8")) if manifest_path.exists() else []
    package = next((p for p in manifest if p.get("guid") == meta["guid"]), None)
    if package is None:
        package = {"guid": meta["guid"], "versions": []}
        manifest.append(package)
    versions = package.get("versions", [])
    package.clear()
    package.update({k: meta[k] for k in ("guid", "name", "overview", "description", "owner", "category")})
    if (HERE / IMAGE).is_file():
        package["imageUrl"] = f"{args.base_url.rstrip('/')}/{IMAGE}"

    release = {
        "version": version,
        "changelog": meta["changelog"],
        "targetAbi": meta["targetAbi"],
        "sourceUrl": f"{args.base_url.rstrip('/')}/dist/{zip_name}",
        "checksum": checksum,
        "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }
    previous = next((v for v in versions if v.get("version") == version), None)
    if previous and all(previous.get(k) == release[k] for k in release if k != "timestamp"):
        release["timestamp"] = previous["timestamp"]  # nothing changed: keep the manifest stable
    versions = [v for v in versions if v.get("version") != version] + [release]
    # Newest first, which is the order Jellyfin shows them in.
    versions.sort(key=lambda v: tuple(int(n) for n in v["version"].split(".")), reverse=True)
    package["versions"] = versions

    manifest_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"{zip_path.relative_to(HERE)}  md5 {checksum}")
    print(f"manifest.json: {meta['name']} {version} for Jellyfin {meta['targetAbi']}, {release['sourceUrl']}")


if __name__ == "__main__":
    main()
