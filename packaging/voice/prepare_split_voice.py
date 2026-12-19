"""Reassemble trusted voice materials with optional cached or mirrored dependencies.

Models and configuration are mandatory in main. Only fixed, published cache
artifacts can be downloaded. Preparation never mutates either source component.
"""
from __future__ import annotations

import argparse
import importlib.util
import json
import os
from pathlib import Path
import sys


def _module(path, name):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


split = _module(Path(__file__).with_name("split_voice.py"), "split_voice")


def assemble(main, manifest_sha256, assembled, dependencies=None, preset="offline", *,
             download_cache=None, acquirer_factory=None):
    split.require(preset in ("offline", "mainland", "global", "auto"), "preset_invalid")
    main = Path(os.path.abspath(main))
    dependencies = Path(os.path.abspath(dependencies)) if dependencies is not None else None
    sources = [main, Path(__file__).absolute().parent] + ([dependencies] if dependencies is not None else [])
    assembled, = split.new_outputs([assembled], sources)
    reusable_cache = download_cache is not None
    download_cache = (Path(os.path.abspath(download_cache)) if reusable_cache
                      else assembled.with_name(assembled.name + ".download-cache"))
    split.regular(download_cache)
    split.require(all(split.disjoint(download_cache, path) for path in sources + [assembled]),
                  "download_cache_overlap")
    split.require(not download_cache.exists() or (reusable_cache and download_cache.is_dir()),
                  "download_cache_must_be_new_or_explicit")
    # All main files (including models) pass before importing shipped helpers,
    # creating an output, or contacting any remote dependency source.
    manifest = split.validate_component(main, manifest_sha256, component="main")
    if dependencies is not None:
        other = split.validate_component(dependencies, manifest_sha256, component="dependencies")
        split.require(other == manifest, "release_mismatch")
    files = split.entries(manifest["files"])
    artifacts, _ = split.artifact_map(main / "bundle", files)
    split.require(preset != "offline" or dependencies is not None or reusable_cache or not manifest["dependencies"],
                  "offline_dependencies_missing")
    # The acquirer source was just validated against the independently pinned
    # complete main inventory. Manifests cannot select executable entrypoints.
    acquire = _module(main / "bundle/acquire_voice.py", "split_pinned_acquire_voice")
    for name in split.LOCK_MANIFESTS:
        acquire.load_manifest(main / "bundle" / name, files[name]["sha256"])
    factory = acquirer_factory or acquire.Acquirer
    if preset == "offline" and dependencies is None and reusable_cache:
        # Missing offline inputs are rejected before producing an incomplete
        # assembly. Unlisted cache files are neither copied nor interpreted.
        offline = factory(download_cache, preset="offline")
        for name in manifest["dependencies"]:
            offline.acquire(artifacts[name])
    assembled.mkdir(parents=True, exist_ok=False)
    for name in manifest["main"]:
        split.copy_exact(main / "bundle" / name, assembled / name, files[name])
    if dependencies is not None:
        for name in manifest["dependencies"]:
            split.copy_exact(dependencies / "bundle" / name, assembled / name, files[name])
    cached = factory(assembled / "cache", preset="offline")
    downloader = None
    receipts = []
    for name in sorted(artifacts):
        if (assembled / name).exists():
            receipts.append(cached.acquire(artifacts[name]))
        else:
            if downloader is None:
                downloader = factory(download_cache, preset=preset)
            receipts.append(downloader.acquire(artifacts[name]))
            # Acquisition lock files belong to the separate, newly created
            # transfer cache. Only exact verified artifacts enter the bundle.
            split.copy_exact(download_cache / name.removeprefix("cache/"), assembled / name, files[name])
    # A successful mirror transfer cannot substitute a model or alter metadata.
    split.verify_tree(assembled, files)
    return {"schemaVersion": 1, "status": "VoiceMaterialsAssembledNotInstalled",
            "manifestSha256": manifest_sha256, "releaseSha256": manifest["sourceReleaseSha256"],
            "sourceInventorySha256": manifest["sourceInventorySha256"], "preset": preset,
            "files": len(files), "artifacts": receipts,
            "events": list(cached.events) + (list(downloader.events) if downloader else []),
            "modelsFromMain": True}


def prepare(main, manifest_sha256, assembled, destination, dependencies=None,
            preset="offline", *, download_cache=None, acquirer_factory=None, runner=None):
    sources = [Path(main), Path(__file__).absolute().parent, Path(assembled),
               Path(assembled).with_name(Path(assembled).name + ".download-cache")] + (
        [Path(dependencies)] if dependencies is not None else [])
    if download_cache is not None:
        sources.append(Path(download_cache))
    destination, = split.new_outputs([destination], sources)
    receipt = assemble(main, manifest_sha256, assembled, dependencies, preset,
                       download_cache=download_cache, acquirer_factory=acquirer_factory)
    # Only the literal verified preparer is invoked, never a manifest command.
    preparer = _module(Path(assembled) / "prepare_voice.py", "split_pinned_prepare_voice")
    options = {} if runner is None else {"runner": runner}
    runtime = preparer.prepare(Path(assembled), receipt["releaseSha256"], destination, **options)
    return {"schemaVersion": 1, "status": "DependenciesReadyNotSynthesized",
            "assembly": receipt, "runtime": runtime}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--main", type=Path, required=True)
    parser.add_argument("--manifest-sha256", required=True)
    parser.add_argument("--dependencies", type=Path)
    parser.add_argument("--download-cache", type=Path,
                        help="Explicit reusable transfer cache; only pinned artifacts are read or downloaded")
    parser.add_argument("--preset", choices=("offline", "mainland", "global", "auto"), default="mainland")
    parser.add_argument("--assembled", type=Path, required=True)
    parser.add_argument("--destination", type=Path)
    parser.add_argument("--assemble-only", action="store_true")
    args = parser.parse_args(argv)
    if not args.assemble_only and args.destination is None:
        parser.error("--destination is required unless --assemble-only is selected")
    try:
        dependencies = args.dependencies
        if dependencies is None:
            sibling = args.main.absolute().parent / "LilithVoiceDependencies"
            if sibling.exists() or sibling.is_symlink():
                dependencies = sibling
        if args.assemble_only:
            result = assemble(args.main, args.manifest_sha256, args.assembled, dependencies, args.preset,
                              download_cache=args.download_cache)
        else:
            result = prepare(args.main, args.manifest_sha256, args.assembled, args.destination,
                             dependencies, args.preset, download_cache=args.download_cache)
        print(json.dumps(result))
        return 0
    except Exception as error:
        # Existing pinned helpers also expose stable categories; OS/network text
        # can contain local paths or credentials and must not be serialized.
        safe_types = {"SplitError", "PrepareError", "StageError", "AcquisitionError"}
        category = str(error) if type(error).__name__ in safe_types else type(error).__name__
        print(json.dumps({"status": "Failed", "category": category}))
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
