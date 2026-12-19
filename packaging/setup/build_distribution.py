"""Create the single main download from an already verified full setup build.

The optional dependency archive remains a separate user download. This command
does not rebuild, install, launch, upload, or include private build metadata.
"""
from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import sys
import zipfile

_spec = importlib.util.spec_from_file_location(
    "distribution_paths", Path(__file__).resolve().parents[1] / "full/build_main.py")
package = importlib.util.module_from_spec(_spec)
sys.modules[_spec.name] = package
_spec.loader.exec_module(package)


def read_json(path):
    path = package.regular(path)
    package.require(path.is_file() and path.stat().st_size <= 65536, "metadata_size")
    try:
        return json.loads(path.read_text(encoding="utf-8-sig"))
    except (ValueError, UnicodeError):
        raise package.PackageError("metadata_invalid") from None


def identity(value):
    package.require(isinstance(value, dict), "identity_invalid")
    name, size, sha = value.get("fileName"), value.get("bytes"), value.get("sha256")
    package.safe_relative(name)
    package.require("/" not in name and isinstance(size, int) and not isinstance(size, bool)
                    and 0 < size <= 100_000_000_000 and isinstance(sha, str)
                    and re.fullmatch(r"[a-fA-F0-9]{64}", sha), "identity_invalid")
    return {"fileName": name, "bytes": size, "sha256": sha.lower()}


def verify_file(path, expected):
    path = package.regular(path)
    package.require(path.is_file() and path.name == expected["fileName"]
                    and path.stat().st_size == expected["bytes"]
                    and package.digest(path) == expected["sha256"], "distribution_input_mismatch")
    return path


def instruction_text(setup_name, main_name, dependency_name):
    return (
        f"{package.RELEASE}  |  Windows x64  |  Unity Mono\r\n\r\n"
        "請先用 Steam 更新到相容的 Mono 版遊戲，安裝前請退出遊戲及控制中心（含系統匣）。\r\n"
        "本包不含遊戲本體。若安裝器提示版本不符，請先確認遊戲資料夾及 Steam 檔案完整性。\r\n\r\n"
        "1. 解壓縮本包，保留以下兩個檔案在同一資料夾：\r\n"
        f"   {setup_name}\r\n   {main_name}\r\n"
        "   不需要再解壓縮 Main.zip。\r\n\r\n"
        "2. 若要使用中日語音合成，請依下方說明準備語音環境。\r\n"
        "3. 開啟檔名結尾為 -Setup.exe 的安裝程式，確認遊戲位置和語音選項，按「開始安裝」。\r\n"
        "   完成後可用桌面捷徑啟動控制中心，再從 Steam 開啟遊戲。\r\n\r\n"
        "中日語音合成（選用）\r\n"
        "升級時不用解除安裝。保留語音勾選與「完全離線」，離線依賴包留空。\r\n"
        "完整且未修改的標準 Beta.4 語音環境會自動升級，已安裝的相容 v2 會直接沿用。\r\n"
        "首次離線安裝，或原有檔案缺漏、曾修改時，請另下載本版 v2 語音 ZIP。\r\n"
        f"   {dependency_name}\r\n"
        "放在安裝程式同一資料夾或上一層即可自動偵測。請勿更名或解壓縮。\r\n"
        "也可自行改選線上下載來源，讓安裝程式下載缺少的依賴。\r\n"
        "沒有安裝語音合成時，抽鬼牌和西洋棋的固定台詞錄音仍可使用。\r\n\r\n"
        "從 Beta.4 更新\r\n"
        "安裝器會檢查舊版安裝紀錄與載入器。若遇到檔案衝突，請保留提示內容並聯絡維護者。\r\n"
        "請勿手動混裝舊版 IL2CPP 載入器，也請勿刪除玩家資料或直接覆蓋其他 MOD。\r\n"
        "如需移除，請在 Windows「設定 → 應用程式」找到 Lilith AI MOD。\r\n\r\n"
        "简体中文 | 在 Steam 更新游戏，退出游戏和控制中心。只解压外层 ZIP，将 Main.zip 留在安装程序旁。\r\n"
        "运行以 -Setup.exe 结尾的文件，确认游戏目录。请勿混装旧加载器或删除玩家数据。\r\n"
        "升级无需卸载。保持语音开启并选择「完全离线」，离线依赖包留空。安装程序会自动升级完整且未修改的\r\n"
        "标准 Beta.4 语音环境，已有兼容的 v2 则直接沿用。首次离线安装语音或文件缺失、修改时，请将上方的\r\n"
        "v2 语音 ZIP 原样放在安装程序所在目录或上一级目录。也可自行选择在线下载来源。\r\n\r\n"
        "English | Update the game in Steam. Close the game and Control Center. Extract only the outer ZIP.\r\n"
        "Keep Main.zip next to the installer. Run the file ending in -Setup.exe and confirm the game folder.\r\n"
        "Keep player data and avoid mixing old loaders. To upgrade voice, leave the old installation in place.\r\n"
        "Keep voice enabled, select Offline only and leave the dependency ZIP blank. Setup automatically upgrades\r\n"
        "a complete, unmodified standard Beta.4 voice installation or reuses compatible v2 files.\r\n"
        "For first-time offline voice setup or missing or modified files, put the v2 voice ZIP listed above next to\r\n"
        "the installer or one folder above, unopened. You can also choose an online download source.\r\n\r\n"
        "日本語 | Steam でゲームを更新し、ゲームとコントロールセンターを終了してください。\r\n"
        "外側の ZIP だけを展開し、Main.zip と同じ場所にある -Setup.exe を実行してゲームの場所を確認します。\r\n"
        "旧ローダーの混在やプレイヤーデータの削除は避けてください。更新時にアンインストールは不要です。\r\n"
        "音声を有効にして「オフラインのみ」を選び、パッケージ欄を空にします。標準の Beta.4 音声環境が\r\n"
        "欠損や変更なく残っていれば自動更新され、互換性のある v2 はそのまま使えます。\r\n"
        "初回のオフライン導入時やファイルの不足・変更がある場合は、上記の v2 音声 ZIP を展開せずに\r\n"
        "インストーラーと同じフォルダーか一つ上の階層に置きます。オンラインの配布元も選択できます。\r\n"
    ).encode("utf-8-sig")


