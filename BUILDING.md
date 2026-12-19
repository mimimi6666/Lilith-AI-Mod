# Building this public source snapshot

**Beta.5 for Mono** targets the Windows x64 Steam game, build `27493526` (Unity `2021.3.45f2c1`). The repository includes the source for installer **1.0.0.10**. Players with a standard Beta.4 installation can [upgrade in place](docs/INSTALLATION_EN.md) using the [Beta.5 main package](docs/BETA5.md). Running the old IL2CPP installer on Mono can crash the game.

## Choose a build

| Goal | Instructions |
| --- | --- |
| Build the Mono game plugins and preloader | Follow the [Mono build guide](src/LilithMono/README.md). Use a clean BepInEx 5.4.23.6 x64 extraction and the matching local game and Unity references. |
| Check window and floor geometry without the game | Run the [PowerShell regression checks](tests/LilithMonoChecks/README.md). |
| Build the desktop applications without game references | Run `pwsh -NoProfile -File ./scripts/build-public.ps1 -SkipGamePlugins`. |
| Build or test the Beta.5 installer | See [Installer builds and offline voice upgrades](#installer-builds-and-offline-voice-upgrades). |
| Work on the previous IL2CPP player | Use the legacy build instructions below with compatible IL2CPP references. |

The game handles cross-monitor dragging and each display's floor. The MOD adds one-way window tops, movement with the window and momentum on release. With cross-screen dragging enabled, the MOD clips visible window tops to the actual monitors, including staggered layouts. With it off, the MOD uses the base monitor.

The update also adjusts the F10 history viewport, the chess board and menu updates, and local connection shutdown. The Mono build uses the shared game source with `LILITH_MONO` defined. Temporary references and projected sources stay in the specified output folder. Keep that folder private.

## What is included

- `src/LilithControlCenter`: the independent Windows Control Center.
- `src/LilithRuntime`, its contracts, provider bridge and shared configuration: local service, game conversation bridge, model routing and profile integration.
- `src/LilithTextInjector`: game integration, Old Maid and chess, dialogue, display languages and character interactions.
- `src/LilithMono`: the Mono build, loader bindings and game compatibility checks.
- `src/LilithMonoChess`: the [chess rules port](src/LilithMonoChess/README.md) and the accompanying MIT licenses.
- `src/LilithCursorGuard`: the local fullscreen cursor guard derived from SmallYuanSY's MIT-licensed project. Its original license is retained and embedded during compilation.
- `src/LilithLocalSceneCapture` and `src/LilithVoiceHost`: local scene capture and the voice host.
- `packaging/hermes/patches`: all **164** ordered changes pinned by the accompanying upstream lock. Hermes upstream is commit `3c5fd918e3e2537cd74f4f88c990c5de5cbd9f63`, package version `0.20.1`.
- Three small CC0 Kenney sound-effect samples needed to compile the game plugin. Their provenance, conversion details and license are in `src/LilithTextInjector/Assets/Audio`.

`src/LilithRuntime/Assets/PlayerSave` contains the implementation of save handling, not a player's save data. The identity packages are shipped application defaults. Runtime authority manifests contain dependency names, lengths and hashes, not executable payloads or credentials.

## Requirements

Use Windows and the .NET SDK specified by `global.json` (8.0.423, with compatible patch roll-forward). The projects use .NET 6, .NET 8 and .NET Framework 4.7.2 reference assemblies. NuGet restore may need network access. Use 64-bit PowerShell 7.4 or later for the Mono scripts.

## Legacy IL2CPP build

The two game plugins additionally need a legitimate local game installation and its **matching** BepInEx 6 IL2CPP core and generated game interop assemblies. Those game binaries are not included here. Copy `config/examples/local.paths.props.example` to `local.paths.props` beside this document, then set `LILITH_BEPINEX_CORE_DIR` and `LILITH_INTEROP_DIR` for your own installation. Keep that machine-specific file untracked. Alternatively, set `LILITH_LOCAL_PATHS_FILE` to your own MSBuild properties file.

The public snapshot uses repository-relative resource paths. It does not require the author's `local` directory. The two reference policy JSON resources originally kept with internal development candidates are now under `src/LilithRuntimeContracts/Assets`; their contents and embedded resource names are unchanged.

### Compile the desktop apps and legacy plugins

From this directory:

```powershell
pwsh -NoProfile -File ./scripts/build-public.ps1 -SkipGamePlugins
```

After supplying the legacy IL2CPP game references, omit the switch to include both legacy plugins:

```powershell
pwsh -NoProfile -File ./scripts/build-public.ps1
```

These commands invoke ordinary `dotnet build`; they do not install, deploy, start the game, copy files into Steam, modify player data, or assemble a complete release. Individual projects may also be built directly. The private workspace solution and its deployment/evidence projects are deliberately not copied into this public snapshot.

## Check the Mono port

From the repository root, run the following commands. The second chess run requires the Unity Mono executable from the Editor installation. The two chess targets should report 11,641 positions with the same digest.

~~~powershell
pwsh -NoProfile -NonInteractive -File ./tests/LilithMonoChecks/Test-Physics.ps1
dotnet build ./tests/LilithMonoChessChecks/LilithMonoChessChecks.csproj -c Release
dotnet ./tests/LilithMonoChessChecks/bin/Release/net8.0/LilithMonoChessChecks.dll
$mono = Read-Host 'Full path to Unity MonoBleedingEdge/bin/mono-bdwgc.exe'
& $mono ./tests/LilithMonoChessChecks/bin/Release/net472/LilithMonoChessChecks.exe
~~~

The [geometry checks](tests/LilithMonoChecks/README.md) exercise the plugin's coordinate and clipping logic. A separate in-game check is needed for dragging, actual window collisions and release momentum. The Mono build checks game assembly identities and bindings. If the game changes, inspect the differences before updating those checks.

## Installer builds and offline voice upgrades

On Windows x64, build the WPF preview with `dotnet build packaging/setup/LilithSetup.csproj -c Release`. The preview cannot install anything. The [setup guide](packaging/setup/README.md) covers the test projects, rendering the UI, building the full executable and packaging the two downloads.

For a release build, supply the [verified main package and descriptor](packaging/full/README.md) and the matching v2 dependency ZIP. The setup build embeds the v2 inventory and four small replacement files. The full dependency ZIP stays separate. The public project was rebuilt with the approved inputs and produced the same [installer SHA-256](docs/BETA5.md) as the tested build.

[VoiceDependencyUpgrade.cs](packaging/setup/VoiceDependencyUpgrade.cs) reads a compatible installed Beta.4 environment when voice is enabled and the dependency ZIP field is blank. Setup checks file sizes and hashes against the v2 inventory and stages a fresh environment before replacing any installed files. The original interpreter is not run during conversion. A subsequent update can reuse the installed v2 environment.

## Hermes source and release limitations

The Hermes lock records the upstream commit, the exact order and SHA-256 of all patches, and expected patched-file identities. A developer may obtain that upstream revision separately and inspect or apply the patches in listed order. The upstream MIT license is included as `packaging/legal/licenses/Hermes-MIT.txt`.

Only the original developer-machine `sourcePath` and `venvPath` fields were removed from the public copy of `HermesUpstream.lock.json`. Patch bytes and their hashes were not changed. Fictional Windows paths in upstream patch test cases are test fixtures, not the author's paths or player files.

Rebuilding the complete distribution from a source download alone requires additional inputs. The internal portable-component builder still targets an older schema (105), whereas this release's source lock is schema 164. That old builder is omitted. Rebuilding the sealed runtime requires reconstructing and checking the pinned Python dependencies, generated manifests and component authority. Original game binaries, packaged tools, model weights, generated voice recordings and game art remain external.

The checked-in runtime authority manifest matches the reviewed distribution components. A differently rebuilt Hermes component cannot simply replace those components without the corresponding authority generation and verification. Do not weaken the runtime checks to make an unrelated build start.

The Mono plugins and preloader were compiled from this public source on the development machine and compared with the tested local build. The checks cover these components only. No full clean-machine installer test was performed for this snapshot.

## Licensing and attribution

See `packaging/legal/THIRD_PARTY_NOTICES.md`, the original notices alongside resources, and the upstream license texts. In particular, the CursorGuard integration credits [SmallYuanSY/LilithCursorGuard](https://github.com/SmallYuanSY/LilithCursorGuard). The separately distributed chess engine is Stockfish 16 (GPL-3.0); its matching source, network file and licenses accompany the game distribution as described in `packaging/legal/CHESS-NOTICES.txt`.

This snapshot does not assign a new license to existing first-party code or to game/voice artwork. Software dependency licenses do not automatically license character art, recordings, model weights or other content. Existing project licensing and individual third-party terms continue to apply.

## Files intentionally omitted

Player saves, conversation histories, API keys, runtime settings, private logs, internal audit/handoff reports, local machine configuration, installation backups, historical candidate trees, compiler outputs, Python bytecode, third-party runtime binaries, training materials, and release archives are excluded. The full private test/evidence tree is also omitted rather than publishing machine-bound or historical operational records as a public test suite.
