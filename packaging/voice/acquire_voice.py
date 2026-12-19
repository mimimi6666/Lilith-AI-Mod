"""Acquire hash-pinned voice artifacts; never install or select a CPU/GPU variant.

The caller supplies the SHA256 of an independently trusted manifest. This is a
digest trust anchor, not a signature scheme. Cache: <root>/<sha256>/<filename>.
Only the manifest's exact artifact URLs and redirect hosts may be contacted.
"""

from __future__ import annotations

import argparse
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import socket
import stat
import time
from typing import Callable
import urllib.error
import urllib.parse
import urllib.request


class AcquisitionError(Exception):
    """A safe, stable error code; remote exception text is never reported."""

    def __init__(self, code: str):
        super().__init__(code)
        self.code = code


_HASH = re.compile(r"[0-9a-fA-F]{64}\Z")
_ID = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]{0,127}\Z")
_RANGE = re.compile(r"bytes (\d+)-(\d+)/(\d+)\Z")
_DEVICES = {"CON", "PRN", "AUX", "NUL", *(f"COM{i}" for i in range(1, 10)),
            *(f"LPT{i}" for i in range(1, 10))}


def _require(condition: bool, code: str = "manifest_invalid") -> None:
    if not condition:
        raise AcquisitionError(code)


def _plain_int(value: object, minimum: int, maximum: int) -> bool:
    return type(value) is int and minimum <= value <= maximum


def _leaf(value: object) -> bool:
    return (isinstance(value, str) and 0 < len(value) <= 200
            and not value.startswith(".") and value[-1] not in ". "
            and not value.lower().endswith((".part", ".lock"))
            and not any(ord(c) < 32 or c in '<>:"/\\|?*' for c in value)
            and value.split(".", 1)[0].upper() not in _DEVICES)


def _host(value: object) -> bool:
    return (isinstance(value, str) and len(value) <= 253
            and re.fullmatch(r"[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?", value) is not None
            and ".." not in value)


def _url_host(url: object) -> str:
    _require(isinstance(url, str) and len(url) <= 4096, "source_url_rejected")
    _require(all(32 < ord(c) < 127 for c in url) and "\\" not in url,
             "source_url_rejected")
    try:
        parsed = urllib.parse.urlsplit(url)
        host = parsed.hostname
        port = parsed.port
    except ValueError:
        raise AcquisitionError("source_url_rejected") from None
    _require(parsed.scheme == "https" and _host(host)
             and parsed.username is None and parsed.password is None
             and port in (None, 443) and not parsed.query and not parsed.fragment,
             "source_url_rejected")
    return str(host)


def _unique_object(pairs: list[tuple[str, object]]) -> dict:
    result = {}
    for key, value in pairs:
        _require(key not in result)
        result[key] = value
    return result


def load_manifest(path: Path, expected_sha256: str) -> dict:
    _require(isinstance(expected_sha256, str) and bool(_HASH.fullmatch(expected_sha256)),
             "manifest_digest_required")
    _assert_regular_path(path, file_required=True)
    _require(path.stat().st_size <= 8 * 1024 * 1024, "manifest_too_large")
    data = path.read_bytes()
    _require(hashlib.sha256(data).hexdigest() == expected_sha256.lower(),
             "manifest_digest_mismatch")
    try:
        manifest = json.loads(data, object_pairs_hook=_unique_object)
    except (ValueError, UnicodeError):
        raise AcquisitionError("manifest_invalid") from None
    validate_manifest(manifest)
    return manifest


def validate_manifest(manifest: object) -> None:
    _require(isinstance(manifest, dict) and type(manifest.get("schemaVersion")) is int
             and manifest["schemaVersion"] == 1)
    artifacts = manifest.get("artifacts")
    _require(isinstance(artifacts, list) and 0 < len(artifacts) <= 4096)
    ids, cache_keys = set(), set()
    for artifact in artifacts:
        _require(isinstance(artifact, dict))
        identity, filename, digest = (artifact.get(k) for k in ("id", "filename", "sha256"))
        _require(isinstance(identity, str) and bool(_ID.fullmatch(identity))
                 and identity not in ids and _leaf(filename))
        _require(isinstance(digest, str) and bool(_HASH.fullmatch(digest)))
        _require(_plain_int(artifact.get("size"), 1, 64 * 1024**3))
        cache_key = (digest.lower(), filename.casefold())
        _require(cache_key not in cache_keys)
        ids.add(identity)
        cache_keys.add(cache_key)
        probe = artifact.get("probe")
        if probe is not None:
            _require(isinstance(probe, dict)
                     and _plain_int(probe.get("size"), 1, min(1024**2, artifact["size"]))
                     and isinstance(probe.get("sha256"), str)
                     and bool(_HASH.fullmatch(probe["sha256"])))
        sources = artifact.get("sources")
        _require(isinstance(sources, list) and len(sources) <= 8)
        source_ids = set()
        for source in sources:
            _require(isinstance(source, dict))
            source_id = source.get("id")
            _require(isinstance(source_id, str) and bool(_ID.fullmatch(source_id))
                     and source_id not in source_ids
                     and isinstance(source.get("region"), str)
                     and source["region"] in {"global", "mainland"})
            source_ids.add(source_id)
            _url_host(source.get("url"))
            hosts = source.get("allowedRedirectHosts", [])
            _require(isinstance(hosts, list) and len(hosts) <= 16
                     and all(_host(host) for host in hosts))


