"""Hostile packaging inputs must not become trusted installer content."""
import hashlib
import importlib.util
import json
from pathlib import Path
import sys
import tempfile
import subprocess
from types import SimpleNamespace
import unittest
import zipfile
import xml.etree.ElementTree as ET

spec = importlib.util.spec_from_file_location("full_main", Path(__file__).resolve().parents[2] / "packaging/full/build_main.py")
main = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = main
spec.loader.exec_module(main)


class MainPackageTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.source = self.root / "safe.txt"
        self.source.write_text("product", encoding="utf-8")

    def tearDown(self):
        self.temp.cleanup()

    def test_shared_voice_tools_require_verified_byte_identical_pair(self):
        inventory = main.Inventory()
        folder = "runtime/Tools/v1-win-x64-20261008/ffmpeg"
        marker = {"schemaVersion": 1, "directory": folder, "files": []}
        for name in ("ffmpeg.exe", "ffprobe.exe"):
            marker["files"].append({"path": name, "sha256": main.digest(self.source),
                                    "size": self.source.stat().st_size})
        with self.assertRaisesRegex(main.PackageError, "voice_tools_mismatch"):
            main.validate_shared_voice_tools(inventory, marker)
        for item in marker["files"]:
            inventory.add(self.source, main.BASE + "/" + folder + "/" + item["path"], "local-tools")
        main.validate_shared_voice_tools(inventory, marker)
        with self.assertRaisesRegex(main.PackageError, "voice_tools_manifest_invalid"):
            main.validate_shared_voice_tools(inventory, dict(marker, directory="../ffmpeg"))
        with self.assertRaisesRegex(main.PackageError, "voice_tools_manifest_invalid"):
            main.validate_shared_voice_tools(inventory, dict(marker, files=marker["files"][:1] * 2))
        marker["files"][1]["sha256"] = "0" * 64
        with self.assertRaisesRegex(main.PackageError, "voice_tools_mismatch"):
            main.validate_shared_voice_tools(inventory, marker)

    def test_product_release_agrees_across_setup_main_and_retained_uninstaller(self):
        repository = Path(__file__).resolve().parents[2]
        project = ET.parse(repository / "packaging/setup/LilithSetup.csproj").getroot()
        version = project.findtext("PropertyGroup/Version")
        release = project.findtext("PropertyGroup/LilithReleaseName").replace("$(Version)", version)
        self.assertEqual(main.VERSION, version)
        self.assertEqual(main.RELEASE, release)
        coordinator = (repository / "packaging/setup/SetupCoordinator.cs").read_text(encoding="utf-8-sig")
        self.assertIn('"/setup/' + release + '-Setup.exe"', coordinator)
        inventory = main.Inventory()
        inventory.add(self.source, "product.txt", "test")
        descriptor = main.write_archive(inventory, self.root / (release + "-Main.zip"),
                                        {"sourceReleaseSha256": "1" * 64})
        with zipfile.ZipFile(self.root / (release + "-Main.zip")) as archive:
            manifest = json.loads(archive.read("main-package.json"))
        self.assertEqual(manifest["version"], version)
        self.assertEqual(manifest["release"], release)
        self.assertEqual(descriptor["version"], version)
        self.assertEqual(descriptor["releaseName"], release)

    def test_windows_ambiguous_archive_names_rejected(self):
        for name in ("../a", "/a", "a\\b", "a:b", "a//b", "a/./b", "a.", "a ", "NUL.txt", "con/x", "a\n"):
            with self.subTest(name=name), self.assertRaises(main.PackageError):
                main.safe_relative(name)

    def test_mono_overlay_never_packages_player_or_unlisted_files(self):
        repository = Path(__file__).resolve().parents[2]
        lock = json.loads((repository / "packaging/full/mono-overlay.lock.json").read_text())
        fake = self.root / "packaging/full"
        fake.mkdir(parents=True)
        path = fake / "mono-overlay.lock.json"
        plugin = self.root / "BepInEx/plugins"
        for relative in lock["files"]:
            file = self.root / relative
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_bytes(b"test")
            lock["files"][relative] = {"sha256": hashlib.sha256(b"test").hexdigest(), "length": 4}
        path.write_text(json.dumps(lock))
        (plugin / "private.dll").write_bytes(b"not reviewed")
        (self.root / "BepInEx/corlib/mscorlib.dll").write_bytes(b"never redistribute")
        def load():
            inventory = main.Inventory()
            main.add_mono_overlay(inventory, self.root, self.root, plugin, main.load_game_assets_lock(repository))
            return inventory.files
        files = load()
        self.assertEqual(set(files), {name.casefold() for name in lock["files"]})
        self.assertIn("bepinex/patchers/lilithbindings.dll", files)
        self.assertFalse(any(n.endswith("mscorlib.dll") or "unity-libs" in n or "il2cpp" in n for n in files))
        (plugin / "LilithTextInjector.dll").write_bytes(b"tampered")
        with self.assertRaisesRegex(main.PackageError, "mono_plugin_source_mismatch"):
            load()
        lock["files"]["BepInEx/corlib/mscorlib.dll"] = lock["files"].pop("BepInEx/corlib/System.dll")
        (plugin / "LilithTextInjector.dll").write_bytes(b"test")
        path.write_text(json.dumps(lock))
        with self.assertRaisesRegex(main.PackageError, "mono_player_file"):
            load()

    def test_destination_case_collision_rejected(self):
        inventory = main.Inventory()
        inventory.add(self.source, "BepInEx/A.txt", "test")
        with self.assertRaises(main.PackageError):
            inventory.add(self.source, "bepinex/a.TXT", "test")

    def test_wrong_component_digest_rejected(self):
        with self.assertRaises(main.PackageError):
            main.Inventory().add(self.source, "safe.txt", "test", {"length": 7, "sha256": "0" * 64})

    def test_archive_inventory_matches_written_payload(self):
        inventory = main.Inventory()
        inventory.add(self.source, "BepInEx/safe.txt", "test")
        archive = self.root / "main.zip"
        descriptor = main.write_archive(inventory, archive, {"sourceReleaseSha256": "1" * 64})
        with zipfile.ZipFile(archive) as zip:
            self.assertEqual(set(zip.namelist()), {"main-package.json", "BepInEx/safe.txt"})
            manifest = zip.read("main-package.json")
            self.assertEqual(descriptor["manifestSha256"], hashlib.sha256(manifest).hexdigest())
            self.assertEqual(json.loads(manifest)["schemaVersion"], "lilith-main-package/v1")
            self.assertEqual(zip.read("BepInEx/safe.txt"), b"product")
        self.assertEqual(descriptor["mainPackage"]["sha256"], main.digest(archive))
        with self.assertRaises(main.PackageError):
            main.write_archive(inventory, archive, {"sourceReleaseSha256": "1" * 64})

    def test_required_empty_component_directory_survives_archive(self):
        inventory = main.Inventory()
        inventory.add(self.source, "component/product.txt", "test")
        inventory.directories.add("component/optional-skills")
        archive = self.root / "dirs.zip"
        main.write_archive(inventory, archive, {"sourceReleaseSha256": "1" * 64})
        with zipfile.ZipFile(archive) as zip:
            self.assertTrue(zip.getinfo("component/optional-skills/").is_dir())
            self.assertEqual(json.loads(zip.read("main-package.json"))["directories"], ["component/optional-skills"])

    def test_changed_input_never_publishes_a_success_descriptor(self):
        inventory = main.Inventory()
        inventory.add(self.source, "safe.txt", "test")
        self.source.write_text("mutated", encoding="utf-8")
        with self.assertRaisesRegex(main.PackageError, "input_changed"):
            main.write_archive(inventory, self.root / "partial.zip", {"sourceReleaseSha256": "1" * 64})

    def test_machine_paths_rejected_even_in_binary_inputs(self):
        prefix = "Z:" + "\\private-build"
        self.source.write_bytes(b"before\x00" + prefix.encode("utf-16-le") + b"\x00after")
        inventory = main.Inventory()
        inventory.add(self.source, "safe.dll", "test")
        with self.assertRaisesRegex(main.PackageError, "private_path"):
            main.scan_private_prefixes(inventory, [prefix])

    def test_locked_tree_rejects_extra_private_file(self):
        source = self.root / "component"
        source.mkdir()
        (source / "safe.txt").write_bytes(b"product")
        (source / "chat.json").write_bytes(b"private")
        lock = self.root / "lock.json"
        lock.write_text(json.dumps({"files": {"safe.txt": {"length": 7, "sha256": main.digest(self.source)}}}))
        with self.assertRaisesRegex(main.PackageError, "locked_tree_file_set"):
            main.add_locked_tree(main.Inventory(), source, lock, "component", "test")

    def test_hardlinked_input_rejected(self):
        import os
        alias = self.root / "alias.txt"
        os.link(self.source, alias)
        with self.assertRaisesRegex(main.PackageError, "hardlink"):
            main.Inventory().add(alias, "safe.txt", "test")

    def test_prebuilt_dependency_descriptor_never_falls_back_to_old_archive(self):
        identity = {"fileName": "LilithDependencies-voice-cu128-prebuilt-20261008.zip",
                    "bytes": 3704435802, "sha256": "d682ad33514fe1336d27acc2cccdbf97a8a8e75c01a530113063aceaf1dd3f18"}
        for index, value in enumerate((dict(identity, prebuiltVoiceManifestSha256="A" * 64),
                                      {"voiceDependencies": identity, "prebuiltVoiceManifestSha256": "A" * 64})):
            path = self.root / (str(index) + ".json")
            path.write_text(json.dumps(value), encoding="utf-8")
            actual, marker = main.load_dependency_descriptor(path)
            inventory = main.Inventory()
            inventory.add(self.source, "safe.txt", "test")
            descriptor = main.write_archive(inventory, self.root / (str(index) + ".zip"),
                {"sourceReleaseSha256": "1" * 64}, voice_dependencies=actual, prebuilt_manifest=marker)
            self.assertEqual(identity, descriptor["voiceDependencies"])
            self.assertEqual("a" * 64, descriptor["prebuiltVoiceManifestSha256"])

    def test_invalid_supplied_dependency_descriptor_is_rejected(self):
        path = self.root / "invalid-dependencies.json"
        for value in ({}, {"prebuiltVoiceManifestSha256": "a" * 64},
                      {"voiceDependencies": {}, "prebuiltVoiceManifestSha256": "a" * 64},
                      {"fileName": "../wrong.zip", "bytes": True, "sha256": "b" * 64,
                       "prebuiltVoiceManifestSha256": "a" * 64}):
            path.write_text(json.dumps(value), encoding="utf-8")
            with self.assertRaises(main.PackageError):
                main.load_dependency_descriptor(path)
        path.write_text('{"bytes":1,"bytes":2}', encoding="utf-8")
        with self.assertRaisesRegex(main.PackageError, "duplicate_key"):
            main.load_dependency_descriptor(path)

    def identity_fixture(self):
        for name in ("packaging/full/Verify-HermesPackageIdentity.ps1", "packaging/hermes/HermesUpstream.lock.json",
                     "src/LilithRuntime/Assets/HermesComponentAuthority.v1.json", "runtime/LilithRuntime.dll",
                     "component/HermesComponent.manifest.json", "pwsh.exe"):
            path = self.root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"synthetic fixture, never executed")
        receipt = {"Passed": True, "NativeSchema": 128, "PatchCount": 128, "ProductionPinCount": 400,
                   "ClosureSha256": "A" * 64}
        for key, relative in (("SourceLockSha256", "packaging/hermes/HermesUpstream.lock.json"),
                              ("AuthoritySha256", "src/LilithRuntime/Assets/HermesComponentAuthority.v1.json"),
                              ("RuntimeSha256", "runtime/LilithRuntime.dll"),
                              ("ComponentManifestSha256", "component/HermesComponent.manifest.json")):
            receipt[key] = main.digest(self.root / relative).upper()
        inventory = main.Inventory()
        inventory.add(self.root / "runtime/LilithRuntime.dll", main.BASE + "/runtime/LilithRuntime.dll", "runtime")
        inventory.add(self.root / "component/HermesComponent.manifest.json",
                      main.BASE + "/runtime/Components/hermes/" + main.HERMES + "/HermesComponent.manifest.json", "hermes")
        return receipt, inventory

    def test_identity_verifier_is_bounded_and_does_not_execute_target(self):
        receipt, inventory = self.identity_fixture()
        def synthetic_runner(command, **kwargs):
            self.assertEqual(str(self.root / "pwsh.exe"), command[0])
            self.assertIn("-NonInteractive", command)
            self.assertIn("-AsJson", command)
            self.assertEqual(90, kwargs["timeout"])
            self.assertEqual(subprocess.DEVNULL, kwargs["stdin"])
            self.assertNotIn("shell", kwargs)
            return SimpleNamespace(returncode=0, stdout=json.dumps(receipt).encode(), stderr=b"")
        accepted = main.verify_hermes_package_identity(self.root, self.root / "runtime", self.root / "component",
                                                      self.root / "pwsh.exe", run=synthetic_runner)
        self.assertEqual(receipt, accepted)
        main.bind_hermes_identity_inventory(accepted, inventory, self.root, self.root / "runtime", self.root / "component")

    def test_identity_failed_oversized_unknown_or_duplicate_receipts_rejected(self):
        receipt, _ = self.identity_fixture()
        payloads = [(1, b"{}", b"private error must not surface"), (0, b" " * 16385, b""),
                    (0, json.dumps(dict(receipt, extra="private")).encode(), b""),
                    (0, b'{"Passed":true,' + json.dumps(receipt).encode()[1:], b""),
                    (0, json.dumps(dict(receipt, Passed=False)).encode(), b"")]
        for code, stdout, stderr in payloads:
            with self.subTest(code=code, size=len(stdout)), self.assertRaises(main.PackageError) as error:
                main.verify_hermes_package_identity(self.root, self.root / "runtime", self.root / "component",
                    self.root / "pwsh.exe", run=lambda *a, **k: SimpleNamespace(returncode=code, stdout=stdout, stderr=stderr))
            self.assertNotIn("private", str(error.exception))

    def test_identity_timeout_never_becomes_success(self):
        self.identity_fixture()
        def timeout(*args, **kwargs):
            raise subprocess.TimeoutExpired("fixture", 90)
        with self.assertRaisesRegex(main.PackageError, "identity_verifier_unavailable"):
            main.verify_hermes_package_identity(self.root, self.root / "runtime", self.root / "component",
                                                self.root / "pwsh.exe", run=timeout)

    def test_identity_metadata_drift_before_compression_rejected(self):
        for relative in ("packaging/hermes/HermesUpstream.lock.json", "runtime/LilithRuntime.dll",
                         "src/LilithRuntime/Assets/HermesComponentAuthority.v1.json", "component/HermesComponent.manifest.json"):
            receipt, inventory = self.identity_fixture()
            (self.root / relative).write_bytes(b"changed after metadata validation")
            with self.subTest(path=relative), self.assertRaisesRegex(main.PackageError, "identity_changed_before_packaging"):
                main.bind_hermes_identity_inventory(receipt, inventory, self.root, self.root / "runtime", self.root / "component")

    def test_identity_cannot_be_substituted_by_inventory(self):
        receipt, inventory = self.identity_fixture()
        inventory.files.clear()
        with self.assertRaisesRegex(main.PackageError, "identity_inventory_mismatch"):
            main.bind_hermes_identity_inventory(receipt, inventory, self.root, self.root / "runtime", self.root / "component")


if __name__ == "__main__":
    unittest.main()
