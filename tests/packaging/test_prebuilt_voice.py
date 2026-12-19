"""The deployable dependency bundle excludes build provenance and runtime caches."""
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile


SPEC = importlib.util.spec_from_file_location("build_prebuilt_voice", Path(__file__).resolve().parents[2] /
                                             "packaging/voice/build_prebuilt_voice.py")
prebuilt = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(prebuilt)
REPACK = importlib.util.spec_from_file_location("repack_prebuilt_voice", Path(SPEC.origin).with_name("repack_prebuilt_voice.py"))
repacker = importlib.util.module_from_spec(REPACK)
REPACK.loader.exec_module(repacker)


class InferenceLayoutTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.site = self.root / repacker.SITE
        self.drop = {"torch/lib/" + name + ".lib" for name in (
            "_C asmjit caffe2_nvrtc cpuinfo dnnl fbgemm fmt kineto libprotobuf-lite libprotobuf "
            "libprotoc microkernels-prod pthreadpool shm sleef XNNPACK").split()}
        self.keep = {"torch/lib/" + name + ".lib" for name in (
            "c10 c10_cuda torch_cpu torch_cuda torch torch_python unknown").split()}
        self.keep.update({"torch/lib/dnnl.dll", "torch/lib/torch_cuda.dll", "torch/include/torch.h",
                          "other/dnnl.lib", "torch/lib/subdir/XNNPACK.lib"})
        self.record = self.site / prebuilt.prepare.TORCH_RECORD
        self.record.parent.mkdir(parents=True)
        lines = []
        for name in sorted(self.drop | self.keep):
            path = self.site / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(name.encode())
            lines.append(f"{name},sha256=fixture,{len(name)}\r\n")
        lines.append(f"{prebuilt.prepare.TORCH_RECORD},,\r\n")
        self.record.write_bytes("".join(lines).encode())
        self.expected = "".join(line for line in lines if line.partition(",")[0] not in self.drop).encode()

    def test_pinned_wheel_filter_exactly_preserves_runtime_files_and_record(self):
        prebuilt.prepare._prepare_inference_site(self.site)
        for name in self.keep:
            self.assertEqual((self.site / name).read_bytes(), name.encode())
        for name in self.drop:
            self.assertFalse((self.site / name).exists())
        self.assertEqual(self.record.read_bytes(), self.expected)

    def test_filter_requires_full_record_and_all_input_files_before_pruning(self):
        original = self.record.read_bytes()
        for altered in (self.expected, original + b"torch/lib/dnnl.lib,,\n"):
            self.record.write_bytes(altered)
            with self.assertRaises(prebuilt.prepare.PrepareError):
                prebuilt.prepare._prepare_inference_site(self.site)
            self.assertTrue(all((self.site / name).exists() for name in self.drop))
        self.record.write_bytes(original)
        (self.site / "torch/lib/sleef.lib").unlink()
        with self.assertRaises(prebuilt.prepare.acquire.AcquisitionError):
            prebuilt.prepare._prepare_inference_site(self.site)
        self.assertTrue((self.site / "torch/lib/_C.lib").is_file())
        self.assertEqual(self.record.read_bytes(), original)

    def test_only_pinned_source_is_repacked_and_v2_inventory_matches_every_entry(self):
        source = self.root / "original.zip"
        dest = self.root / "fresh"
        (self.site / "sitecustomize.py").write_bytes(b"# old\n")
        (self.root / "runtime/python/lilith-component.json").write_bytes(b"{}")
        rows = []
        with zipfile.ZipFile(source, "x") as archive:
            for path in sorted((self.root / "runtime").rglob("*")):
                if path.is_file():
                    relative = path.relative_to(self.root).as_posix()
                    rows.append(prebuilt.split.record(path, relative))
                    archive.write(path, relative)
            archive.writestr("prepared-voice.json", json.dumps({
                "componentId": "voice-cu128-cp310-20261008-v1", "files": rows}))
        with self.assertRaisesRegex(repacker.split.SplitError, "prebuilt_source_mismatch"):
            repacker.repack(source, dest)
        self.assertFalse(dest.exists())
        pin = prebuilt.split.digest(source)
        with patch.object(repacker, "BETA4_SHA256", pin):
            result = repacker.repack(source, dest)
            with self.assertRaisesRegex(repacker.split.SplitError, "destination_must_be_new"):
                repacker.repack(source, dest)
        self.assertEqual(prebuilt.split.digest(source), pin)
        archive = dest / result["voiceDependencies"]["fileName"]
        self.assertEqual(prebuilt.split.digest(archive), result["voiceDependencies"]["sha256"])
        with zipfile.ZipFile(archive) as z:
            raw = z.read("prepared-voice.json")
            self.assertEqual(hashlib.sha256(raw).hexdigest(), result["prebuiltVoiceManifestSha256"])
            manifest = json.loads(raw)
            self.assertEqual(manifest["componentId"], "voice-cu128-cp310-20261219-v2")
            self.assertEqual(json.loads(z.read("runtime/python/lilith-component.json"))["componentId"],
                             manifest["componentId"])
            self.assertEqual(z.read(repacker.SITE + prebuilt.prepare.TORCH_RECORD), self.expected)
            self.assertEqual(z.read(repacker.SITE + "sitecustomize.py"), prebuilt.inference_bootstrap())
            self.assertEqual({r["path"] for r in rows} - {r["path"] for r in manifest["files"]},
                             {repacker.SITE + name for name in self.drop})
            self.assertEqual(set(z.namelist()), {r["path"] for r in manifest["files"]} | {"prepared-voice.json"})
            for item in manifest["files"]:
                data = z.read(item["path"])
                self.assertEqual(len(data), item["size"])
                self.assertEqual(hashlib.sha256(data).hexdigest(), item["sha256"])


class PrebuiltVoiceTests(unittest.TestCase):
    def test_freeze_removes_local_wheel_origin_and_compiled_cache(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp) / "candidate"
            site = root / "runtime/python/Lib/site-packages"
            (site / "demo.dist-info").mkdir(parents=True)
            (site / "demo/__pycache__").mkdir(parents=True)
            (site / "demo.dist-info/direct_url.json").write_text('{"url":"file:///private-build/example.whl"}')
            (site / "demo/__pycache__/module.pyc").write_bytes(b"private-compiled-path")
            (site / "demo/__init__.py").write_bytes(b"VERSION=1\n")
            (root / "runtime/python/pyvenv.cfg").write_text("home = " + prebuilt.HOME_TOKEN + "\n")
            receipt = prebuilt.freeze(root)
            manifest = json.loads((root / "prepared-voice.json").read_text())
            self.assertEqual(manifest["componentId"], prebuilt.COMPONENT)
            self.assertEqual(receipt["files"], 2)
            self.assertFalse((site / "demo.dist-info/direct_url.json").exists())
            self.assertFalse((site / "demo/__pycache__/module.pyc").exists())
            archive = Path(temp) / "public.zip"
            identity = prebuilt.archive_tree(root, archive)
            with zipfile.ZipFile(archive) as content:
                self.assertEqual(set(content.namelist()), {row["path"] for row in manifest["files"]} | {"prepared-voice.json"})
            self.assertEqual(identity["sha256"], prebuilt.split.digest(archive))

    def test_archive_refuses_existing_output(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp) / "candidate"
            root.mkdir()
            archive = Path(temp) / "already.zip"
            archive.write_bytes(b"preserve")
            with self.assertRaises(prebuilt.split.SplitError):
                prebuilt.archive_tree(root, archive)
            self.assertEqual(archive.read_bytes(), b"preserve")


if __name__ == "__main__":
    unittest.main()
