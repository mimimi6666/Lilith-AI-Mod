"""Reconstruct a new voice runtime from an independently trusted offline bundle.

No network, installed runtime, player profile or global Python state is used.
A dependency-ready receipt is not a synthesis or installed-game acceptance.
"""
from __future__ import annotations

import argparse
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys


def _helper(name):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(name + ".py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


stage = _helper("stage_voice")
acquire = _helper("acquire_voice")


class PrepareError(ValueError):
    pass


IMPORTS = ("torch", "torchaudio", "numpy", "scipy", "soundfile", "librosa",
           "transformers", "onnxruntime", "nltk", "pyopenjtalk", "yaml", "av")
_HASH = re.compile(r"[0-9a-fA-F]{64}\Z")
_REQUIREMENT = re.compile(r"([A-Za-z0-9][A-Za-z0-9_.-]*)==([A-Za-z0-9][A-Za-z0-9_.+!]*)"
                          r"[ \t]+--hash=sha256:([0-9a-fA-F]{64})\Z")
_ASSET_ROOTS = {"python-base", "ffmpeg", "gpt-sovits", "config", "nltk_data", "bootstrap", "licenses"}
_REQUIRED_ASSETS = {"runtime/python-base/python.exe", "runtime/bootstrap/sitecustomize.py",
                    "runtime/LilithVoiceHost.exe"}
COMPONENT = "voice-cu128-cp310-20261219-v2"
TORCH_RECORD = "torch-2.7.1+cu128.dist-info/RECORD"
# Specific to this pinned Windows wheel. Keep every DLL and header, unknown
# files, and the six libraries used by torch.utils.cpp_extension.
BUILD_LIBRARIES = frozenset("torch/lib/" + name for name in (
    "_C.lib", "asmjit.lib", "caffe2_nvrtc.lib", "cpuinfo.lib", "dnnl.lib",
    "fbgemm.lib", "fmt.lib", "kineto.lib", "libprotobuf-lite.lib",
    "libprotobuf.lib", "libprotoc.lib", "microkernels-prod.lib",
    "pthreadpool.lib", "shm.lib", "sleef.lib", "XNNPACK.lib",
))


def _require(condition, category):
    if not condition:
        raise PrepareError(category)


def _name(value):
    return re.sub(r"[-_.]+", "-", value).lower()


def _load_json(path, expected):
    _require(isinstance(expected, str) and _HASH.fullmatch(expected), "digest_required")
    acquire._assert_regular_path(path, file_required=True)
    _require(path.stat().st_size <= 16 * 1024**2, "manifest_too_large")
    _require(stage.digest(path) == expected.lower(), "input_digest_mismatch")
    try:
        return json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=acquire._unique_object)
    except (ValueError, UnicodeError):
        raise PrepareError("invalid_json") from None


def _release_input(bundle, specification):
    _require(isinstance(specification, dict), "invalid_release_input")
    name = stage.relative(specification.get("path"))
    digest = specification.get("sha256")
    _require(isinstance(digest, str) and _HASH.fullmatch(digest), "digest_required")
    path = bundle / name
    acquire._assert_regular_path(path, file_required=True)
    _require(stage.digest(path) == digest.lower(), "input_digest_mismatch")
    return path


def _asset_shape(manifest):
    _require(isinstance(manifest, dict) and type(manifest.get("schemaVersion")) is int
             and manifest["schemaVersion"] == 1 and isinstance(manifest.get("files"), list),
             "invalid_assets_manifest")
    outputs = set()
    for entry in manifest["files"] + manifest.get("generatedFiles", []):
        _require(isinstance(entry, dict), "invalid_asset")
        relative = stage.public_path(entry.get("path"))
        parts = relative.split("/")
        allowed = (relative in {"runtime/LilithVoiceHost.exe", "runtime/japanese_interjections.py"}
                   or (len(parts) >= 3 and parts[0] == "runtime" and parts[1] in _ASSET_ROOTS)
                   or (len(parts) >= 2 and parts[0] == "voice"))
        _require(allowed, "asset_destination_rejected")
        if "source" in entry:
            _require(entry.get("root") == "payload", "asset_source_root_rejected")
        _require(not relative.casefold().startswith("runtime/python-base/lib/site-packages/"),
                 "preinstalled_dependencies_rejected")
        outputs.add(relative)
    _require(_REQUIRED_ASSETS <= outputs, "required_asset_missing")