def copy_entry(archive, source, name, expected):
    info = zipfile.ZipInfo(name, (1980, 1, 1, 0, 0, 0))
    # Main.zip is already compressed. Recompressing it costs time without
    # improving the user's download or changing any verified product byte.
    info.compress_type = zipfile.ZIP_STORED
    checksum = hashlib.sha256()
    size = 0
    package.regular(source)
    with source.open("rb") as inp, archive.open(info, "w", force_zip64=True) as out:
        while data := inp.read(1024 * 1024):
            out.write(data)
            checksum.update(data)
            size += len(data)
    package.require(size == expected["bytes"] and checksum.hexdigest() == expected["sha256"],
                    "distribution_input_changed")


def build(setup_receipt, descriptor_path, main_path, output, notices=None):
    receipt_path = package.regular(setup_receipt)
    receipt = read_json(receipt_path)
    descriptor = read_json(descriptor_path)
    package.require(receipt.get("schemaVersion") == 1 and receipt.get("status") == "SetupBuiltNotInstalled"
                    and receipt.get("release") == package.RELEASE and receipt.get("version") == package.VERSION
                    and descriptor.get("schemaVersion") == 1 and descriptor.get("releaseName") == package.RELEASE
                    and descriptor.get("version") == package.VERSION, "distribution_release_mismatch")
    setup = identity(receipt.get("setup"))
    main = identity(descriptor.get("mainPackage"))
    dependency = identity(descriptor.get("voiceDependencies"))
    package.require(setup["fileName"] == package.RELEASE + "-Setup.exe"
                    and main["fileName"] == package.RELEASE + "-Main.zip"
                    and identity(receipt.get("mainPackage")) == main
                    and receipt.get("manifestSha256") == descriptor.get("manifestSha256")
                    and isinstance(descriptor.get("manifestSha256"), str)
                    and re.fullmatch(r"[a-fA-F0-9]{64}", descriptor["manifestSha256"]),
                    "distribution_receipt_mismatch")
    setup_path = verify_file(receipt_path.parent / setup["fileName"], setup)
    main_path = verify_file(main_path, main)
    output = package.regular(output)
    package.require(output.parent.is_dir() and not output.exists()
                    and output.name == package.RELEASE + ".zip", "distribution_output_must_be_new")
    prefix = package.RELEASE + "/"
    names = [prefix + setup["fileName"], prefix + main["fileName"], prefix + "安裝說明.txt"]
    extra = []
    if notices is not None:
        approved = read_json(Path(__file__).with_name("mono-notices.lock.json"))
        for name, pin in approved.items():
            package.safe_relative(name)
            package.require("/" not in name and name.endswith((".txt", ".md", "-source.zip")), "notice_name")
            expected = identity(dict(pin, fileName=name))
            extra.append((verify_file(notices / name, expected), prefix + "Notices/" + name, expected))
    with zipfile.ZipFile(output, "x", allowZip64=True) as archive:
        copy_entry(archive, setup_path, names[0], setup)
        copy_entry(archive, main_path, names[1], main)
        instructions = zipfile.ZipInfo(names[2], (1980, 1, 1, 0, 0, 0))
        instructions.compress_type = zipfile.ZIP_DEFLATED
        archive.writestr(instructions, instruction_text(setup["fileName"], main["fileName"], dependency["fileName"]))
        for source, name, expected in extra:
            copy_entry(archive, source, name, expected)
            names.append(name)
    with zipfile.ZipFile(output) as archive:
        package.require(archive.namelist() == names and len(archive.infolist()) == len(names),
                        "distribution_inventory")
    return {"schemaVersion": 1, "status": "DistributionBuiltNotPublished", "release": package.RELEASE,
            "fileName": output.name, "bytes": output.stat().st_size, "sha256": package.digest(output),
            "entries": names, "setup": setup, "mainPackage": main, "optionalDependencies": dependency}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("setup-receipt", "descriptor", "main", "output", "notices"):
        parser.add_argument("--" + name, type=Path, required=True)
    args = parser.parse_args(argv)
    # Keep redirected receipts portable across Windows console code pages.
    print(json.dumps(build(args.setup_receipt, args.descriptor, args.main, args.output, args.notices), ensure_ascii=True))


if __name__ == "__main__":
    try:
        main()
    except (package.PackageError, KeyError, TypeError) as error:
        code = str(error) if isinstance(error, package.PackageError) else "metadata_invalid"
        print(json.dumps({"status": "Rejected", "code": code}))
        raise SystemExit(2) from None
