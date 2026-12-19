import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch


class VoiceToolTests(unittest.TestCase):
    def test_embedded_bootstrap_selects_a_complete_pair_in_product_scope(self):
        script = Path(__file__).resolve().parents[2] / "packaging/voice/voice_sitecustomize.py"
        with tempfile.TemporaryDirectory() as root:
            root = Path(root).resolve()
            shared = root / "runtime/Tools/v1-win-x64-20261008/ffmpeg"
            shared.mkdir(parents=True)

            def selected(folder):
                site = root / folder / "python/Lib/site-packages/sitecustomize.py"
                with patch.dict(os.environ, PATH="sentinel"):
                    exec(compile(script.read_bytes(), str(script), "exec"), {"__file__": str(site)})
                    prefix, remaining = os.environ["PATH"].split(os.pathsep, 1)
                    self.assertEqual("sentinel", remaining)
                    return Path(prefix)

            local = root / "voice-runtime/ffmpeg"
            self.assertEqual(local, selected("voice-runtime"))
            (shared / "ffmpeg.exe").touch()
            self.assertEqual(local, selected("voice-runtime"))
            (shared / "ffprobe.exe").touch()
            self.assertEqual(shared, selected("voice-runtime"))
            self.assertEqual(root / "runtime/ffmpeg", selected("runtime"))


if __name__ == "__main__":
    unittest.main()
