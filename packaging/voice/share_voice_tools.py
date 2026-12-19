"""Create new full-product materials from a trusted standalone voice bundle.

Retain both license notices. The full builder must match each omitted executable
against the local-tools inventory before this variant may be packaged.
"""
from __future__ import annotations

import argparse
import importlib.util
import json
from pathlib import Path
import shutil


spec = importlib.util.spec_from_file_location("refresh", Path(__file__).with_name("refresh_voice_materials.py"))
refresh = importlib.util.module_from_spec(spec)
spec.loader.exec_module(refresh)
split = refresh.split
TOOLS = "runtime/Tools/v1-win-x64-20261008/ffmpeg"
PAIR = ("ffmpeg.exe", "ffprobe.exe")
MARKER = "runtime/bootstrap/shared-ffmpeg.v1.json"
SITE = "runtime/bootstrap/sitecustomize.py"


def build(source, source_hash, destination):
    source, destination = Path(source).absolute(), Path(destination).absolute()
    original = split.validate_component(source, source_hash, component="main")
    split.new_outputs([destination], [source])
    payload = source / "bundle/payload"
    omitted = {"runtime/ffmpeg/" + name for name in PAIR}
    assets = split.load_json(source / "bundle/voice-assets.json")
    files = {item["path"]: item for item in assets["files"]}
    split.require(MARKER not in files and SITE in files and
                  {p for p in files if p.startswith("runtime/ffmpeg/")} == omitted, "ffmpeg_pair_required")
    identities = []
    for name in PAIR:
        path = "runtime/ffmpeg/" + name
        split.verify_file(payload / path, files[path])
        identities.append(split.record(payload / path, name))
    excluded = {payload / p for p in omitted}
    shutil.copytree(source, destination, ignore=lambda directory, names:
                    [name for name in names if Path(directory) / name in excluded])
    bundle = destination / "bundle"
    target = bundle / "payload"
    shutil.copyfile(Path(__file__).with_name("prepare_voice.py"), bundle / "prepare_voice.py")
    shutil.copyfile(Path(__file__).with_name("voice_sitecustomize.py"), target / SITE)
    (target / MARKER).write_bytes(split.encode({"schemaVersion": 1, "directory": TOOLS, "files": identities}))
    result = refresh.reseal(destination, original, {SITE, MARKER}, omitted)
    return {**result, "requiresSharedTools": True, "sharedBytes": sum(item["size"] for item in identities)}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", required=True, type=Path)
    parser.add_argument("--source-sha256", required=True)
    parser.add_argument("--destination", required=True, type=Path)
    args = parser.parse_args()
    print(json.dumps(build(args.source, args.source_sha256, args.destination)))
