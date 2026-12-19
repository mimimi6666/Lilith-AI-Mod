param([Parameter(Mandatory)][string]$SourceRoot)
$ErrorActionPreference = 'Stop'
$replacements = [ordered]@{
    'Convert.ToHexString(' = 'global::MonoCompatibility.ToHexString('
    'Convert.FromHexString(' = 'global::MonoCompatibility.FromHexString('
    'SHA256.HashData(' = 'global::MonoCompatibility.HashData('
    'RandomNumberGenerator.GetBytes(' = 'global::MonoCompatibility.RandomBytes('
    'System.Random.Shared.' = 'global::MonoCompatibility.ThreadRandom.'
    'Random.Shared.' = 'global::MonoCompatibility.ThreadRandom.'
    'Environment.ProcessId' = 'MonoCompatibility.ProcessId'
    'Environment.TickCount64' = 'global::MonoCompatibility.TickCount64'
    'Path.TrimEndingDirectorySeparator(' = 'global::MonoCompatibility.TrimEndingDirectorySeparator('
    'File.Move(' = 'global::MonoCompatibility.Move('
    'Enum.GetValues<' = 'global::MonoCompatibility.GetValues<'
    'ValueTask.FromResult(' = 'global::MonoCompatibility.FromResult('
    'string.Create(' = 'global::MonoCompatibility.Create('
    'Rune.GetRuneAt(' = 'global::MonoScalar.GetRuneAt('
    'Rune.GetUnicodeCategory(' = 'global::MonoScalar.GetUnicodeCategory('
    'Rune.IsWhiteSpace(' = 'global::MonoScalar.IsWhiteSpace('
    'new ZLibStream(compressed, CompressionMode.Decompress)' = 'new ICSharpCode.SharpZipLib.Zip.Compression.Streams.InflaterInputStream(compressed, new ICSharpCode.SharpZipLib.Zip.Compression.Inflater(false))'
}
$utf8 = [Text.UTF8Encoding]::new($false)
foreach($f in Get-ChildItem -LiteralPath $SourceRoot -Filter *.cs -File) {
    $original=[IO.File]::ReadAllText($f.FullName)
    $text=$original
    foreach($k in $replacements.Keys){ $text=$text.Replace($k,$replacements[$k]) }
    $text=$text -creplace 'ArgumentNullException\.ThrowIfNull\((\w+)\);','if ($1 is null) throw new ArgumentNullException(nameof($1));'
    $text=$text -creplace '\bEnum\.IsDefined\(([\w.]+)\)','global::MonoCompatibility.IsDefined($1)'
    if ($text -cne $original) { [IO.File]::WriteAllText($f.FullName,$text,$utf8) }
}
