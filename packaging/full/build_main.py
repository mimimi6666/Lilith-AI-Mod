"""Build the complete, pinned Beta main archive from explicit product inputs.

This builder never reads a user profile and never installs or launches a product.
The source component trees are immutable inputs, not an installed-file discovery
mechanism. Its output descriptor is embedded into the independently built setup.
"""
from __future__ import annotations

import argparse
from dataclasses import dataclass
import hashlib
import importlib.util
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
import subprocess
import zipfile

MONO_VERSION = "1.0.0-Beta.5"
VERSION = MONO_VERSION
RELEASE = f"Lilith-AI-Mod-{VERSION}"
BASE = "BepInEx/data/LilithTextInjector"
HERMES = "v1-win-x64-cp311-hermes-0.20.1-3c5fd918"
STT = "v3-win-x64-cp311-hermes-0.20.1"
STT_CLOSURE = "130ECF3B2818829AF22774696231CF868308581184EE50B8100D1E52F9F89656"
VOICE_SPLIT = "cba5e77035fdab2582ed84af3c8fdfb1aaba58f0abd03fec686f732232e543b2"
VOICE_DEPENDENCIES = {
    "fileName": "LilithDependencies-voice-cu128-20260917.zip",
    "bytes": 3542111823,
    "sha256": "d2a5e472ffe67dc93b2dd683a4c641fe9838a33b569a40959001ec5897fb6371",
}
PLUGIN_FILES = (
    "LilithTextInjector.dll", "NAudio.dll", "NAudio.Asio.dll",
    "NAudio.Core.dll", "NAudio.Midi.dll", "NAudio.Wasapi.dll", "NAudio.WinMM.dll",
    "ChessLibrary.dll", "Ardalis.SmartEnum.dll",
)


class PackageError(ValueError):
    pass


def require(condition, code):
    if not condition:
        raise PackageError(code)


def safe_relative(value):
    require(isinstance(value, str) and bool(value), "path_empty")
    require("\\" not in value and ":" not in value and not value.startswith("/"), "path_not_relative")
    parts = value.split("/")
    require(all(p not in ("", ".", "..") and p.rstrip(" .") == p for p in parts), "path_segment")
    require(all(not re.match(r"(?i)^(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|$)", p)
                and not any(ord(c) < 32 or c in '<>"|?*' for c in p) for p in parts), "path_reserved")
    return value


def regular(path):
    path = Path(os.path.abspath(path))
    for node in (path, *path.parents):
        if node.exists() or node.is_symlink():
            s = node.lstat()
            require(not stat.S_ISLNK(s.st_mode) and not (getattr(s, "st_file_attributes", 0) & 0x400),
                    "reparse_input")
            if node == path and stat.S_ISREG(s.st_mode):
                require(s.st_nlink == 1, "hardlink_input")
    require(not str(path).startswith("\\\\"), "network_input")
    return path


def tree(root):
    root = regular(root)
    require(root.is_dir(), "input_directory_missing")
    result = {}
    seen = set()
    for current, directories, files in os.walk(root, followlinks=False):
        for name in directories + files:
            p = regular(Path(current) / name)
            relative = safe_relative(p.relative_to(root).as_posix())
            require(relative.casefold() not in seen, "case_collision")
            seen.add(relative.casefold())
            result[relative] = p
    return result


def digest(path):
    regular(path)
    with Path(path).open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def json_bytes(value):
    return (json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":")) + "\n").encode("utf-8")


