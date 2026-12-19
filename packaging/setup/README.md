# Lilith graphical setup

**Lilith-AI-Mod-1.0.0-Beta.5** uses a Windows x64 self-contained WPF setup,
file version 1.0.0.10. The installer follows the Windows UI language for
Traditional Chinese, Simplified Chinese, Japanese and English fallback.

## Distribution and installation

Extract the outer ZIP. Leave the main ZIP compressed beside the setup EXE.
Keep the installation notes and the Notices folder with the distribution.
For a standard Beta.4 upgrade, keep the installation in place. Close the game
and Control Center, select the existing game directory, enable voice, choose
Offline only and leave the dependency archive blank. Setup verifies and copies
26,797 files from the installed v1 environment into a fresh staging directory.
Four replacement files and the inventory come from the new setup. The Mono
main package provides the shared media tools. Setup verifies the staged files
before replacement. A compatible installed v2 environment can be reused.

For first-time offline synthesis or when conversion cannot validate the source,
place LilithDependencies-voice-cu128-prebuilt-20261219.zip beside the EXE or in
the immediate parent folder, without extracting it. Online acquisition remains
an explicit option. A v1 archive by itself cannot replace an installed v1 tree.
Old Maid and chess use their own fixed recordings in a core-only install.

The installer checks the actual game binaries against six Mono player pins.
It verifies the sealed main inventory and stages the installed game copy of
mscorlib.dll locally. The patcher is owned by Lilith. Shared loader files
remain on uninstall. A known Beta.4 fast-install receipt and byte matches
permit retiring obsolete IL2CPP loader files. Changed or unrecognized loader
DLLs block that migration. The reviewed development profile can stay in
place if its complete set of extra libraries still matches. Setup never
claims those additional files.

All installation exercises require `--unity-player-fixture` pointing to
UnityPlayer.dll in a supported player folder. They copy the six checked
inputs to a new private fixture and never target the supplied game for
installation. Keep this test data outside the distributable.

The full installer has two steps: Installation options → Installation progress.
One Start installation action prepares dependencies and installs the MOD.
Download-source and archive choices appear directly on the options page.
At startup it reads Steam's local registry/library metadata and validates game
folders across libraries. A sole match fills an empty path; multiple matches
require an explicit selection. Manual paths are preserved and folder browsing
remains available. Discovery performs no disk-wide scan or game/registry writes;
preview, rendering and direct-uninstall modes do not probe the machine.
New and existing installations use the same scoped replacement flow; there is
no old-version backup prompt or requirement to uninstall first. Preparation
retains existing program files until the replacement phase.
Offline only is the default: compatible installed dependencies or a local archive
are used without downloading. Tsinghua TUNA, official and automatic sources remain
available when the user selects online acquisition. GPU artifacts retain
their actual pinned official source. Mirrors are not used to recover missing
Lilith voice models: those always belong to the main archive. Original-game
Chinese recordings remain in the game.

Setup validates the selected stopped game and the embedded release inventory,
verifies extracted payload bytes, then prepares inputs in an isolated work area.
Compatible large components are reused. Voice preparation uses the bundled
interpreter and exact dependency locks. Installation creates destination-specific
game trust and Python bindings, with a short voice readiness check. Optional
readiness or Windows registration failures are reported without undoing a
successful core installation. It does not copy
the developer's profiles, conversations, settings, API keys or private keys.

Replacement removes only the fixed Lilith program roots and owned plugin files,
preserving admitted reusable components, then moves prepared component trees
into place on the same volume. Destination, link, write and deletion-scope
checks remain. No previous MOD version is retained. If replacement is
interrupted, rerun setup to repair it; there is no old-version rollback.