def _requirements(path, wheels):
    _require(path.stat().st_size <= 1024**2, "requirements_too_large")
    expected = {}
    for wheel in wheels["artifacts"]:
        filename = wheel["filename"]
        _require(filename.endswith(".whl"), "runtime_requires_wheels")
        parts = filename[:-4].split("-")
        _require(len(parts) in (5, 6), "invalid_wheel_filename")
        identity = _name(parts[0])
        _require(identity not in expected, "duplicate_distribution")
        expected[identity] = (parts[1], wheel["sha256"].lower())
    requirements = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        match = _REQUIREMENT.fullmatch(line)
        _require(match is not None, "requirements_not_exact")
        name, version, digest = match.groups()
        name = _name(name)
        _require(name not in requirements, "duplicate_requirement")
        requirements[name] = (version, digest.lower())
    _require(requirements == expected, "requirements_wheel_mismatch")
    return {name: value[0] for name, value in expected.items()}


def validate(bundle, release_sha256, destination):
    bundle, destination = Path(os.path.abspath(bundle)), Path(os.path.abspath(destination))
    acquire._assert_regular_path(bundle)
    acquire._assert_regular_path(destination)
    _require(bundle.is_dir() and not destination.exists(), "destination_must_be_new")
    _require(bundle != destination and bundle not in destination.parents
             and destination not in bundle.parents, "bundle_destination_overlap")
    release = _load_json(bundle / "release.json", release_sha256)
    _require(isinstance(release, dict) and type(release.get("schemaVersion")) is int
             and release["schemaVersion"] == 1, "unsupported_release")
    paths = {key: _release_input(bundle, release.get(key))
             for key in ("assets", "wheels", "requirements", "uv")}
    _require(type(release["uv"].get("size")) is int and release["uv"]["size"] > 0
             and paths["uv"].stat().st_size == release["uv"]["size"], "uv_identity_mismatch")
    _require(release["uv"]["path"] == "tools/uv.exe", "uv_path_rejected")
    assets = _load_json(paths["assets"], release["assets"]["sha256"])
    _asset_shape(assets)
    wheels = acquire.load_manifest(paths["wheels"], release["wheels"]["sha256"])
    packages = _requirements(paths["requirements"], wheels)
    offline = acquire.Acquirer(bundle / "cache", preset="offline")
    for wheel in wheels["artifacts"]:
        offline.acquire(wheel)
    return bundle, destination, release, paths, wheels, packages


def _environment(runtime):
    env = {key: os.environ[key] for key in ("SystemRoot", "WINDIR", "COMSPEC") if key in os.environ}
    cache = runtime / "cache"
    temp = cache / "tmp"
    temp.mkdir(parents=True, exist_ok=True)
    system = Path(env.get("SystemRoot", "C:/Windows")) / "System32"
    env.update({"PATH": os.pathsep.join(map(str, (runtime / "ffmpeg", runtime / "python-base", system))),
                "TEMP": str(temp), "TMP": str(temp), "UV_CACHE_DIR": str(cache / "uv"),
                "XDG_CACHE_HOME": str(cache), "UV_OFFLINE": "1", "UV_NO_CONFIG": "1",
                "UV_PYTHON_DOWNLOADS": "never", "PIP_NO_INDEX": "1", "PIP_CONFIG_FILE": os.devnull,
                "PYTHONNOUSERSITE": "1", "PYTHONDONTWRITEBYTECODE": "1", "PYTHONIOENCODING": "utf-8",
                "HF_HUB_OFFLINE": "1", "TRANSFORMERS_OFFLINE": "1", "HF_HOME": str(cache / "huggingface"),
                "TORCH_HOME": str(cache / "torch"), "NLTK_DATA": str(runtime / "nltk_data"),
                "OPEN_JTALK_DICT_DIR": str(runtime / "gpt-sovits/TEMP/ja/open_jtalk_dic")})
    return env


def _subprocess(command, *, cwd, env, timeout):
    return subprocess.run(command, cwd=cwd, env=env, timeout=timeout, capture_output=True,
                          text=True, encoding="utf-8", errors="replace", check=False,
                          creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))


def _run(runner, command, runtime, env, label, timeout=180):
    try:
        result = runner(command, cwd=runtime, env=env, timeout=timeout)
    except subprocess.TimeoutExpired:
        raise PrepareError(label + "_timeout") from None
    _require(result.returncode == 0, label + "_failed")
    _require(len(result.stdout or "") <= 1024**2, label + "_output_too_large")
    return result.stdout or ""


def inference_record(raw):
    # Preserve every other RECORD row byte-for-byte, including the unhashed
    # RECORD self-entry. These exact names have no CSV escape characters.
    expected = {name.encode("ascii") for name in BUILD_LIBRARIES}
    removed = set()
    keep = []
    for line in raw.splitlines(keepends=True):
        name = line.partition(b",")[0]
        if name in expected:
            _require(name not in removed, "duplicate_torch_library")
            removed.add(name)
        else:
            keep.append(line)
    _require(removed == expected, "torch_record_mismatch")
    return b"".join(keep)