def verify_hermes_package_identity(repository, runtime, component, powershell, *, run=subprocess.run):
    """Read PE metadata in a bounded verifier, never execute Runtime or Hermes.

    The callable seam is for synthetic tests; no CLI/environment bypass exists.
    """
    executable = regular(powershell)
    require(Path(powershell).is_absolute() and executable.is_file(), "identity_verifier_host_missing")
    verifier = regular(repository / "packaging/full/Verify-HermesPackageIdentity.ps1")
    require(verifier.is_file(), "identity_verifier_missing")
    try:
        completed = run([str(executable), "-NoLogo", "-NoProfile", "-NonInteractive", "-File", str(verifier),
                         "-RepositoryRoot", str(repository), "-RuntimeAssembly", str(runtime / "LilithRuntime.dll"),
                         "-ComponentRoot", str(component), "-AsJson"],
                        stdin=subprocess.DEVNULL, capture_output=True, timeout=90, check=False)
    except (OSError, subprocess.SubprocessError):
        raise PackageError("identity_verifier_unavailable") from None
    require(completed.returncode == 0 and len(completed.stdout) <= 16384 and not completed.stderr,
            "identity_verifier_rejected")

    def unique_object(pairs):
        result = {}
        for key, value in pairs:
            require(key not in result, "identity_verifier_duplicate_key")
            result[key] = value
        return result

    try:
        receipt = json.loads(completed.stdout.decode("utf-8-sig"), object_pairs_hook=unique_object)
    except (UnicodeError, ValueError):
        raise PackageError("identity_verifier_invalid_receipt") from None
    digests = {"SourceLockSha256", "AuthoritySha256", "RuntimeSha256", "ComponentManifestSha256", "ClosureSha256"}
    counts = {"NativeSchema", "PatchCount", "ProductionPinCount"}
    require(isinstance(receipt, dict) and set(receipt) == digests | counts | {"Passed"}, "identity_verifier_receipt_shape")
    require(receipt["Passed"] is True and all(type(receipt[k]) is int and receipt[k] > 0 for k in counts)
            and receipt["NativeSchema"] >= 98 and receipt["PatchCount"] == receipt["NativeSchema"], "identity_verifier_not_passed")
    require(all(isinstance(receipt[k], str) and re.fullmatch(r"[A-F0-9]{64}", receipt[k]) for k in digests),
            "identity_verifier_digest_shape")
    return receipt


def bind_hermes_identity_inventory(receipt, inventory, repository, runtime, component):
    """Bind the successful read to exact inventory identities before compression."""
    for key, path in (("SourceLockSha256", repository / "packaging/hermes/HermesUpstream.lock.json"),
                      ("AuthoritySha256", repository / "src/LilithRuntime/Assets/HermesComponentAuthority.v1.json"),
                      ("RuntimeSha256", runtime / "LilithRuntime.dll"),
                      ("ComponentManifestSha256", component / "HermesComponent.manifest.json")):
        require(digest(path).upper() == receipt[key], "identity_changed_before_packaging")
    for key, relative in (("RuntimeSha256", BASE + "/runtime/LilithRuntime.dll"),
                          ("ComponentManifestSha256", BASE + "/runtime/Components/hermes/" + HERMES + "/HermesComponent.manifest.json")):
        entry = inventory.files.get(relative.casefold())
        require(entry is not None and entry.sha256.upper() == receipt[key], "identity_inventory_mismatch")


@dataclass(frozen=True)
class Input:
    source: Path
    path: str
    component: str
    length: int
    sha256: str


class Inventory:
    def __init__(self):
        self.files = {}
        self.directories = set()

    def add(self, source, path, component, expected=None):
        safe_relative(path)
        key = path.casefold()
        require(key not in self.files and path != "main-package.json", "destination_collision")
        p = regular(source)
        require(p.is_file(), "input_file_missing")
        size = p.stat().st_size
        sha = digest(p)
        if expected is not None:
            require(size == expected["length"] and sha == expected["sha256"].lower(), "input_identity_mismatch")
        self.files[key] = Input(p, path, component, size, sha)

    def add_tree(self, root, prefix, component):
        for relative, p in sorted(tree(root).items()):
            if p.is_file():
                self.add(p, prefix + "/" + relative, component)

    def manifest(self):
        return {"schemaVersion": "lilith-main-package/v1", "release": RELEASE, "version": VERSION,
                "directories": sorted(self.directories),
                "files": [{"path": f.path, "length": f.length, "sha256": f.sha256, "component": f.component}
                          for f in sorted(self.files.values(), key=lambda f: f.path)]}


