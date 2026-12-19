"""Refresh a pinned public voice material tree with explicit reviewed inputs.

The caller supplies exact Japanese after-images and sanitized weights, never an
installed runtime or player profile. Existing Chinese/public base assets remain
byte-identical. Outputs are new and legacy online acquisition remains possible.
"""
from __future__ import annotations

import argparse
import importlib.util
import json
from pathlib import Path
import shutil


def helper(name):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(name + ".py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


split = helper("split_voice")
stage = helper("stage_voice")


def build(source, source_hash, destination, japanese, weights, voice_host, msvc=None):
    source, destination, japanese, weights, voice_host = map(Path, (source, destination, japanese, weights, voice_host))
    original = split.validate_component(source, source_hash, component="main")
    split.new_outputs([destination], [source, japanese, weights, voice_host.parent])
    # Every explicit Japanese input is selected below. No directory-wide copy of
    # the deployment receipt, profiles, service logs or training tree is allowed.
    overlays = {"runtime/LilithVoiceHost.exe": voice_host,
                "runtime/japanese_interjections.py": voice_host.parent / "japanese_interjections.py"}
    for family in ("clips", "references"):
        entries = sorted((japanese / "preview/config/ja-native-e4-v1" / family).glob("*.wav"))
        split.require(len(entries) == 9, "japanese_cue_count")
        for path in entries:
            overlays["runtime/config/ja-native-e4-v1/" + family + "/" + path.name] = path
    model_names = {"t2s_weights_path": "lilith_ja_official_v1-e4.ckpt",
                   "vits_weights_path": "lilith_ja_official_v1_e4_s1096.pth"}
    for name in model_names.values():
        overlays["runtime/config/ja-native-e4-v1/weights/" + name] = weights / name
    if msvc is not None:
        msvc = Path(msvc)
        for path in sorted(msvc.glob("*.dll")):
            overlays["runtime/python-base/Library/bin/" + path.name] = path
            if not (source / "bundle/payload/runtime/python-base" / path.name).exists():
                overlays["runtime/python-base/" + path.name] = path
        overlays["runtime/licenses/Microsoft-Visual-C-Runtime-LICENSE.txt"] = msvc / "LICENSE.txt"
    for path in overlays.values():
        split.regular(path, file=True)
        stage.scan_file(path, stage.private_path_needles([source, japanese, weights, voice_host.parent]))
    shutil.copytree(source, destination)
    bundle = destination / "bundle"
    payload = bundle / "payload"
    shutil.copy2(Path(__file__).with_name("prepare_voice.py"), bundle / "prepare_voice.py")
    for relative, path in overlays.items():
        target = payload / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(path, target)
    # Start from existing portable profiles. Only approved Japanese v2 model
    # references change; CPU/CUDA precision and original Chinese settings stay.
    for name in ("ja-cpu.yaml", "ja-cuda.yaml"):
        target = payload / "runtime/config" / name
        # Public profiles deliberately use JSON (a YAML subset), avoiding a
        # machine-dependent YAML parser in the build bootstrap interpreter.
        profile = split.load_json(target)
        for section in ("custom", "v2"):
            if section in profile:
                for key, model in model_names.items():
                    profile[section][key] = "../config/ja-native-e4-v1/weights/" + model
        target.write_bytes(split.encode(profile))
    bank = split.load_json(japanese / "preview/config/japanese-interjections.v1.json")
    bank["model_sha256"] = {key: split.digest(weights / name) for key, name in model_names.items()}
    (payload / "runtime/config/japanese-interjections.v1.json").write_bytes(split.encode(bank))
    changed = set(overlays) | {"runtime/config/ja-cpu.yaml", "runtime/config/ja-cuda.yaml",
                               "runtime/config/japanese-interjections.v1.json"}
    result = reseal(destination, original, changed)
    return {**result, "japaneseCueEntries": len(bank["entries"]), "retiredFixedDialogueSupplementIncluded": False}


def reseal(destination, original, changed, omitted=()):
    """Rebuild all three inventories only in a newly copied staging tree."""
    bundle = destination / "bundle"
    payload = bundle / "payload"
    assets_path = bundle / "voice-assets.json"
    assets = split.load_json(assets_path)
    entries = {entry["path"]: entry for entry in assets["files"]}
    for relative in omitted:
        del entries[relative]
    for relative in changed:
        entries[relative] = split.record(payload / relative, relative) | {"root": "payload", "source": relative}
    assets["files"] = [entries[key] for key in sorted(entries)]
    assets_path.write_bytes(split.encode(assets))
    release = split.load_json(bundle / "release.json")
    release["assets"]["sha256"] = split.digest(assets_path)
    (bundle / "release.json").write_bytes(split.encode(release))
    inventory_path = bundle / "bundle-files.json"
    inventory = split.load_json(inventory_path)
    inventory_entries = {entry["path"]: entry for entry in inventory["files"]}
    for relative in omitted:
        del inventory_entries["payload/" + relative]
    for relative in {"payload/" + name for name in changed} | {"voice-assets.json", "release.json", "prepare_voice.py"}:
        inventory_entries[relative] = split.record(bundle / relative, relative)
    inventory["files"] = [inventory_entries[key] for key in sorted(inventory_entries)]
    inventory_path.write_bytes(split.encode(inventory))
    files = dict(inventory_entries)
    files["bundle-files.json"] = split.record(inventory_path, "bundle-files.json")
    manifest = dict(original)
    manifest["sourceInventorySha256"] = split.digest(inventory_path)
    manifest["sourceReleaseSha256"] = split.digest(bundle / "release.json")
    manifest["files"] = [files[key] for key in sorted(files)]
    manifest["main"] = sorted(set(files) - set(manifest["dependencies"]))
    (destination / split.MANIFEST).write_bytes(split.encode(manifest))
    digest = split.digest(destination / split.MANIFEST)
    (destination / "Prepare-Split-Voice.cmd").write_bytes(split.launcher(digest))
    split.validate_component(destination, digest, component="main")
    return {"status": "UpdatedPublicVoiceMaterials", "manifestSha256": digest,
            "mainFiles": len(manifest["main"]), "changedAssets": len(changed),
            "modelsRemainInMain": True}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("source", "destination", "japanese", "weights", "voice-host"):
        parser.add_argument("--" + name, type=Path, required=True)
    parser.add_argument("--source-sha256", required=True)
    parser.add_argument("--msvc", type=Path)
    args = parser.parse_args()
    print(json.dumps(build(args.source, args.source_sha256, args.destination, args.japanese,
                           args.weights, args.voice_host, args.msvc)))


if __name__ == "__main__":
    main()
