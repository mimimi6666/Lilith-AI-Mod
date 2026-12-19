#Requires -Version 7.2
# Transform only copies in the Mono build tree. The IL2CPP target keeps its
# original source. Fail on unexpected API drift.
[CmdletBinding()]
param([Parameter(Mandatory)][string] $SourceRoot)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Get-Item -LiteralPath $SourceRoot
$original = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\LilithTextInjector'))
if (!$root.PSIsContainer -or $root.FullName -eq $original -or
    ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'A separate generated source directory is required.'
}
$utf8 = [Text.UTF8Encoding]::new($false, $true)

function Convert-UnitySource([string] $name, [string] $s) {
    $s = $s.Replace([string][char]13, '')
    $s = $s -creplace '(?m)^using (?:Il2CppInterop\.Runtime(?:\.InteropTypes\.Arrays)?|BepInEx\.Unity\.IL2CPP\.Utils\.Collections);\n', ''
    $s = $s -creplace '(?:Il2CppInterop\.Runtime\.)?Il2CppType\.Of<(\w+)>\(\)', 'typeof($1)'
    $s = $s.Replace('Il2CppSystem.', 'System.')
    $s = $s -creplace 'DelegateSupport\.ConvertDelegate<(?:NativeSelection|System\.Action(?:<ScriptableRenderContext, Camera>)?)>\(\s*(new (?:System\.)?Action(?:<[\w, ]+>)?\(\w+(?:\.\w+)?\))\)', '$1'
    $s = $s.Replace('.Cast<NativeEntries>()', '').Replace('.Cast<NativeEntryCount>()', '')
    $s = $s -creplace 'RenderPipelineManager\.add_beginCameraRendering\((\w+)\)', 'RenderPipelineManager.beginCameraRendering += $1'
    $s = $s -creplace 'RenderPipelineManager\.remove_beginCameraRendering\((\w+)\)', 'RenderPipelineManager.beginCameraRendering -= $1'
    $s = $s.Replace('Il2CppReferenceArray<Camera> _cameras = new(MaximumCameras)', 'Camera[] _cameras = new Camera[MaximumCameras]')
    $s = $s.Replace('new Il2CppStructArray<Vector3>(points.Length)', 'new Vector3[points.Length]')
    # The scratch UV and colour buffers are mutated, so preserve the copy made
    # by Il2CppStructArray. The originals are still used for tint/UV restoration.
    $s = $s -creplace 'new Il2CppStructArray<(\w+)>\((\w+\.ToArray\(\))\)', '$2'
    $s = $s -creplace 'new Il2CppStructArray<(\w+)>\((colors|uv2?|triangles)\)', '($1[])$2.Clone()'
    $s = $s -creplace 'Il2CppStructArray<(\w+)> (\w+);', '$1[] $2;'
    $s = $s -creplace 'Il2CppStructArray<(\w+)>\? (\w+);', '$1[]? $2;'

    # Keep Unity's own object equality for AudioSource and AudioClip wrappers.
    # Use reference equality for two managed pointers compared in one scope.
    $s = $s.Replace('source.Pointer == _miniGameOwnedVoiceSource.Pointer', 'source == _miniGameOwnedVoiceSource')
    $s = $s.Replace('source.clip.Pointer == _miniGameOwnedVoiceClip.Pointer', 'source.clip == _miniGameOwnedVoiceClip')
    $s = $s -creplace '([\w.\[\]]+)\.Pointer == ([\w.]+)\.Pointer', 'ReferenceEquals($1, $2)'
    $s = $s -creplace '([\w.\[\]]+)\.Pointer != ([\w.]+)\.Pointer', '!ReferenceEquals($1, $2)'
    $s = $s -creplace '\b(archive|character|nodeBefore|node|source|previousNode|current)\.Pointer\b', 'MonoUnityIdentity.Of($1)'

    switch ($name) {
        'Plugin.cs' {
            # Current Mono stores real compiler-generated iterator names.
            # StartDialogueByTrigger is the interactive SaveNote caller.
            # Keep the coverage check at fourteen, including both MoveNexts.
            $s = $s.Replace('typeof(GameManagerSystem)', 'typeof(DialogueManager)')
            $s = $s.Replace('"TriggerWriteNoteWithFeedback"', '"StartDialogueByTrigger"')
            $s = $s -creplace '"_(Save(?:SleepStartup|SecondLaunch)NoteNextFrame)_d__"', '"<$1>d__"'
            if (!$s.Contains('"StartDialogueByTrigger"') -or
                !$s.Contains('"<SaveSleepStartupNoteNextFrame>d__"') -or
                !$s.Contains('"<SaveSecondLaunchNoteNextFrame>d__"') -or
                !$s.Contains('ExpectedTargetCount = 14;') -or $s.Contains('class MonoUnityIdentity')) {
                throw 'Unknown or already converted note writer patch. Start with freshly copied sources.'
            }
            $s += [char]10 + [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'MonoUnity.csinc'), $utf8).Replace([string][char]13, '')
        }
        'NativeNoteWriteProvenance.cs' {
            # Preserve all historical IDs. The outer dialogue scope uses the
            # default (lowest) precedence. More specific writer scopes, e.g.
            # TrySaveNoteSilently, must still take priority over that scope.
            $s = $s.Replace('ModHermesNoteInboxTool = 13', 'ModHermesNoteInboxTool = 13, OfficialDialogueTriggeredNote = 14')
            $s = $s -creplace '\("GameManagerSystem", "TriggerWriteNoteWithFeedback"\) =>\s*NativeNoteWriterOrigin\s*\.OfficialGameManagerWriteNoteFeedback,', '("DialogueManager", "StartDialogueByTrigger") => NativeNoteWriterOrigin.OfficialDialogueTriggeredNote,'
            if (!$s.Contains('NativeNoteWriterOrigin.OfficialDialogueTriggeredNote,')) {
                throw 'Mono note writer classification missing.'
            }
        }
        'ChessSeatLift.cs' {
            $s = $s -creplace 'component\.TryCast<(\w+)>\(\) != null', 'component is $1'
        }
        'ChessAssets.cs' {
            # The managed no-argument overload delegates to mip level zero.
            $s = $s.Replace('sheet.GetPixels32().ToArray()', 'sheet.GetPixels32(0)')
        }
        'OldMaidDiscardLayer.cs' {
            # This player's two-argument overload passes the same empty default.
            $s = $s.Replace('material.GetTag("RenderType", false, string.Empty)', 'material.GetTag("RenderType", false)')
        }
        'FlacMusicPlayerPatches.cs' {
            $s = $s.Replace('internal static class FlacMusicPlayerPatches', 'internal static partial class FlacMusicPlayerPatches')
            $legacyDiscovery = @'
            // Publish discovery last: a partially patched build must not show
            // tracks that the installed adapter cannot handle.
            originalExtensions = MusicLibrary.SupportedExtensions;
            if (originalExtensions is null) throw new InvalidOperationException("Native music extensions unavailable.");
            MusicLibrary.SupportedExtensions = new Il2CppStringArray(
                FlacMusicPreparation.WithFlac(originalExtensions));
'@
            $s = $s.Replace($legacyDiscovery.Replace([string][char]13, ''), '            InstallPreparedBranch(harmony);')
            $s = $s.Replace('        Il2CppStringArray? originalExtensions = null;' + [char]10, '')
            $s = $s.Replace('                if (originalExtensions is not null) MusicLibrary.SupportedExtensions = originalExtensions;' + [char]10, '')
            # On timeout or decode failure, the sentinel FailurePath must leave
            # both the native decoder and the unmodified source URI available.
            $s = $s.Replace('_nativeWavePath is not null && string.Equals(path, _nativeTicket.SourcePath,',
                'string.Equals(_nativeWavePath, _nativeTicket.WavePath, StringComparison.Ordinal) && string.Equals(path, _nativeTicket.SourcePath,')
            $s = $s.Replace('.WrapToIl2Cpp()', '').Replace('_native.TryCast<System.IDisposable>()', '(_native as IDisposable)')
            if ($s.Contains('originalExtensions') -or $s.Contains('MusicLibrary.SupportedExtensions') -or
                !$s.Contains('InstallPreparedBranch(harmony);') -or !$s.Contains('string.Equals(_nativeWavePath, _nativeTicket.WavePath,')) {
                throw 'Unknown native FLAC bridge. Verify the source and fallback paths.'
            }
            $s += [char]10 + [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'MonoFlac.csinc'), $utf8).Replace([string][char]13, '')
        }
    }
    $s = $s.Replace('Il2CppStringArray', 'string[]')
    if ($s -cmatch 'Il2Cpp|\.Pointer\b|\.TryCast<|DelegateSupport|GameManagerSystem|\.Cast<NativeEntr') {
        throw "Unconverted Unity API in $name ($($Matches[0]))."
    }
    return $s
}