def add_hermes(inventory, root, authority):
    manifest = json.loads(Path(authority).read_text(encoding="utf-8-sig"))
    require(manifest["componentVersion"] == HERMES, "hermes_version")
    actual = tree(root)
    approved = {e["path"]: e for e in manifest["entries"]}
    # Python bytecode generated by earlier consumers is never part of the product.
    extras = set(actual) - set(approved) - {"HermesComponent.manifest.json"}
    require(all("__pycache__" in PurePosixPath(p).parts or p.endswith(".pyc") for p in extras),
            "hermes_unreviewed_extra")
    for relative, e in approved.items():
        require(relative in actual, "hermes_entry_missing")
        if e["type"] == "file":
            inventory.add(actual[relative], f"{BASE}/runtime/Components/hermes/{HERMES}/{relative}", "hermes", e)
    shipped = Path(root) / "HermesComponent.manifest.json"
    require(json.loads(shipped.read_text(encoding="utf-8-sig")) == manifest, "hermes_manifest_mismatch")
    inventory.add(shipped, f"{BASE}/runtime/Components/hermes/{HERMES}/HermesComponent.manifest.json", "hermes")
    inventory.directories.add(f"{BASE}/runtime/Components/hermes/{HERMES}/source/optional-skills")


def add_stt(inventory, root):
    actual = tree(root)
    canonical = ["lilith-hermes-voice-closure-v1\n"]
    count = 0
    for relative, p in sorted(actual.items()):
        if p.is_dir():
            canonical.append(f"D\t{relative}\n")
        else:
            count += 1
            canonical.append(f"F\t{relative}\t{p.stat().st_size}\t{digest(p).upper()}\n")
    require(len(actual) == 2289 and count == 2066 and
            hashlib.sha256("".join(canonical).encode()).hexdigest().upper() == STT_CLOSURE, "stt_closure")
    inventory.add_tree(root, f"{BASE}/runtime/Components/voice/{STT}", "speech-recognition")


def add_locked_tree(inventory, root, lock, prefix, component):
    locked = json.loads(Path(lock).read_text(encoding="utf-8-sig"))["files"]
    actual = {k: p for k, p in tree(root).items() if p.is_file()}
    require(set(actual) == set(locked), "locked_tree_file_set")
    for relative, e in sorted(locked.items()):
        inventory.add(actual[relative], (prefix + "/" if prefix else "") + relative, component, e)


def game_asset_paths():
    cards = {f"OldMaidCards/faces/{rank}.png" for rank in
             ("A", "2", "3", "4", "5", "6", "7", "8", "9", "10", "J", "Q", "K", "JOKER")}
    cards.add("OldMaidCards/back/card-back-v1.png")
    chess = {"LilithChess/" + name for name in (
        "chessboard-sofa-pink-8x8.png", "chess-clock-left-shell-v1.png",
        "chess-pieces-white-pink-flat-v2.png", "stockfish.exe", "payload.json", "CHESS-NOTICES.txt",
        "source/stockfish16-official.zip", "source/nn-5af11540bbfe.nnue",
        "licenses/Stockfish-GPL-3.0.txt", "licenses/Stockfish-AUTHORS.txt",
        "licenses/Gera.Chess-MIT.txt", "licenses/Ardalis.SmartEnum-MIT.txt")}
    ids = {f"GD-{kind}{number:03}" for kind, count in (("S", 24), ("OM", 74), ("CH", 84))
           for number in range(1, count + 1)}
    voices = {f"MiniGameVoice/{locale}/{identity}.wav" for locale in ("zh", "ja") for identity in ids}
    return cards | chess | voices | {"MiniGameVoice/catalog.json", "MiniGameVoice/payload.json"}, ids


def load_game_assets_lock(repository):
    lock = json.loads(regular(repository / "packaging/full/game-assets.lock.json").read_text(encoding="utf-8"))
    require(lock.get("schemaVersion") == "lilith-game-assets/v1", "game_assets_lock_schema")
    expected, _ = game_asset_paths()
    require(set(lock.get("files", {})) == expected and
            set(lock.get("pluginFiles", {})) == {"ChessLibrary.dll", "Ardalis.SmartEnum.dll"},
            "game_assets_lock_scope")
    for relative, identity in (lock["files"] | lock["pluginFiles"]).items():
        safe_relative(relative)
        require(set(identity) == {"length", "sha256"} and type(identity["length"]) is int
                and identity["length"] > 0 and isinstance(identity["sha256"], str)
                and re.fullmatch("[0-9a-f]{64}", identity["sha256"]), "game_assets_lock_identity")
    require(lock.get("catalogSha256") == lock["files"]["MiniGameVoice/catalog.json"]["sha256"],
            "game_assets_catalog_lock")
    return lock


