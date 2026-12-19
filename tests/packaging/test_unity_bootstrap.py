"""The new main must supply sealed first-run Unity inputs, without personal caches."""
import hashlib
import importlib.util
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

ROOT = Path(__file__).resolve().parents[2]


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


bootstrap = load("unity_bootstrap_test", ROOT / "packaging/full/unity_bootstrap.py")
main = load("full_main_unity_test", ROOT / "packaging/full/build_main.py")


class UnityBootstrapTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.root = Path(self.temporary.name)
        self.archive = self.root / "2021.3.45.zip"
        self.lock_path = self.root / "lock.json"
        self.make_archive(["UnityEngine.dll", "UnityEngine.CoreModule.dll"])

    def tearDown(self):
        self.temporary.cleanup()

    def make_archive(self, names):
        with zipfile.ZipFile(self.archive, "w") as output:
            for name in names:
                output.writestr(name, b"synthetic fixture")
        self.lock = bootstrap.load_lock()
        self.lock.update(length=self.archive.stat().st_size,
                         sha256=hashlib.sha256(self.archive.read_bytes()).hexdigest(),
                         fileCount=len(names), expandedBytes=len(names) * len(b"synthetic fixture"))
        self.lock_path.write_text(json.dumps(self.lock), encoding="utf-8")

    def test_valid_explicit_input_is_carried_in_main(self):
        inventory = main.Inventory()
        main.add_unity_libraries(inventory, self.archive, self.lock_path)
        output = self.root / "main.zip"
        main.write_archive(inventory, output, {"sourceReleaseSha256": "1" * 64})
        with zipfile.ZipFile(output) as archive:
            entry, = json.loads(archive.read("main-package.json"))["files"]
            self.assertEqual(entry["component"], "unity-base-libraries")
            self.assertEqual(entry["path"], self.lock["targetPath"])
            self.assertEqual(archive.read(entry["path"]), self.archive.read_bytes())

    def test_missing_input_cannot_build_main(self):
        self.archive.unlink()
        with self.assertRaisesRegex(main.PackageError, "unity_bootstrap_invalid"):
            main.add_unity_libraries(main.Inventory(), self.archive, self.lock_path)

    def test_changed_bytes_cannot_build_main(self):
        content = bytearray(self.archive.read_bytes())
        content[40] ^= 1
        self.archive.write_bytes(content)
        with self.assertRaisesRegex(main.PackageError, "unity_bootstrap_invalid"):
            main.add_unity_libraries(main.Inventory(), self.archive, self.lock_path)

    def test_correct_cache_does_not_request_network(self):
        with patch.object(bootstrap.urllib.request, "build_opener") as network:
            bootstrap.acquire(self.archive, self.lock)
            network.assert_not_called()

    def test_corrupt_cache_is_not_silently_overwritten(self):
        self.archive.write_bytes(b"untrusted")
        with patch.object(bootstrap.urllib.request, "build_opener") as network:
            with self.assertRaises(bootstrap.BootstrapError):
                bootstrap.acquire(self.archive, self.lock)
            network.assert_not_called()
        self.assertEqual(self.archive.read_bytes(), b"untrusted")

    def test_game_assemblies_and_private_files_rejected_even_with_fixture_digest(self):
        for name in ("Assembly-CSharp.dll", "chat.json", "../UnityEngine.dll", "sub/UnityEngine.dll"):
            with self.subTest(name=name):
                self.make_archive(["UnityEngine.dll", "UnityEngine.CoreModule.dll", name])
                with self.assertRaisesRegex(bootstrap.BootstrapError, "unity_archive_entry"):
                    bootstrap.validate_archive(self.archive, self.lock)

    def test_case_collision_rejected(self):
        self.make_archive(["UnityEngine.dll", "UnityEngine.CoreModule.dll", "UnityEngine.coreModule.dll"])
        with self.assertRaisesRegex(bootstrap.BootstrapError, "unity_archive_entry"):
            bootstrap.validate_archive(self.archive, self.lock)

    def test_incomplete_module_inventory_rejected(self):
        self.make_archive(["UnityEngine.dll"])
        with self.assertRaisesRegex(bootstrap.BootstrapError, "unity_archive_inventory"):
            bootstrap.validate_archive(self.archive, self.lock)

    def test_source_and_destination_remain_bound_to_version(self):
        for field, value in (("sourceUri", "http://example.invalid/2021.3.45.zip"),
                             ("targetPath", "BepInEx/interop/Assembly-CSharp.dll"),
                             ("fileName", "../2021.3.45.zip"), ("unityVersion", "2021.3.4500")):
            with self.subTest(field=field):
                self.lock_path.write_text(json.dumps(self.lock | {field: value}))
                with self.assertRaises(bootstrap.BootstrapError):
                    bootstrap.load_lock(self.lock_path)

    def test_redirect_is_not_followed(self):
        with self.assertRaisesRegex(bootstrap.BootstrapError, "unity_download_redirect"):
            bootstrap.NoRedirect().redirect_request(None, None, 302, "", {}, "https://example.invalid")

    def test_hardlinked_archive_is_rejected(self):
        import os
        alias = self.root / "alias.zip"
        os.link(self.archive, alias)
        with self.assertRaisesRegex(bootstrap.BootstrapError, "unity_not_regular"):
            bootstrap.validate_archive(alias, self.lock)


if __name__ == "__main__":
    unittest.main()