def _assert_regular_path(path: Path, *, file_required: bool = False) -> None:
    """Reject symlinks, Windows reparse points and hard-linked writable leaves."""
    absolute = Path(os.path.abspath(path))
    for candidate in reversed((absolute, *absolute.parents)):
        try:
            info = candidate.lstat()
        except FileNotFoundError:
            if candidate == absolute and not file_required:
                continue
            if not file_required:
                continue
            raise AcquisitionError("path_missing") from None
        _require(not stat.S_ISLNK(info.st_mode)
                 and not (getattr(info, "st_file_attributes", 0) & 0x400), "path_unsafe")
        if candidate != absolute:
            _require(stat.S_ISDIR(info.st_mode), "path_unsafe")
        else:
            _require(stat.S_ISREG(info.st_mode) or stat.S_ISDIR(info.st_mode), "path_unsafe")
            if stat.S_ISREG(info.st_mode):
                _require(info.st_nlink == 1, "path_unsafe")
    if file_required:
        _require(absolute.is_file(), "path_unsafe")


def _mkdir(path: Path) -> None:
    _assert_regular_path(path)
    path.mkdir(parents=True, exist_ok=True)
    _assert_regular_path(path)
    _require(path.is_dir(), "path_unsafe")


def _verify(path: Path, artifact: dict) -> bool:
    _assert_regular_path(path, file_required=True)
    if path.stat().st_size != artifact["size"]:
        return False
    hasher = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024**2), b""):
            hasher.update(chunk)
    return hasher.hexdigest() == artifact["sha256"].lower()


class _CacheLease:
    """OS leases release on process exit, so interrupted CLI runs can resume.

    The zero-content lock file remains: unlinking a lock inode after unlocking
    could let another process lock an obsolete inode while a third creates one.
    """

    def __init__(self, path: Path):
        self.path = path
        self.descriptor = None

    def __enter__(self):
        _assert_regular_path(self.path)
        flags = os.O_RDWR | os.O_CREAT | getattr(os, "O_NOFOLLOW", 0)
        descriptor = os.open(self.path, flags, 0o600)
        try:
            info = os.fstat(descriptor)
            _require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1, "path_unsafe")
            if os.name == "nt":
                import msvcrt
                # Windows permits locking one byte beyond EOF; no lock owner
                # identity, source URL or private machine data is persisted.
                msvcrt.locking(descriptor, msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(descriptor, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except AcquisitionError:
            os.close(descriptor)
            raise
        except OSError:
            os.close(descriptor)
            raise AcquisitionError("cache_busy") from None
        self.descriptor = descriptor
        return self

    def __exit__(self, *_args):
        os.close(self.descriptor)


class ApprovedRedirects(urllib.request.HTTPRedirectHandler):
    max_redirections = 5

    def __init__(self, source: dict):
        self.hosts = {_url_host(source["url"]), *source.get("allowedRedirectHosts", [])}

    def redirect_request(self, request, response, code, message, headers, newurl):
        _require(_url_host(newurl) in self.hosts, "redirect_rejected")
        return super().redirect_request(request, response, code, message, headers, newurl)


def _open(source: dict, headers: dict, timeout: float):
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), ApprovedRedirects(source))
    request = urllib.request.Request(source["url"], headers=headers, method="GET")
    return opener.open(request, timeout=timeout)


def _error_code(error: Exception) -> str:
    if isinstance(error, AcquisitionError):
        return error.code
    if isinstance(error, urllib.error.HTTPError):
        return f"http_{error.code}"
    if isinstance(error, (TimeoutError, socket.timeout)):
        return "network_timeout"
    if isinstance(error, urllib.error.URLError):
        return "network_timeout" if isinstance(error.reason, TimeoutError) else "network_unavailable"
    return "transfer_failed"