def add_game_assets(inventory, root, repository, plugin, lock):
    """Publish only approved game art, engine/source/licenses and fixed voices.

    The developer's art preview/prompt manifests and any installed files are
    deliberately outside this input contract. These recorded clips are core
    content and do not depend on selecting optional synthesized speech.
    """
    import struct
    actual = {k: p for k, p in tree(root).items() if p.is_file()}
    require(set(actual) == set(lock["files"]), "game_assets_file_set")
    for relative, identity in lock["files"].items():
        inventory.add(actual[relative], "BepInEx/plugins/" + relative, "game-assets", identity)
    catalog_path = repository / "src/LilithTextInjector/Assets/MiniGameDialogue/catalog.json"
    catalog_bytes = regular(catalog_path).read_bytes()
    require(hashlib.sha256(catalog_bytes).hexdigest() == lock["catalogSha256"], "game_assets_catalog_source")
    # .NET embedded resources preserve their input bytes. Inspect the PE bytes,
    # never load or execute the game plugin just to establish resource presence.
    plugin_bytes = regular(plugin / "LilithTextInjector.dll").read_bytes()
    require(plugin_bytes.count(catalog_bytes) == 1, "game_assets_catalog_not_embedded")
    subtitles = catalog_path.parent / "Subtitles"
    locales = {"en", "es-419", "id", "ko", "pt-BR", "ru", "th", "tr", "vi", "zh-CN"}
    require({p.name for p in regular(subtitles).glob("*.json")} == {locale + ".json" for locale in locales},
            "game_assets_subtitle_locales")
    for locale in locales:
        require(plugin_bytes.count(regular(subtitles / (locale + ".json")).read_bytes()) == 1,
                "game_assets_subtitle_not_embedded")
    catalog = json.loads(catalog_bytes)
    _, ids = game_asset_paths()
    require(catalog.get("schemaVersion") == 1 and len(catalog.get("lines", [])) == len(ids)
            and {line["id"] for line in catalog["lines"]} == ids, "game_assets_catalog_ids")
    for line in catalog["lines"]:
        for locale in ("zh", "ja"):
            spec = line["audio"][locale]
            relative = locale + "/" + line["id"] + ".wav"
            identity = lock["files"]["MiniGameVoice/" + relative]
            require(spec["relativePath"] == relative and spec["byteLength"] == identity["length"]
                    and spec["sha256"].lower() == identity["sha256"]
                    and (spec["sampleRate"], spec["channels"], spec["bitsPerSample"]) == (32000, 1, 16),
                    "game_assets_voice_identity")
            raw = actual["MiniGameVoice/" + relative].read_bytes()
            require(19244 <= len(raw) <= 1920044 and len(raw) % 2 == 0
                    and raw[:4] == b"RIFF" and raw[8:16] == b"WAVEfmt "
                    and struct.unpack_from("<I", raw, 4)[0] == len(raw) - 8
                    and struct.unpack_from("<IHHIIHH", raw, 16) == (16, 1, 1, 32000, 64000, 2, 16)
                    and raw[36:40] == b"data" and struct.unpack_from("<I", raw, 40)[0] == len(raw) - 44
                    and abs((len(raw) - 44) / 64000 - spec["durationSeconds"]) < .000001,
                    "game_assets_voice_pcm")
    chess = json.loads(actual["LilithChess/payload.json"].read_text(encoding="utf-8-sig"))
    rows = chess.get("Files", [])
    required_rows = {p for p in lock["files"] if p.startswith("LilithChess/") and p != "LilithChess/payload.json"}
    required_rows |= {"LilithTextInjector.dll", "ChessLibrary.dll", "Ardalis.SmartEnum.dll"}
    require(len(rows) == len(required_rows) and {r["Path"] for r in rows} == required_rows,
            "game_assets_chess_inventory")
    for row in rows:
        path = actual[row["Path"]] if row["Path"].startswith("LilithChess/") else plugin / row["Path"]
        require(digest(path) == row["Sha256"].lower() and path.stat().st_size == row["Bytes"],
                "game_assets_chess_identity")


