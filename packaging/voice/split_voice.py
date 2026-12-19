"""Split a trusted voice bundle into required materials and optional dependencies.

The material component is an input to the future full MOD main package, not a
completed MOD installer. Source bundles are read-only; every output must be new.
The caller supplies an independent inventory digest, never an adjacent sidecar.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import sys
import zipfile


class SplitError(ValueError):
    """Stable, path-free failure category."""


MANIFEST = "split-release.json"
HELPERS = ("split_voice.py", "prepare_split_voice.py")
LOCK_MANIFESTS = (
    "voice-wheels.json",
    "locks/voice-cu128-win-x64-cp310.artifacts.json",
    "locks/source-wheel-build-tools.artifacts.json",
)
HASH = re.compile(r"[0-9a-f]{64}\Z")
MAX_JSON = 16 * 1024**2
MAX_FILES = 20000
README = (
    "Lilith voice materials - split distribution candidate\n\n"
    "This contains the voice models, references, configuration, bundled Python\n"
    "and preparation tools. It is not a full MOD installer.\n"
    "Run Prepare-Split-Voice.cmd to select TUNA, global, auto or offline.\n"
    "Optional offline dependencies: unpack the matching component beside this\n"
    "folder and name its folder LilithVoiceDependencies. Keep both manifests.\n"
    "Absent offline dependencies are downloaded with fixed hashes; models are\n"
    "always required locally and are never fetched by dependency mirrors.\n"
    "New sibling LilithVoiceAssembled and LilithVoicePrepared folders are used.\n"
    "Existing folders are refused. No game or player profile is changed.\n"
    "Dependency readiness is not synthesis or MOD installation acceptance.\n"
    "This candidate is not publisher-signed.\n"
).encode("utf-8")


def require(condition, code):
    if not condition:
        raise SplitError(code)


def safe_path(value):
    require(isinstance(value, str) and value and len(value) <= 1024, "relative_path_invalid")
    require(not any(c in value for c in '\\:<>"|?*'), "relative_path_invalid")
    path = PurePosixPath(value)
    require(not path.is_absolute() and str(path) == value, "relative_path_invalid")
    for part in path.parts:
        require(part not in (".", "..") and not part.endswith((" ", "."))
                and not any(ord(c) < 32 for c in part), "relative_path_invalid")
        require(not re.fullmatch(r"(?i)(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?", part),
                "relative_path_invalid")
    return value


def regular(path, *, file=False):
    path = Path(path)
    require(not str(path).startswith(("\\\\", "//")), "path_unsafe")
    for item in (path, *path.parents):
        try:
            info = item.lstat()
        except FileNotFoundError:
            continue
        require(not stat.S_ISLNK(info.st_mode)
                and not getattr(info, "st_file_attributes", 0) & 0x400, "path_unsafe")
        require(stat.S_ISDIR(info.st_mode) or stat.S_ISREG(info.st_mode), "path_unsafe")
        if stat.S_ISREG(info.st_mode):
            require(info.st_nlink == 1, "path_unsafe")
    if file:
        require(path.is_file(), "required_file_missing")
    return path


def digest(path):
    regular(path, file=True)
    h = hashlib.sha256()
    with Path(path).open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024**2), b""):
            h.update(chunk)
    return h.hexdigest()


def record(path, relative):
    return {"path": safe_path(relative), "size": path.stat().st_size, "sha256": digest(path)}


def unique(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "duplicate_json_key")
        result[key] = value
    return result


def load_json(path, expected=None):
    regular(path, file=True)
    require(path.stat().st_size <= MAX_JSON, "manifest_too_large")
    if expected is not None:
        require(isinstance(expected, str) and HASH.fullmatch(expected), "digest_required")
        require(digest(path) == expected, "input_digest_mismatch")
    try:
        return json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=unique)
    except (UnicodeError, json.JSONDecodeError):
        raise SplitError("manifest_invalid") from None


def encode(value):
    return (json.dumps(value, sort_keys=True, ensure_ascii=False, indent=2) + "\n").encode("utf-8")


def entries(value):
    require(isinstance(value, list) and 0 < len(value) <= MAX_FILES, "inventory_invalid")
    result, folded = {}, set()
    for item in value:
        require(isinstance(item, dict) and set(item) == {"path", "size", "sha256"}, "inventory_invalid")
        name = safe_path(item["path"])
        require(name.casefold() not in folded, "path_collision")
        require(type(item["size"]) is int and 0 <= item["size"] <= 64 * 1024**3, "inventory_invalid")
        require(isinstance(item["sha256"], str) and HASH.fullmatch(item["sha256"]), "inventory_invalid")
        result[name] = item
        folded.add(name.casefold())
    # A path cannot be both a file and a directory, even with case differences.
    for name in result:
        require(not any(str(parent).casefold() in folded for parent in PurePosixPath(name).parents
                        if str(parent) != "."), "path_collision")
    return result


def tree(root):
    regular(root)
    require(root.is_dir(), "component_missing")
    result, folded = set(), set()
    for current, directories, files in os.walk(root, followlinks=False):
        for name in directories + files:
            path = Path(current) / name
            regular(path)
            relative = safe_path(path.relative_to(root).as_posix())
            require(relative.casefold() not in folded, "path_collision")
            folded.add(relative.casefold())
            if path.is_file():
                result.add(relative)
            require(len(folded) <= MAX_FILES * 2, "inventory_too_large")
    return result


def verify_file(path, item):
    regular(path, file=True)
    require(path.stat().st_size == item["size"] and digest(path) == item["sha256"], "file_identity_mismatch")


def verify_tree(root, files):
    require(tree(root) == set(files), "unexpected_or_missing_files")
    for name, item in files.items():
        verify_file(root / name, item)


def disjoint(a, b):
    return a != b and a not in b.parents and b not in a.parents


def new_outputs(targets, sources):
    targets = [Path(os.path.abspath(p)) for p in targets]
    sources = [Path(os.path.abspath(p)) for p in sources]
    for target in targets:
        regular(target)
        require(not target.exists(), "destination_must_be_new")
        require(all(disjoint(target, source) for source in sources), "source_output_overlap")
    for index, target in enumerate(targets):
        require(all(disjoint(target, other) for other in targets[index + 1:]), "output_overlap")
    return targets


def copy_exact(source, target, item):
    verify_file(source, item)
    regular(target)
    target.parent.mkdir(parents=True, exist_ok=True)
    with source.open("rb") as src, target.open("xb") as dst:
        shutil.copyfileobj(src, dst, 1024**2)
    verify_file(target, item)


def artifact_map(bundle, files):
    artifacts, runtime_local = {}, set()
    for name in LOCK_MANIFESTS:
        require(name in files, "required_metadata_missing")
        manifest = load_json(bundle / name, files[name]["sha256"])
        require(isinstance(manifest, dict) and manifest.get("schemaVersion") == 1
                and isinstance(manifest.get("artifacts"), list), "artifact_manifest_invalid")
        for artifact in manifest["artifacts"]:
            require(isinstance(artifact, dict), "artifact_manifest_invalid")
            sha, filename = artifact.get("sha256"), artifact.get("filename")
            require(isinstance(sha, str) and HASH.fullmatch(sha)
                    and isinstance(filename, str) and "/" not in filename, "artifact_manifest_invalid")
            path = safe_path("cache/" + sha + "/" + filename)
            require(path in files and files[path]["size"] == artifact.get("size")
                    and files[path]["sha256"] == sha, "cache_inventory_mismatch")
            require(isinstance(artifact.get("sources"), list), "artifact_manifest_invalid")
            if path in artifacts:
                require({k: v for k, v in artifacts[path].items() if k != "id"}
                        == {k: v for k, v in artifact.items() if k != "id"}, "artifact_identity_conflict")
            else:
                artifacts[path] = artifact
            if name == "voice-wheels.json" and not artifact["sources"]:
                runtime_local.add(path)
    require({name for name in files if name.startswith("cache/")} == set(artifacts), "cache_inventory_mismatch")
    require(all(a["sources"] or name in runtime_local for name, a in artifacts.items()),
            "nonruntime_local_artifact")
    return artifacts, runtime_local


def launcher(manifest_sha256):
    text = (
        '@echo off\r\nsetlocal\r\n'
        'echo 1. Tsinghua TUNA first (default)\r\n'
        'echo 2. Global sources first\r\n'
        'echo 3. Automatic transfer probe\r\n'
        'echo 4. Offline dependencies only\r\n'
        'choice /C 1234 /N /T 20 /D 1 /M "Dependency source [1-4]: "\r\n'
        'set "VOICE_SOURCE=mainland"\r\n'
        'if errorlevel 2 set "VOICE_SOURCE=global"\r\n'
        'if errorlevel 3 set "VOICE_SOURCE=auto"\r\n'
        'if errorlevel 4 set "VOICE_SOURCE=offline"\r\n'
        '"%~dp0bundle\\payload\\runtime\\python-base\\python.exe" -I -B "%~dp0prepare_split_voice.py" '
        '--main "%~dp0." --manifest-sha256 ' + manifest_sha256 + ' --preset %VOICE_SOURCE% '
        '--assembled "%~dp0..\\LilithVoiceAssembled" --destination "%~dp0..\\LilithVoicePrepared"\r\n'
        'set "VOICE_EXIT=%ERRORLEVEL%"\r\npause\r\nexit /b %VOICE_EXIT%\r\n'
    )
    return text.encode("ascii")


def validate_component(root, expected_sha256, *, component):
    require(component in ("main", "dependencies"), "component_invalid")
    root = Path(os.path.abspath(root))
    manifest = load_json(root / MANIFEST, expected_sha256)
    require(isinstance(manifest, dict) and set(manifest) == {
        "schemaVersion", "kind", "sourceInventorySha256", "sourceReleaseSha256", "files",
        "main", "dependencies", "helpers"}, "split_manifest_invalid")
    require(type(manifest["schemaVersion"]) is int and manifest["schemaVersion"] == 1
            and manifest["kind"] == "LilithVoiceSplitMaterials", "split_manifest_invalid")
    files = entries(manifest["files"])
    helpers = entries(manifest["helpers"])
    require(set(helpers) == set(HELPERS), "helper_inventory_invalid")
    main, dependencies = manifest["main"], manifest["dependencies"]
    require(isinstance(main, list) and isinstance(dependencies, list)
            and all(isinstance(n, str) for n in main + dependencies), "component_partition_invalid")
    require(len(set(main + dependencies)) == len(main + dependencies)
            and set(main + dependencies) == set(files), "component_partition_invalid")
    require(all(name.startswith("cache/") for name in dependencies), "dependencies_cannot_contain_models")
    for field, name in (("sourceInventorySha256", "bundle-files.json"), ("sourceReleaseSha256", "release.json")):
        require(name in files and files[name]["sha256"] == manifest[field], "source_binding_mismatch")
    selected = {"bundle/" + n: files[n] for n in manifest[component]}
    selected[MANIFEST] = record(root / MANIFEST, MANIFEST)
    if component == "main":
        selected.update(helpers)
        for name, data in (("Prepare-Split-Voice.cmd", launcher(expected_sha256)), ("START-HERE.txt", README)):
            selected[name] = {"path": name, "size": len(data), "sha256": hashlib.sha256(data).hexdigest()}
    verify_tree(root, selected)
    if component == "main":
        original = load_json(root / "bundle/bundle-files.json", manifest["sourceInventorySha256"])
        require(isinstance(original, dict) and original.get("schemaVersion") == 1, "inventory_invalid")
        require(entries(original.get("files")) == {n: e for n, e in files.items() if n != "bundle-files.json"},
                "source_inventory_mismatch")
        artifacts, local = artifact_map(root / "bundle", files)
        require(set(dependencies) == set(artifacts) - local, "dependency_partition_mismatch")
    return manifest


def archive_component(source, destination):
    regular(destination)
    with zipfile.ZipFile(destination, "x", allowZip64=True) as package:
        for relative in sorted(tree(source)):
            path = source / relative
            info = zipfile.ZipInfo(relative, date_time=(1980, 1, 1, 0, 0, 0))
            info.external_attr = (stat.S_IFREG | 0o644) << 16
            info.compress_type = zipfile.ZIP_STORED if path.suffix.lower() == ".whl" else zipfile.ZIP_DEFLATED
            with path.open("rb") as src, package.open(info, "w", force_zip64=True) as dst:
                shutil.copyfileobj(src, dst, 1024**2)
    sha = digest(destination)
    with destination.with_suffix(destination.suffix + ".sha256").open("x", encoding="utf-8", newline="\n") as stream:
        stream.write(sha + "  " + destination.name + "\n")
    return {"bytes": destination.stat().st_size, "sha256": sha}


def build(source, source_inventory_sha256, main_output, dependencies_output,
          main_archive=None, dependencies_archive=None):
    source = Path(os.path.abspath(source))
    code = Path(__file__).absolute().parent
    targets = [main_output, dependencies_output]
    archives = [Path(a) for a in (main_archive, dependencies_archive) if a is not None]
    targets += [p for a in archives for p in (a, a.with_suffix(a.suffix + ".sha256"))]
    main_output, dependencies_output, *_ = new_outputs(targets, [source, code])
    inventory = load_json(source / "bundle-files.json", source_inventory_sha256)
    require(isinstance(inventory, dict) and inventory.get("schemaVersion") == 1, "inventory_invalid")
    files = entries(inventory.get("files"))
    require("bundle-files.json" not in files, "inventory_self_reference")
    files["bundle-files.json"] = record(source / "bundle-files.json", "bundle-files.json")
    verify_tree(source, files)
    artifacts, local = artifact_map(source, files)
    dependencies = sorted(set(artifacts) - local)
    main = sorted(set(files) - set(dependencies))
    require("release.json" in files, "required_metadata_missing")
    manifest = {
        "schemaVersion": 1, "kind": "LilithVoiceSplitMaterials",
        "sourceInventorySha256": source_inventory_sha256,
        "sourceReleaseSha256": files["release.json"]["sha256"],
        "files": [files[n] for n in sorted(files)], "main": main, "dependencies": dependencies,
        "helpers": [record(code / name, name) for name in HELPERS],
    }
    data = encode(manifest)
    sha = hashlib.sha256(data).hexdigest()
    for root, names in ((main_output, main), (dependencies_output, dependencies)):
        root.mkdir(parents=True, exist_ok=False)
        (root / MANIFEST).write_bytes(data)
        for name in names:
            copy_exact(source / name, root / "bundle" / name, files[name])
    for item in manifest["helpers"]:
        copy_exact(code / item["path"], main_output / item["path"], item)
    (main_output / "Prepare-Split-Voice.cmd").write_bytes(launcher(sha))
    (main_output / "START-HERE.txt").write_bytes(README)
    for component, root in (("main", main_output), ("dependencies", dependencies_output)):
        validate_component(root, sha, component=component)
    result = {"status": "VoiceMaterialsSplitNotFullModInstaller", "manifestSha256": sha,
              "sourceInventorySha256": source_inventory_sha256,
              "mainFiles": len(main), "dependencyFiles": len(dependencies),
              "mainBytes": sum(files[n]["size"] for n in main),
              "dependencyBytes": sum(files[n]["size"] for n in dependencies),
              "localOnlyRuntimeWheels": len(local), "modelsRemainInMain": True}
    for component, root, archive in (("main", main_output, main_archive),
                                      ("dependencies", dependencies_output, dependencies_archive)):
        if archive is not None:
            result[component + "Archive"] = archive_component(root, Path(archive))
    return result


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--source-inventory-sha256", required=True)
    parser.add_argument("--main-output", type=Path, required=True)
    parser.add_argument("--dependencies-output", type=Path, required=True)
    parser.add_argument("--main-archive", type=Path)
    parser.add_argument("--dependencies-archive", type=Path)
    args = parser.parse_args(argv)
    try:
        print(json.dumps(build(args.source, args.source_inventory_sha256, args.main_output,
                               args.dependencies_output, args.main_archive, args.dependencies_archive)))
        return 0
    except (SplitError, OSError, ValueError, TypeError, KeyError) as error:
        print(json.dumps({"status": "Failed", "category": str(error) if isinstance(error, SplitError)
                          else type(error).__name__}))
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
