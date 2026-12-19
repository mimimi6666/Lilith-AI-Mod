"""Offline metadata-only gate tests. Never execute the supplied Runtime assembly.

Pass --runtime with a build embedding the current repository authority. Optional
--stale-runtime exercises a retained old release without copying player data.
All mutations below affect disposable product-metadata fixtures only.
"""
import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


REPOSITORY = Path(__file__).resolve().parents[2]
AUTHORITY = "src/LilithRuntime/Assets/HermesComponentAuthority.v1.json"
LOCK = "packaging/hermes/HermesUpstream.lock.json"
OPTIONS = None


class PackageIdentityTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if OPTIONS is None:
            raise unittest.SkipTest("metadata integration requires an explicit --runtime product build")

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="lilith-package-identity-")
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.repo = self.root / "repo"
        self.component = self.root / "component"
        self.component.mkdir()
        for relative in (AUTHORITY, LOCK):
            destination = self.repo / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(REPOSITORY / relative, destination)
        self.lock = json.loads((self.repo / LOCK).read_bytes())
        for patch in self.lock["lilithFork"]["patches"]:
            destination = self.repo / patch["path"]
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(REPOSITORY / patch["path"], destination)
        self.authority = (self.repo / AUTHORITY).read_bytes()
        self.manifest = self.component / "HermesComponent.manifest.json"
        self.manifest.write_bytes(self.authority)
        self.runtime = self.root / "Runtime.dll"
        shutil.copyfile(OPTIONS.runtime, self.runtime)

    def run_gate(self, expected=None, runtime=None):
        before = {p: hashlib.sha256(p.read_bytes()).hexdigest()
                  for p in self.root.rglob("*") if p.is_file()}
        result = subprocess.run(
            [OPTIONS.powershell, "-NoLogo", "-NoProfile", "-File",
             str(REPOSITORY / "packaging/full/Verify-HermesPackageIdentity.ps1"),
             "-RepositoryRoot", str(self.repo), "-RuntimeAssembly", str(runtime or self.runtime),
             "-ComponentRoot", str(self.component)],
            capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=90)
        self.assertEqual(before, {p: hashlib.sha256(p.read_bytes()).hexdigest()
                                  for p in self.root.rglob("*") if p.is_file()})
        if expected is None:
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            self.assertIn("Passed", result.stdout)
        else:
            self.assertNotEqual(0, result.returncode)
            self.assertIn(expected, result.stderr)
        return result

    def save_lock(self):
        (self.repo / LOCK).write_text(json.dumps(self.lock), encoding="utf-8")

    def test_current_cross_binding_passes_without_writes(self):
        self.run_gate()

    def test_direct_builder_consumes_real_metadata_receipt(self):
        spec = importlib.util.spec_from_file_location("identity_builder_fixture", REPOSITORY / "packaging/full/build_main.py")
        builder = importlib.util.module_from_spec(spec)
        sys.modules[spec.name] = builder
        spec.loader.exec_module(builder)
        script = self.repo / "packaging/full/Verify-HermesPackageIdentity.ps1"
        script.parent.mkdir(parents=True)
        shutil.copyfile(REPOSITORY / "packaging/full/Verify-HermesPackageIdentity.ps1", script)
        # A private copy satisfies the builder's exact product filename contract.
        self.runtime.rename(self.root / "LilithRuntime.dll")
        receipt = builder.verify_hermes_package_identity(self.repo, self.root, self.component,
                                                         Path(shutil.which(OPTIONS.powershell)))
        self.assertTrue(receipt["Passed"])
        self.assertEqual(self.lock["schemaVersion"], receipt["NativeSchema"])
        self.assertEqual(hashlib.sha256(self.authority).hexdigest().upper(), receipt["AuthoritySha256"])

    def test_semantically_equal_component_manifest_format_is_supported(self):
        self.manifest.write_text(json.dumps(json.loads(self.authority), indent=1, sort_keys=True), encoding="utf-8")
        self.run_gate()

    def test_retained_old_runtime_rejected(self):
        if not OPTIONS.stale_runtime:
            self.skipTest("provide --stale-runtime for retained-release integration coverage")
        self.run_gate("package_identity_runtime_authority_mismatch", OPTIONS.stale_runtime)

    def test_component_manifest_drift_rejected(self):
        manifest = json.loads(self.authority)
        manifest["fileCount"] += 1
        self.manifest.write_text(json.dumps(manifest), encoding="utf-8")
        self.run_gate("package_identity_component_manifest_mismatch")

    def test_production_pin_drift_rejected(self):
        self.lock["lilithFork"]["patchedFiles"]["gateway/config.py"] = "0" * 64
        self.save_lock()
        self.run_gate("package_identity_source_pin_mismatch")

    def test_historical_guard_patch_drift_rejected(self):
        patch = self.repo / self.lock["lilithFork"]["patches"][97]["path"]
        patch.write_bytes(patch.read_bytes() + b"\n")
        self.run_gate("package_identity_patch_mismatch")

    def test_unreviewed_missing_production_pin_is_not_optional(self):
        self.lock["lilithFork"]["patchedFiles"]["gateway/not-shipped.py"] = "0" * 64
        self.save_lock()
        self.run_gate("package_identity_source_pin_mismatch")

    def test_patch_path_traversal_rejected(self):
        self.lock["lilithFork"]["patches"][97]["path"] = "../outside.patch"
        self.save_lock()
        self.run_gate("package_identity_ambiguous_relative_path")

    def test_duplicate_json_key_rejected(self):
        self.manifest.write_bytes(b'{"fileCount":0,' + self.authority[1:])
        self.run_gate("package_identity_duplicate_json_key")

    def test_closure_digest_recomputed_even_when_three_copies_agree(self):
        manifest = json.loads(self.authority)
        old_digest = manifest["closureSha256"].encode()
        changed = self.authority.replace(old_digest, b"0" * 64)
        self.assertEqual(len(self.authority), len(changed))
        runtime = self.runtime.read_bytes()
        self.assertEqual(1, runtime.count(self.authority), "test input must embed exact current authority")
        self.runtime.write_bytes(runtime.replace(self.authority, changed))
        (self.repo / AUTHORITY).write_bytes(changed)
        self.manifest.write_bytes(changed)
        self.run_gate("package_identity_closure_mismatch")

    def test_invalid_pe_is_not_executed(self):
        self.runtime.write_bytes(b"not an assembly")
        result = self.run_gate("Exception")
        self.assertNotEqual(0, result.returncode)

    def test_wrapper_and_direct_builder_require_metadata_gate(self):
        wrapper = (REPOSITORY / "packaging/full/New-LilithMainPackage.ps1").read_text(encoding="utf-8-sig")
        self.assertIn("#Requires -Version 7.4", wrapper)
        self.assertIn("'--powershell-executable', (Join-Path $PSHOME 'pwsh.exe')", wrapper)
        builder = (REPOSITORY / "packaging/full/build_main.py").read_text(encoding="utf-8")
        main = builder[builder.index("def main("):]
        self.assertLess(main.index("identity = verify_hermes_package_identity("), main.index("inventory = Inventory()"))
        self.assertLess(main.index("bind_hermes_identity_inventory("), main.index("descriptor = write_archive("))
        validator = (REPOSITORY / "packaging/full/Verify-HermesPackageIdentity.ps1").read_text(encoding="utf-8")
        self.assertIn("PortableExecutable.PEReader", validator)
        for prohibited in ("Assembly]::Load", "Assembly.Load", "Import-Module", "Start-Process", "Invoke-Expression"):
            self.assertNotIn(prohibited, validator)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime", type=Path, required=True)
    parser.add_argument("--stale-runtime", type=Path)
    parser.add_argument("--powershell", default="pwsh")
    OPTIONS, remaining = parser.parse_known_args()
    unittest.main(argv=[__file__, *remaining])