def add_unity_libraries(inventory, archive, lock_path=None):
    spec = importlib.util.spec_from_file_location("unity_bootstrap", Path(__file__).with_name("unity_bootstrap.py"))
    bootstrap = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(bootstrap)
    try:
        lock = bootstrap.load_lock(lock_path or Path(__file__).with_name("unity-base-libraries.lock.json"))
        bootstrap.validate_archive(archive, lock)
    except (bootstrap.BootstrapError, OSError, ValueError, zipfile.BadZipFile) as error:
        raise PackageError("unity_bootstrap_invalid") from error
    inventory.add(archive, lock["targetPath"], "unity-base-libraries", lock)


def add_publish(inventory, root, prefix, component, executable):
    actual = tree(root)
    require(all(name in actual for name in (executable, "coreclr.dll", "hostfxr.dll", "hostpolicy.dll")),
            "publish_not_self_contained")
    forbidden = {"logs", "__pycache__", ".git", ".env", "profiles", "sessions"}
    for relative, p in actual.items():
        require(not forbidden.intersection(x.lower() for x in PurePosixPath(relative).parts), "publish_private_directory")
        require(not relative.lower().endswith((".pdb", ".db", ".sqlite", ".sqlite3", ".log", ".pyc")), "publish_private_file")
        require(not Path(relative).name.startswith("game-bridge-peer-trust."), "publish_machine_trust")
        if p.is_file():
            inventory.add(p, prefix + "/" + relative, component)


def add_voice_materials(inventory, root, repository, expected_manifest=VOICE_SPLIT):
    spec = importlib.util.spec_from_file_location("full_build_split", Path(repository) / "packaging/voice/split_voice.py")
    split = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(split)
    manifest = split.validate_component(Path(root), expected_manifest, component="main")
    shared = Path(root) / "bundle/payload/runtime/bootstrap/shared-ffmpeg.v1.json"
    if shared.is_file():
        validate_shared_voice_tools(inventory, split.load_json(shared))
    inventory.add_tree(root, "voice-materials", "voice-materials")
    return manifest


def validate_shared_voice_tools(inventory, marker):
    directory = "runtime/Tools/v1-win-x64-20261008/ffmpeg"
    require(marker.get("schemaVersion") == 1 and marker.get("directory") == directory
            and isinstance(marker.get("files"), list) and len(marker["files"]) == 2
            and {entry["path"] for entry in marker["files"]} == {"ffmpeg.exe", "ffprobe.exe"},
            "voice_tools_manifest_invalid")
    for entry in marker["files"]:
        key = (BASE + "/" + directory + "/" + entry["path"]).casefold()
        tool = inventory.files.get(key)
        require(tool is not None and tool.component == "local-tools" and tool.length == entry.get("size")
                and tool.sha256 == entry.get("sha256"), "voice_tools_mismatch")


def scan_private_prefixes(inventory, prefixes):
    needles = []
    for value in prefixes:
        if not value:
            continue
        for spelling in {value, value.replace("\\", "/"), value.replace("\\", "\\\\")}:
            needles.extend((spelling.lower().encode("utf-8"), spelling.lower().encode("utf-16-le")))
    if not needles:
        return
    overlap = max(map(len, needles))
    matches = []
    for f in inventory.files.values():
        # All formats are scanned, including embedded build paths in binaries.
        with f.source.open("rb") as stream:
            previous = b""
            while chunk := stream.read(1024 * 1024):
                data = previous + chunk.lower()
                # The immutable upstream documentation uses a generic Windows
                # account literally named "user". It can equal a developer's
                # account spelling; exempt only that exact example and source
                # digest, never this file's other content or a whole component.
                if f.sha256 == "43ff6777011ad77bbb64a9a0093c35d78ef49cfa00c80ba540246fc1c1157101":
                    data = data.replace(b"c:\\\\users\\\\user\\\\.cache", b"[upstream public example]")
                # Exact PyPI opencv-contrib-python 4.10.0.84 metadata describes
                # a placeholder account "username", which shares the prefix
                # of a developer account named "USER". Exempt only the public
                # example in byte-identical upstream metadata, not other paths.
                if f.sha256 == "5f4c7d397dbc82ca5084cea55543b916aeeb4284995f7d534576089083bf570e":
                    data = data.replace(b"c:\\users\\username\\appdata\\local\\programs\\python\\pythonxx\\lib\\site-packages\\cv2",
                                        b"[upstream public example]")
                if any(n in data for n in needles):
                    matches.append(f.path)
                    break
                previous = data[-overlap:]
    require(not matches, "private_path_in_payload:" + ";".join(matches[:12]))


