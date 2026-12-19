#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
# Compile only these plugin methods with the in-memory test doubles. The source
# uses four-space class indentation. Fail if a method moves or becomes ambiguous.
$source = Get-Content -Raw -LiteralPath "$PSScriptRoot/../../src/LilithTextInjector/Plugin.cs"
$fixture = Get-Content -Raw -LiteralPath "$PSScriptRoot/PhysicsChecks.cs"
$methods = foreach ($name in 'TryClipMotionWindowTop', 'IsOnMotionMonitor', 'GetMotionGroundTop', 'TryConvertDesktopRectToWorld') {
    $pattern = "(?ms)^    (?:internal|private) static (?:bool|float) $name\(.*?^    \}\r?$"
    $found = [regex]::Matches($source, $pattern)
    if ($found.Count -ne 1) { throw "Expected one definition of $name in Plugin.cs." }
    $found[0].Value
}
Add-Type -TypeDefinition ($fixture.Replace('// PLUGIN_METHODS', ($methods -join [Environment]::NewLine)))
Write-Output ("PASS Mono geometry: {0} checks" -f [LilithPhysicsChecks]::Run())
