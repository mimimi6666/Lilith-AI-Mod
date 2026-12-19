"""Product-local offline resources for the bundled TTS Python interpreter.

Installed as python/Lib/site-packages/sitecustomize.py by the offline builder.
Only the interpreter process and its children receive these settings.
"""
import os
from pathlib import Path

_runtime = Path(__file__).resolve().parents[3]
os.environ["NLTK_DATA"] = str(_runtime / "nltk_data")
os.environ["OPEN_JTALK_DICT_DIR"] = str(_runtime / "gpt-sovits/TEMP/ja/open_jtalk_dic")
os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["HF_HOME"] = str(_runtime / "cache/huggingface")
os.environ["TORCH_HOME"] = str(_runtime / "cache/torch")
os.environ["PYTHONIOENCODING"] = "utf-8"
os.environ["PYTHONDONTWRITEBYTECODE"] = "1"
# Full installations share the verified pair shipped with the local tools.
# A standalone voice bundle keeps its own copy. Never combine two versions.
_media = _runtime / "ffmpeg"
_shared = _runtime.parent / "runtime/Tools/v1-win-x64-20261008/ffmpeg"
if _runtime.name == "voice-runtime" and all((_shared / name).is_file() for name in ("ffmpeg.exe", "ffprobe.exe")):
    _media = _shared
os.environ["PATH"] = str(_media) + os.pathsep + os.environ.get("PATH", "")