def add_tools(inventory, root):
    metadata = json.loads((root / "tools-manifest.json").read_text(encoding="utf-8-sig"))
    expected = {entry["path"]: entry for entry in metadata["files"]}
    actual = {relative for relative, path in tree(root).items() if path.is_file()}
    require(actual == set(expected) | {"tools-manifest.json"}, "tools_inventory")
    required = {"node/node.exe", "node/npm.cmd", "node/npx.cmd", "browser/agent-browser.exe",
                "chromium/chrome-win64/chrome.exe", "git/bin/bash.exe", "git/cmd/git.exe",
                "ripgrep/rg.exe", "uv/uv.exe", "uv/uvx.exe", "ffmpeg/ffmpeg.exe", "ffmpeg/ffprobe.exe"}
    require(required.issubset(expected), "tools_dependency_missing")
    prefix = BASE + "/runtime/Tools/v1-win-x64-20261008/"
    for relative, entry in expected.items():
        inventory.add(root / relative, prefix + relative, "local-tools", {"length": entry["length"], "sha256": entry["sha256"]})
    inventory.add(root / "tools-manifest.json", prefix + "tools-manifest.json", "local-tools")


def load_dependency_descriptor(path):
    def unique(pairs):
        value = {}
        for key, item in pairs:
            require(key not in value, "dependency_descriptor_duplicate_key")
            value[key] = item
        return value
    try:
        value = json.loads(regular(path).read_text(encoding="utf-8-sig"), object_pairs_hook=unique)
    except (UnicodeError, json.JSONDecodeError):
        raise PackageError("dependency_descriptor_invalid") from None
    require(isinstance(value, dict), "dependency_descriptor_invalid")
    if set(value) == {"voiceDependencies", "prebuiltVoiceManifestSha256"}:
        identity = value["voiceDependencies"]
    elif set(value) == {"fileName", "bytes", "sha256", "prebuiltVoiceManifestSha256"}:
        identity = {key: value[key] for key in ("fileName", "bytes", "sha256")}
    else:
        raise PackageError("dependency_descriptor_shape")
    require(isinstance(identity, dict) and set(identity) == {"fileName", "bytes", "sha256"},
            "dependency_identity_shape")
    require(isinstance(identity["fileName"], str)
            and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]*\.zip", identity["fileName"]), "dependency_filename")
    safe_relative(identity["fileName"])
    require(type(identity["bytes"]) is int and 0 < identity["bytes"] <= 100_000_000_000, "dependency_size")
    manifest = value["prebuiltVoiceManifestSha256"]
    require(all(isinstance(item, str) and re.fullmatch(r"[A-Fa-f0-9]{64}", item)
                for item in (identity["sha256"], manifest)), "dependency_digest")
    return dict(identity, sha256=identity["sha256"].lower()), manifest.lower()


