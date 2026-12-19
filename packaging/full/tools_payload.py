"""Seal explicit, public tool inputs; never discover a developer's profile.

Acquisition archives are separately pinned in tools-public.lock.json. The full
builder binds this inventory into the main package; recipients do not hash the
whole tree again on every launch. Supplemental Python libraries are kept after
the sealed core import path and must not replace a core distribution.
"""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import stat

VERSION = "v1-win-x64-20261008"
REQUIRED = (
    "bin/python", "bin/python.cmd", "bin/uv", "bin/uv.cmd",
    "node/node.exe", "node/npm.cmd", "node/npx.cmd", "node/LICENSE",
    "browser/agent-browser.exe", "browser/LICENSE",
    "chromium/chrome-win64/chrome.exe", "chromium/chrome-win64/ABOUT",
    "git/bin/bash.exe", "git/cmd/git.exe", "git/LICENSE.txt",
    "ripgrep/rg.exe", "ripgrep/COPYING", "uv/uv.exe", "uv/uvx.exe",
    "uv/LICENSE-MIT", "uv/LICENSE-APACHE", "ffmpeg/ffmpeg.exe",
    "ffmpeg/ffprobe.exe", "ffmpeg/LICENSE", "ffmpeg/README.txt",
    "python-libs/docx/__init__.py", "python-libs/openpyxl/__init__.py",
    "python-libs/pptx/__init__.py", "python-libs/pypdf/__init__.py",
    "python-libs/pdfplumber/__init__.py", "python-libs/pypdfium2/__init__.py",
    "python-libs/reportlab/__init__.py",
    "python-libs/anydoc/__init__.py", "python-libs/anydoc/_anydoc.pyd",
)
CAPABILITIES = ["local-browser", "node-npm-npx", "git-bash", "file-search",
                "audio-conversion", "uv", "docx", "xlsx", "pptx", "pdf-read-render-create"]


def seal(root: Path, lock: Path):
    root = root.resolve()
    for name in REQUIRED:
        if not (root / name).is_file():
            raise ValueError("tool_payload_required_file_missing: " + name)
    files = []
    for path in sorted(root.rglob("*")):
        info = path.lstat()
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400:
            raise ValueError("tool_payload_reparse")
        if not path.is_file() or path == root / "tools-manifest.json":
            continue
        if info.st_nlink != 1:
            raise ValueError("tool_payload_hardlink")
        relative = path.relative_to(root).as_posix()
        if "__pycache__" in path.parts or path.suffix in {".pyc", ".pth"} or path.name == ".lock":
            raise ValueError("tool_payload_generated_or_unreviewed_file: " + relative)
        with path.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        files.append({"path": relative, "length": info.st_size, "sha256": digest})
    manifest = {"schemaVersion": "lilith-tool-payload/v1", "version": VERSION,
                "capabilities": CAPABILITIES, "acquisitions": json.loads(lock.read_text(encoding="utf-8-sig")),
                "files": files}
    (root / "tools-manifest.json").write_text(json.dumps(manifest, ensure_ascii=False, sort_keys=True, indent=2) + "\n", encoding="utf-8")
    return {"files": len(files), "bytes": sum(item["length"] for item in files)}


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--lock", type=Path, default=Path(__file__).with_name("tools-public.lock.json"))
    args = parser.parse_args()
    print(json.dumps(seal(args.root, args.lock)))