Beta.5 also owns the exact plugin-relative `OldMaidCards`, `LilithChess` and
`MiniGameVoice` asset directories. They are replaced as complete component
directories, recorded for interrupted-install recovery and removed on uninstall.
The generic `ChessLibrary.dll` and `Ardalis.SmartEnum.dll` dependencies are shared:
matching bytes are reused. Outside a verified Beta.4 migration conflicts stop program
replacement, and uninstall leaves them in place like the shared NAudio libraries.
These additions do not grant ownership of the whole plugins directory.

Updates and uninstall preserve shared BepInEx/core, loader and shared dependency
files, other MODs, external Python/cache/drivers, independent player profiles,
product-root player data and manually renamed backup folders. The installer
does not clear the whole BepInEx directory. New-format installation receipts
support direct updates and dependency reuse. Uninstall removes the registered
Lilith program components and its Windows registration, without restoring an
old MOD version. Compatibility recovery for interrupted older installers remains
available separately; it does not make their retained-backup workflow the new
installation default.

## Full setup build

First create the verified main archive and descriptor using
[`packaging/full`](../full/README.md). The descriptor is an explicit build input;
the setup embeds it as `LilithSetup.Release.json`. Without a descriptor, a
direct project publish remains a non-installing `SetupPreview` artifact.

Use the configured SDK and a **new** external output directory:

```powershell
.\packaging\setup\Build-LilithSetup.ps1 `
    -DotNetExecutable <absolute-path-to-configured-dotnet.exe> `
    -ReleaseDescriptor <absolute-path-to-release-descriptor.json> `
    -OutputRoot <new-absolute-output-directory>
```

The wrapper requires the main ZIP beside either the descriptor or the output
directory. It checks the actual length/SHA256, the embedded main manifest and
the project release/version before publishing. For a full build the publisher
must also supply the reviewed v2 dependency ZIP in one of those locations.
The wrapper checks it and embeds five entries for offline conversion. The
complete v2 ZIP stays separate. Input validation with -ValidateOnly can run
without the ZIP and reports its absence.
The output parent must already exist; output is never overwritten. Descriptor
and archive handles deny writes/deletion during the build. A path-free build
receipt is written only after the expected full setup executable is produced.
The wrapper performs no install, upload, game launch or service restart.
Unknown or duplicate descriptor fields are rejected before embedding; build
paths containing MSBuild property metacharacters are rejected.

Add `-ValidateOnly` to perform all available input checks without publishing or
creating the output directory. The wrapper freezes the already verified
descriptor into the new output before MSBuild embeds it. Distribute the setup
EXE and main ZIP through the outer distribution builder below;
`setup-build-receipt.json` is local build evidence.

## Create the two-download distribution

After freezing and testing the actual full setup build, use the configured
Python interpreter to create a **new** outer main ZIP:

```powershell
python -I -B packaging/setup/build_distribution.py `
    --setup-receipt <absolute-path-to-setup-build-receipt.json> `
    --descriptor <absolute-path-to-release-descriptor.json> `
    --main <absolute-path-to-Lilith-AI-Mod-1.0.0-Beta.5-Main.zip> `
    --notices <approved-notices-directory> `
    --output <new-absolute-path-to-Lilith-AI-Mod-1.0.0-Beta.5.zip>
```

The final setup executable must be beside its build receipt. The builder
verifies its identity, the main identity and agreement between the receipt and
descriptor. The outer archive contains setup, main, installation notes and
the notices listed in mono-notices.lock.json. The already compressed main ZIP is stored without redundant compression. No build
descriptor, debug files, test output or private paths are copied. Source bytes
are verified again while entering the archive. The existing optional dependency
ZIP is distributed separately and is neither renamed nor rebuilt by this step.

## Verification and evidence

```powershell
dotnet run --project tests/LilithSetupChecks/LilithSetupChecks.csproj -c Release
dotnet run --project tests/LilithSetupIntegrationChecks/LilithSetupIntegrationChecks.csproj -c Release
dotnet run --project tests/LilithFastSetupChecks/LilithFastSetupChecks.csproj -c Release
dotnet run --project tests/LilithLegacyChecks/LilithLegacyChecks.csproj -c Release
dotnet run --project tests/LilithGameDiscoveryChecks/LilithGameDiscoveryChecks.csproj -c Release
python -B -X utf8 -m unittest discover -s tests/packaging -p "test_*.py"
```

