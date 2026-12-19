[CmdletBinding()]
param([Parameter(Mandatory = $true)][string] $SourceRoot)

$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
$files = @(
    'ControlCenterStageCTransport.cs'
    'GameChatTestEndpointTransport.cs'
    'LilithGameBridgeProtocol.cs'
    'LilithGameHermesClient.cs'
)
foreach ($name in $files) {
    $path = Join-Path $SourceRoot $name
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }
    $path = (Resolve-Path -LiteralPath $path).ProviderPath
    $original = [IO.File]::ReadAllText($path)
    $source = $original.Replace('using System.IO.Pipes;', 'using LilithMono.Pipes;')
    if ($name -eq 'ControlCenterStageCTransport.cs') {
        $source = $source.Replace('DateTimeOffset.UtcNow);', 'LocalPipeWindows.StatusUtcNow());')
        if (!$source.Contains('LocalPipeWindows.StatusUtcNow()')) { throw 'Missing Mono status clock binding.' }
    }
    if ($name -eq 'LilithGameHermesClient.cs') {
        $source = $source.Replace('using Microsoft.Win32.SafeHandles;', 'using SafePipeHandle = LilithMono.Pipes.SafePipeHandle;')
    }
    if ($source -cne $original) { [IO.File]::WriteAllText($path, $source, $utf8) }
}
