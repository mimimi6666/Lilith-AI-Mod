"""Offline preparation rejects incomplete bundles before it creates a runtime."""
from contextlib import redirect_stdout
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
from types import SimpleNamespace
import tempfile
import unittest
from unittest.mock import Mock, patch


SPEC = importlib.util.spec_from_file_location("prepare_voice", Path(__file__).resolve().parents[2] / "packaging/voice/prepare_voice.py")
prepare = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(prepare)


class PrepareTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.bundle = self.root / "bundle"
        self.bundle.mkdir()
        self.destination = self.root / "fresh runtime"
        self.calls = []
        self.assets = {"schemaVersion": 1, "files": []}
        for name, data in (("runtime/python-base/python.exe", b"synthetic interpreter"),
                           ("runtime/bootstrap/sitecustomize.py", b"# synthetic bootstrap\n"),
                           ("runtime/LilithVoiceHost.exe", b"synthetic host")):
            source = self.bundle / "payload" / name
            source.parent.mkdir(parents=True, exist_ok=True)
            source.write_bytes(data)
            self.assets["files"].append({"root": "payload", "source": name, "path": name,
                                         "size": len(data), "sha256": hashlib.sha256(data).hexdigest()})
        data = b"synthetic exact wheel bytes"
        self.wheel = {"id": "tts-demo", "filename": "demo-1.0-py3-none-any.whl", "size": len(data),
                      "sha256": hashlib.sha256(data).hexdigest(), "sources": []}
        self.cache = self.bundle / "cache" / self.wheel["sha256"] / self.wheel["filename"]
        self.cache.parent.mkdir(parents=True)
        self.cache.write_bytes(data)
        self.wheels = {"schemaVersion": 1, "artifacts": [self.wheel]}
        (self.bundle / "tools").mkdir()
        (self.bundle / "tools/uv.exe").write_bytes(b"synthetic pinned uv")
        self.release = {"schemaVersion": 1}
        self.freeze()

    def freeze(self, requirements=None):
        (self.bundle / "voice-assets.json").write_text(json.dumps(self.assets), encoding="utf-8")
        (self.bundle / "voice-wheels.json").write_text(json.dumps(self.wheels), encoding="utf-8")
        if requirements is None:
            requirements = "demo==1.0 --hash=sha256:" + self.wheel["sha256"] + "\n"
        (self.bundle / "voice-runtime.txt").write_text(requirements, encoding="utf-8")
        for key, relative in (("assets", "voice-assets.json"), ("wheels", "voice-wheels.json"),
                              ("requirements", "voice-runtime.txt"), ("uv", "tools/uv.exe")):
            path = self.bundle / relative
            self.release[key] = {"path": relative, "sha256": prepare.stage.digest(path)}
            if key == "uv":
                self.release[key]["size"] = path.stat().st_size
        return self.freeze_release()

    def freeze_release(self):
        path = self.bundle / "release.json"
        path.write_text(json.dumps(self.release), encoding="utf-8")
        self.release_hash = prepare.stage.digest(path)
        return self.release_hash

    def runner(self, command, *, cwd, env, timeout):
        self.calls.append((command, cwd, dict(env), timeout))
        runtime = self.destination / "runtime"
        if "venv" in command:
            (runtime / "python/Scripts").mkdir(parents=True)
            (runtime / "python/Lib/site-packages").mkdir(parents=True)
            (runtime / "python/Scripts/python.exe").write_bytes(b"venv interpreter")
            (runtime / "python/pyvenv.cfg").write_text(
                "home = ../python-base\ninclude-system-site-packages = false\nrelocatable = true\n"
                + "executable = " + str(runtime / "python-base/python.exe") + "\ncommand = private build command\n")
        stdout = ""
        if "-c" in command:
            report = {"executable": str(runtime / "python/Scripts/python.exe"), "prefix": str(runtime / "python"),
                      "basePrefix": str(runtime / "python-base"), "baseExecutable": str(runtime / "python-base/python.exe"),
                      "version": [3, 10]}
            if "r['imports']" in command[-1]:
                report.update({"imports": {name: True for name in prepare.IMPORTS}, "packages": {"demo": "1.0"},
                               "importOrigins": {name: str(runtime / "python/Lib/site-packages" / name / "__init__.py")
                                                 for name in prepare.IMPORTS}, "distributionCount": 1,
                               "sitecustomize": str(runtime / "python/Lib/site-packages/sitecustomize.py"),
                               "resources": {"NLTK_DATA": str(runtime / "nltk_data"),
                                             "OPEN_JTALK_DICT_DIR": str(runtime / "gpt-sovits/TEMP/ja/open_jtalk_dic"),
                                             "HF_HOME": str(runtime / "cache/huggingface"),
                                             "TORCH_HOME": str(runtime / "cache/torch")}, "offline": True})
            stdout = "LILITH_VOICE_PROBE=" + json.dumps(report)
        return SimpleNamespace(returncode=0, stdout=stdout)

    def run_prepare(self, **kwargs):
        return prepare.prepare(self.bundle, kwargs.pop("release_sha256", self.release_hash),
                               kwargs.pop("destination", self.destination), runner=kwargs.pop("runner", self.runner))

    def test_offline_reconstruction_exact_inputs_child_flags_and_truthful_receipt(self):
        original = dict(os.environ)
        with patch.dict(os.environ, {"UV_INDEX_URL": "https://private.invalid", "PIP_EXTRA_INDEX_URL": "secret",
                                     "PYTHONPATH": "private", "MODEL_API_KEY": "private"}):
            receipt = self.run_prepare()
        self.assertEqual(os.environ, original)
        self.assertEqual(receipt["status"], "DependenciesReadyNotSynthesized")
        self.assertEqual(receipt["distributionCount"], 1)
        self.assertFalse((self.destination / "runtime/.ready").exists())
        self.assertNotIn(str(self.root), json.dumps(receipt))
        self.assertEqual(len(self.calls), 5)
        commands = [call[0] for call in self.calls]
        sync = next(command for command in commands if "sync" in command)
        for flag in ("--no-config", "--offline", "--no-python-downloads", "--no-index", "--only-binary=:all:",
                     "--require-hashes", "--link-mode", "copy", "--find-links"):
            self.assertIn(flag, sync)
        self.assertNotIn("--no-deps", sync)  # uv sync intrinsically uses exact requirements.
        for _, _, env, _ in self.calls:
            self.assertFalse({"UV_INDEX_URL", "PIP_EXTRA_INDEX_URL", "PYTHONPATH", "MODEL_API_KEY"} & env.keys())
            self.assertEqual(env["UV_OFFLINE"], "1")
            self.assertEqual(env["HF_HUB_OFFLINE"], "1")
        config = (self.destination / "runtime/python/pyvenv.cfg").read_text()
        self.assertIn("home = ../python-base", config)
        self.assertNotIn("executable", config)
        self.assertNotIn("command", config)
        self.assertNotIn(str(self.root), config)

    def test_prebuilt_and_wheel_routes_share_inference_layout_before_import_check(self):
        site = self.destination / "runtime/python/Lib/site-packages"
        media = "runtime/bootstrap/shared-ffmpeg.v1.json"
        (self.bundle / "payload" / media).write_bytes(b"{}")
        self.assets["files"].append({"root": "payload", "source": media, "path": media,
                                     "size": 2, "sha256": hashlib.sha256(b"{}").hexdigest()})
        self.wheel["filename"] = "torch-2.7.1+cu128-cp310-cp310-win_amd64.whl"
        self.cache = self.cache.rename(self.cache.with_name(self.wheel["filename"]))
        self.freeze("torch==2.7.1+cu128 --hash=sha256:" + self.wheel["sha256"] + "\n")

        def wheel_runner(command, **kwargs):
            result = self.runner(command, **kwargs)
            if "sync" in command:
                record = site / prepare.TORCH_RECORD
                record.parent.mkdir()
                (site / "torch/lib").mkdir(parents=True)
                for name in prepare.BUILD_LIBRARIES:
                    (site / name).write_bytes(b"dev")
                record.write_bytes(b"".join(name.encode() + b",,3\n" for name in prepare.BUILD_LIBRARIES))
            if "-c" in command and "r['imports']" in command[-1]:
                self.assertTrue(all(not (site / name).exists() for name in prepare.BUILD_LIBRARIES))
                result.stdout = result.stdout.replace('"demo": "1.0"', '"torch": "2.7.1+cu128"')
            return result

        receipt = self.run_prepare(runner=wheel_runner)
        self.assertEqual(receipt["componentId"], "voice-cu128-cp310-20261219-v2")
        self.assertEqual((site / prepare.TORCH_RECORD).read_bytes(), b"")

    def test_standalone_wheel_bundle_keeps_legacy_layout_even_with_pinned_torch(self):
        self.wheel["filename"] = "torch-2.7.1+cu128-cp310-cp310-win_amd64.whl"
        self.cache = self.cache.rename(self.cache.with_name(self.wheel["filename"]))
        self.freeze("torch==2.7.1+cu128 --hash=sha256:" + self.wheel["sha256"] + "\n")

        def original_runner(command, **kwargs):
            result = self.runner(command, **kwargs)
            result.stdout = result.stdout.replace('"demo": "1.0"', '"torch": "2.7.1+cu128"')
            return result

        with patch.object(prepare, "_prepare_inference_site") as filtered:
            self.assertNotIn("componentId", self.run_prepare(runner=original_runner))
            filtered.assert_not_called()

    def test_missing_wheel_cache_rejected_before_destination_or_process(self):
        self.cache.unlink()
        with self.assertRaisesRegex(prepare.acquire.AcquisitionError, "offline_artifact_missing"):
            self.run_prepare()
        self.assertFalse(self.destination.exists())
        self.assertEqual(self.calls, [])

    def test_corrupt_cache_rejected_before_mutation(self):
        self.cache.write_bytes(b"tampered")
        with self.assertRaisesRegex(prepare.acquire.AcquisitionError, "cached_artifact_mismatch"):
            self.run_prepare()
        self.assertFalse(self.destination.exists())

    def test_untrusted_release_or_manifest_hash_rejected_before_mutation(self):
        with self.assertRaisesRegex(prepare.PrepareError, "input_digest_mismatch"):
            self.run_prepare(release_sha256="0" * 64)
        (self.bundle / "voice-assets.json").write_text("{}")
        with self.assertRaisesRegex(prepare.PrepareError, "input_digest_mismatch"):
            self.run_prepare()
        self.assertFalse(self.destination.exists())

    def test_asset_bytes_must_match_before_any_stage_creation(self):
        (self.bundle / "payload/runtime/LilithVoiceHost.exe").write_bytes(b"changed host")
        with self.assertRaisesRegex(prepare.stage.StageError, "source_identity_mismatch"):
            self.run_prepare()
        self.assertFalse(self.destination.exists())

    def test_requirements_cannot_add_index_urls_or_unlisted_versions(self):
        for text in ("--index-url https://unapproved.invalid\n", "demo==2.0 --hash=sha256:" + self.wheel["sha256"],
                     "demo>=1.0", "demo==1.0 --hash=sha256:" + "0" * 64):
            with self.subTest(text=text):
                self.freeze(requirements=text)
                with self.assertRaises(prepare.PrepareError):
                    self.run_prepare()
                self.assertFalse(self.destination.exists())

    def test_bundle_destination_overlap_and_existing_destination_rejected(self):
        for destination in (self.bundle / "output", self.root, self.bundle):
            with self.subTest(destination=destination), self.assertRaises(prepare.PrepareError):
                self.run_prepare(destination=destination)
        self.assertFalse(self.destination.exists())

    def test_release_path_escape_and_required_assets_rejected(self):
        self.release["uv"]["path"] = "../tools/uv.exe"
        self.freeze_release()
        with self.assertRaises(prepare.stage.StageError):
            self.run_prepare()
        self.assets["files"] = self.assets["files"][:-1]
        self.freeze()
        with self.assertRaisesRegex(prepare.PrepareError, "required_asset_missing"):
            self.run_prepare()
        self.assertFalse(self.destination.exists())

    def test_prebuilt_venv_and_wrong_payload_roots_rejected(self):
        for path in ("runtime/python/Lib/site-packages/injected.py", "runtime/python-base/Lib/site-packages/injected.py",
                     "runtime/unapproved/data.bin", "player/secrets.json"):
            with self.subTest(path=path):
                self.assets["generatedFiles"] = [{"path": path, "content": "synthetic"}]
                self.freeze()
                with self.assertRaises((prepare.PrepareError, prepare.stage.StageError)):
                    self.run_prepare()
                self.assertFalse(self.destination.exists())

    def test_external_base_interpreter_fails_before_sync_without_ready_receipt(self):
        def escaped(command, **kwargs):
            result = self.runner(command, **kwargs)
            if "-c" in command:
                result.stdout = result.stdout.replace("python-base", "outside-base")
            return result
        with self.assertRaisesRegex(prepare.PrepareError, "interpreter_outside_bundle"):
            self.run_prepare(runner=escaped)
        self.assertFalse(any("sync" in call[0] for call in self.calls))
        self.assertFalse((self.destination / "voice-runtime-receipt.json").exists())

    def test_dependency_failure_keeps_stage_but_does_not_claim_success(self):
        def failing(command, **kwargs):
            if "sync" in command:
                return SimpleNamespace(returncode=1, stdout="private path and secret should not appear")
            return self.runner(command, **kwargs)
        with self.assertRaisesRegex(prepare.PrepareError, "dependency_sync_failed"):
            self.run_prepare(runner=failing)
        self.assertTrue(self.destination.exists())
        self.assertFalse((self.destination / "voice-runtime-receipt.json").exists())

    def test_extra_installed_distribution_cannot_pass(self):
        def extra(command, **kwargs):
            result = self.runner(command, **kwargs)
            if "-c" in command and "r['imports']" in command[-1]:
                result.stdout = result.stdout.replace('"demo": "1.0"', '"demo": "1.0", "unexpected": "1"')
            return result
        with self.assertRaisesRegex(prepare.PrepareError, "installed_distribution_mismatch"):
            self.run_prepare(runner=extra)
        self.assertFalse((self.destination / "voice-runtime-receipt.json").exists())

    def test_absolute_home_to_exact_new_bundled_interpreter_is_allowed(self):
        def windows_venv(command, **kwargs):
            result = self.runner(command, **kwargs)
            if "venv" in command:
                (self.destination / "runtime/python/pyvenv.cfg").write_text(
                    "home = " + str(self.destination / "runtime/python-base") +
                    "\ninclude-system-site-packages = false\n")
            return result
        receipt = self.run_prepare(runner=windows_venv)
        self.assertTrue(receipt["interpreterBundled"])
        self.assertFalse(receipt["runtimeRelocatable"])
        self.assertNotIn(str(self.root), json.dumps(receipt))

    def test_import_outside_packaged_site_and_duplicate_distribution_rejected(self):
        for defect, category in (("import", "import_outside_bundle"),
                                 ("duplicate", "duplicate_installed_distribution")):
            with self.subTest(defect=defect):
                def contaminated(command, **kwargs):
                    result = self.runner(command, **kwargs)
                    if "-c" in command and "r['imports']" in command[-1]:
                        marker, raw = result.stdout.split("=", 1)
                        report = json.loads(raw)
                        if defect == "import":
                            report["importOrigins"][prepare.IMPORTS[0]] = str(self.root / "outside.py")
                        else:
                            report["distributionCount"] = 2
                        result.stdout = marker + "=" + json.dumps(report)
                    return result
                destination = self.root / ("new-" + defect)
                old_destination = self.destination
                self.destination = destination
                try:
                    with self.assertRaisesRegex(prepare.PrepareError, category):
                        self.run_prepare(runner=contaminated)
                finally:
                    self.destination = old_destination

    def test_absolute_external_home_is_rejected_not_silently_rewritten(self):
        def absolute(command, **kwargs):
            result = self.runner(command, **kwargs)
            if "venv" in command:
                (self.destination / "runtime/python/pyvenv.cfg").write_text("home = " + str(self.root) + "\n")
            return result
        with self.assertRaisesRegex(prepare.PrepareError, "venv_absolute_dependency"):
            self.run_prepare(runner=absolute)

    def test_cli_error_output_contains_no_absolute_paths_or_process_text(self):
        output = io.StringIO()
        with redirect_stdout(output):
            result = prepare.main(["--bundle", str(self.bundle), "--release-sha256", "0" * 64,
                                   "--destination", str(self.destination)])
        self.assertEqual(result, 2)
        self.assertEqual(json.loads(output.getvalue())["category"], "input_digest_mismatch")
        self.assertNotIn(str(self.root), output.getvalue())


if __name__ == "__main__":
    unittest.main()
