[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $DotNetExecutable,
    [Parameter(Mandatory = $true)][string] $ReleaseDescriptor,
    [Parameter(Mandatory = $true)][string] $OutputRoot,
    [switch] $ValidateOnly
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$handles = [System.Collections.Generic.List[System.IDisposable]]::new()
$utf8 = [System.Text.UTF8Encoding]::new($false, $true)

function Get-RegularLocalPath([string] $Path, [bool] $MustExist) {
    if ($Path -notmatch '^[A-Za-z]:[\\/]' -or $Path.Substring(2).Contains(':')) {
        throw 'A fully qualified local path is required.'
    }
    if ($Path.IndexOfAny([char[]]@(';', '%', '$')) -ge 0) {
        throw 'Build paths containing MSBuild property metacharacters are not supported.'
    }
    $full = [System.IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
    if ($full.Length -le 3 -or ([System.IO.DriveInfo]::new([System.IO.Path]::GetPathRoot($full))).DriveType -eq 'Network') {
        throw 'Drive roots and network locations are not build inputs.'
    }
    foreach ($part in $full.Substring(3).Split([char[]]@('\', '/'))) {
        if (-not $part -or $part.EndsWith('.') -or $part.EndsWith(' ') -or
            $part -match '[<>:"|?*\x00-\x1f]' -or $part -match '^(?i:CON|PRN|AUX|NUL|CLOCK\$|COM[1-9]|LPT[1-9])(?:\.|$)') {
            throw 'An ambiguous Windows path was rejected.'
        }
    }
    if ($MustExist -and -not (Test-Path -LiteralPath $full)) { throw 'A required build input is missing.' }
    $cursor = $full
    while ($cursor) {
        if (Test-Path -LiteralPath $cursor) {
            if (((Get-Item -LiteralPath $cursor -Force).Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Build paths cannot cross a reparse point.'
            }
        }
        $cursor = [System.IO.Path]::GetDirectoryName($cursor)
    }
    return $full
}
function Assert-Digest($Value) {
    if ($Value -isnot [string] -or $Value -cnotmatch '^[A-Fa-f0-9]{64}$') { throw 'A release digest is invalid.' }
}
function Get-StreamDigest([System.IO.Stream] $Stream) {
    $hasher = [System.Security.Cryptography.SHA256]::Create()
    try { return [System.BitConverter]::ToString($hasher.ComputeHash($Stream)).Replace('-', '').ToLowerInvariant() }
    finally { $hasher.Dispose() }
}
function Read-BoundedStream([System.IO.Stream] $Stream, [long] $Maximum) {
    $buffer = [byte[]]::new(65536)
    $memory = [System.IO.MemoryStream]::new()
    try {
        while (($count = $Stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            if ($memory.Length + $count -gt $Maximum) { throw 'Release metadata exceeds its size limit.' }
            $memory.Write($buffer, 0, $count)
        }
        return ,$memory.ToArray()
    }
    finally { $memory.Dispose() }
}
function Assert-ArchiveIdentity($Identity) {
    if ($null -eq $Identity -or $Identity.fileName -isnot [string] -or
        $Identity.fileName -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]*\.zip$' -or
        $Identity.fileName -match '^(?i:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\.' -or
        $Identity.bytes -is [string] -or $Identity.bytes -is [bool] -or
        [decimal]$Identity.bytes -le 0 -or [decimal]$Identity.bytes -gt 100000000000 -or
        [decimal]$Identity.bytes -ne [decimal]([long]$Identity.bytes)) {
        throw 'A release archive identity is invalid.'
    }
    Assert-Digest $Identity.sha256
}
function Open-ReleaseArchive($Identity, [string[]] $Locations, [bool] $Required) {
    Assert-ArchiveIdentity $Identity
    foreach ($directory in $Locations) {
        $candidate = Get-RegularLocalPath ([System.IO.Path]::Combine($directory, $Identity.fileName)) $false
        if (-not [System.IO.File]::Exists($candidate)) { continue }
        $stream = [System.IO.FileStream]::new($candidate, [System.IO.FileMode]::Open,
            [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
        $handles.Add($stream)
        if ($stream.Length -ne [long]$Identity.bytes -or (Get-StreamDigest $stream) -cne $Identity.sha256.ToLowerInvariant()) {
            throw 'An archive beside the descriptor/output does not match the release identity.'
        }
        $stream.Position = 0
        return $stream
    }
    if ($Required) { throw 'The main archive must be beside the descriptor or the output directory.' }
    return $null
}
function New-VoiceUpgradeResource([System.IO.Stream] $ArchiveStream, [string] $Destination) {
    # Only the inventory, the three differences and portable interpreter config
    # are needed. Never embed the interpreter, models or native libraries.
    $names = @('prepared-voice.json', 'runtime/python/pyvenv.cfg', 'runtime/python/lilith-component.json',
        'runtime/python/Lib/site-packages/sitecustomize.py',
        'runtime/python/Lib/site-packages/torch-2.7.1+cu128.dist-info/RECORD')
    $source = [System.IO.Compression.ZipArchive]::new($ArchiveStream, 'Read', $true)
    try {
        $target = [IO.File]::Open($Destination, 'CreateNew', 'Write', 'None')
        try {
            $zip = [System.IO.Compression.ZipArchive]::new($target, 'Create', $true)
            try {
                foreach ($name in $names) {
                    $entry = $source.GetEntry($name)
                    if ($null -eq $entry -or $entry.Length -gt 6000000) { throw 'Missing or oversized voice upgrade input.' }
                    $copy = $zip.CreateEntry($name)
                    $copy.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
                    $src = $entry.Open()
                    try {
                        $dst = $copy.Open()
                        try { $src.CopyTo($dst) } finally { $dst.Dispose() }
                    }
                    finally { $src.Dispose() }
                }
            }
            finally { $zip.Dispose() }
        }
        finally { $target.Dispose() }
    }
    finally { $source.Dispose() }
}
try {
    $dotnet = Get-RegularLocalPath $DotNetExecutable $true
    if (-not [System.IO.File]::Exists($dotnet) -or [System.IO.Path]::GetFileName($dotnet) -ine 'dotnet.exe') {
        throw 'DotNetExecutable must name the configured dotnet.exe SDK host.'
    }
    $descriptorPath = Get-RegularLocalPath $ReleaseDescriptor $true
    if (-not [System.IO.File]::Exists($descriptorPath)) { throw 'ReleaseDescriptor must be a file.' }
    $output = Get-RegularLocalPath $OutputRoot $false
    if (Test-Path -LiteralPath $output) { throw 'OutputRoot must be new; existing output is never overwritten.' }
    $outputParent = [System.IO.Path]::GetDirectoryName($output)
    if (-not [System.IO.Directory]::Exists($outputParent)) { throw 'OutputRoot parent must already exist.' }
    $descriptorStream = [System.IO.FileStream]::new($descriptorPath, [System.IO.FileMode]::Open,
        [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
    $handles.Add($descriptorStream)
    $descriptorBytes = Read-BoundedStream $descriptorStream 65536
    $descriptorText = $utf8.GetString($descriptorBytes)
    $descriptor = $descriptorText | ConvertFrom-Json
    # Embed only the descriptor contract. Unknown/duplicate JSON properties
    # could otherwise smuggle unrelated private data into the setup resource.
    $keyCounts = @{}
    foreach ($match in [regex]::Matches($descriptorText, '"((?:\\.|[^"\\])*)"\s*:')) {
        $key = $match.Groups[1].Value
        if ($keyCounts.ContainsKey($key)) { $keyCounts[$key]++ } else { $keyCounts[$key] = 1 }
    }
    $expectedKeys = @{ schemaVersion = 1; releaseName = 1; version = 1; mainPackage = 1;
        manifestSha256 = 1; voiceSplitManifestSha256 = 1; voiceDependencies = 1;
        fileName = 2; bytes = 2; sha256 = 2 }
    if ($descriptor.PSObject.Properties.Name -contains 'voiceAssemblyReleaseSha256') {
        $expectedKeys['voiceAssemblyReleaseSha256'] = 1
        Assert-Digest $descriptor.voiceAssemblyReleaseSha256
    }
    if ($descriptor.PSObject.Properties.Name -contains 'prebuiltVoiceManifestSha256') {
        $expectedKeys['prebuiltVoiceManifestSha256'] = 1
        Assert-Digest $descriptor.prebuiltVoiceManifestSha256
    }
    if ($keyCounts.Count -ne $expectedKeys.Count) { throw 'The descriptor contains unsupported metadata.' }
    foreach ($key in $expectedKeys.Keys) {
        if (-not $keyCounts.ContainsKey($key) -or $keyCounts[$key] -ne $expectedKeys[$key]) {
            throw 'The descriptor contains unknown or duplicate properties.'
        }
    }
    [xml]$project = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'LilithSetup.csproj') -Raw
    $version = [string]$project.Project.PropertyGroup.Version
    $releaseName = ([string]$project.Project.PropertyGroup.LilithReleaseName).Replace('$(Version)', $version)
    if ($descriptor.schemaVersion -ne 1 -or $descriptor.releaseName -cne $releaseName -or $descriptor.version -cne $version) {
        throw 'The descriptor release/version does not match the setup project.'
    }
    Assert-Digest $descriptor.manifestSha256
    Assert-Digest $descriptor.voiceSplitManifestSha256
    Assert-ArchiveIdentity $descriptor.mainPackage
    Assert-ArchiveIdentity $descriptor.voiceDependencies
    if ($descriptor.mainPackage.fileName -cne ($releaseName + '-Main.zip') -or
        $descriptor.mainPackage.fileName -ieq $descriptor.voiceDependencies.fileName) {
        throw 'The main archive filename does not match this release.'
    }
    $locations = @([System.IO.Path]::GetDirectoryName($descriptorPath), $outputParent) | Select-Object -Unique
    $mainStream = Open-ReleaseArchive $descriptor.mainPackage $locations $true
    $dependencyStream = Open-ReleaseArchive $descriptor.voiceDependencies $locations $false
    Add-Type -AssemblyName System.IO.Compression
    $archive = [System.IO.Compression.ZipArchive]::new($mainStream, [System.IO.Compression.ZipArchiveMode]::Read, $true)
    try {
        $manifests = @($archive.Entries | Where-Object { $_.FullName -ceq 'main-package.json' })
        if ($manifests.Count -ne 1 -or $manifests[0].Length -gt 33554432) { throw 'The main payload manifest is missing or invalid.' }
        $manifestStream = $manifests[0].Open()
        try { $manifestBytes = Read-BoundedStream $manifestStream 33554432 }
        finally { $manifestStream.Dispose() }
        $manifestMemory = [System.IO.MemoryStream]::new($manifestBytes, $false)
        try { $manifestDigest = Get-StreamDigest $manifestMemory }
        finally { $manifestMemory.Dispose() }
        if ($manifestDigest -cne $descriptor.manifestSha256.ToLowerInvariant()) { throw 'The main manifest digest does not match.' }
        $manifest = $utf8.GetString($manifestBytes) | ConvertFrom-Json
        if ($manifest.schemaVersion -cne 'lilith-main-package/v1' -or $manifest.release -cne $releaseName -or
            $manifest.version -cne $version -or @($manifest.files).Count -eq 0) {
            throw 'The main manifest release/version/inventory is invalid.'
        }
    }
    finally { $archive.Dispose() }
    Write-Output 'Release descriptor, main archive and main manifest: PASS'
    Write-Output $(if ($null -eq $dependencyStream) { 'Offline dependencies: absent (online acquisition remains available)' }
        else { 'Offline dependencies: identity PASS' })
    if ($ValidateOnly) { return }

    if ($null -eq $dependencyStream -or
        $descriptor.voiceDependencies.sha256 -ine '3a3a43fed4c6fa33e5c00253c7a9b042b9578855e55d2a525b3c51e9aa21bd6b' -or
        $descriptor.prebuiltVoiceManifestSha256 -ine 'cd616bf8dfac859009fe9da9498b2a2682d3a01106c2f7f3c6a8bad0b4748af6') {
        throw 'The publisher needs the reviewed v2 dependency ZIP to build the offline Beta.4 migration.'
    }
    [System.IO.Directory]::CreateDirectory($output) | Out-Null
    $upgrade = Join-Path $output 'voice-upgrade.zip'
    New-VoiceUpgradeResource $dependencyStream $upgrade
    $handles.Add([IO.File]::Open($upgrade, 'Open', 'Read', 'Read'))
    # Freeze the validated descriptor; no dependency discovery or user settings
    # become an embedded setup build input.
    $frozenDescriptor = Join-Path $output 'release-descriptor.json'
    [System.IO.File]::WriteAllBytes($frozenDescriptor, $descriptorBytes)
    $frozenStream = [System.IO.FileStream]::new($frozenDescriptor, [System.IO.FileMode]::Open,
        [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
    $handles.Add($frozenStream)
    Push-Location ([System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..')))
    try {
        & $dotnet publish (Join-Path $PSScriptRoot 'LilithSetup.csproj') -c Release -r win-x64 `
            --self-contained true --disable-build-servers "-p:SetupReleaseDescriptor=$frozenDescriptor" "-p:SetupVoiceMigration=$upgrade" -o $output
        if ($LASTEXITCODE -ne 0) { throw 'The setup publish failed; no successful build receipt was written.' }
    }
    finally { Pop-Location }
    $executable = Join-Path $output ($releaseName + '-Setup.exe')
    if (-not [System.IO.File]::Exists($executable)) { throw 'The expected full setup executable was not produced.' }
    $receipt = [ordered]@{
        schemaVersion = 1
        status = 'SetupBuiltNotInstalled'
        release = $releaseName
        version = $version
        setup = [ordered]@{ fileName = [System.IO.Path]::GetFileName($executable)
            bytes = (Get-Item -LiteralPath $executable).Length
            sha256 = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash.ToLowerInvariant() }
        mainPackage = $descriptor.mainPackage
        manifestSha256 = $descriptor.manifestSha256
        offlineArchiveVerified = ($null -ne $dependencyStream)
    }
    [System.IO.File]::WriteAllText((Join-Path $output 'setup-build-receipt.json'), ($receipt | ConvertTo-Json -Depth 5), $utf8)
    Write-Output 'Full setup publish: PASS; installation and public upload were not performed.'
}
finally {
    for ($index = $handles.Count - 1; $index -ge 0; $index--) { $handles[$index].Dispose() }
}