class Acquirer:
    def __init__(self, cache: Path, *, preset: str = "mainland", timeout: float = 15,
                 transfer_timeout: float = 1800, retries: int = 2,
                 transport: Callable = _open, clock: Callable = time.monotonic):
        _require(preset in {"auto", "global", "mainland", "offline"}, "preset_invalid")
        _require(0 < timeout <= 60 and 0 < transfer_timeout <= 7200
                 and type(retries) is int and 1 <= retries <= 3, "limits_invalid")
        self.cache = Path(os.path.abspath(cache))
        self.preset, self.timeout, self.transfer_timeout = preset, timeout, transfer_timeout
        self.retries, self.transport, self.clock = retries, transport, clock
        self.events: list[dict] = []

    def _request(self, source: dict, offset: int, end: int | None = None):
        headers = {"User-Agent": "Lilith-Voice-Acquirer/1", "Accept-Encoding": "identity"}
        if offset or end is not None:
            headers["Range"] = f"bytes={offset}-{'' if end is None else end}"
        return self.transport(source, headers, min(self.timeout, self.transfer_timeout))

    @staticmethod
    def _response_bounds(response, artifact: dict, offset: int, end: int | None = None) -> int:
        _require(response.headers.get("Content-Encoding", "identity") == "identity",
                 "response_encoding_rejected")
        status = response.status
        _require(status in {200, 206}, "response_status_rejected")
        if status == 206:
            range_header = response.headers.get("Content-Range", "")
            _require(len(range_header) <= 100, "range_mismatch")
            match = _RANGE.fullmatch(range_header)
            _require(match is not None, "range_mismatch")
            start, last, total = map(int, match.groups())
            _require(start == offset and total == artifact["size"]
                     and start <= last < total and (end is None or last == end), "range_mismatch")
            expected = last - start + 1
        else:
            expected = artifact["size"]
        length = response.headers.get("Content-Length")
        if length is not None:
            _require(len(length) <= 20 and length.isdigit() and int(length) == expected,
                     "response_size_mismatch")
        return 0 if status == 200 else offset

    def _read(self, response, count: int, deadline: float) -> bytes:
        _require(self.clock() < deadline, "transfer_timeout")
        # read1 performs at most one socket read, allowing the wall-clock budget
        # to be checked even if a peer continually trickles individual bytes.
        data = getattr(response, "read1", response.read)(count)
        _require(self.clock() <= deadline, "transfer_timeout")
        return data

    def _probe(self, artifact: dict, source: dict) -> float:
        size = artifact.get("probe", {}).get("size", min(65536, artifact["size"]))
        started = self.clock()
        deadline = started + min(self.transfer_timeout, 10)
        with self._request(source, 0, size - 1) as response:
            self._response_bounds(response, artifact, 0, size - 1)
            prefix = bytearray()
            while len(prefix) < size:
                chunk = self._read(response, size - len(prefix), deadline)
                _require(bool(chunk), "probe_truncated")
                prefix.extend(chunk)
        verified = "probe" in artifact
        if verified:
            _require(hashlib.sha256(prefix).hexdigest() == artifact["probe"]["sha256"].lower(),
                     "probe_digest_mismatch")
        elapsed = max(self.clock() - started, 0.000001)
        rate = size / elapsed
        self.events.append({"artifact": artifact["id"], "source": source["id"],
                            "event": "probe", "prefixVerified": verified,
                            "bytes": size, "bytesPerSecond": round(rate)})
        return rate

    def _sources(self, artifact: dict):
        # Defer all fallback-region traffic until preferred sources have failed
        # their probe or transfer. A blocked global mirror must not add one
        # timeout per wheel to a healthy explicitly selected mainland source.
        groups = [artifact["sources"]] if self.preset == "auto" else [
            [s for s in artifact["sources"] if s["region"] == self.preset],
            [s for s in artifact["sources"] if s["region"] != self.preset]]
        for sources in groups:
            ranked = []
            for index, source in enumerate(sources):
                try:
                    ranked.append((-self._probe(artifact, source), index, source))
                except (AcquisitionError, OSError, urllib.error.URLError, http.client.HTTPException) as error:
                    self.events.append({"artifact": artifact["id"], "source": source["id"],
                                        "event": "probe_failed", "code": _error_code(error)})
            for _, _, source in sorted(ranked):
                yield source

    def _download(self, artifact: dict, source: dict, partial: Path) -> None:
        _assert_regular_path(partial)
        offset = partial.stat().st_size if partial.exists() else 0
        if offset >= artifact["size"]:
            if offset == artifact["size"] and _verify(partial, artifact):
                return
            partial.unlink()
            offset = 0
        deadline = self.clock() + self.transfer_timeout
        with self._request(source, offset) as response:
            start = self._response_bounds(response, artifact, offset)
            _assert_regular_path(partial)
            flags = os.O_WRONLY | os.O_CREAT | (os.O_APPEND if start else os.O_TRUNC)
            flags |= getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_BINARY", 0)
            with os.fdopen(os.open(partial, flags, 0o600), "ab" if start else "wb") as stream:
                _require(os.fstat(stream.fileno()).st_nlink == 1, "path_unsafe")
                received = start
                while True:
                    chunk = self._read(response, min(1024**2, artifact["size"] - received + 1), deadline)
                    if not chunk:
                        break
                    received += len(chunk)
                    _require(received <= artifact["size"], "response_too_large")
                    stream.write(chunk)
                stream.flush()
                os.fsync(stream.fileno())
            _require(received == artifact["size"], "transfer_truncated")
        if not _verify(partial, artifact):
            partial.unlink()
            raise AcquisitionError("artifact_digest_mismatch")

    def acquire(self, artifact: dict) -> dict:
        validate_manifest({"schemaVersion": 1, "artifacts": [artifact]})
        directory = self.cache / artifact["sha256"].lower()
        final = directory / artifact["filename"]
        _assert_regular_path(final)
        if final.exists():
            _require(_verify(final, artifact), "cached_artifact_mismatch")
            return {"artifact": artifact["id"], "status": "verified_cache", "sha256": artifact["sha256"].lower()}
        _require(self.preset != "offline", "offline_artifact_missing")
        _require(bool(artifact["sources"]), "artifact_has_no_sources")
        _mkdir(directory)
        with _CacheLease(directory / (artifact["filename"] + ".lock")):
            partial = directory / (artifact["filename"] + ".part")
            _assert_regular_path(partial)
            # A previously completed transfer is useful offline too, but only
            # online mode is allowed to publish or mutate the cache.
            if partial.exists() and _verify(partial, artifact):
                sources = [None]
            else:
                sources = self._sources(artifact)
            for source in sources:
                if source is not None:
                    self.events.append({"artifact": artifact["id"], "source": source["id"],
                                        "event": "source_selected", "region": source["region"],
                                        "preset": self.preset, "regionFallback":
                                        self.preset != "auto" and source["region"] != self.preset})
                for attempt in range(self.retries):
                    try:
                        if source is not None:
                            self._download(artifact, source, partial)
                        _require(_verify(partial, artifact), "artifact_digest_mismatch")
                        _assert_regular_path(final)
                        os.replace(partial, final)
                        _require(_verify(final, artifact), "artifact_digest_mismatch")
                        return {"artifact": artifact["id"], "status": "verified_download",
                                "sha256": artifact["sha256"].lower(),
                                "source": source["id"] if source else "resumed_cache"}
                    except (AcquisitionError, OSError, urllib.error.URLError, http.client.HTTPException) as error:
                        code = _error_code(error)
                        self.events.append({"artifact": artifact["id"], "source": source["id"] if source else "cache",
                                            "event": "download_failed", "attempt": attempt + 1, "code": code})
                        if code in {"path_unsafe", "cache_busy"}:
                            raise AcquisitionError(code) from None
                        if code.startswith("http_4") and code not in {"http_408", "http_429"}:
                            break
            raise AcquisitionError("all_sources_failed")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", required=True, type=Path)
    parser.add_argument("--manifest-sha256", required=True)
    parser.add_argument("--cache", required=True, type=Path)
    parser.add_argument("--preset", choices=("auto", "global", "mainland", "offline"), default="mainland")
    parser.add_argument("--artifact", action="append", default=[])
    parser.add_argument("--timeout", type=float, default=15)
    parser.add_argument("--transfer-timeout", type=float, default=1800)
    parser.add_argument("--retries", type=int, default=2)
    args = parser.parse_args(argv)
    client = None
    try:
        manifest = load_manifest(args.manifest, args.manifest_sha256)
        chosen = set(args.artifact)
        _require(chosen <= {a["id"] for a in manifest["artifacts"]}, "artifact_unknown")
        client = Acquirer(args.cache, preset=args.preset, timeout=args.timeout,
                          transfer_timeout=args.transfer_timeout, retries=args.retries)
        results = [client.acquire(a) for a in manifest["artifacts"] if not chosen or a["id"] in chosen]
        print(json.dumps({"ok": True, "artifacts": results, "events": client.events}))
        return 0
    except (AcquisitionError, OSError) as error:
        print(json.dumps({"ok": False, "code": _error_code(error), "events": client.events if client else []}))
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