def _prepare_inference_site(site):
    # Only operate on a fresh offline sync, never on an installed runtime.
    record = site / TORCH_RECORD
    acquire._assert_regular_path(record, file_required=True)
    filtered = inference_record(record.read_bytes())
    remove = [site / name for name in sorted(BUILD_LIBRARIES)]
    for path in remove:
        acquire._assert_regular_path(path, file_required=True)
    for path in remove:
        path.unlink()
    record.write_bytes(filtered)


def _normalize_venv(runtime):
    config = runtime / "python/pyvenv.cfg"
    acquire._assert_regular_path(config, file_required=True)
    lines = []
    home = None
    for line in config.read_text(encoding="utf-8-sig").splitlines():
        if "=" not in line:
            _require(not line.strip(), "invalid_venv_configuration")
            continue
        key, value = (part.strip() for part in line.split("=", 1))
        # CPython/uv runtime resolution does not use these two informational
        # fields. Discard build-command provenance; never rewrite runtime home.
        if key in {"command", "executable"}:
            continue
        if re.search(r"(?:[A-Za-z]:[\\/]|^[/\\]{1,2})", value):
            # Windows' venv redirector needs an absolute home. It is generated
            # on the recipient's machine, never shipped in the material bundle.
            # Accept ONLY this new runtime's own bundled interpreter.
            _require(key == "home" and Path(value).resolve() ==
                     (runtime / "python-base").resolve(), "venv_absolute_dependency")
        if key == "home":
            home = value
        if key == "include-system-site-packages":
            _require(value.lower() == "false", "venv_system_packages_rejected")
        lines.append(f"{key} = {value}")
    _require(bool(home), "venv_home_missing")
    config.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")


def _probe(runner, python, runtime, env, expected_packages=None):
    full = expected_packages is not None
    code = ("import sys,json,os,pathlib,importlib,importlib.metadata as md;"
            "r={'executable':sys.executable,'prefix':sys.prefix,'basePrefix':sys.base_prefix,"
            "'baseExecutable':sys._base_executable,'version':list(sys.version_info[:2])};")
    if full:
        code += ("mods=" + repr(IMPORTS) + ";"
                 "r['imports']={m:bool(importlib.import_module(m)) for m in mods};"
                 "r['importOrigins']={m:importlib.import_module(m).__file__ for m in mods};"
                 "ds=list(md.distributions(path=[str(pathlib.Path(sys.prefix)/'Lib'/'site-packages')]));"
                 "r['packages']={d.metadata['Name']:d.version for d in ds};"
                 "r['distributionCount']=len(ds);"
                 "r['sitecustomize']=importlib.import_module('sitecustomize').__file__;"
                 "r['resources']={k:os.environ.get(k) for k in "
                 "('NLTK_DATA','OPEN_JTALK_DICT_DIR','HF_HOME','TORCH_HOME')};"
                 "r['offline']=os.environ.get('HF_HUB_OFFLINE')=='1' and "
                 "os.environ.get('TRANSFORMERS_OFFLINE')=='1';")
    code += "print('LILITH_VOICE_PROBE='+json.dumps(r,separators=(',',':')))"
    output = _run(runner, [str(python), "-I", "-B", "-c", code], runtime, env,
                  "imports" if full else "interpreter", timeout=600 if full else 60)
    matches = [line[len("LILITH_VOICE_PROBE="):] for line in output.splitlines()
               if line.startswith("LILITH_VOICE_PROBE=")]
    _require(len(matches) == 1, "interpreter_report_missing")
    try:
        report = json.loads(matches[0])
        _require(Path(report["executable"]).resolve() == python.resolve()
                 and Path(report["prefix"]).resolve() == (runtime / "python").resolve()
                 and Path(report["basePrefix"]).resolve() == (runtime / "python-base").resolve()
                 and Path(report["baseExecutable"]).resolve() == (runtime / "python-base/python.exe").resolve()
                 and report["version"] == [3, 10], "interpreter_outside_bundle")
        if full:
            _require({_name(k): v for k, v in report["packages"].items()} == expected_packages,
                     "installed_distribution_mismatch")
            _require(report["distributionCount"] == len(expected_packages), "duplicate_installed_distribution")
            _require(report["imports"] == {name: True for name in IMPORTS}, "required_import_missing")
            site_packages = (runtime / "python/Lib/site-packages").resolve()
            _require(all(site_packages in Path(report["importOrigins"][name]).resolve().parents
                         for name in IMPORTS), "import_outside_bundle")
            _require(Path(report["sitecustomize"]).resolve() ==
                     (runtime / "python/Lib/site-packages/sitecustomize.py").resolve(), "bootstrap_not_loaded")
            resources = {"NLTK_DATA": runtime / "nltk_data",
                         "OPEN_JTALK_DICT_DIR": runtime / "gpt-sovits/TEMP/ja/open_jtalk_dic",
                         "HF_HOME": runtime / "cache/huggingface", "TORCH_HOME": runtime / "cache/torch"}
            _require(report["offline"] is True and all(Path(report["resources"][k]).resolve() == value.resolve()
                                                       for k, value in resources.items()), "resource_escape")
    except (KeyError, TypeError, ValueError) as error:
        if isinstance(error, PrepareError):
            raise
        raise PrepareError("invalid_interpreter_report") from None


