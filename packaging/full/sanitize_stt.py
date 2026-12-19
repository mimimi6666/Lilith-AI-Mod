"""Create the v3 speech component with pinned app-local Microsoft runtimes."""
import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import shutil
import sys

spec = importlib.util.spec_from_file_location("stt_package", Path(__file__).with_name("build_main.py"))
package = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = package
spec.loader.exec_module(package)


def closure(root):
    entries = package.tree(root)
    canonical = ["lilith-hermes-voice-closure-v1\n"]
    count = 0
    for relative, p in sorted(entries.items()):
        if p.is_dir():
            canonical.append(f"D\t{relative}\n")
        else:
            count += 1
            canonical.append(f"F\t{relative}\t{p.stat().st_size}\t{package.digest(p).upper()}\n")
    return len(entries), count, hashlib.sha256("".join(canonical).encode()).hexdigest().upper()


def sanitize(source, destination, lock, msvc_runtime):
    source = package.regular(source)
    destination = package.regular(destination)
    authority = json.loads(Path(lock).read_text(encoding="utf-8"))
    package.require(not destination.exists(), "stt_output_must_be_new")
    package.require(source not in destination.parents, "stt_output_overlap")
    expected_source = (authority["sourceEntries"], authority["sourceFiles"], authority["sourceClosureSha256"])
    package.require(closure(source) == expected_source, "stt_original_closure")
    files = package.tree(source)
    removed = authority["removed"]
    package.require({p for p in files if p.startswith("site-packages/bin/")} == set(removed), "stt_removal_set")
    for relative, expected in removed.items():
        p = files[relative]
        package.require(p.stat().st_size == expected["length"] and package.digest(p) == expected["sha256"],
                        "stt_removal_identity")
    # Validate every external byte before materializing the new component.
    # DLLs sit beside their native consumers; Python 3.11 does not use PATH
    # to resolve extension DLL dependencies. Never copy from System32.
    msvc_runtime = package.regular(msvc_runtime)
    additions = authority["additions"]
    for relative, expected in additions.items():
        package.safe_relative(relative)
        package.safe_relative(expected["source"])
        package.require("/" not in expected["source"] and relative not in files, "stt_addition_path")
        p = package.regular(msvc_runtime / expected["source"])
        package.require(p.is_file() and p.stat().st_size == expected["length"]
                        and package.digest(p) == expected["sha256"], "stt_addition_identity")
    for relative, source_file in sorted(files.items()):
        if relative == "site-packages/bin" or relative in removed:
            continue
        target = destination / relative
        if source_file.is_dir():
            target.mkdir(parents=True, exist_ok=True)
        else:
            target.parent.mkdir(parents=True, exist_ok=True)
            with source_file.open("rb") as inp, target.open("xb") as out:
                shutil.copyfileobj(inp, out)
    for relative, expected in sorted(additions.items()):
        target = destination / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        with (msvc_runtime / expected["source"]).open("rb") as inp, target.open("xb") as out:
            shutil.copyfileobj(inp, out)
    package.require(closure(destination) == (authority["entries"], authority["files"], authority["closureSha256"]),
                    "stt_sanitized_closure")
    return {"status": "SanitizedNotInstalled", "version": authority["version"], "removedLaunchers": len(removed),
            "appLocalFiles": len(additions), "files": authority["files"], "closureSha256": authority["closureSha256"]}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--destination", type=Path, required=True)
    parser.add_argument("--msvc-runtime", type=Path, required=True)
    args = parser.parse_args()
    print(json.dumps(sanitize(args.source, args.destination, Path(__file__).with_name("stt-sanitization.lock.json"), args.msvc_runtime)))
