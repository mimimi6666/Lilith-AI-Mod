"""Copy the reviewed minigame tree and bind its chess manifest to the Mono DLLs."""
import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import shutil
import sys


spec = importlib.util.spec_from_file_location("mono_assets_main", Path(__file__).with_name("build_main.py"))
package = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = package
spec.loader.exec_module(package)


def stage(source, target):
    repo = Path(__file__).resolve().parents[2]
    lock = package.load_game_assets_lock(repo)
    mono = json.loads(package.regular(repo / "packaging/full/mono-overlay.lock.json").read_text(encoding="utf-8"))
    source, target = package.regular(source), package.regular(target)
    package.require(not target.exists() and target.parent.is_dir() and source not in target.parents,
                    "assets_destination_invalid")
    actual = {key: path for key, path in package.tree(source).items() if path.is_file()}
    package.require(actual.keys() == lock["files"].keys(), "game_assets_file_set")
    manifest = "LilithChess/payload.json"
    target.mkdir()
    for name, pin in lock["files"].items():
        path = actual[name]
        dest = package.regular(target / name)
        dest.parent.mkdir(parents=True, exist_ok=True)
        if name == manifest:
            raw = path.read_bytes()
            package.require(hashlib.sha256(raw).hexdigest() in {pin["sha256"], mono["chessManifest"]["sha256"]},
                            "chess_input_mismatch")
            payload = json.loads(raw.decode("utf-8-sig"))
            for row in payload["Files"]:
                if row["Path"] in {"LilithTextInjector.dll", "ChessLibrary.dll", "Ardalis.SmartEnum.dll"}:
                    dll = mono["files"]["BepInEx/plugins/" + row["Path"]]
                    row.update(Sha256=dll["sha256"].upper(), Bytes=dll["length"])
            with dest.open("xb") as output:
                output.write((json.dumps(payload, ensure_ascii=False, indent=2) + "\n").encode())
            pin = mono["chessManifest"]
        else:
            with path.open("rb") as data, dest.open("xb") as output:
                shutil.copyfileobj(data, output)
        package.require(dest.stat().st_size == pin["length"] and package.digest(dest) == pin["sha256"],
                        "game_assets_staged_mismatch")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--destination", type=Path, required=True)
    args = parser.parse_args()
    stage(args.source, args.destination)