Run these checks from the repository root on Windows x64 with the configured
.NET SDK, PowerShell 7 and Python 3.11. Some checks require optional local
inputs and report a skip when unavailable. The install exercises below
require a release build. For the published file identities, see
[Beta.5 checksums](../../docs/BETA5.md).

`--render-preview <new-local-directory>` renders actual WPF views and exercises
presentation without capturing the user's desktop. `--language zh-TW|zh-CN|ja|en`
selects a diagnostic locale without changing Windows settings. The diagnostic
mode exercises preview navigation even in an installer build, preventing an
image-generation run from installing. `--verify-package <local-dependency-zip>`
adds real pinned dependency verification/cancellation evidence. Its output
parent must exist; generated evidence never overwrites an existing directory.

Full builds additionally support `--render-installer <new-local-directory>
--language <locale>` for actual full-mode WPF layout/state evidence without
deployment. `--exercise-install <new-local-directory> --main-package <zip>
--dependencies <zip-or-none> --unity-player-fixture <path-to-UnityPlayer.dll>` creates only a synthetic game fixture under that
new directory, runs prepare/install/isolated Runtime smoke/removal, and writes
a bounded receipt. It never accepts an existing game target or registers the
fixture with Windows. `none` tests the core-only choice; real voice preparation
checks fixed distributions/imports, not game-level playback acceptance.

Use `--exercise-beta4` in place of `--exercise-install` with the Beta.5 main
package and a Beta.4 prebuilt voice ZIP next to the matching Beta.4 main ZIP.
This seeds an isolated installation with the old loader and voice environment.
The actual upgrade receives no dependency archive and uses offline mode. The
exercise checks conversion, reuse on a second install and uninstall behavior.

Beta.5's opt-in exercise also hashes all installed mini-game asset and shared
game-library files against the prepared inventory after install and update. It
requires the three owned asset roots to be absent after removal and both shared
DLLs to retain their expected bytes. Legacy exercises seed obsolete assets in
those roots and require their removal. These are release diagnostics, not extra
verification added to normal player installation, and do not launch a game or
play a recording.

`--exercise-legacy <new-local-directory> --main-package <zip> --dependencies
<zip-or-none>` additionally seeds a synthetic legacy installation and checks
replacement, dependency reuse on a second install, removal and preserved player
fixtures. It requires that no old-version backup be created. Voice fixtures
include generated Python/GPT-SoVITS/config/log files with the old VoiceHost
already absent. This mode accepts only a **new evidence directory**, creates its
own fake game beneath it and never accepts a live or existing game target. It
does not register the fixture with Windows. Use `none` for the core fixture; a
matching dependency ZIP exercises voice preparation. `online` is also supported
as an explicit diagnostic choice and downloads pinned dependencies. A generated
receipt records only the checks actually completed; passing this fixture does
not establish recipient game or listening acceptance.

`--exercise-legacy-dependencies` uses an older wheel archive for the first
offline installation, then removes fixture component markers and updates
without an archive. It checks compatible installed dependencies are reused and
rejects missing native dependencies, wrong package versions and broken imports.

The dedicated historical legacy checks cover cancellation, long paths, actual interrupted
child-process recovery, changed files, junctions and hostile journals in fresh
test fixtures. They default to the OS temporary directory; set
`LILITH_LEGACY_TEST_ROOT` to an isolated test parent to choose another drive.

The Beta.5 upgrade exercise passed with the standard Beta.4 prebuilt
environment. The first upgrade converted it offline, and the second install
reused v2. Both voice and local scene imports passed. The isolated checks
do not cover every player configuration or in-game playback.