def write_archive(inventory, output, voice_manifest, voice_split=VOICE_SPLIT, voice_dependencies=None, prebuilt_manifest=None):
    output = regular(output)
    require(output.parent.is_dir() and not output.exists(), "archive_must_be_new")
    manifest_bytes = json_bytes(inventory.manifest())
    with zipfile.ZipFile(output, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=1, allowZip64=True) as archive:
        info = zipfile.ZipInfo("main-package.json", (1980, 1, 1, 0, 0, 0))
        info.compress_type = zipfile.ZIP_DEFLATED
        archive.writestr(info, manifest_bytes)
        for relative in sorted(inventory.directories):
            safe_relative(relative)
            require(relative.casefold() not in inventory.files, "directory_file_collision")
            archive.writestr(zipfile.ZipInfo(relative + "/", (1980, 1, 1, 0, 0, 0)), b"")
        for f in sorted(inventory.files.values(), key=lambda f: f.path):
            regular(f.source)
            checksum = hashlib.sha256()
            size = 0
            info = zipfile.ZipInfo(f.path, (1980, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            with f.source.open("rb") as source, archive.open(info, "w", force_zip64=True) as target:
                while chunk := source.read(1024 * 1024):
                    target.write(chunk)
                    checksum.update(chunk)
                    size += len(chunk)
            require(size == f.length and checksum.hexdigest() == f.sha256, "input_changed_during_packaging")
    descriptor = {"schemaVersion": 1, "releaseName": RELEASE, "version": VERSION,
                  "mainPackage": {"fileName": output.name, "bytes": output.stat().st_size, "sha256": digest(output)},
                  "manifestSha256": hashlib.sha256(manifest_bytes).hexdigest(),
                  "voiceSplitManifestSha256": voice_split,
                  "voiceAssemblyReleaseSha256": voice_manifest["sourceReleaseSha256"],
                  "voiceDependencies": voice_dependencies or VOICE_DEPENDENCIES}
    if prebuilt_manifest:
        descriptor["prebuiltVoiceManifestSha256"] = prebuilt_manifest
    return descriptor


def add_mono_overlay(inventory, repository, overlay, plugin, game_assets):
    """Only ship reviewed files. The player supplies its own mscorlib at install."""
    lock = json.loads(regular(repository / "packaging/full/mono-overlay.lock.json").read_text(encoding="utf-8"))
    files = lock["files"]
    require(lock["schemaVersion"] == "lilith-mono-overlay/v1" and len(files) == 71, "mono_lock_invalid")
    for path, expected in files.items():
        safe_relative(path)
        require(path in {".doorstop_version", "winhttp.dll", "doorstop_config.ini"} or
                path.startswith(("BepInEx/core/", "BepInEx/corlib/", "BepInEx/patchers/", "BepInEx/plugins/")),
                "mono_target_invalid")
        require(not path.lower().endswith(("/mscorlib.dll", "/assembly-csharp.dll", "/gameassembly.dll"))
                and not PurePosixPath(path).name.lower().startswith("unity"), "mono_player_file")
        component = "loader"
        if path.startswith("BepInEx/plugins/"):
            component = "cursor-guard" if "/LilithCursorGuard/" in path else "game-plugin"
            if component == "game-plugin":
                require(digest(regular(plugin / PurePosixPath(path).name)) == expected["sha256"],
                        "mono_plugin_source_mismatch")
        inventory.add(overlay / path, path, component, expected)
    for name in game_assets["pluginFiles"]:
        game_assets["pluginFiles"][name] = files["BepInEx/plugins/" + name]
    game_assets["files"]["LilithChess/payload.json"] = lock["chessManifest"]


def main(argv=None):
    global VERSION, RELEASE
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("repository", "runtime", "control-center", "plugin", "voice-host", "components", "loader",
                 "voice-materials", "speech-recognition", "game-assets", "output", "descriptor"):
        parser.add_argument("--" + name, type=Path, required=True)
    engine = parser.add_mutually_exclusive_group(required=True)
    engine.add_argument("--mono", action="store_true")
    engine.add_argument("--unity-libraries", type=Path)
    parser.add_argument("--private-prefix", action="append", default=[])
    parser.add_argument("--powershell-executable", type=Path, required=True)
    parser.add_argument("--voice-split-sha256", required=True)
    parser.add_argument("--voice-dependencies-descriptor", type=Path, required=True)
    parser.add_argument("--tools", type=Path, required=True)
    parser.add_argument("--local-scene-assets", type=Path, required=True)
    parser.add_argument("--local-scene-capture", type=Path, required=True)
    parser.add_argument("--cursor-guard", type=Path)
    parser.add_argument("--validate-only", action="store_true")
    parser.add_argument("--inventory-report", type=Path)
    args = parser.parse_args(argv)
    VERSION = MONO_VERSION if args.mono else "1.0.0-Beta.4"
    RELEASE = f"Lilith-AI-Mod-{VERSION}"
    require(args.mono == (args.cursor_guard is None), "cursor_guard_source_mismatch")
    dependencies, prebuilt_manifest = load_dependency_descriptor(args.voice_dependencies_descriptor)
    if args.mono:
        require(dependencies["sha256"] == "3a3a43fed4c6fa33e5c00253c7a9b042b9578855e55d2a525b3c51e9aa21bd6b"
                and prebuilt_manifest == "cd616bf8dfac859009fe9da9498b2a2682d3a01106c2f7f3c6a8bad0b4748af6"
                and args.voice_split_sha256 == "48d63274ec7991b5ea5be70374ab9995b3370bd0a42bf3019863209ddd7ef091",
                "mono_voice_identity")
    repository = regular(args.repository)
    require(not args.output.exists() and not args.descriptor.exists(), "outputs_must_be_new")
    hermes_component = args.components / "hermes" / HERMES
    identity = verify_hermes_package_identity(repository, args.runtime, hermes_component, args.powershell_executable)
    inventory = Inventory()
    if not args.mono:
        add_unity_libraries(inventory, args.unity_libraries)
    add_publish(inventory, args.runtime, BASE + "/runtime", "runtime", "LilithRuntime.exe")
    add_publish(inventory, args.control_center, BASE + "/control-center", "control-center", "LilithControlCenter.exe")
    game_assets_lock = load_game_assets_lock(repository)
    if args.mono:
        add_mono_overlay(inventory, repository, args.loader, args.plugin, game_assets_lock)
    else:
        for name in PLUGIN_FILES:
            inventory.add(args.plugin / name, "BepInEx/plugins/" + name, "game-plugin",
                          game_assets_lock["pluginFiles"].get(name))
        inventory.add(args.cursor_guard / "LilithCursorGuard.dll", "BepInEx/plugins/LilithCursorGuard/LilithCursorGuard.dll", "cursor-guard")
        inventory.add(repository / "packaging/legal/LilithCursorGuard-MIT.txt",
                      "BepInEx/plugins/LilithCursorGuard/LilithCursorGuard-MIT.txt", "cursor-guard")
    add_game_assets(inventory, regular(args.game_assets), repository, args.plugin, game_assets_lock)
    add_tools(inventory, regular(args.tools))
    add_publish(inventory, args.local_scene_capture, BASE + "/runtime/LocalSceneCapture", "local-scene-capture", "LilithLocalSceneCapture.exe")
    scene = json.loads((args.local_scene_assets / "local-scene-package.json").read_text(encoding="utf-8"))
    require(scene["schemaVersion"] == "lilith-local-scene-assets/v1", "scene_manifest_invalid")
    for relative, expected in scene["files"].items():
        safe_relative(relative)
        require(digest(args.local_scene_assets / relative) == expected, "scene_asset_changed")
    require(not (args.local_scene_assets / "ocr/.venv/pyvenv.cfg").exists(), "scene_machine_binding_present")
    inventory.add_tree(args.local_scene_assets, BASE + "/runtime/LocalSceneAssets/v1", "local-scene-assets")
    inventory.add(args.voice_host / "LilithVoiceHost.exe", BASE + "/voice-runtime/LilithVoiceHost.exe", "voice-host")
    add_hermes(inventory, args.components / "hermes" / HERMES,
               repository / "src/LilithRuntime/Assets/HermesComponentAuthority.v1.json")
    add_stt(inventory, args.speech_recognition)
    add_locked_tree(inventory, args.components / "cua-driver/0.21.0",
                    repository / "packaging/hermes/CuaDriverPortableInputs.lock.json",
                    BASE + "/runtime/Components/cua-driver/0.21.0", "computer-use")
    if not args.mono:
        add_locked_tree(inventory, args.loader, repository / "packaging/full/bepinex-be780.lock.json", "", "loader")
    voice = add_voice_materials(inventory, args.voice_materials, repository, args.voice_split_sha256)
    require(digest(args.voice_host / "LilithVoiceHost.exe") ==
            digest(args.voice_materials / "bundle/payload/runtime/LilithVoiceHost.exe"),
            "voice_host_split_collision")
    scan_private_prefixes(inventory, args.private_prefix)
    bind_hermes_identity_inventory(identity, inventory, repository, args.runtime, hermes_component)
    print(json.dumps({"status": "Validated", "files": len(inventory.files),
                      "bytes": sum(f.length for f in inventory.files.values())}), flush=True)
    if args.inventory_report:
        with regular(args.inventory_report).open("xb") as report:
            report.write(json_bytes(inventory.manifest()))
    if args.validate_only:
        return 0
    descriptor = write_archive(inventory, args.output, voice, args.voice_split_sha256,
                               dependencies, prebuilt_manifest)
    regular(args.descriptor)
    with args.descriptor.open("xb") as stream:
        stream.write(json_bytes(descriptor))
    print(json.dumps({"status": "PackagedNotInstalled", "descriptor": descriptor}), flush=True)
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except PackageError as error:
        print(json.dumps({"status": "Rejected", "code": str(error)}), flush=True)
        raise SystemExit(2) from None
