"""Build the offline voice dependency environment once on the release machine.

Only the pinned wheel closure becomes the distributed Python environment. Models
and public language resources remain mandatory main-package materials. No global
Python, package cache, user profile or installed game is an input.
"""
from __future__ import annotations

import argparse
import importlib.util
import json
from pathlib import Path
import shutil
import time
import zipfile


def helper(name):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(name + ".py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


prepare = helper("prepare_voice")
split = helper("split_voice")
COMPONENT = prepare.COMPONENT
HOME_TOKEN = "@LILITH_PYTHON_BASE@"


def inference_bootstrap():
    return Path(__file__).with_name("voice_sitecustomize.py").read_bytes()


def component_marker():
    return split.encode({"schemaVersion": "lilith-voice-dependency/v1", "componentId": COMPONENT,
                         "python": "3.10", "distributionCount": 128})


def build(bundle, release_hash, work, output, archive=None):
    start = time.monotonic()
    bundle, work, release, paths, wheels, packages = prepare.validate(Path(bundle), release_hash, Path(work))
    split.require(len(packages) == 128, "dependency_component_package_count")
    output = Path(output).absolute()
    split.new_outputs([output], [bundle, work])
    work.mkdir(parents=True)
    runtime = work / "runtime"
    # Small bundled interpreter/bootstrap plus offline language resources enable
    # the same clean import probe used by the legacy build without model copies.
    for name in ("python-base", "bootstrap", "nltk_data"):
        shutil.copytree(bundle / "payload/runtime" / name, runtime / name)
    if not (runtime / "bootstrap/shared-ffmpeg.v1.json").is_file():
        shutil.copytree(bundle / "payload/runtime/ffmpeg", runtime / "ffmpeg")
    dictionary = "gpt-sovits/TEMP/ja/open_jtalk_dic"
    shutil.copytree(bundle / "payload/runtime" / dictionary, runtime / dictionary)
    env = prepare._environment(runtime)
    home = work / "process-home"
    home.mkdir()
    env["USERPROFILE"] = str(home)
    uv = [str(paths["uv"]), "--no-config", "--offline", "--no-python-downloads", "--no-cache"]
    prepare._run(prepare._subprocess, uv + ["venv", "--relocatable", "--python",
                 str(runtime / "python-base/python.exe"), str(runtime / "python")], runtime, env, "venv")
    python = runtime / "python/Scripts/python.exe"
    prepare._normalize_venv(runtime)
    command = uv + ["pip", "sync", "--python", str(python), "--no-index", "--only-binary=:all:",
                    "--require-hashes", "--link-mode", "copy", str(paths["requirements"])]
    for wheel in wheels["artifacts"]:
        command += ["--find-links", wheel["sha256"].lower()]
    prepare._run(prepare._subprocess, command, bundle / "cache", env, "dependency_sync", timeout=1800)
    site = runtime / "python/Lib/site-packages"
    prepare._prepare_inference_site(site)
    with (site / "sitecustomize.py").open("xb") as bootstrap:
        bootstrap.write(inference_bootstrap())
    prepare._run(prepare._subprocess, uv + ["pip", "check", "--python", str(python)], runtime, env, "dependency_check")
    prepare._probe(prepare._subprocess, python, runtime, env, packages)
    built_seconds = round(time.monotonic() - start, 3)
    # The interpreter redirector is rebound by Setup to the recipient's own
    # bundled base. Strip build provenance before any distributable is emitted.
    cfg = runtime / "python/pyvenv.cfg"
    lines = cfg.read_text(encoding="utf-8").splitlines()
    cfg.write_text("\n".join("home = " + HOME_TOKEN if line.startswith("home =") else line
                              for line in lines) + "\n", encoding="utf-8", newline="\n")
    (runtime / "python/lilith-component.json").write_bytes(component_marker())
    output.mkdir(parents=True)
    shutil.move(str(runtime / "python"), str(output / "python"))
    (output / "runtime").mkdir()
    shutil.move(str(output / "python"), str(output / "runtime/python"))
    return freeze(output, built_seconds, start, archive)


def freeze(output, built_seconds=None, start=None, archive=None):
    output = Path(output).absolute()
    files = []
    for path in sorted((output / "runtime/python").rglob("*")):
        split.regular(path)
        if not path.is_file():
            continue
        relative = path.relative_to(output).as_posix()
        if "__pycache__" in path.parts or relative.endswith(".pyc") or path.name == "direct_url.json":
            # uv records an absolute local wheel URL; it is build provenance,
            # never needed for imports and must not leave the build machine.
            path.unlink()
            continue
        files.append(split.record(path, relative))
    manifest = {"schemaVersion": "lilith-prebuilt-voice/v1", "componentId": COMPONENT,
                "python": "3.10", "distributionCount": 128, "files": files}
    (output / "prepared-voice.json").write_bytes(split.encode(manifest))
    receipt = {"status": "PreparedDependencyImportsPassed", "componentId": COMPONENT,
               "manifestSha256": split.digest(output / "prepared-voice.json"), "files": len(files),
               "expandedBytes": sum(item["size"] for item in files), "buildSeconds": built_seconds,
               "python": "3.10", "distributions": 128}
    if archive:
        receipt["archive"] = archive_tree(output, Path(archive))
    receipt["totalSeconds"] = round(time.monotonic() - start, 3) if start else None
    return receipt


def archive_tree(root, destination):
    split.regular(destination)
    split.require(not destination.exists(), "archive_must_be_new")
    destination.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(destination, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=1,
                         allowZip64=True) as archive:
        for path in sorted(root.rglob("*")):
            if path.is_file():
                archive.write(path, path.relative_to(root).as_posix())
    return {"fileName": destination.name, "bytes": destination.stat().st_size,
            "sha256": split.digest(destination)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bundle", type=Path, required=True)
    parser.add_argument("--release-sha256", required=True)
    parser.add_argument("--work", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--archive", type=Path)
    args = parser.parse_args()
    print(json.dumps(build(args.bundle, args.release_sha256, args.work, args.output, args.archive)))


if __name__ == "__main__":
    main()