$targets = @(
    'ChessAssets.cs', 'ChessClockDigits.cs', 'ChessNativeMenu.cs', 'ChessPresentation.cs',
    'ChessPresentation.Rendering.cs', 'ChessSeatLift.cs', 'FlacMusicPlayerPatches.cs',
    'LilithNativeMemoBookAdapter.cs', 'MiniGameDialoguePluginRuntime.cs',
    'NativeNoteWriteProvenance.cs', 'OldMaidCardVisuals.cs', 'OldMaidDiscardLayer.cs',
    'OldMaidNativeBridge.cs', 'OldMaidNativeBridge.RoundEnd.cs', 'OldMaidNativeBridge.Ui.cs',
    'OldMaidPresentation.cs', 'OldMaidPresentation.Rendering.cs', 'OldMaidSpatialCardVisual.cs',
    'Plugin.cs', 'UnityDesktopArtifactPresenter.cs'
)
$edits = [ordered]@{}
foreach ($name in $targets) {
    $file = Get-Item -LiteralPath (Join-Path $root.FullName $name)
    if ($file.LinkType -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Linked source: $name" }
    $edits[$file.FullName] = Convert-UnitySource $name ([IO.File]::ReadAllText($file.FullName, $utf8))
}
foreach ($edit in $edits.GetEnumerator()) {
    [IO.File]::WriteAllText($edit.Key, $edit.Value, $utf8)
}
