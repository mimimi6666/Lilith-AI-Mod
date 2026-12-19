"""Required voice models stay in main; mirrors only supply pinned dependencies."""
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import zipfile


CODE = Path(__file__).resolve().parents[2] / "packaging/voice"


def module(name):
    spec = importlib.util.spec_from_file_location(name, CODE / (name + ".py"))
    result = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(result)
    return result


split = module("split_voice")
prepare = module("prepare_split_voice")
acquire = module("acquire_voice")


class Response(io.BytesIO):
    def __init__(self, data, start, end):
        super().__init__(data[start:end + 1])
        self.status = 206
        self.headers = {"Content-Range": f"bytes {start}-{end}/{len(data)}",
                        "Content-Length": str(end - start + 1)}


class SplitTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.source = self.root / "trusted original"
        self.main = self.root / "主包 materials"
        self.dependencies = self.root / "LilithVoiceDependencies"
        self.assembled = self.root / "new assembled"
        self.source.mkdir()
        self.bytes = {}
        self.requests = []
        self.models = (
            "payload/runtime/gpt-sovits/models/lilith.ckpt",
            "payload/runtime/gpt-sovits/GPT_SoVITS/text/G2PWModel/g2p.onnx",
            "payload/voice/中文參考.wav",
            "payload/runtime/config/speech-delivery.v1.json",
            "payload/runtime/python-base/python.exe",
        )
        for index, name in enumerate(self.models):
            self.write(name, ("reviewed product bytes " + str(index)).encode())
        for name in ("acquire_voice.py", "prepare_voice.py", "stage_voice.py"):
            self.write(name, (CODE / name).read_bytes())
        self.local = [self.artifact("jieba", b"local jieba", False),
                      self.artifact("Distance", b"local distance", False)]
        self.remote = [self.artifact("demo", b"remote demo exact bytes", True)]
        self.build_tool = self.artifact("buildtool", b"remote reproducibility source", True)
        runtime = self.local + self.remote
        self.write("voice-wheels.json", split.encode({"schemaVersion": 1, "artifacts": runtime}))
        self.write("locks/voice-cu128-win-x64-cp310.artifacts.json",
                   split.encode({"schemaVersion": 1, "artifacts": self.remote}))
        self.write("locks/source-wheel-build-tools.artifacts.json", split.encode({
            "schemaVersion": 1, "artifacts": [dict(self.remote[0], id="build-tools-demo"), self.build_tool]}))
        self.write("release.json", split.encode({"schemaVersion": 1}))
        self.freeze()

    def write(self, name, data):
        path = self.source / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        return path

    def artifact(self, name, data, remote):
        sha = hashlib.sha256(data).hexdigest()
        filename = name + "-1.0-py3-none-any.whl"
        result = {"id": name, "filename": filename, "size": len(data), "sha256": sha,
                  "sources": ([{"id": "tuna", "region": "mainland", "allowedRedirectHosts": [],
                                "url": "https://mirrors.tuna.tsinghua.edu.cn/pypi/" + filename}]
                              if remote else [])}
        self.bytes[filename] = data
        self.write("cache/" + sha + "/" + filename, data)
        return result

    def freeze(self):
        files = [split.record(path, path.relative_to(self.source).as_posix())
                 for path in sorted(self.source.rglob("*")) if path.is_file() and path.name != "bundle-files.json"]
        self.inventory = split.encode({"schemaVersion": 1, "files": files})
        self.write("bundle-files.json", self.inventory)
        self.inventory_sha = hashlib.sha256(self.inventory).hexdigest()

    def build(self, **kwargs):
        result = split.build(self.source, kwargs.pop("source_inventory_sha256", self.inventory_sha),
                             kwargs.pop("main_output", self.main),
                             kwargs.pop("dependencies_output", self.dependencies), **kwargs)
        self.sha = result["manifestSha256"]
        return result

    def transport(self, source, headers, timeout):
        filename = source["url"].rsplit("/", 1)[-1]
        data = self.bytes[filename]
        self.requests.append(filename)
        start, end = headers.get("Range", "bytes=0-").removeprefix("bytes=").split("-", 1)
        return Response(data, int(start), int(end) if end else len(data) - 1)

    def factory(self, cache, *, preset):
        return acquire.Acquirer(cache, preset=preset, retries=1, transport=self.transport)

    def assemble(self, **kwargs):
        return prepare.assemble(self.main, self.sha, kwargs.pop("assembled", self.assembled),
                                kwargs.pop("dependencies", self.dependencies), kwargs.pop("preset", "offline"),
                                acquirer_factory=self.factory, **kwargs)

    def test_split_models_and_local_only_wheels_stay_main(self):
        result = self.build()
        self.assertEqual(2, result["localOnlyRuntimeWheels"])
        self.assertEqual(2, result["dependencyFiles"])
        manifest = split.load_json(self.main / split.MANIFEST)
        self.assertTrue(all(name in manifest["main"] for name in self.models))
        self.assertTrue(all(name.startswith("cache/") for name in manifest["dependencies"]))
        for artifact in self.local:
            self.assertTrue((self.main / "bundle/cache" / artifact["sha256"] / artifact["filename"]).is_file())
        self.assertEqual((self.main / split.MANIFEST).read_bytes(), (self.dependencies / split.MANIFEST).read_bytes())
        self.assertNotIn(str(self.root), json.dumps(manifest))

    def test_offline_reassembly_is_byte_identical_with_no_network(self):
        self.build()
        result = self.assemble()
        self.assertEqual("VoiceMaterialsAssembledNotInstalled", result["status"])
        self.assertEqual([], self.requests)
        expected = {p.relative_to(self.source): p.read_bytes() for p in self.source.rglob("*") if p.is_file()}
        actual = {p.relative_to(self.assembled): p.read_bytes() for p in self.assembled.rglob("*") if p.is_file()}
        self.assertEqual(expected, actual)

    def test_real_acquirer_online_keeps_locks_outside_assembled_inventory(self):
        self.build()
        result = self.assemble(dependencies=None, preset="mainland")
        self.assertEqual({self.remote[0]["filename"], self.build_tool["filename"]}, set(self.requests))
        self.assertTrue(any(a["status"] == "verified_download" for a in result["artifacts"]))
        self.assertEqual([], list(self.assembled.rglob("*.lock")))
        self.assertEqual(2, len(list(self.assembled.with_name(self.assembled.name + ".download-cache").rglob("*.lock"))))
        self.assertEqual(split.tree(self.source), split.tree(self.assembled))

    def test_complete_dependency_component_needs_no_download_in_online_mode(self):
        self.build()
        result = self.assemble(preset="auto")
        self.assertEqual([], self.requests)
        self.assertTrue(all(a["status"] == "verified_cache" for a in result["artifacts"]))

    def test_reusable_cache_hybrid_download_then_second_assembly_all_cached(self):
        self.build()
        cache = self.root / "transfer-cache"
        artifact = self.remote[0]
        target = cache / artifact["sha256"] / artifact["filename"]
        target.parent.mkdir(parents=True)
        target.write_bytes(self.bytes[artifact["filename"]])
        (cache / "private-chat.txt").write_bytes(b"private synthetic content must not copy")
        self.assemble(dependencies=None, preset="mainland", download_cache=cache)
        self.assertEqual({self.build_tool["filename"]}, set(self.requests))
        self.requests.clear()
        self.assemble(assembled=self.root / "second new assembly", dependencies=None,
                      preset="offline", download_cache=cache)
        self.assertEqual([], self.requests)
        self.assertFalse((self.assembled / "private-chat.txt").exists())
        self.assertEqual(b"private synthetic content must not copy", (cache / "private-chat.txt").read_bytes())

    def test_failed_transfer_resumes_in_explicit_cache_with_new_assembly(self):
        self.build()
        cache = self.root / "reusable-transfer-cache"
        wanted = self.remote[0]["filename"]
        normal = self.transport
        resumed_ranges = []

        class Interrupted(Response):
            def read1(self, count):
                if self.tell():
                    raise ConnectionResetError("synthetic transfer interrupted")
                return super().read1(min(count, 8))

        def interrupted(source, headers, timeout):
            if source["url"].endswith(wanted) and "Range" not in headers:
                data = self.bytes[wanted]
                return Interrupted(data, 0, len(data) - 1)
            return normal(source, headers, timeout)

        with patch.object(self, "transport", interrupted):
            with self.assertRaisesRegex(acquire.AcquisitionError, "all_sources_failed"):
                self.assemble(dependencies=None, preset="mainland", download_cache=cache)
        partial = cache / self.remote[0]["sha256"] / (wanted + ".part")
        self.assertEqual(8, partial.stat().st_size)

        def resumed(source, headers, timeout):
            if source["url"].endswith(wanted):
                resumed_ranges.append(headers.get("Range"))
            return normal(source, headers, timeout)

        with patch.object(self, "transport", resumed):
            result = self.assemble(assembled=self.root / "new retry assembly", dependencies=None,
                                   preset="mainland", download_cache=cache)
        self.assertIn("bytes=8-", resumed_ranges)
        self.assertEqual("VoiceMaterialsAssembledNotInstalled", result["status"])
        self.assertFalse(partial.exists())

    def test_tampered_explicit_cached_final_rejected_before_offline_output(self):
        self.build()
        cache = self.root / "selected cache"
        shutil.copytree(self.source / "cache", cache)
        artifact = self.remote[0]
        (cache / artifact["sha256"] / artifact["filename"]).write_bytes(b"X" * artifact["size"])
        with self.assertRaisesRegex(acquire.AcquisitionError, "cached_artifact_mismatch"):
            self.assemble(dependencies=None, preset="offline", download_cache=cache)
        self.assertFalse(self.assembled.exists())
        self.assertEqual([], self.requests)

    def test_runtime_destination_cannot_overlap_explicit_cache(self):
        self.build()
        cache = self.root / "selected-cache"
        with self.assertRaisesRegex(prepare.split.SplitError, "source_output_overlap"):
            prepare.prepare(self.main, self.sha, self.assembled, cache / "runtime", self.dependencies,
                            preset="offline", download_cache=cache)
        self.assertFalse(self.assembled.exists())

    def test_local_only_wheel_still_required_when_transfer_cache_has_all_wheels(self):
        self.build()
        cache = self.root / "complete-cache"
        shutil.copytree(self.source / "cache", cache)
        a = self.local[0]
        (self.main / "bundle/cache" / a["sha256"] / a["filename"]).unlink()
        with self.assertRaisesRegex(prepare.split.SplitError, "unexpected_or_missing_files"):
            self.assemble(dependencies=None, preset="mainland", download_cache=cache)
        self.assertFalse(self.assembled.exists())

    @unittest.skipUnless(os.name == "nt", "Windows junction case")
    def test_junction_and_dangling_junction_rejected(self):
        target = self.root / "junction-target"
        target.mkdir()
        link = self.root / "junction-link"
        result = subprocess.run(["cmd.exe", "/d", "/c", "mklink", "/J", str(link), str(target)],
                                capture_output=True, check=False)
        if result.returncode:
            self.skipTest("junction creation unavailable")
        with self.assertRaisesRegex(split.SplitError, "path_unsafe"):
            split.regular(link)
        target.rmdir()
        with self.assertRaisesRegex(split.SplitError, "path_unsafe"):
            split.regular(link)

    def test_missing_model_always_fails_before_helper_execution_or_download(self):
        self.build()
        (self.main / "bundle" / self.models[0]).unlink()
        for preset in ("offline", "mainland", "global", "auto"):
            with self.subTest(preset=preset), patch.object(prepare, "_module", side_effect=AssertionError("must not import")):
                with self.assertRaisesRegex(prepare.split.SplitError, "unexpected_or_missing_files"):
                    self.assemble(preset=preset)
        self.assertFalse(self.assembled.exists())
        self.assertEqual([], self.requests)

    def test_missing_local_only_wheel_cannot_be_mirrored(self):
        self.build()
        a = self.local[0]
        (self.main / "bundle/cache" / a["sha256"] / a["filename"]).unlink()
        with self.assertRaises(prepare.split.SplitError):
            self.assemble(dependencies=None, preset="mainland")
        self.assertFalse(self.assembled.exists())
        self.assertEqual([], self.requests)

    def test_unlisted_private_source_file_rejected_before_output(self):
        self.write("private-chat.json", b"synthetic personal data")
        with self.assertRaisesRegex(split.SplitError, "unexpected_or_missing_files"):
            self.build()
        self.assertFalse(self.main.exists())
        self.assertFalse(self.dependencies.exists())

    def test_input_inventory_digest_is_required_and_cannot_trust_sidecar(self):
        with self.assertRaisesRegex(split.SplitError, "input_digest_mismatch"):
            self.build(source_inventory_sha256="0" * 64)
        self.assertFalse(self.main.exists())

    def test_same_length_model_tampering_rejected(self):
        self.build()
        path = self.main / "bundle" / self.models[0]
        path.write_bytes(b"X" * path.stat().st_size)
        with self.assertRaisesRegex(prepare.split.SplitError, "file_identity_mismatch"):
            self.assemble()
        self.assertFalse(self.assembled.exists())

    def test_dependency_tamper_and_extras_rejected_before_output(self):
        self.build()
        (self.dependencies / "private-chat.json").write_bytes(b"synthetic private")
        with self.assertRaisesRegex(prepare.split.SplitError, "unexpected_or_missing_files"):
            self.assemble()
        self.assertFalse(self.assembled.exists())

    def test_mismatched_dependency_release_rejected(self):
        self.build()
        manifest = split.load_json(self.dependencies / split.MANIFEST)
        manifest["sourceReleaseSha256"] = "0" * 64
        (self.dependencies / split.MANIFEST).write_bytes(split.encode(manifest))
        with self.assertRaisesRegex(prepare.split.SplitError, "input_digest_mismatch"):
            self.assemble()
        self.assertFalse(self.assembled.exists())

    def test_dependency_manifest_cannot_claim_a_model_even_if_digest_is_supplied(self):
        self.build()
        manifest = split.load_json(self.dependencies / split.MANIFEST)
        model = self.models[0]
        manifest["main"].remove(model)
        manifest["dependencies"].append(model)
        data = split.encode(manifest)
        (self.dependencies / split.MANIFEST).write_bytes(data)
        with self.assertRaisesRegex(split.SplitError, "dependencies_cannot_contain_models"):
            split.validate_component(self.dependencies, hashlib.sha256(data).hexdigest(), component="dependencies")

    def test_offline_missing_dependencies_rejected_before_assembly(self):
        self.build()
        with self.assertRaisesRegex(prepare.split.SplitError, "offline_dependencies_missing"):
            self.assemble(dependencies=None)
        self.assertFalse(self.assembled.exists())

    def test_existing_and_overlapping_outputs_preserved(self):
        self.build()
        self.assembled.mkdir()
        marker = self.assembled / "keep.txt"
        marker.write_bytes(b"existing")
        with self.assertRaisesRegex(prepare.split.SplitError, "destination_must_be_new"):
            self.assemble()
        self.assertEqual(b"existing", marker.read_bytes())
        with self.assertRaisesRegex(prepare.split.SplitError, "source_output_overlap"):
            self.assemble(assembled=self.main / "new")

    def test_download_cache_cannot_overlap_sources_or_output(self):
        self.build()
        for cache in (self.main / "cache", self.dependencies, self.assembled, CODE / "cache"):
            with self.subTest(cache=cache.name), self.assertRaisesRegex(prepare.split.SplitError, "download_cache_overlap"):
                self.assemble(preset="mainland", download_cache=cache)
        self.assertFalse(self.assembled.exists())

    def test_path_traversal_case_collisions_and_reserved_names_rejected(self):
        original = json.loads(self.inventory)
        for value in ("../outside", "payload/../escape", "A/CON.txt", "A/file:stream", "A\\x", "/root"):
            with self.subTest(value=value), self.assertRaises(split.SplitError):
                split.entries([dict(original["files"][0], path=value)])
        item = original["files"][0]
        with self.assertRaisesRegex(split.SplitError, "path_collision"):
            split.entries([item, dict(item, path=item["path"].upper())])

    def test_symlink_rejected_before_copy(self):
        target = self.source / self.models[0]
        link = self.source / "linked-model"
        try:
            link.symlink_to(target)
        except OSError:
            self.skipTest("symlink creation privilege unavailable")
        with self.assertRaisesRegex(split.SplitError, "path_unsafe"):
            self.build()
        self.assertFalse(self.main.exists())

    def test_hardlink_source_rejected(self):
        target = self.source / self.models[0]
        os.link(target, self.root / "same-inode")
        with self.assertRaisesRegex(split.SplitError, "path_unsafe"):
            self.build()
        self.assertFalse(self.main.exists())

    def test_deterministic_manifest_archives_and_original_unchanged(self):
        archive = self.root / "main.zip"
        deps_archive = self.root / "dependencies.zip"
        first = self.build(main_archive=archive, dependencies_archive=deps_archive)
        second_archive = self.root / "main-again.zip"
        second = self.build(main_output=self.root / "another-main", dependencies_output=self.root / "another-deps",
                            main_archive=second_archive)
        self.assertEqual(first["manifestSha256"], second["manifestSha256"])
        self.assertEqual(archive.read_bytes(), second_archive.read_bytes())
        self.assertEqual(self.inventory, (self.source / "bundle-files.json").read_bytes())
        with zipfile.ZipFile(deps_archive) as package:
            self.assertTrue(all(n == split.MANIFEST or n.startswith("bundle/cache/") for n in package.namelist()))


if __name__ == "__main__":
    unittest.main()
