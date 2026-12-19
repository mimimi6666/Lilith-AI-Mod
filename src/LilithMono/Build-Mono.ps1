#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GameRoot,
    [Parameter(Mandatory)][string]$LoaderRoot,
    [Parameter(Mandatory)][string]$MonoLib,
    [Parameter(Mandatory)][string]$OutputRoot,
    [string]$DotNet,
    [Alias('SkipRestore')][switch]$SkipDependencyBuild
)
$ErrorActionPreference='Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Use 64-bit PowerShell 7.4+ on Windows.' }
$checkout=(Resolve-Path -LiteralPath "$PSScriptRoot\..\..").ProviderPath
$GameRoot=(Resolve-Path -LiteralPath $GameRoot).ProviderPath
$LoaderRoot=(Resolve-Path -LiteralPath $LoaderRoot).ProviderPath
$MonoLib=(Resolve-Path -LiteralPath $MonoLib).ProviderPath
$build=[IO.Path]::GetFullPath($OutputRoot, (Get-Location).ProviderPath)
foreach ($root in $GameRoot,$LoaderRoot,$MonoLib,"$checkout\src") {
    $parent=[IO.Path]::TrimEndingDirectorySeparator($root)
    if ($build -eq $parent -or $build.StartsWith("$parent\",[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose a separate output folder outside the game, loader, Mono and source trees.'
    }
}
if (Test-Path -LiteralPath $build) {
    $output=Get-Item -LiteralPath $build -Force
    if (!$output.PSIsContainer -or ($output.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $build -Force | Select-Object -First 1)) {
        throw 'OutputRoot must be a new or empty directory, not a link.'
    }
}
$game=(Resolve-Path -LiteralPath "$GameRoot\Lilith_Data\Managed").ProviderPath
if ((Get-FileHash -LiteralPath "$game\Assembly-CSharp.dll").Hash -ne '6674A8C2B65363CEC86856E6E7390F6CDAEBEF6FC8FF41E7FE8301E3243B6209' -or
    (Get-FileHash -LiteralPath "$game\spine-unity.dll").Hash -ne '4B10CB5A38DB440CCDEDA1EABB0ECB03F66D2FCC042CBE0E3DB3788FA5F4931C') { throw 'Game updated. Review the game bindings before building.' }
$core=(Resolve-Path -LiteralPath "$LoaderRoot\BepInEx\core").ProviderPath
$facades=(Resolve-Path -LiteralPath "$MonoLib\Facades").ProviderPath
if ((Split-Path $MonoLib -Leaf) -ne 'unityjit-win32') { throw 'Use the Windows Unity player Mono assemblies (unityjit-win32).' }
$original=(Resolve-Path -LiteralPath "$PSScriptRoot\..\LilithTextInjector").ProviderPath
$deps="$PSScriptRoot\bin\Release\net472"
if ($DotNet) { $DotNet=(Resolve-Path -LiteralPath $DotNet).ProviderPath }
else { $DotNet=(Get-Command dotnet.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source }

# Use the SDK selected by the checkout's global.json, even from another directory.
# The host executable and SDK can live in different installation directories.
Push-Location -LiteralPath $checkout
try {
    $sdkVersion = & $DotNet --version
    if ($LASTEXITCODE) { throw 'Install the SDK specified by global.json.' }
    $compiler = $null
    foreach ($line in (& $DotNet --list-sdks)) {
        if ($line -match '^(\S+) \[(.+)\]$' -and $Matches[1] -eq $sdkVersion) {
            $compiler=Join-Path $Matches[2] "$sdkVersion\Roslyn\bincore\csc.dll"
            break
        }
    }
    if (!$compiler -or !(Test-Path -LiteralPath $compiler -PathType Leaf)) {
        throw "Cannot find Roslyn for SDK $sdkVersion."
    }
    if (!$SkipDependencyBuild) {
        & $DotNet build "$PSScriptRoot\Dependencies.csproj" -c Release --no-restore --nologo
        if ($LASTEXITCODE) {throw 'Build failed. Restore Dependencies.csproj with --locked-mode before building.'}
    }
} finally { Pop-Location }
$encoding=[Text.UTF8Encoding]::new($false)
foreach($dir in 'src','guard','refs','plugins','patchers'){
    $p=[IO.Directory]::CreateDirectory("$build\$dir")
    if ($p.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Unsafe build target $dir"}
}
[xml]$project=Get-Content -Raw "$original\LilithTextInjector.csproj"
$files=@(Get-ChildItem "$original\*.cs") + @($project.Project.ItemGroup.Compile | Where-Object Include | ForEach-Object { Get-Item "$original\$($_.Include)" })
foreach ($group in $files | Group-Object Name) { if ($group.Count -gt 1) {throw "Duplicate source $($group.Name)"} }
function Write-MonoProjection($inputs,$destination) {
    foreach ($f in $inputs) {
        $source=[IO.File]::ReadAllText($f.FullName)
        $source=$source.Replace('using BepInEx.Unity.IL2CPP;','').Replace(' : BasePlugin',' : BaseUnityPlugin')
        $source=$source.Replace('public override void Load()', "private BepInEx.Logging.ManualLogSource Log => Logger;"+[Environment]::NewLine+'    private void Awake()')
        $source=$source.Replace('public override bool Unload() => false;','')
        if ($f.Name -in 'Plugin.cs','GuardPlugin.cs') {
            $start='private void Awake()'
            $pos=$source.IndexOf('{',$source.IndexOf($start,[StringComparison]::Ordinal))
            $source=$source.Insert($pos+1,[Environment]::NewLine + '        if (!object.Equals(AppDomain.CurrentDomain.GetData("Lilith.Mono.Bindings"), "2021.3.45f2c1-v1")) { Logger.LogError("Lilith Mono compatibility check failed. Startup stopped."); return; }')
        }
        $source=$source.Replace('OperatingSystem.IsWindows()', '(Environment.OSVersion.Platform == PlatformID.Win32NT)')
        $source=$source.Replace('IReadOnlySet<','ISet<')
        [IO.File]::WriteAllText("$destination\$($f.Name)",$source,$encoding)
    }
}
Write-MonoProjection $files "$build\src"
$guard=@(Get-ChildItem "$PSScriptRoot\..\LilithCursorGuard\*.cs")
Write-MonoProjection $guard "$build\guard"
[IO.File]::WriteAllText("$build\guard\Usings.cs",'global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;',$encoding)
& "$PSScriptRoot\UnityPort\Convert-UnitySources.ps1" -SourceRoot "$build\src"
if (Test-Path "$PSScriptRoot\HttpTransport\Convert-HttpSources.ps1") { & "$PSScriptRoot\HttpTransport\Convert-HttpSources.ps1" -SourceRoot "$build\src" }
if (Test-Path "$PSScriptRoot\Pipes\*.cs") { & "$PSScriptRoot\Pipes\Convert-PipeSources.ps1" -SourceRoot "$build\src" }
if (Test-Path "$PSScriptRoot\Convert-Framework.ps1") { & "$PSScriptRoot\Convert-Framework.ps1" -SourceRoot "$build\src" }
# References are private build artifacts. The game files stay untouched.
[void][Reflection.Assembly]::LoadFrom("$core\Mono.Cecil.dll")
Add-Type -Path "$PSScriptRoot\UnityPort\RestoreStrippedUnity.cs" -ReferencedAssemblies (@("$core\Mono.Cecil.dll") + @(Get-ChildItem "$PSHome\ref\*.dll" | ForEach-Object FullName))
[RestoreStrippedUnity]::ValidatePlayer($GameRoot)
$restore=@([RestoreStrippedUnity]::TargetDLLs)
$targets=@('Assembly-CSharp.dll','spine-unity.dll')+$restore
foreach($file in $targets){
    $reader=[Mono.Cecil.ReaderParameters]::new()
    $reader.AssemblyResolver=[Mono.Cecil.DefaultAssemblyResolver]::new()
    $reader.AssemblyResolver.AddSearchDirectory($game)
    $assembly=[Mono.Cecil.AssemblyDefinition]::ReadAssembly("$game\$file",$reader)
    try {
        if ($file -in $restore) {
            [RestoreStrippedUnity]::Apply($assembly)
            $assembly.Write("$build\refs\$file")
            continue
        }
        foreach($t in $assembly.MainModule.GetTypes()){
            if ($t.Name -eq '<Module>') { continue }
            if ($t.IsNested) { $t.IsNestedPublic=$true } else { $t.IsPublic=$true }
            foreach($m in $t.Methods){$m.IsPublic=$true}
            foreach($f in $t.Fields){$f.IsPublic=$true}
        }
        $assembly.Write("$build\refs\$file")
    } finally { $assembly.Dispose(); $reader.AssemblyResolver.Dispose() }
}
$common=@('System','System.Core','System.Xml','System.Xml.Linq','System.Data','System.Numerics','System.IO.Compression','System.IO.Compression.FileSystem','System.Net.Http','System.Runtime.Serialization','System.Security','Facades\netstandard') | ForEach-Object { "$MonoLib\$_.dll" }
$common+="$game\mscorlib.dll"
$common+=@("$core\BepInEx.dll","$game\UnityEngine.dll","$build\refs\UnityEngine.CoreModule.dll")
function Invoke-MonoCompile($name,$refs,$sources,$resources,$folder='plugins') {
    $argsFile="$build\$name.rsp"
    $lines=@('/target:library','/deterministic','/optimize+','/langversion:latest','/nullable:enable','/unsafe','/utf8output','/nostdlib+','/nologo',"/out:""$build\$folder\$name.dll""")
    if ($name -eq 'LilithTextInjector') { $lines += '/define:LILITH_MONO' }
    $lines+=@($refs | Sort-Object -Unique | ForEach-Object { "/reference:""$_""" })
    $lines+=@($resources | Where-Object {$_})
    $lines+=@($sources | Sort-Object -Unique | ForEach-Object { """$_""" })
    [IO.File]::WriteAllLines($argsFile,[string[]]$lines,$encoding)
    & $DotNet $compiler /noconfig "@$argsFile" > "$build\$name.log"
    if ($LASTEXITCODE) {
        Get-Content "$build\$name.log" | Where-Object { $_ -match 'error' } | Select-Object -First 5
        $script:failures+=$name
    } else { Write-Host "$name compiled." }
}
$failures=@()
Invoke-MonoCompile LilithCursorGuard $common (@("$build\guard\Usings.cs")+@($guard | ForEach-Object {"$build\guard\$($_.Name)"})) @("/resource:""$PSScriptRoot\..\..\packaging\legal\LilithCursorGuard-MIT.txt"",LilithCursorGuard.UpstreamLicense.txt")
$refs=$common+@("$core\0Harmony.dll","$build\refs\Assembly-CSharp.dll","$build\refs\spine-unity.dll","$game\spine-csharp.dll","$game\Assembly-CSharp-firstpass.dll")
$refs+=@(Get-ChildItem "$game\Unity*.dll","$game\UniTask*.dll" | Where-Object { $_.Name -notin $restore } | ForEach-Object FullName)
$refs+=@($restore | ForEach-Object { "$build\refs\$_" })
$refs+=@("$game\ICSharpCode.SharpZipLib.dll","$facades\System.Memory.dll","$facades\System.Threading.Tasks.Extensions.dll","$facades\System.Buffers.dll")
$packages='System.Text.Json','System.Text.Encodings.Web','Microsoft.Bcl.AsyncInterfaces','System.Runtime.CompilerServices.Unsafe','NAudio.Core','NAudio.Wasapi','NAudio.WinMM','ChessLibrary','Ardalis.SmartEnum'
$refs+=@($packages | ForEach-Object { "$deps\$_.dll" })
$resources=foreach ($r in $project.Project.ItemGroup.EmbeddedResource | Where-Object Include) {
    $path=$r.Include.Replace('$(OldMaidDrawPcm)','Assets\Audio\card-slide-1.pcm')
    if (![IO.Path]::IsPathRooted($path)) { $path=Join-Path $original $path }
    $items=@(Get-Item $path)
    if(!$items.Count) { throw "Missing resource $($r.Include)" }
    foreach($item in $items){
        $logical=$r.LogicalName.Replace('%(Filename)%(Extension)',$item.Name)
        "/resource:""$($item.FullName)"",$logical"
    }
}
$sources=@($files | ForEach-Object {"$build\src\$($_.Name)"})
$sources+=@(Get-ChildItem "$PSScriptRoot\Pipes\*.cs","$PSScriptRoot\Framework\*.cs" | ForEach-Object FullName)
if (Test-Path "$PSScriptRoot\HttpTransport\*.cs") { $sources+=@(Get-ChildItem "$PSScriptRoot\HttpTransport\*.cs" | ForEach-Object FullName) }
Invoke-MonoCompile LilithTextInjector $refs $sources $resources
if($failures.Count) { throw "Failed to compile $failures. See logs under $build" }

$resolve=[Mono.Cecil.ReaderParameters]::new()
$resolve.AssemblyResolver=[Mono.Cecil.DefaultAssemblyResolver]::new()
$resolve.AssemblyResolver.AddSearchDirectory($game)
$plugin=[Mono.Cecil.AssemblyDefinition]::ReadAssembly("$build\plugins\LilithTextInjector.dll",$resolve)
try {
    $access=foreach($name in 'Assembly-CSharp','spine-unity'){
        $originalAssembly=[Mono.Cecil.AssemblyDefinition]::ReadAssembly("$game\$name.dll")
        try {
            $names=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($ref in $plugin.MainModule.GetMemberReferences()){
                if ($ref.DeclaringType.Scope.Name -ceq $name) {
                    $definition=$ref.Resolve()
                    if(!$definition){throw "Unresolved member $($ref.FullName)"}
                    [void]$names.Add($definition.FullName)
                }
            }
            foreach ($ref in $plugin.MainModule.GetTypeReferences()){
                if ($ref.Scope.Name -ceq $name) { [void]$names.Add($ref.FullName) }
            }
            $entries=foreach($t in $originalAssembly.MainModule.GetTypes()) {
                if (!$t.IsPublic -and !$t.IsNestedPublic -and $names.Contains($t.FullName)) { $t.FullName }
                foreach ($m in @($t.Fields)+@($t.Methods)) {
                    if (!$m.IsPublic -and $names.Contains($m.FullName)) { $m.FullName }
                }
            }
            if (!$entries.Count) { throw "No matching members in $name." }
            $dest="$build\refs\$name.dll.access"
            [IO.File]::WriteAllLines($dest, [string[]](@($originalAssembly.MainModule.Mvid.ToString())+$entries),$encoding)
            "/resource:""$dest"",$name.dll.access"
        } finally { $originalAssembly.Dispose() }
    }
} finally { $plugin.Dispose(); $resolve.AssemblyResolver.Dispose() }
$patchRefs=@("$game\mscorlib.dll","$MonoLib\System.dll","$MonoLib\System.Core.dll","$core\Mono.Cecil.dll","$core\BepInEx.dll")
Invoke-MonoCompile LilithBindings $patchRefs @("$PSScriptRoot\Preloader\LilithBindings.cs","$PSScriptRoot\UnityPort\RestoreStrippedUnity.cs") $access 'patchers'
if($failures.Count) { throw 'Mono preloader failed to compile.' }
foreach ($lib in $packages) { Copy-Item -LiteralPath "$deps\$lib.dll" -Destination "$build\plugins" }
& "$PSScriptRoot\UnityPort\Test-UnityBindings.ps1" -ManagedRoot $game -CecilPath "$core\Mono.Cecil.dll" -SourceRoot "$build\src"
Write-Host "Built Mono plugin set from $($files.Count) shared source files and $($resources.Count) resources."
Write-Host "Plugin and preloader assemblies are in $build\plugins and $build\patchers."
