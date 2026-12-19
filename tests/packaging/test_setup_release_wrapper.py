"""Validate release metadata with the actual setup wrapper, without publishing."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
import zipfile


REPOSITORY = Path(__file__).resolve().parents[2]
POWERSHELL = shutil.which("pwsh")


@unittest.skipUnless(os.name == "nt" and POWERSHELL, "Windows PowerShell wrapper contract")
class SetupReleaseWrapperTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="LilithSetupReleaseWrapper-")
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        project = ET.parse(REPOSITORY / "packaging/setup/LilithSetup.csproj").getroot()
        self.version = project.findtext("PropertyGroup/Version")
        self.release = project.findtext("PropertyGroup/LilithReleaseName").replace("$(Version)", self.version)
        self.sdk = self.root / "dotnet.exe"
        self.sdk.write_bytes(b"must not be executed by ValidateOnly")
        self.main = self.root / (self.release + "-Main.zip")
        self.output = self.root / "not-created"
        self.descriptor_path = self.root / "release-descriptor.json"
        self.manifest = {"schemaVersion": "lilith-main-package/v1", "release": self.release,
                         "version": self.version, "files": [{"path": "product.txt", "length": 4,
                         "sha256": hashlib.sha256(b"test").hexdigest(), "component": "fixture"}]}
        # The dependency package has its own stable component version, not a
        # product Beta suffix; the next product release can reuse its bytes.
        self.descriptor = {"schemaVersion": 1, "releaseName": self.release, "version": self.version,
            "voiceSplitManifestSha256": "1" * 64,
            "prebuiltVoiceManifestSha256": "2" * 64,
            "voiceDependencies": {"fileName": "LilithDependencies-voice-cu128-prebuilt-20261008.zip",
                "bytes": 3704435802, "sha256": "d682ad33514fe1336d27acc2cccdbf97a8a8e75c01a530113063aceaf1dd3f18"}}

    def run_wrapper(self):
        raw = json.dumps(self.manifest).encode("utf-8")
        with zipfile.ZipFile(self.main, "w") as archive:
            archive.writestr("main-package.json", raw)
            archive.writestr("product.txt", b"test")
        self.descriptor["mainPackage"] = {"fileName": self.main.name, "bytes": self.main.stat().st_size,
                                          "sha256": hashlib.sha256(self.main.read_bytes()).hexdigest()}
        self.descriptor["manifestSha256"] = hashlib.sha256(raw).hexdigest()
        self.descriptor_path.write_text(json.dumps(self.descriptor), encoding="utf-8")
        return subprocess.run([POWERSHELL, "-NoProfile", "-NonInteractive", "-File",
            str(REPOSITORY / "packaging/setup/Build-LilithSetup.ps1"), "-DotNetExecutable", str(self.sdk),
            "-ReleaseDescriptor", str(self.descriptor_path), "-OutputRoot", str(self.output), "-ValidateOnly"],
            capture_output=True, timeout=30, check=False)

    def test_current_release_accepts_existing_dependency_identity_without_publish(self):
        result = self.run_wrapper()
        self.assertEqual(result.returncode, 0, result.stderr.decode("utf-8", errors="replace"))
        self.assertIn(b"main manifest: PASS", result.stdout)
        self.assertFalse(self.output.exists())

    def test_previous_product_descriptor_rejected_before_publish(self):
        self.descriptor["releaseName"] = "Lilith-AI-Mod-1.0.0-Beta.3"
        self.descriptor["version"] = "1.0.0-Beta.3"
        result = self.run_wrapper()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b"does not match the setup project", result.stderr)
        self.assertFalse(self.output.exists())

    def test_previous_main_manifest_rejected_even_with_fresh_archive_hash(self):
        self.manifest["release"] = "Lilith-AI-Mod-1.0.0-Beta.3"
        self.manifest["version"] = "1.0.0-Beta.3"
        result = self.run_wrapper()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b"main manifest release/version/inventory is invalid", result.stderr)
        self.assertFalse(self.output.exists())


if __name__ == "__main__":
    unittest.main()
