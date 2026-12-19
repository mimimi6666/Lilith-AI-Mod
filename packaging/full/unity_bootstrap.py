"""Acquire and validate the sealed Unity base libraries, never a player's cache."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import re
import stat
import time
import urllib.request
import zipfile

LOCK = Path(__file__).with_name("unity-base-libraries.lock.json")


class BootstrapError(ValueError):
    pass


def require(condition, code):
    if not condition:
        raise BootstrapError(code)


def regular(path):
    path = Path(path).absolute()
    require(not str(path).startswith("\\\\"), "unity_network_path")
    for node in (path, *path.parents):
        if node.exists() or node.is_symlink():
            info = node.lstat()
            require(not stat.S_ISLNK(info.st_mode)
                    and not (getattr(info, "st_file_attributes", 0) & 0x400), "unity_linked_path")
            if node == path:
                require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1, "unity_not_regular")
    return path


def load_lock(path=LOCK):
    lock = json.loads(Path(path).read_text(encoding="utf-8-sig"))
    version = lock.get("unityVersion", "")
    require(lock.get("schemaVersion") == "lilith-unity-base-libraries/v1"
            and re.fullmatch(r"[0-9]{4}\.[0-9]{1,3}\.[0-9]{1,3}", version), "unity_lock_invalid")
    require(lock.get("fileName") == version + ".zip"
            and lock.get("targetPath") == "BepInEx/unity-libs/" + version + ".zip"
            and lock.get("sourceUri") == "https://unity.bepinex.dev/libraries/" + version + ".zip"
            and re.fullmatch(r"[a-f0-9]{64}", lock.get("sha256", ""))
            and 0 < lock.get("length", 0) <= 32 * 1024 * 1024
            and 0 < lock.get("fileCount", 0) <= 256
            and 0 < lock.get("expandedBytes", 0) <= 128 * 1024 * 1024, "unity_lock_invalid")
    return lock


def validate_archive(path, lock):
    path = regular(path)
    require(path.is_file(), "unity_archive_missing")
    require(path.stat().st_size == lock["length"], "unity_archive_size")
    with path.open("rb") as stream:
        require(hashlib.file_digest(stream, "sha256").hexdigest() == lock["sha256"], "unity_archive_hash")
    with zipfile.ZipFile(path) as archive:
        entries = archive.infolist()
        require(len(entries) == lock["fileCount"]
                and sum(e.file_size for e in entries) == lock["expandedBytes"], "unity_archive_inventory")
        names = set()
        for entry in entries:
            require(re.fullmatch(r"UnityEngine(?:\.[A-Za-z0-9]+)*\.dll", entry.filename)
                    and entry.filename.casefold() not in names
                    and (entry.external_attr >> 16) & 0xf000 in (0, 0x8000)
                    and not entry.external_attr & 0x400, "unity_archive_entry")
            names.add(entry.filename.casefold())
        require("unityengine.dll" in names and "unityengine.coremodule.dll" in names
                and archive.testzip() is None, "unity_archive_inventory")
    return path


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        raise BootstrapError("unity_download_redirect")


def acquire(destination, lock):
    destination = regular(destination)
    if destination.exists():
        return validate_archive(destination, lock)
    require(destination.name == lock["fileName"], "unity_destination_name")
    require(destination.parent.is_dir(), "unity_destination_parent")
    temporary = regular(destination.with_suffix(".zip.part"))
    require(not temporary.exists(), "unity_partial_exists")
    deadline = time.monotonic() + 120
    created = False
    try:
        request = urllib.request.Request(lock["sourceUri"], headers={"User-Agent": "Lilith-Package-Builder"})
        with temporary.open("xb") as output:
            created = True
            with urllib.request.build_opener(NoRedirect()).open(request, timeout=30) as response:
                require(response.status == 200, "unity_download_status")
                total = 0
                while chunk := response.read(256 * 1024):
                    total += len(chunk)
                    require(total <= lock["length"], "unity_download_size")
                    require(time.monotonic() < deadline, "unity_download_timeout")
                    output.write(chunk)
        validate_archive(temporary, lock)
        # Create-new publication also rejects a destination introduced during acquisition.
        with destination.open("xb") as output, temporary.open("rb") as source:
            output.write(source.read())
        return validate_archive(destination, lock)
    finally:
        if created and temporary.exists():
            temporary.unlink()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--destination", type=Path, required=True)
    args = parser.parse_args()
    lock = load_lock()
    acquire(args.destination, lock)
    print(json.dumps({"status": "VerifiedBuildInput", "unityVersion": lock["unityVersion"],
                      "bytes": lock["length"], "sha256": lock["sha256"]}))


if __name__ == "__main__":
    try:
        main()
    except (BootstrapError, OSError, ValueError, zipfile.BadZipFile) as error:
        print(json.dumps({"status": "Rejected", "code": str(error) if isinstance(error, BootstrapError)
                          else "unity_acquisition_failed"}))
        raise SystemExit(2) from None
