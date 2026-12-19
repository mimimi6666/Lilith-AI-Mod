"""The STT component must bind app-local DLL bytes before publishing a closure."""
import importlib.util
import json
from pathlib import Path
import sys
import tempfile
import unittest

spec = importlib.util.spec_from_file_location("sanitize_stt", Path(__file__).resolve().parents[2] / "packaging/full/sanitize_stt.py")
stt = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = stt
spec.loader.exec_module(stt)


class SttRuntimeTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.source = self.root / "source"
        self.msvc = self.root / "redistributables"
        self.msvc.mkdir()
        self.destination = self.root / "output"
        self.lock_path = self.root / "lock.json"
        self.put(self.source / "site-packages/bin/unused.exe", b"machine-bound launcher")
        self.put(self.source / "site-packages/consumer/native.pyd", b"native consumer")
        self.put(self.msvc / "msvcp140.dll", b"reviewed DLL")
        expected = self.root / "expected"
        self.put(expected / "site-packages/consumer/native.pyd", b"native consumer")
        self.put(expected / "site-packages/consumer/msvcp140.dll", b"reviewed DLL")
        entries, files, digest = stt.closure(self.source)
        result_entries, result_files, result_digest = stt.closure(expected)
        self.lock = {"sourceEntries": entries, "sourceFiles": files, "sourceClosureSha256": digest,
                     "version": "fixture-v3", "entries": result_entries, "files": result_files,
                     "closureSha256": result_digest,
                     "removed": {"site-packages/bin/unused.exe": self.identity(self.source / "site-packages/bin/unused.exe")},
                     "additions": {"site-packages/consumer/msvcp140.dll": self.identity(self.msvc / "msvcp140.dll") | {"source": "msvcp140.dll"}}}

    @staticmethod
    def put(path, data):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)

    @staticmethod
    def identity(path):
        return {"length": path.stat().st_size, "sha256": stt.package.digest(path)}

    def run_sanitize(self):
        self.lock_path.write_text(json.dumps(self.lock), encoding="utf-8")
        return stt.sanitize(self.source, self.destination, self.lock_path, self.msvc)

    def tearDown(self):
        self.temp.cleanup()

    def test_exact_dll_is_beside_consumer_and_machine_launcher_is_removed(self):
        result = self.run_sanitize()
        self.assertEqual(result["appLocalFiles"], 1)
        self.assertEqual((self.destination / "site-packages/consumer/msvcp140.dll").read_bytes(), b"reviewed DLL")
        self.assertFalse((self.destination / "site-packages/bin").exists())
        self.assertEqual(stt.closure(self.destination)[2], self.lock["closureSha256"])

    def test_modified_external_dll_is_rejected_before_writing_output(self):
        (self.msvc / "msvcp140.dll").write_bytes(b"unreviewed DLL")
        with self.assertRaisesRegex(stt.package.PackageError, "stt_addition_identity"):
            self.run_sanitize()
        self.assertFalse(self.destination.exists())

    def test_destination_escape_is_rejected_before_writing_output(self):
        self.lock["additions"]["../escape.dll"] = self.lock["additions"].pop("site-packages/consumer/msvcp140.dll")
        with self.assertRaises(stt.package.PackageError):
            self.run_sanitize()
        self.assertFalse(self.destination.exists())

    def test_missing_external_dll_is_rejected_without_system_fallback(self):
        (self.msvc / "msvcp140.dll").unlink()
        with self.assertRaisesRegex(stt.package.PackageError, "stt_addition_identity"):
            self.run_sanitize()
        self.assertFalse(self.destination.exists())


if __name__ == "__main__":
    unittest.main()
