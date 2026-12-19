# Building the Lilith Mono plugins

This builds the Windows x64 game plugins and preloader for Steam build `27493526` (Unity `2021.3.45f2c1`). For the Control Center and Runtime, see [BUILDING.md](../../BUILDING.md).

## Prerequisites

Use 64-bit PowerShell 7.4 or later and the [.NET SDK selected by this checkout](../../global.json). Prepare three local inputs.

| Parameter | Directory |
| --- | --- |
| `-GameRoot` | The matching game installation containing `Lilith.exe`, `UnityPlayer.dll` and `Lilith_Data/Managed`. |
| `-LoaderRoot` | A clean extraction of [BepInEx 5.4.23.6 for Windows x64](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.6) containing `BepInEx/core`. |
| `-MonoLib` | The Unity Editor's `Editor/Data/MonoBleedingEdge/lib/mono/unityjit-win32` folder, including `Facades`. The development setup used Editor `6000.3.2f1`. The build takes `mscorlib.dll` from the game. |

## Build

From the repository root, run the following in PowerShell. Enter paths without surrounding quotes. The locked NuGet restore may require network access. Each invocation uses a fresh output folder.

~~~powershell
$game = Read-Host 'Game directory'
$loader = Read-Host 'Extracted BepInEx directory'
$libs = Read-Host 'Unity unityjit-win32 directory'
$output = Join-Path $PWD "artifacts/mono-$([guid]::NewGuid().ToString('N'))"
$dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
& $dotnet restore .\src\LilithMono\Dependencies.csproj --locked-mode
if ($LASTEXITCODE) { throw 'Dependency restore failed.' }
pwsh -NoProfile -File .\src\LilithMono\Build-Mono.ps1 -GameRoot $game -LoaderRoot $loader -MonoLib $libs -OutputRoot $output -DotNet $dotnet
if ($LASTEXITCODE) { throw 'Mono build failed.' }
$output
~~~

Use `-DotNet` to select a specific host or omit it to use `dotnet.exe` on PATH. The build script uses `--no-restore`. Pass `-SkipDependencyBuild` only when the matching Release dependencies, including [the Mono chess library](../LilithMonoChess/README.md), have already been built.

## Check the result

A successful build runs `UnityPort/Test-UnityBindings.ps1` and produces `plugins/LilithTextInjector.dll`, `plugins/LilithCursorGuard.dll`, their managed dependencies and `patchers/LilithBindings.dll`. The check reads the compiled output and game metadata without starting the game. A game or Unity version mismatch stops the build pending review.

Keep the output directory local. It contains generated source, reference copies of game assemblies and logs. The build leaves the game installation untouched. A complete installation also requires the matching loader setup, runtime libraries, minigame assets and a bridge trust manifest matching the installed game and plugin.
