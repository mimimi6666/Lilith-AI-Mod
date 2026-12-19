"""The user-facing archive contains exactly setup, main, and installation notes."""
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest import mock
import zipfile

spec = importlib.util.spec_from_file_location("distribution", Path(__file__).resolve().parents[2] / "packaging/setup/build_distribution.py")
distribution = importlib.util.module_from_spec(spec)
spec.loader.exec_module(distribution)


class DistributionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.release = distribution.package.RELEASE
        self.setup = self.root / (self.release + "-Setup.exe")
        self.main = self.root / (self.release + "-Main.zip")
        self.setup.write_bytes(b"verified setup")
        self.main.write_bytes(b"verified main")
        self.descriptor_path = self.root / "release-descriptor.json"
        self.receipt_path = self.root / "setup-build-receipt.json"
        self.output = self.root / (self.release + ".zip")
        self.descriptor = {"schemaVersion": 1, "releaseName": self.release, "version": distribution.package.VERSION,
                           "mainPackage": self.identity(self.main), "manifestSha256": "1" * 64,
                           "voiceDependencies": {"fileName": "deps.zip", "bytes": 1, "sha256": "2" * 64}}
        self.receipt = {"schemaVersion": 1, "status": "SetupBuiltNotInstalled", "release": self.release,
                        "version": distribution.package.VERSION, "setup": self.identity(self.setup),
                        "mainPackage": self.identity(self.main), "manifestSha256": "1" * 64}
        self.save()

    def tearDown(self):
        self.temp.cleanup()

    def identity(self, path):
        return {"fileName": path.name, "bytes": path.stat().st_size,
                "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}

    def save(self):
        self.descriptor_path.write_text(json.dumps(self.descriptor))
        self.receipt_path.write_text(json.dumps(self.receipt))

    def build(self):
        return distribution.build(self.receipt_path, self.descriptor_path, self.main, self.output)

    def test_exact_three_entries_and_stored_main(self):
        (self.root / "debug.pdb").write_bytes(b"do not ship")
        (self.root / "private.json").write_bytes(b"do not ship")
        result = self.build()
        with zipfile.ZipFile(self.output) as archive:
            self.assertEqual(len(archive.namelist()), 3)
            self.assertEqual(archive.namelist(), result["entries"])
            self.assertEqual(archive.read(self.release + "/" + self.main.name), self.main.read_bytes())
            self.assertEqual(archive.getinfo(self.release + "/" + self.main.name).compress_type, zipfile.ZIP_STORED)
            instructions = archive.read(self.release + "/安裝說明.txt").decode("utf-8-sig")
            self.assertIn("上一層", instructions)
            self.assertNotIn(str(self.root), instructions)
        self.assertEqual(result["sha256"], hashlib.sha256(self.output.read_bytes()).hexdigest())

    def test_changed_setup_is_rejected_before_output(self):
        self.setup.write_bytes(b"other setup")
        with self.assertRaises(distribution.package.PackageError):
            self.build()
        self.assertFalse(self.output.exists())

    def test_notices_accept_only_pinned_files(self):
        notice = self.root / "Approved.txt"
        notice.write_bytes(b"license")
        pins = {notice.name: self.identity(notice)}
        (self.root / "private.txt").write_bytes(b"not approved")
        read = distribution.read_json
        def read_pins(path):
            return pins if path.name == "mono-notices.lock.json" else read(path)
        with mock.patch.object(distribution, "read_json", side_effect=read_pins):
            notice.write_bytes(b"changed")
            with self.assertRaisesRegex(distribution.package.PackageError, "distribution_input_mismatch"):
                distribution.build(self.receipt_path, self.descriptor_path, self.main, self.output, self.root)
            self.assertFalse(self.output.exists())
            notice.write_bytes(b"license")
            distribution.build(self.receipt_path, self.descriptor_path, self.main, self.output, self.root)
        with zipfile.ZipFile(self.output) as archive:
            self.assertEqual(archive.namelist()[3:], [self.release + "/Notices/Approved.txt"])
            instructions = archive.read(self.release + "/安裝說明.txt").decode("utf-8-sig")
            self.assertIn("Unity Mono", instructions)
            self.assertIn("完整且未修改的標準 Beta.4", instructions)
            self.assertIn("離線依賴包留空", instructions)
            self.assertIn("leave the dependency ZIP blank", instructions)
            self.assertIn(self.descriptor["voiceDependencies"]["fileName"], instructions)

    def test_receipt_and_descriptor_must_agree(self):
        self.receipt["mainPackage"]["sha256"] = "0" * 64
        self.save()
        with self.assertRaises(distribution.package.PackageError):
            self.build()

    def test_preview_and_traversal_setup_names_rejected(self):
        for name in ("preview.exe", "../other.exe", "sub/other.exe"):
            self.receipt["setup"]["fileName"] = name
            self.save()
            with self.subTest(name=name), self.assertRaises(distribution.package.PackageError):
                self.build()
        self.assertFalse(self.output.exists())

    def test_existing_output_not_overwritten(self):
        self.output.write_bytes(b"keep")
        with self.assertRaises(distribution.package.PackageError):
            self.build()
        self.assertEqual(self.output.read_bytes(), b"keep")

    def test_old_release_descriptor_is_rejected_before_output(self):
        self.descriptor["version"] = "1.0.0-Beta.3"
        self.save()
        with self.assertRaisesRegex(distribution.package.PackageError, "distribution_release_mismatch"):
            self.build()
        self.assertFalse(self.output.exists())

    def test_mutation_during_copy_prevents_success(self):
        original = distribution.copy_entry
        def changed(archive, source, name, expected):
            source.write_bytes(b"changed after preflight")
            original(archive, source, name, expected)
        with mock.patch.object(distribution, "copy_entry", side_effect=changed):
            with self.assertRaisesRegex(distribution.package.PackageError, "input_changed"):
                self.build()


if __name__ == "__main__":
    unittest.main()
