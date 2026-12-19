# Lilith AI MOD · 1.0.0 Beta.5 · Windows x64 · Mono

[繁體中文安裝教學](INSTALLATION.md) · [简体中文升级说明](../README_简体中文.md) · [English instructions](INSTALLATION_EN.md) · [日本語の手順](INSTALLATION_JA.md)

**下載 Beta.5 / Downloads** · [Google Drive](https://drive.google.com/drive/folders/10LsNTg5AIGjKjpfxn6LY58ZaDf69QMbN) · [百度网盘 / Baidu Netdisk](https://pan.baidu.com/s/1DaAUAaOftR5h9uUlhCZR6A?pwd=6666) (提取码 / code `6666`)

Google 雲端硬碟的主包為單一 ZIP。百度主包請將 `.001` 和 `.002` 都下載到同一個資料夾，用 7-Zip 解壓縮 `.001`。[Windows 解壓縮步驟](#baidu-split)

| 檔案 / File | 位元組 / Bytes | SHA-256 |
| --- | ---: | --- |
| `Lilith-AI-Mod-1.0.0-Beta.5.zip` | 4,788,310,186 | `8ff59ef4faefd866f3a18a3a34f8b99ed4a1b90139a16f3943ba4b73f00ad6f7` |
| `LilithDependencies-voice-cu128-prebuilt-20261219.zip` | 3,568,907,593 | `3a3a43fed4c6fa33e5c00253c7a9b042b9578855e55d2a525b3c51e9aa21bd6b` |

**繁體中文**　已完整安裝標準 Beta.4 語音的玩家只需第一個檔案。解壓縮外層後，請確認安裝器檔案版本為 **1.0.0.10**。較早的 1.0.0.9 主包同名，但沒有離線轉換功能。

**简体中文**　标准 Beta.4 语音环境完整的用户只需要第一个文件。解压外层后，请确认安装程序的文件版本为 **1.0.0.10**。较早的 1.0.0.9 主包同名，无法离线转换。

**English**　If the standard Beta.4 voice environment is installed and intact, you only need the first file. Check that the extracted installer has file version **1.0.0.10**. The older 1.0.0.9 package has the same name and lacks offline conversion.

**日本語**　標準の Beta.4 音声環境が完全な状態でインストールされていれば、必要なのは表の一つ目のファイルだけです。展開後、インストーラーのファイルバージョンが **1.0.0.10** であることを確認してください。同名の旧版 1.0.0.9 はオフライン変換に対応していません。

<a name="baidu-split"></a>

## 百度主包分卷 / Baidu split ZIP / 百度版の分割ファイル

| 分卷 / Part | 位元組 / Bytes |
| --- | ---: |
| `Lilith-AI-Mod-1.0.0-Beta.5.zip.001` | 3,221,225,472 |
| `Lilith-AI-Mod-1.0.0-Beta.5.zip.002` | 1,567,084,714 |

**繁體中文**　兩個分卷請保留原檔名，放在同一個資料夾。用 **7-Zip 解壓縮 `.001`** 就會自動讀取 `.002`。語音包是獨立 ZIP，無須合併。若沒有 7-Zip，請在該資料夾的檔案總管位址列輸入 `cmd`，按 Enter，再依序執行下方兩行指令。確認合併後的 SHA-256 與上方主包相符，再解壓縮合併好的 ZIP。

**简体中文**　两个分卷请保留原文件名，放在同一文件夹。用 **7-Zip 解压 `.001`** 就会自动读取 `.002`。语音包是独立 ZIP，无需合并。如果没有 7-Zip，在该文件夹的资源管理器地址栏输入 `cmd`，按回车，再依次执行下方两行命令。确认合并后的 SHA-256 与上方主包一致，再解压合并好的 ZIP。

**English**　Keep both parts in one folder with their original names. **Extract `.001` with 7-Zip** and it will read `.002` automatically. The voice ZIP is separate. Without 7-Zip, open that folder in File Explorer, type `cmd` in the address bar, press Enter and run the two commands below in order. Extract the combined ZIP only if its SHA-256 matches the main ZIP in the first table.

**日本語**　両方のファイルを元の名前のまま同じフォルダーに保存してください。**7-Zip で `.001` を展開**すると `.002` も自動的に読み込まれます。音声 ZIP は結合不要です。7-Zip がない場合は、そのフォルダーをエクスプローラーで開き、アドレスバーに `cmd` と入力して Enter を押し、次の 2 行を順に実行します。結合した ZIP の SHA-256 が最初の表の本体と一致することを確認してから展開してください。

```bat
copy /b Lilith-AI-Mod-1.0.0-Beta.5.zip.001+Lilith-AI-Mod-1.0.0-Beta.5.zip.002 Lilith-AI-Mod-1.0.0-Beta.5.zip
certutil -hashfile Lilith-AI-Mod-1.0.0-Beta.5.zip SHA256
```

## 主包內容 / Inside the main ZIP

| 檔案 / File | SHA-256 |
| --- | --- |
| `Lilith-AI-Mod-1.0.0-Beta.5-Setup.exe` | `0f3c191f17521b6009e9071549e8db8aa380d3cd7a47c0eeb142f8f632dc9312` |
| `Lilith-AI-Mod-1.0.0-Beta.5-Main.zip` | `9ca89e58739f73dacbad70a7fc4a7096ad38749f771409e22abb75c3816a6981` |

## 核對主包 / Verify the main ZIP in PowerShell

```powershell
Get-FileHash -LiteralPath '.\Lilith-AI-Mod-1.0.0-Beta.5.zip' -Algorithm SHA256
```