def prepare(bundle, release_sha256, destination, *, runner=_subprocess):
    print("[1/5] Checking the offline bundle and package hashes...", file=sys.stderr, flush=True)
    bundle, destination, release, paths, wheels, packages = validate(bundle, release_sha256, destination)
    # All pinned download inputs are verified before assemble creates any output.
    print("[2/5] Checking and copying voice assets...", file=sys.stderr, flush=True)
    staged = stage.assemble(paths["assets"], release["assets"]["sha256"],
                            {"payload": bundle / "payload"}, destination)
    runtime = destination / "runtime"
    env = _environment(runtime)
    uv = [str(paths["uv"]), "--no-config", "--offline", "--no-python-downloads", "--no-cache"]
    python = runtime / "python/Scripts/python.exe"
    print("[3/5] Creating a new environment with the bundled Python...", file=sys.stderr, flush=True)
    _run(runner, uv + ["venv", "--relocatable", "--python", str(runtime / "python-base/python.exe"),
                       str(runtime / "python")], runtime, env, "venv")
    _normalize_venv(runtime)
    _probe(runner, python, runtime, env)
    # uv pip sync is an exact environment synchronization and does not resolve
    # undeclared transitive dependencies; uv 0.11 has no sync --no-deps flag.
    command = uv + ["pip", "sync", "--python", str(python), "--no-index", "--only-binary=:all:",
                    "--require-hashes", "--link-mode", "copy", str(paths["requirements"])]
    for wheel in wheels["artifacts"]:
        # Relative cache directory names keep Windows' command line bounded,
        # even when the bundle itself is in a deep Unicode path.
        command += ["--find-links", wheel["sha256"].lower()]
    print("[4/5] Installing the locked dependencies offline...", file=sys.stderr, flush=True)
    _run(runner, command, bundle / "cache", env, "dependency_sync", timeout=1800)
    site_packages = runtime / "python/Lib/site-packages"
    acquire._assert_regular_path(site_packages)
    _require(site_packages.is_dir(), "site_packages_missing")
    # A refreshed standalone bundle still carries the original private media
    # tools and must remain compatible with the v1 installation layout.
    slim = (runtime / "bootstrap/shared-ffmpeg.v1.json").is_file()
    if slim:
        _require(packages.get("torch") == "2.7.1+cu128", "unexpected_inference_wheel")
        _prepare_inference_site(site_packages)
    target = site_packages / "sitecustomize.py"
    _require(not target.exists(), "bootstrap_collision")
    source = runtime / "bootstrap/sitecustomize.py"
    with source.open("rb") as input_stream, target.open("xb") as output_stream:
        shutil.copyfileobj(input_stream, output_stream)
    _require(stage.digest(source) == stage.digest(target), "bootstrap_copy_mismatch")
    print("[5/5] Checking dependencies, imports and packaged resources...", file=sys.stderr, flush=True)
    _run(runner, uv + ["pip", "check", "--python", str(python)], runtime, env, "dependency_check")
    _probe(runner, python, runtime, env, packages)
    # No writable environment/cache state or absolute paths are serialized.
    receipt = {"schemaVersion": 1, "status": "DependenciesReadyNotSynthesized",
               "releaseSha256": release_sha256.lower(), "assetManifestSha256": staged["manifestSha256"],
               "wheelManifestSha256": release["wheels"]["sha256"].lower(),
               "distributionCount": len(packages), "python": "3.10", "offline": True,
               "interpreterBundled": True, "runtimeRelocatable": False, "imports": list(IMPORTS)}
    if slim:
        receipt["componentId"] = COMPONENT
    (destination / "voice-runtime-receipt.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
    return receipt


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bundle", type=Path, required=True)
    parser.add_argument("--release-sha256", required=True)
    parser.add_argument("--destination", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        print(json.dumps(prepare(args.bundle, args.release_sha256, args.destination)))
        return 0
    except (PrepareError, stage.StageError, acquire.AcquisitionError, OSError, ValueError, TypeError, KeyError) as error:
        category = str(error) if isinstance(error, (PrepareError, stage.StageError, acquire.AcquisitionError)) else type(error).__name__
        print(json.dumps({"status": "Failed", "category": category}))
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
