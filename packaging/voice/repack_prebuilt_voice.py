"""Build the inference-only dependency ZIP from the pinned Beta.4 ZIP.

Does not extract or execute archived code. The original pinned wheel builder
is still supported for rebuilding from scratch. This conversion verifies
contents only. The resulting package still needs install and synthesis tests.
"""
from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import zipfile


spec = importlib.util.spec_from_file_location("build_prebuilt_voice", Path(__file__).with_name("build_prebuilt_voice.py"))
builder = importlib.util.module_from_spec(spec)
spec.loader.exec_module(builder)
split, prepare = builder.split, builder.prepare

BETA4_SHA256 = "d682ad33514fe1336d27acc2cccdbf97a8a8e75c01a530113063aceaf1dd3f18"
SITE = "runtime/python/Lib/site-packages/"
OUTPUT = "LilithDependencies-voice-cu128-prebuilt-20261219.zip"
MANIFEST = "prepared-voice.json"


def _transfer(source, target):
    manifest = json.loads(source.read(MANIFEST), object_pairs_hook=split.unique)
    split.require(manifest["componentId"] == "voice-cu128-cp310-20261008-v1", "unexpected_component")
    files = {item["path"]: item for item in manifest["files"]}
    split.require(len(files) == len(manifest["files"]) == len(source.infolist()) - 1
                  and set(source.namelist()) == set(files) | {MANIFEST}, "unexpected_inventory")
    drop = {SITE + path for path in prepare.BUILD_LIBRARIES}
    changed = {
        SITE + prepare.TORCH_RECORD: prepare.inference_record(source.read(SITE + prepare.TORCH_RECORD)),
        SITE + "sitecustomize.py": builder.inference_bootstrap(),
        "runtime/python/lilith-component.json": builder.component_marker(),
    }
    split.require(drop | changed.keys() <= files.keys(), "inference_inputs_missing")
    for name in drop:
        del files[name]
    for name, item in files.items():
        with target.open(name, "w") as dest:
            if name in changed:
                data = changed[name]
                item.update(size=len(data), sha256=hashlib.sha256(data).hexdigest())
                dest.write(data)
            else:
                digest = hashlib.sha256()
                with source.open(name) as src:
                    for block in iter(lambda: src.read(1024 ** 2), b""):
                        digest.update(block)
                        dest.write(block)
                split.require(source.getinfo(name).file_size == item["size"] and
                              digest.hexdigest() == item["sha256"], "prebuilt_file_mismatch")
    manifest.update(componentId=builder.COMPONENT, files=list(files.values()))
    raw = split.encode(manifest)
    with target.open(MANIFEST, "w") as dest:
        dest.write(raw)
    return hashlib.sha256(raw).hexdigest()


def repack(source_path, output):
    source_path = split.regular(Path(source_path).absolute(), file=True)
    output, = split.new_outputs([output], [source_path])
    archive = output / OUTPUT
    with source_path.open("rb") as stream:
        digest = hashlib.sha256()
        for block in iter(lambda: stream.read(1024 ** 2), b""):
            digest.update(block)
        split.require(digest.hexdigest() == BETA4_SHA256, "prebuilt_source_mismatch")
        stream.seek(0)
        output.mkdir(parents=True)
        with zipfile.ZipFile(stream) as source, zipfile.ZipFile(
                archive, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=1) as target:
            manifest_digest = _transfer(source, target)
    descriptor = {"voiceDependencies": {"fileName": archive.name, "bytes": archive.stat().st_size,
                                        "sha256": split.digest(archive)},
                  "prebuiltVoiceManifestSha256": manifest_digest}
    with (output / "voice-dependencies-descriptor.json").open("xb") as dest:
        dest.write(split.encode(descriptor))
    return descriptor


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--beta4", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    print(json.dumps(repack(args.beta4, args.output)))
