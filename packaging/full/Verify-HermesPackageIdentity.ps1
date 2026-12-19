#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $RepositoryRoot,
    [Parameter(Mandatory = $true)][string] $RuntimeAssembly,
    [Parameter(Mandatory = $true)][string] $ComponentRoot,
    [switch] $AsJson
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Read product metadata only. Never load the target assembly, start Hermes, or
# inspect a player profile. build_main.py separately verifies all component bytes.
function PlainPath([string] $Path, [bool] $Directory = $false) {
    if (-not [IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\')) {
        throw 'package_identity_absolute_local_path_required'
    }
    $full = [IO.Path]::GetFullPath($Path)
    if (-not (Test-Path -LiteralPath $full -PathType $(if ($Directory) { 'Container' } else { 'Leaf' }))) {
        throw 'package_identity_input_missing'
    }
    for ($cursor = $full; $cursor; $cursor = [IO.Path]::GetDirectoryName($cursor)) {
        if (((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'package_identity_reparse_point'
        }
    }
    return $full
}
function RelativePath([string] $Path) {
    if (-not $Path -or $Path -cmatch '[\\:\x00-\x1F]' -or $Path.StartsWith('/') -or
        @($Path.Split('/') | Where-Object { $_ -in @('', '.', '..') -or $_.EndsWith('.') -or $_.EndsWith(' ') }).Count) {
        throw 'package_identity_ambiguous_relative_path'
    }
}
function Digest([byte[]] $Bytes) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)) }
function ReadBytes([string] $Path) {
    $plain = PlainPath $Path
    if ((Get-Item -LiteralPath $plain).Length -gt 16777216) { throw 'package_identity_metadata_too_large' }
    return ,([IO.File]::ReadAllBytes($plain))
}
function UniqueJson($Element) {
    if ($Element.ValueKind -eq [Text.Json.JsonValueKind]::Object) {
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($property in $Element.EnumerateObject()) {
            if (-not $seen.Add($property.Name)) { throw 'package_identity_duplicate_json_key' }
            UniqueJson $property.Value
        }
    } elseif ($Element.ValueKind -eq [Text.Json.JsonValueKind]::Array) {
        foreach ($item in $Element.EnumerateArray()) { UniqueJson $item }
    }
}
function ParseJson([byte[]] $Bytes) {
    $text = [Text.UTF8Encoding]::new($false, $true).GetString($Bytes).TrimStart([char]0xFEFF)
    $document = [Text.Json.JsonDocument]::Parse($text)
    try { UniqueJson $document.RootElement } finally { $document.Dispose() }
    return ConvertFrom-Json -InputObject $text -AsHashtable
}
function EmbeddedAuthority([string] $Path) {
    # PEReader reads the manifest resource directory without running target code.
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $reader = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            if (-not $reader.HasMetadata -or $null -eq $reader.PEHeaders.CorHeader) { throw 'package_identity_not_managed_pe' }
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
            $matches = @()
            foreach ($handle in $metadata.ManifestResources) {
                $resource = $metadata.GetManifestResource($handle)
                if ($metadata.GetString($resource.Name) -ceq 'LilithRuntime.HermesComponentAuthority.v1.json') { $matches += $resource }
            }
            if ($matches.Count -ne 1 -or -not $matches[0].Implementation.IsNil) { throw 'package_identity_embedded_authority_required' }
            $directory = $reader.PEHeaders.CorHeader.ResourcesDirectory
            [long]$offset = $matches[0].Offset
            if ($directory.Size -lt 4 -or $offset -gt ([long]$directory.Size - 4)) { throw 'package_identity_resource_bounds' }
            $section = $reader.GetSectionData($directory.RelativeVirtualAddress)
            $length = $section.GetReader([int]$offset, 4).ReadInt32()
            if ($length -lt 1 -or $length -gt 16777216 -or $length -gt ([long]$directory.Size - $offset - 4)) {
                throw 'package_identity_resource_bounds'
            }
            $bytes = $section.GetReader([int]($offset + 4), $length).ReadBytes($length)
            $stream.Position = 0
            return @{ Bytes = $bytes; Sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
}

$repository = PlainPath $RepositoryRoot $true
$assembly = PlainPath $RuntimeAssembly
$component = PlainPath $ComponentRoot $true
$lockBytes = ReadBytes (Join-Path $repository 'packaging/hermes/HermesUpstream.lock.json')
$authorityBytes = ReadBytes (Join-Path $repository 'src/LilithRuntime/Assets/HermesComponentAuthority.v1.json')
$componentBytes = ReadBytes (Join-Path $component 'HermesComponent.manifest.json')
$lock = ParseJson $lockBytes
$authority = ParseJson $authorityBytes
$componentManifest = ParseJson $componentBytes
$embedded = EmbeddedAuthority $assembly
if ((Digest $embedded.Bytes) -cne (Digest $authorityBytes)) { throw 'package_identity_runtime_authority_mismatch' }
if (-not [Text.Json.Nodes.JsonNode]::DeepEquals(
    [Text.Json.Nodes.JsonNode]::Parse(($authority | ConvertTo-Json -Depth 100 -Compress)),
    [Text.Json.Nodes.JsonNode]::Parse(($componentManifest | ConvertTo-Json -Depth 100 -Compress)))) {
    throw 'package_identity_component_manifest_mismatch'
}
if ($authority.schemaVersion -cne 'lilith-hermes-portable-component/v1' -or
    $authority.hermesCommit -cne $lock.upstream.commit -or $authority.target.hermesVersion -cne $lock.upstream.packageVersion) {
    throw 'package_identity_upstream_mismatch'
}
$entries = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
$closure = [Text.StringBuilder]::new("lilith-hermes-portable-closure-v1`n")
[long]$totalBytes = 0
[int]$files = 0
$previous = ''
foreach ($entry in $authority.entries) {
    RelativePath $entry.path
    if ([StringComparer]::Ordinal.Compare($previous, $entry.path) -ge 0 -or $entries.ContainsKey($entry.path)) {
        throw 'package_identity_closure_not_unique_sorted'
    }
    $previous = $entry.path
    $entries.Add($entry.path, $entry)
    if ($entry.type -ceq 'directory') { [void]$closure.Append("D`t$($entry.path)`n") }
    elseif ($entry.type -ceq 'file' -and $entry.sha256 -cmatch '^[A-F0-9]{64}$' -and
        $entry.length -is [long] -and $entry.length -ge 0 -and $entry.length -le ([long]::MaxValue - $totalBytes)) {
        [void]$closure.Append("F`t$($entry.path)`t$($entry.length)`t$($entry.sha256)`n")
        $totalBytes += $entry.length
        $files++
    } else { throw 'package_identity_invalid_closure_entry' }
}
if ($authority.entryCount -ne $entries.Count -or $authority.fileCount -ne $files -or
    $authority.fileBytes -ne $totalBytes -or
    $authority.closureSha256 -cne (Digest ([Text.Encoding]::UTF8.GetBytes($closure.ToString())))) {
    throw 'package_identity_closure_mismatch'
}
$patches = @($lock.lilithFork.patches)
if ($lock.schemaVersion -lt 98 -or $patches.Count -ne $lock.schemaVersion) { throw 'package_identity_patch_chain_incomplete' }
for ($index = 0; $index -lt $patches.Count; $index++) {
    $patch = $patches[$index]
    RelativePath $patch.path
    if ($patch.path -cnotmatch ('^packaging/hermes/patches/{0:D4}-[a-z0-9-]+\.patch$' -f ($index + 1)) -or
        $patch.sha256 -cnotmatch '^[A-F0-9]{64}$' -or (Digest (ReadBytes (Join-Path $repository $patch.path))) -cne $patch.sha256) {
        throw 'package_identity_patch_mismatch'
    }
}
if ($patches[97].path -cne 'packaging/hermes/patches/0098-managed-sethome-receipt-guard.patch' -or
    $patches[97].sha256 -cne '7DB1A21ECDF30BADB8A7BD6C181FD9ED3961344737BDB9EBDAB8F538446D938D') {
    throw 'package_identity_managed_sethome_guard_missing'
}
[int]$productionPins = 0
# These six historical upstream frontend pins are not shipped by the portable
# component. Do not treat an arbitrary missing production source as optional.
$unshippedFrontendPins = @(
    'ui-tui/src/__tests__/createSlashHandler.test.ts',
    'ui-tui/src/app/slash/commands/core.ts',
    'ui-tui/src/app/slash/commands/ops.ts',
    'ui-tui/src/gatewayTypes.ts',
    'web/src/lib/api.ts',
    'web/src/pages/ChannelsPage.tsx'
)
foreach ($pin in $lock.lilithFork.patchedFiles.GetEnumerator()) {
    RelativePath $pin.Key
    if ($pin.Value -cnotmatch '^[A-F0-9]{64}$') { throw 'package_identity_invalid_source_pin' }
    if ($pin.Key.StartsWith('tests/', [StringComparison]::Ordinal)) { continue }
    $relative = 'source/' + $pin.Key
    if (-not $entries.ContainsKey($relative) -and $pin.Key -cin $unshippedFrontendPins) { continue }
    if (-not $entries.ContainsKey($relative) -or $entries[$relative].type -cne 'file' -or $entries[$relative].sha256 -cne $pin.Value) {
        throw 'package_identity_source_pin_mismatch'
    }
    $productionPins++
}
foreach ($guarded in @('gateway/config.py', 'gateway/slash_commands.py', 'hermes_cli/commands.py')) {
    if (-not $lock.lilithFork.patchedFiles.Contains($guarded)) { throw 'package_identity_managed_sethome_source_missing' }
}
$receipt = [pscustomobject]@{
    Passed = $true
    NativeSchema = $lock.schemaVersion
    PatchCount = $patches.Count
    ProductionPinCount = $productionPins
    SourceLockSha256 = Digest $lockBytes
    AuthoritySha256 = Digest $authorityBytes
    RuntimeSha256 = $embedded.Sha256
    ComponentManifestSha256 = Digest $componentBytes
    ClosureSha256 = $authority.closureSha256
}
if ($AsJson) { $receipt | ConvertTo-Json -Compress } else { $receipt }
