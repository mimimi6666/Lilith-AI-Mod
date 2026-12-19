"""Assemble a reviewed, exact-file voice input manifest into a NEW directory.

This is an offline packaging helper, not the legacy installer. A manifest digest
must come from the release builder, not from the download mirror. Source roots
are supplied separately so machine-specific paths never enter the manifest.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat


class StageError(ValueError):
    pass


PRIVATE_NAMES = {".env", "auth.json", "credentials.json", "memory.json", "state.db",
                 "pyvenv.cfg", "device.txt", ".ready", "direct_url.json"}
PRIVATE_PARTS = {"playerdata", "sessions", "conversation-history", "logs", "backups",
                 "private-training", ".git", "__pycache__"}
SECRET = re.compile(rb"-----BEGIN (?:RSA |EC |OPENSSH |ENCRYPTED )?PRIVATE KEY-----|(?<![A-Za-z0-9_-])sk-[A-Za-z0-9_-]{24,}|AIza[A-Za-z0-9_-]{30,}|\b[0-9]{8,12}:[A-Za-z0-9_-]{30,}")


def utf16_secret_pattern(encoding: str) -> re.Pattern:
    def literal(value: str) -> bytes:
        return re.escape(value.encode(encoding))
    def chars(value: bytes, minimum: int, maximum: int | None = None) -> bytes:
        pair = value + b"\x00" if encoding == "utf-16-le" else b"\x00" + value
        count = str(minimum) + "," + (str(maximum) if maximum else "")
        return b"(?:" + pair + b"){" + count.encode() + b"}"
    headers = [literal("-----BEGIN " + kind + "PRIVATE KEY-----") for kind in ("", "RSA ", "EC ", "OPENSSH ", "ENCRYPTED ")]
    return re.compile(b"|".join(headers + [
        literal("sk-") + chars(b"[A-Za-z0-9_-]", 24),
        literal("AIza") + chars(b"[A-Za-z0-9_-]", 30),
        chars(b"[0-9]", 8, 12) + literal(":") + chars(b"[A-Za-z0-9_-]", 30)]))


UTF16_SECRET = (utf16_secret_pattern("utf-16-le"), utf16_secret_pattern("utf-16-be"))
SCAN_CHUNK_BYTES = 1024 * 1024

# Reviewed public artifact bytes, not permission to skip an entire file or a
# class of key-shaped text. Each tuple binds encoding, ORIGINAL byte offset,
# byte length and SHA256 of the matching span. The dictionary is a 1377 x 1377
# int16 cost matrix; two byte orders interpret one numeric span as text.
# FFmpeg/FFprobe contain public SSH algorithm identifiers and PEM parser marker
# constants. No matched contents, credentials or developer paths are stored here.
# A different build, a moved/extended match, or any one-byte file modification
# receives no exception. Ordinary PEM detection deliberately remains unchanged.
REVIEWED_PUBLIC_MATCHES = {
    "62fd16b4f64c851d5dc352ef0d5740c5fc83ddc7c203b2b0b1fc5271969a14ce": frozenset({
        ("utf16le", 3021558, 86, "e0e3d542aea6fec10654aea546df288d4132a26fe9782506978825f93de23e61"),
        ("utf16be", 3021557, 86, "b23e64e368b11913eba81e8ea8519b8063f564aaa5cad99dd870af62011d5a38"),
    }),
    "05f4251bce9293c2ab492cb17ca7724a0ffd0d06c881ba2ee83b82a89c2fc740": frozenset({
        ("ascii", 210714588, 31, "3ba30ddc57c5e012f28276fa224e3485067a139cd220da03b730060afb01b2b9"),
        ("ascii", 210718560, 31, "3ba30ddc57c5e012f28276fa224e3485067a139cd220da03b730060afb01b2b9"),
        ("ascii", 210732800, 31, "3ba30ddc57c5e012f28276fa224e3485067a139cd220da03b730060afb01b2b9"),
        ("ascii", 210733360, 31, "8bcac7908eb950419537b91e19adc83ce2c9cbfdacf4f81157fdadfec11f7017"),
        ("ascii", 210733392, 30, "33ea101ddbe7c33be8f143a2779736d0264a4f4c8f323331a4aa9a1f72d8ab2a"),
        ("ascii", 210734360, 35, "03d104c669e3c7b6be7f989db8b12c8b910d3be8c1e2a73c9369d3cc0ba803b5"),
        ("ascii", 210739008, 35, "03d104c669e3c7b6be7f989db8b12c8b910d3be8c1e2a73c9369d3cc0ba803b5"),
    }),
    "51e0780cd881f83749b029ed716cbb841c2eac6289f418050f2f2961b158896b": frozenset({
        ("ascii", 210519004, 31, "3ba30ddc57c5e012f28276fa224e3485067a139cd220da03b730060afb01b2b9"),
        ("ascii", 210522976, 31, "3ba30ddc57c5e012f28276fa224e3485067a139cd220da03b730060afb01b2b9"),
        ("ascii", 210537216, 31, "3ba30ddc57c5e012f28276fa224e3485067a139cd220da03b730060afb01b2b9"),
        ("ascii", 210537776, 31, "8bcac7908eb950419537b91e19adc83ce2c9cbfdacf4f81157fdadfec11f7017"),
        ("ascii", 210537808, 30, "33ea101ddbe7c33be8f143a2779736d0264a4f4c8f323331a4aa9a1f72d8ab2a"),
        ("ascii", 210538776, 35, "03d104c669e3c7b6be7f989db8b12c8b910d3be8c1e2a73c9369d3cc0ba803b5"),
        ("ascii", 210543424, 35, "03d104c669e3c7b6be7f989db8b12c8b910d3be8c1e2a73c9369d3cc0ba803b5"),
    }),
}


def digest(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def relative(value: str) -> str:
    if not isinstance(value, str) or not value or "\\" in value or ":" in value:
        raise StageError("invalid_relative_path")
    path = PurePosixPath(value)
    if path.is_absolute() or str(path) != value:
        raise StageError("noncanonical_relative_path")
    for part in path.parts:
        if part in {".", ".."} or part.endswith((" ", ".")) or any(ord(c) < 32 for c in part):
            raise StageError("unsafe_relative_path")
        if re.fullmatch(r"(?i)(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?", part):
            raise StageError("reserved_path")
    return value


def no_links(path: Path) -> None:
    for part in (path, *path.parents):
        if part.exists() or part.is_symlink():
            info = part.lstat()
            if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400:
                raise StageError("reparse_point_rejected")


def public_path(value: str) -> str:
    value = relative(value)
    parts = [p.lower() for p in PurePosixPath(value).parts]
    if any(p in PRIVATE_PARTS for p in parts) or parts[-1] in PRIVATE_NAMES:
        raise StageError("private_or_runtime_generated_path")
    if parts[-1].startswith(".env") or PurePosixPath(value).suffix.lower() in {".key", ".pem", ".pfx", ".p12", ".sqlite", ".sqlite3", ".db", ".log", ".pyc"}:
        raise StageError("private_file_type")
    return value


def private_path_needles(private_roots: list[Path]) -> tuple[bytes, ...]:
    # The current developer home/workspace may occur outside any mapped input
    # root. Derive them locally; do not store developer paths in the manifest.
    script = Path(__file__).resolve()
    roots = [*private_roots, Path.home(), script.parent]
    if script.parent.name == "voice" and script.parent.parent.name == "packaging":
        roots.append(script.parents[2].parent)
    if os.environ.get("USERPROFILE"):
        roots.append(Path(os.environ["USERPROFILE"]))
    # A home/workspace prefix already covers its nested input roots. Avoid
    # scanning a multi-GB model separately for many redundant path strings.
    unique = {str(root).casefold(): root for root in roots}
    roots = [root for key, root in unique.items()
             if not any(str(parent).casefold() in unique for parent in root.parents)]
    needles = set()
    for root in roots:
        for spelling in (str(root), str(root).replace("\\", "/"), str(root).replace("\\", "\\\\")):
            if len(spelling) <= 5:
                continue
            for variant in (spelling.lower(), json.dumps(spelling.lower(), ensure_ascii=True)[1:-1]):
                for encoding in ("utf-8", "utf-16-le", "utf-16-be"):
                    needles.add(variant.encode(encoding))
    return tuple(needles)


def check_payload(data: bytes, needles: tuple[bytes, ...]) -> None:
    # Match actual UTF-16 code units. Deleting arbitrary NULs from numerical
    # tensors/dictionaries can fabricate a token that never existed as text.
    if SECRET.search(data) or any(pattern.search(data) for pattern in UTF16_SECRET):
        raise StageError("secret_pattern_in_product_payload")
    lower = data.lower()
    if any(needle in lower for needle in needles):
        raise StageError("developer_path_in_product_payload")


def scan_file(path: Path, needles: tuple[bytes, ...]) -> None:
    overlap = max(1024, max((len(needle) for needle in needles), default=0))
    tail = b""
    offset = 0
    hasher = hashlib.sha256()
    matches = set()
    patterns = (("ascii", SECRET), ("utf16le", UTF16_SECRET[0]), ("utf16be", UTF16_SECRET[1]))
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(SCAN_CHUNK_BYTES), b""):
            hasher.update(chunk)
            data = tail + chunk
            for encoding, pattern in patterns:
                for match in pattern.finditer(data):
                    matches.add((encoding, offset - len(tail) + match.start(),
                                 match.end() - match.start(), hashlib.sha256(match.group()).hexdigest()))
                    if len(matches) > 64:
                        raise StageError("secret_pattern_in_product_payload")
            if needles:
                lower = data.lower()
                if any(needle in lower for needle in needles):
                    raise StageError("developer_path_in_product_payload")
            offset += len(chunk)
            tail = data[-overlap:]
    # Hash the SAME complete bytes that were inspected; neither a caller's hash
    # nor a previously read manifest can activate an exception for changed data.
    permitted = REVIEWED_PUBLIC_MATCHES.get(hasher.hexdigest(), frozenset())
    if matches - permitted:
        raise StageError("secret_pattern_in_product_payload")


def assemble(manifest_path: Path, expected_sha256: str, roots: dict[str, Path], destination: Path) -> dict:
    if not re.fullmatch(r"[0-9a-fA-F]{64}", expected_sha256):
        raise StageError("manifest_digest_required")
    no_links(manifest_path)
    if digest(manifest_path) != expected_sha256.lower():
        raise StageError("manifest_digest_mismatch")
    manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    if manifest.get("schemaVersion") != 1 or not isinstance(manifest.get("files"), list):
        raise StageError("unsupported_manifest")
    if not manifest["files"]:
        raise StageError("empty_manifest")
    destination = destination.absolute()
    no_links(destination)
    if destination.exists():
        raise StageError("destination_must_not_exist")
    roots = {key: value.absolute() for key, value in roots.items()}
    for root in roots.values():
        no_links(root)
        if not root.is_dir() or destination == root or destination in root.parents or root in destination.parents:
            raise StageError("invalid_or_overlapping_source_root")
    needles = private_path_needles(list(roots.values()))
    planned: list[tuple[dict, Path]] = []
    names: set[str] = set()
    for entry in manifest["files"]:
        output = public_path(entry["path"])
        key = output.casefold()
        if key in names or any(key.startswith(n + "/") or n.startswith(key + "/") for n in names):
            raise StageError("duplicate_or_colliding_path")
        names.add(key)
        if entry["root"] not in roots:
            raise StageError("missing_source_root")
        source = roots[entry["root"]] / public_path(entry["source"])
        no_links(source)
        if not source.is_file() or source.stat().st_size != entry["size"]:
            raise StageError("source_identity_mismatch")
        planned.append((entry, source))
    generated = manifest.get("generatedFiles", [])
    for entry in generated:
        name = public_path(entry["path"])
        key = name.casefold()
        if key in names or any(key.startswith(n + "/") or n.startswith(key + "/") for n in names):
            raise StageError("duplicate_generated_path")
        names.add(key)
        check_payload(entry["content"].encode("utf-8"), needles)
    # Receipt is reserved so a supplied file cannot be silently overwritten.
    if "voice-input-receipt.json" in names or any(n.startswith("voice-input-receipt.json/") for n in names):
        raise StageError("reserved_receipt_path")
    # Reject structural problems before inspecting multi-gigabyte model inputs.
    for entry, source in planned:
        if digest(source) != entry["sha256"].lower():
            raise StageError("source_identity_mismatch")
        scan_file(source, needles)
    destination.mkdir(parents=True, exist_ok=False)
    outputs = []
    try:
        for entry, source in planned:
            target = destination / entry["path"]
            target.parent.mkdir(parents=True, exist_ok=True)
            no_links(target)
            with source.open("rb") as src, target.open("xb") as dst:
                shutil.copyfileobj(src, dst, 1024 * 1024)
            if digest(target) != entry["sha256"].lower() or target.stat().st_size != entry["size"]:
                raise StageError("copy_identity_mismatch")
            # Exact post-copy SHA-256 binds the output to the inspected input;
            # scanning identical multi-gigabyte bytes a second time adds no gate.
            outputs.append({"path": entry["path"], "size": entry["size"], "sha256": entry["sha256"].lower()})
        for entry in generated:
            target = destination / entry["path"]
            target.parent.mkdir(parents=True, exist_ok=True)
            no_links(target)
            with target.open("x", encoding="utf-8", newline="\n") as stream:
                stream.write(entry["content"])
            outputs.append({"path": entry["path"], "size": target.stat().st_size, "sha256": digest(target)})
        actual = {p.relative_to(destination).as_posix().casefold() for p in destination.rglob("*") if p.is_file()}
        if actual != names:
            raise StageError("unexpected_stage_files")
        receipt = {"schemaVersion": 1, "status": "InputsStagedNotRuntimeReady", "manifestSha256": expected_sha256.lower(),
                   "fileCount": len(outputs), "bytes": sum(e["size"] for e in outputs), "files": outputs}
        (destination / "voice-input-receipt.json").write_text(json.dumps(receipt, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        return {key: receipt[key] for key in ("status", "fileCount", "bytes", "manifestSha256")}
    except Exception:
        # Preserve a failed stage for diagnosis; never publish a ready marker or
        # recursively delete a path that another process could have replaced.
        raise


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, required=True)
    parser.add_argument("--manifest-sha256", required=True)
    parser.add_argument("--root", action="append", default=[], metavar="ALIAS=PATH")
    parser.add_argument("--destination", type=Path, required=True)
    args = parser.parse_args()
    try:
        roots = {}
        for item in args.root:
            key, value = item.split("=", 1)
            if key in roots or not re.fullmatch(r"[a-z][a-z0-9-]*", key):
                raise StageError("invalid_root_alias")
            roots[key] = Path(value)
        print(json.dumps(assemble(args.manifest, args.manifest_sha256, roots, args.destination)))
        return 0
    except (StageError, OSError, ValueError, KeyError, TypeError) as error:
        print(json.dumps({"status": "Failed", "category": str(error) if isinstance(error, StageError) else type(error).__name__}))
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
