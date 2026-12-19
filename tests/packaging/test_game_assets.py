"""The release builder must close the new game assets without developer data."""
import hashlib
import importlib.util
import json
from pathlib import Path
import struct
import sys
import tempfile
import unittest


spec = importlib.util.spec_from_file_location(
    "game_assets_main", Path(__file__).resolve().parents[2] / "packaging/full/build_main.py")
main = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = main
spec.loader.exec_module(main)


class GameAssetsTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.assets = self.root / "assets"
        self.repo = self.root / "repo"
        self.plugin = self.root / "plugin"
        self.plugin.mkdir()
        self.catalog_path = self.repo / "src/LilithTextInjector/Assets/MiniGameDialogue/catalog.json"
        self.catalog_path.parent.mkdir(parents=True)
        self.lock_path = self.repo / "packaging/full/game-assets.lock.json"
        self.lock_path.parent.mkdir(parents=True)
        names, ids = main.game_asset_paths()
        pcm = b"\0" * 19200
        self.wav = (b"RIFF" + struct.pack("<I", 36 + len(pcm)) + b"WAVEfmt "
                    + struct.pack("<IHHIIHH", 16, 1, 1, 32000, 64000, 2, 16)
                    + b"data" + struct.pack("<I", len(pcm)) + pcm)
        self.catalog = {"schemaVersion": 1, "lines": []}
        for identity in sorted(ids):
            row = {"id": identity, "audio": {}}
            for locale in ("zh", "ja"):
                relative = f"{locale}/{identity}.wav"
                row["audio"][locale] = {
                    "relativePath": relative, "byteLength": len(self.wav),
                    "sha256": hashlib.sha256(self.wav).hexdigest(), "durationSeconds": .3,
                    "sampleRate": 32000, "channels": 1, "bitsPerSample": 16}
            self.catalog["lines"].append(row)
        for name in names:
            target = self.assets / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(self.wav if name.endswith(".wav") else name.encode("ascii"))
        for name in ("ChessLibrary.dll", "Ardalis.SmartEnum.dll"):
            (self.plugin / name).write_bytes(("synthetic-private-dependency:" + name).encode("ascii"))
        subtitles = self.catalog_path.parent / "Subtitles"
        subtitles.mkdir()
        for locale in ("en", "es-419", "id", "ko", "pt-BR", "ru", "th", "tr", "vi", "zh-CN"):
            (subtitles / (locale + ".json")).write_bytes(main.json_bytes({"locale": locale, "fixture": True}))
        self.refresh_catalog_and_plugin()
        self.refresh_chess()
        self.refresh_lock()

    def tearDown(self):
        self.temp.cleanup()

    def refresh_catalog_and_plugin(self):
        content = main.json_bytes(self.catalog)
        self.catalog_path.write_bytes(content)
        (self.assets / "MiniGameVoice/catalog.json").write_bytes(content)
        (self.plugin / "LilithTextInjector.dll").write_bytes(
            b"synthetic-resource-container\0" + content + b"\0" + b"\0".join(
                path.read_bytes() for path in sorted((self.catalog_path.parent / "Subtitles").glob("*.json"))))

    def refresh_chess(self):
        rows = []
        for relative in sorted(main.game_asset_paths()[0]):
            if relative.startswith("LilithChess/") and relative != "LilithChess/payload.json":
                path = self.assets / relative
                rows.append({"Path": relative, "Bytes": path.stat().st_size, "Sha256": main.digest(path)})
        for relative in ("LilithTextInjector.dll", "ChessLibrary.dll", "Ardalis.SmartEnum.dll"):
            path = self.plugin / relative
            rows.append({"Path": relative, "Bytes": path.stat().st_size, "Sha256": main.digest(path)})
        (self.assets / "LilithChess/payload.json").write_bytes(main.json_bytes({"Files": rows}))

    def refresh_lock(self):
        def identity(path):
            return {"length": path.stat().st_size, "sha256": main.digest(path)}
        self.lock = {
            "schemaVersion": "lilith-game-assets/v1",
            "catalogSha256": main.digest(self.assets / "MiniGameVoice/catalog.json"),
            "files": {relative: identity(self.assets / relative) for relative in main.game_asset_paths()[0]},
            "pluginFiles": {name: identity(self.plugin / name)
                            for name in ("ChessLibrary.dll", "Ardalis.SmartEnum.dll")}}
        self.lock_path.write_bytes(main.json_bytes(self.lock))

    def package(self):
        lock = main.load_game_assets_lock(self.repo)
        inventory = main.Inventory()
        main.add_game_assets(inventory, self.assets, self.repo, self.plugin, lock)
        return inventory

    def test_complete_core_assets_have_exact_paths_and_no_optional_voice_classification(self):
        inventory = self.package()
        self.assertEqual(393, len(inventory.files))
        self.assertEqual({"game-assets"}, {entry.component for entry in inventory.files.values()})
        self.assertTrue(all(entry.path.startswith("BepInEx/plugins/") for entry in inventory.files.values()))
        self.assertEqual(364, sum(entry.path.endswith(".wav") for entry in inventory.files.values()))
        self.assertTrue({"ChessLibrary.dll", "Ardalis.SmartEnum.dll"}.issubset(main.PLUGIN_FILES))
        self.assertNotIn("Newtonsoft.Json.dll", main.PLUGIN_FILES)

    def test_missing_and_unreviewed_private_leaves_rejected(self):
        private = self.assets / "OldMaidCards/deck-art.json"
        private.write_text('{"privateBuildPath":"fixture"}', encoding="utf-8")
        with self.assertRaisesRegex(main.PackageError, "game_assets_file_set"):
            self.package()
        private.unlink()
        (self.assets / "MiniGameVoice/ja/GD-CH084.wav").unlink()
        with self.assertRaisesRegex(main.PackageError, "game_assets_file_set"):
            self.package()

    def test_changed_voice_bytes_fail_even_with_valid_pcm_header(self):
        path = self.assets / "MiniGameVoice/ja/GD-CH084.wav"
        path.write_bytes(self.wav[:-2] + b"\1\0")
        with self.assertRaisesRegex(main.PackageError, "input_identity_mismatch"):
            self.package()

    def test_even_relocked_invalid_pcm_is_rejected(self):
        row = self.catalog["lines"][0]
        path = self.assets / ("MiniGameVoice/" + row["audio"]["ja"]["relativePath"])
        raw = bytearray(path.read_bytes())
        struct.pack_into("<I", raw, 24, 44100)
        path.write_bytes(raw)
        row["audio"]["ja"]["sha256"] = main.digest(path)
        self.refresh_catalog_and_plugin()
        self.refresh_chess()
        self.refresh_lock()
        with self.assertRaisesRegex(main.PackageError, "game_assets_voice_pcm"):
            self.package()

    def test_catalogue_audio_format_metadata_must_match_runtime(self):
        self.catalog["lines"][0]["audio"]["ja"]["sampleRate"] = 44100
        self.refresh_catalog_and_plugin()
        self.refresh_chess()
        self.refresh_lock()
        with self.assertRaisesRegex(main.PackageError, "game_assets_voice_identity"):
            self.package()

    def test_source_catalogue_drift_is_rejected(self):
        self.catalog_path.write_bytes(self.catalog_path.read_bytes() + b" ")
        with self.assertRaisesRegex(main.PackageError, "game_assets_catalog_source"):
            self.package()

    def test_missing_embedded_catalogue_or_subtitle_is_rejected(self):
        plugin = self.plugin / "LilithTextInjector.dll"
        original = plugin.read_bytes()
        plugin.write_bytes(original.replace(self.catalog_path.read_bytes(), b"stale-catalogue"))
        with self.assertRaisesRegex(main.PackageError, "game_assets_catalog_not_embedded"):
            self.package()
        english = (self.catalog_path.parent / "Subtitles/en.json").read_bytes()
        plugin.write_bytes(original.replace(english, b"missing-resource"))
        with self.assertRaisesRegex(main.PackageError, "game_assets_subtitle_not_embedded"):
            self.package()

    def test_stale_chess_plugin_binding_and_wrong_dependency_rejected(self):
        plugin = self.plugin / "LilithTextInjector.dll"
        original = plugin.read_bytes()
        plugin.write_bytes(original + b"new-build")
        with self.assertRaisesRegex(main.PackageError, "game_assets_chess_identity"):
            self.package()
        plugin.write_bytes(original)
        (self.plugin / "Ardalis.SmartEnum.dll").write_bytes(b"wrong-version")
        with self.assertRaisesRegex(main.PackageError, "game_assets_chess_identity"):
            self.package()

    def test_source_and_stockfish_license_cannot_be_omitted_from_lock(self):
        self.lock["files"].pop("LilithChess/source/stockfish16-official.zip")
        self.lock_path.write_bytes(main.json_bytes(self.lock))
        with self.assertRaisesRegex(main.PackageError, "game_assets_lock_scope"):
            main.load_game_assets_lock(self.repo)

    def test_private_plugin_dependencies_require_both_exact_pin_records(self):
        self.lock["pluginFiles"].pop("Ardalis.SmartEnum.dll")
        self.lock_path.write_bytes(main.json_bytes(self.lock))
        with self.assertRaisesRegex(main.PackageError, "game_assets_lock_scope"):
            main.load_game_assets_lock(self.repo)


if __name__ == "__main__":
    unittest.main()
