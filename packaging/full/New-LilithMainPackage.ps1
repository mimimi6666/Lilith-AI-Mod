#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $RepositoryRoot,
    [Parameter(Mandatory = $true)][string] $DotNetExecutable,
    [Parameter(Mandatory = $true)][string] $PythonExecutable,
    [Parameter(Mandatory = $true)][string] $ComponentsRoot,
    [Parameter(Mandatory = $true)][string] $LoaderRoot,
    [Parameter(Mandatory = $true)][string] $VoiceMaterialsRoot,
    [Parameter(Mandatory = $true)][string] $OutputRoot,
    [Parameter(Mandatory = $true)][string] $ToolsRoot,
    [Parameter(Mandatory = $true)][string] $LocalSceneAssetsRoot,
    [Parameter(Mandatory = $true)][string] $GameAssetsRoot,
    [Parameter(Mandatory = $true)][string] $VoiceDependenciesDescriptor,
    [Parameter(Mandatory = $true)][string] $VoiceSplitManifestSha256,
    [Parameter(Mandatory = $true)][string] $MsvcRuntimeRoot
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-RegularPath([string] $Path, [bool] $MustExist) {
    if (-not [System.IO.Path]::IsPathRooted($Path) -or $Path.StartsWith('\\')) {
        throw 'All package inputs and outputs must be absolute local paths.'
    }
    $full = [System.IO.Path]::GetFullPath($Path)
    if ($MustExist -and -not (Test-Path -LiteralPath $full)) { throw 'A required input is missing.' }
    $cursor = $full
    while ($cursor) {
        if (Test-Path -LiteralPath $cursor) {
            if (((Get-Item -LiteralPath $cursor -Force).Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Package paths cannot cross reparse points.'
            }
        }
        $cursor = [System.IO.Path]::GetDirectoryName($cursor)
    }
    return $full
}

$repository = Assert-RegularPath $RepositoryRoot $true
[xml]$setupProject = Get-Content -LiteralPath (Join-Path $repository 'packaging/setup/LilithSetup.csproj') -Raw
$releaseName = ([string]$setupProject.Project.PropertyGroup.LilithReleaseName).Replace('$(Version)', [string]$setupProject.Project.PropertyGroup.Version)
$dotnet = Assert-RegularPath $DotNetExecutable $true
$python = Assert-RegularPath $PythonExecutable $true
$components = Assert-RegularPath $ComponentsRoot $true
$loader = Assert-RegularPath $LoaderRoot $true
$materials = Assert-RegularPath $VoiceMaterialsRoot $true
$gameAssets = Assert-RegularPath $GameAssetsRoot $true
$output = Assert-RegularPath $OutputRoot $false
if (Test-Path -LiteralPath $output) { throw 'OutputRoot must be new.' }
if (-not (Test-Path -LiteralPath ([System.IO.Path]::GetDirectoryName($output)) -PathType Container)) {
    throw 'OutputRoot parent must already exist.'
}
foreach ($inputRoot in @($repository, $components, $loader, $materials, $gameAssets)) {
    if ($output.StartsWith($inputRoot.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Build output must be separate from input trees and the repository.'
    }
}
[System.IO.Directory]::CreateDirectory($output) | Out-Null
$projects = [ordered]@{
    'runtime' = 'src/LilithRuntime/LilithRuntime.csproj'
    'control-center' = 'src/LilithControlCenter/LilithControlCenter.csproj'
    'voice-host' = 'src/LilithVoiceHost/LilithVoiceHost.csproj'
    'local-scene-capture' = 'src/LilithLocalSceneCapture/LilithLocalSceneCapture.csproj'
}
Push-Location $repository
try {
    # LoaderRoot is the reviewed Mono candidate overlay. Re-publishing the
    # original project here would silently put the IL2CPP plugin back.
    $monoAssets = Join-Path $output 'mono-game-assets'
    & $python -I -B -X utf8 (Join-Path $repository 'packaging/full/stage_mono_assets.py') --source $gameAssets --destination $monoAssets
    if ($LASTEXITCODE -ne 0) { throw 'The pinned Mono game assets could not be prepared.' }
    $speechOutput = Join-Path $output 'speech-recognition/v3-win-x64-cp311-hermes-0.20.1'
    & $python -I -B (Join-Path $repository 'packaging/full/sanitize_stt.py') `
        --source (Join-Path $components 'voice/v1-win-x64-cp311-hermes-0.20.1') --destination $speechOutput `
        --msvc-runtime (Assert-RegularPath $MsvcRuntimeRoot $true)
    if ($LASTEXITCODE -ne 0) { throw 'The pinned speech input could not be sanitized.' }
    foreach ($name in $projects.Keys) {
        $publish = @('publish', (Join-Path $repository $projects[$name]), '-c', 'Release',
            '--disable-build-servers', '-p:DebugType=None', '-p:DebugSymbols=false', '-o', (Join-Path $output $name))
        if ($name -in @('runtime', 'control-center', 'local-scene-capture')) {
            $publish += @('-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=false')
        }
        & $dotnet @publish
        if ($LASTEXITCODE -ne 0) { throw "The $name publish failed." }
    }
    $builder = @('-I', '-B', (Join-Path $repository 'packaging/full/build_main.py'),
        '--powershell-executable', (Join-Path $PSHOME 'pwsh.exe'),
        '--repository', $repository, '--runtime', (Join-Path $output 'runtime'),
        '--control-center', (Join-Path $output 'control-center'), '--plugin', (Join-Path $loader 'BepInEx/plugins'),
        '--voice-host', (Join-Path $output 'voice-host'), '--components', $components, '--loader', $loader,
        '--speech-recognition', $speechOutput, '--mono',
        '--voice-materials', $materials, '--output', (Join-Path $output ($releaseName + '-Main.zip')),
        '--voice-split-sha256', $VoiceSplitManifestSha256, '--voice-dependencies-descriptor', (Assert-RegularPath $VoiceDependenciesDescriptor $true),
        '--tools', (Assert-RegularPath $ToolsRoot $true), '--local-scene-assets', (Assert-RegularPath $LocalSceneAssetsRoot $true),
        '--game-assets', $monoAssets, '--local-scene-capture', (Join-Path $output 'local-scene-capture'),
        '--descriptor', (Join-Path $output 'release-descriptor.json'), '--private-prefix', $repository,
        '--private-prefix', ([System.IO.Path]::GetDirectoryName($repository)))
    $userProfile = [System.Environment]::GetFolderPath([System.Environment+SpecialFolder]::UserProfile)
    if ($userProfile) { $builder += @('--private-prefix', $userProfile) }
    & $python @builder
    if ($LASTEXITCODE -ne 0) { throw 'The full main package was rejected; descriptor was not published.' }
}
finally { Pop-Location }
