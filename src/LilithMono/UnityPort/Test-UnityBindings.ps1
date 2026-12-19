#Requires -Version 7.2
# Read-only check against the actual Mono player, the generated projection and
# its five private reference copies. No Unity or game binary is executed.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ManagedRoot,
    [Parameter(Mandatory)][string] $CecilPath,
    [Parameter(Mandatory)][string] $SourceRoot,
    [string] $ReferenceRoot = (Join-Path $SourceRoot '..\refs')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[void][Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $CecilPath).Path)
if (!('RestoreStrippedUnity' -as [type])) {
    $refs = @((Resolve-Path -LiteralPath $CecilPath).Path) + @(Get-ChildItem "$PSHome\ref\*.dll" | ForEach-Object FullName)
    Add-Type -Path "$PSScriptRoot\RestoreStrippedUnity.cs" -ReferencedAssemblies $refs
}
$gameRoot = [IO.Path]::GetFullPath((Join-Path $ManagedRoot '..\..'))
[RestoreStrippedUnity]::ValidatePlayer($gameRoot)
$modules = [Collections.Generic.List[IDisposable]]::new()

function Open-UnityModule([string] $directory, [string] $file) {
    $assembly = [Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $directory $file))
    $modules.Add($assembly)
    return $assembly
}

function Test-UnityAccess([string] $pluginDirectory, [string] $managedDirectory, [string] $buildReferences) {
    # Resolve generic operands to their definitions, not just their instantiated
    # names. In particular the music shortcuts read SingletonBehaviour<T>.s_instance
    # without causing the game to allocate a player.
    $patcher = Open-UnityModule (Join-Path $pluginDirectory '..\patchers') 'LilithBindings.dll'
    $needed = @{}
    foreach ($name in 'Assembly-CSharp', 'spine-unity') {
        $resource = @($patcher.Resources | Where-Object Name -CEQ "$name.dll.access")
        if ($resource.Count -ne 1) { throw "Missing access resource for $name" }
        $lines = [Text.Encoding]::UTF8.GetString($resource[0].GetResourceData()).Trim().Split([char]10)
        $installed = Open-UnityModule $managedDirectory "$name.dll"
        if ($lines[0].Trim() -cne $installed.Mvid.ToString()) { throw "Access resource mismatch for $name" }
        $needed[$name] = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($entry in $lines | Select-Object -Skip 1) {
            if (!$needed[$name].Add($entry.Trim())) { throw "Duplicate access entry for $name" }
        }
    }
    $count = 0
    foreach ($live in $true,$false) {
        $options = [Mono.Cecil.ReaderParameters]::new()
        $resolver = [Mono.Cecil.DefaultAssemblyResolver]::new()
        $modules.Add($resolver)
        $options.AssemblyResolver = $resolver
        if (!$live) { $resolver.AddSearchDirectory((Resolve-Path -LiteralPath $buildReferences).Path) }
        $resolver.AddSearchDirectory((Resolve-Path -LiteralPath $managedDirectory).Path)
        $inputAssembly = [Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $pluginDirectory 'LilithTextInjector.dll'), $options)
        $modules.Add($inputAssembly)
        foreach ($ref in @($inputAssembly.GetMemberReferences()) + @($inputAssembly.GetTypeReferences())) {
            $isType = $ref -is [Mono.Cecil.TypeReference]
            $scope = if ($isType) { $ref.Scope.Name } else { $ref.DeclaringType.Scope.Name }
            if ($scope -cnotmatch '^(Unity|spine-|Assembly-CSharp)' -or $needed.ContainsKey($scope) -ne $live) { continue }
            $resolved = $ref.Resolve()
            if (!$resolved) { throw "Missing dependency $($ref.FullName)" }
            if (!$resolved.IsPublic -and !($isType -and $resolved.IsNestedPublic)) {
                if (!$live -or !$needed[$scope].Contains($resolved.FullName)) {
                    throw "Inaccessible game reference $($resolved.FullName)"
                }
            }
            $count++
        }
    }
    return $count
}

function Get-UnityMethod($module, [string] $typeName, [string] $methodName) {
    $type = $module.GetType($typeName)
    if (!$type) { throw "Missing Mono target type $typeName" }
    $methods = @($type.Methods | Where-Object Name -CEQ $methodName)
    if ($methods.Count -ne 1) { throw "Missing or ambiguous Mono target $typeName.$methodName" }
    return $methods[0]
}

function Assert-UnitySource([string] $name, [string[]] $snippets) {
    $s = [IO.File]::ReadAllText((Join-Path $SourceRoot $name))
    foreach ($snippet in $snippets) {
        if (!$s.Contains($snippet)) { throw "Missing converted code in $name ($snippet)" }
    }
    if ($s -cmatch 'Il2Cpp|\.Pointer\b|\.TryCast<|DelegateSupport|GameManagerSystem|\.Cast<NativeEntr') {
        throw "Unconverted reference in $name ($($Matches[0]))"
    }
}

try {
    $game = Open-UnityModule $ManagedRoot 'Assembly-CSharp.dll'
    $spine = Open-UnityModule $ManagedRoot 'spine-unity.dll'
    $plugin = Open-UnityModule (Join-Path $SourceRoot '..\plugins') 'LilithTextInjector.dll'
    $awake = Get-UnityMethod $plugin 'LilithTextInjector.Plugin' 'Awake'
    $register = Get-UnityMethod $plugin 'LilithTextInjector.DialogueManagerUpdatePatch' 'RegisterMonoShutdown'
    if (@($plugin.GetType('LilithTextInjector.Plugin').Methods | Where-Object Name -CEQ 'OnDestroy').Count -ne 0 -or
        @($awake.Body.Instructions | Where-Object { "$_" -match 'DialogueManagerUpdatePatch::RegisterMonoShutdown\(' }).Count -ne 1 -or
        @($register.Body.Instructions | Where-Object { "$_" -match 'UnityEngine.Application::add_quitting\(' }).Count -ne 1) {
        throw 'Mono must register process cleanup on Unity quit, never on object destruction.'
    }
    # Native and MOD window tops must use the same desktop coordinate space.
    # In the cropped player, Camera.ScreenToWorldPoint takes local pixels.
    $desktopMap = Get-UnityMethod $game 'LilithWindow' 'DesktopToWorld'
    $nativeMap = Get-UnityMethod $game 'ActiveWindowCollider' 'Win32ToWorld'
    $platformMap = Get-UnityMethod $plugin 'LilithTextInjector.DialogueManagerUpdatePatch' 'TryConvertDesktopRectToWorld'
    if (@($nativeMap.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -ceq $desktopMap.FullName }).Count -ne 1 -or
        @($platformMap.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -ceq $desktopMap.FullName }).Count -ne 2 -or
        @($platformMap.Body.Instructions | Where-Object { "$_" -match 'Camera::|::GetVirtualScreenBounds\(' }).Count) {
        throw 'Mono window platforms must map both corners through the native desktop projection.'
    }
    # Window colliders and screen-edge colliders have different owners. Never
    # ship the old full-width floor or a second below-ground rescue to Mono.
    $motion = $plugin.GetType('LilithTextInjector.DialogueManagerUpdatePatch')
    $surfaces = Get-UnityMethod $plugin $motion.FullName 'EnumerateActionShowcasePlatformWindows'
    $desktop = Get-UnityMethod $plugin $motion.FullName 'EnumerateActionShowcaseDesktopWindows'
    $surfaceCalls = $surfaces.Body.Instructions | ForEach-Object { "$_" }
    if (
        -not ($surfaceCalls -match 'LilithWindow::get_MovementBounds\(') -or
        -not ($surfaceCalls -match 'LilithWindow::get_Monitors\(') -or
        -not ($surfaceCalls -match '::TryClipMotionWindowTop\(') -or
        ($surfaceCalls -match '::GetVirtualScreenBounds\(') -or
        @($desktop.Body.Instructions | Where-Object { "$_" -match '::GetVirtualScreenBounds\(' }).Count) {
        throw 'Mono window enumeration must use the native drag area and clip surfaces to enabled displays.'
    }
    if (@($motion.Methods | Where-Object Name -CIn 'MaintainGlobalMotionGround','DestroyGlobalMotionGround','RecoverGlobalMotionCharacterBelowGround').Count -or
        @($motion.Fields | Where-Object Name -CLike '_globalMotionGround*').Count) {
        throw 'Legacy global floor included in the Mono player.'
    }
    $ground = Get-UnityMethod $plugin $motion.FullName 'GetMotionGroundTop'
    $groundQuery = 'System.Single ActiveWindowCollider::GetGroundTopWorldY(System.Single,System.Single)'
    if (@($ground.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -ceq $groundQuery }).Count -ne 1 -or
        @($plugin.GetMemberReferences() | Where-Object { $_.FullName -ceq 'System.Single ActiveWindowCollider::GetGroundTopWorldY()' }).Count) {
        throw 'Mono motion requires a position-aware floor query.'
    }
    $isolate = Get-UnityMethod $plugin $motion.FullName 'RefreshActionShowcaseNativeWindowCollisionIsolation'
    $fields = @($isolate.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.FieldReference] } | ForEach-Object { $_.Operand.Name })
    if ($fields -cnotcontains 'boxColliders' -or $fields -ccontains '_screenEdgeColliders') {
        throw 'Window isolation must leave native monitor floors alone.'
    }
    $harmony = Open-UnityModule (Split-Path -Parent (Resolve-Path -LiteralPath $CecilPath).Path) '0Harmony.dll'
    if (@($plugin.GetTypeReferences() | Where-Object { $_.FullName -match 'Il2Cpp|GameManagerSystem' }).Count) {
        throw 'Mono plugin still references a removed interop type.'
    }
    # BepInEx exposes only referenced members. Reflection must cover members
    # that stay private as well as those made public before loading the game.
    $all = Get-UnityMethod $harmony 'HarmonyLib.AccessTools' '.cctor'
    $writes = @($all.Body.Instructions | Where-Object {
        $_.OpCode.Name -ceq 'stsfld' -and $_.Operand.Name -ceq 'all'
    })
    if ($writes.Count -ne 1 -or ([int]$writes[0].Previous.Operand -band 48) -ne 48) {
        throw 'Check access flags in this version of Harmony.'
    }
    # The new player uses the Spine renderer bounds to detect an underground
    # character. A lifted chess portrait must never write its screen offset to
    # the bounds used by this check. Verify the emitted Mono branch.
    $seat = Get-UnityMethod $plugin 'LilithTextInjector.ChessSeatLift' 'Process'
    $boundOps = @($seat.Body.Instructions | Where-Object {
        $_.Operand -is [Mono.Cecil.FieldReference] -and $_.Operand.DeclaringType.Name -ceq 'MeshGenerator' -and
        $_.Operand.Name -cin 'meshBoundsMin','meshBoundsMax'
    })
    if (@($boundOps | Where-Object { $_.OpCode.Name -cne 'ldfld' }).Count -or
        @($boundOps | ForEach-Object { $_.Operand.Name } | Sort-Object -Unique).Count -ne 2) {
        throw 'Mono chess must read and preserve both native Spine bounds.'
    }
    $noteTargets = Get-UnityMethod $plugin 'LilithTextInjector.NativeNoteWriterOriginScopePatch' 'TargetMethods'
    $nested = @($noteTargets.Body.Instructions | Where-Object {
        $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -ceq 'GetNestedTypes'
    })
    if ($nested.Count -ne 1 -or ([int]$nested[0].Previous.Operand -band 48) -ne 48) {
        throw 'Private or public note iterators cannot be discovered.'
    }
    if (@($game.GetType('CharacterController').Properties | Where-Object { $_.Name -ceq 'IsMovementDisabled' -and $_.SetMethod }).Count -ne 1 -or
        @($game.GetType('LilithControlArbiter').Fields | Where-Object Name -CEQ '_owner').Count -ne 1 -or
        @($game.GetType('MusicLibrary').Fields | Where-Object { $_.Name -ceq 'SupportedExtensions' -and $_.IsStatic -and $_.FieldType.FullName -ceq 'System.String[]' }).Count -ne 1) {
        throw 'A reflected character or music member is missing.'
    }
    $bindings = [ordered]@{
        'DialogueManager' = 'Update EndSnackSeating PlayNodeVoice ForceSay AdvanceDialogue CompleteCurrentNode EndDialogue ForceEndDialogue'
        'Archive' = 'Load'
        'NoteImageSaver' = 'SaveNote'
        'CharacterController' = 'HideAwayUntilSummoned OnDestroy ReleaseSofaSit get_BubbleHeadDropWorldY'
        'LilithControlArbiter' = 'EnterHiddenAway'
        'LilithWalkLeftState' = 'HasReachedLimit'
        'LilithWalkRightState' = 'HasReachedLimit'
        'LilithSitState' = 'OnEnter CancelSit'
        'ActiveWindowCollider' = 'TryGetWindowTopByHandle'
        'LilithWalkBaseState' = 'HasNoGroundAhead'
        'CharacterInteractionHandler' = 'EndDrag HandleMouseDown'
        'DialogueBubbleUI' = 'ShowNode LateUpdate'
        'TypewriterEffect' = 'Play SetIsTyping Stop Skip'
        'PlayerLineController' = 'ShowSnackTimeMenu ShowEntryOptions OnDestroy LateUpdate'
        'AudioManager' = 'PlayBGMFromFile PlayBGM StopBGM StopUserMusic SilenceForProcessExit OnDestroy TickUserMusicPlayback LoadAndPlayBGMRoutine BuildLocalFileUrl GetAudioTypeByExtension'
        'MusicFileMetadata' = 'TryRead TryReadDurationSeconds'
        'MusicPlayerController' = 'Update'
    }
    $hookCount = 0
    foreach ($type in $bindings.Keys) {
        foreach ($name in $bindings[$type].Split(' ')) {
            $target = Get-UnityMethod $game $type $name
            if (!$target.HasBody) { throw "Missing managed body $type.$name" }
            $hookCount++
        }
    }
    $mesh = Get-UnityMethod $spine 'Spine.Unity.MeshGenerator' 'FillVertexData'
    if (!$mesh.HasBody) { throw 'Chess seat lift target unavailable.' }
    $say = @($game.GetType('DialogueManager').Methods | Where-Object Name -CEQ 'Say')
    if ($say.Count -ne 2 -or $say.FullName -cnotcontains 'System.Boolean DialogueManager::Say(System.String,System.String,System.Single,System.Int32,System.Boolean)') {
        throw 'Official application speech overload changed.'
    }
    $hookCount += 2
    $menu = Get-UnityMethod $game 'PlayerLineController' 'ShowSnackTimeMenu'
    $show = Get-UnityMethod $game 'PlayerLineController' 'ShowEntryOptions'
    if ($menu.Body.Instructions.Operand -notcontains $show -or
        $show.FullName -cne 'System.Void PlayerLineController::ShowEntryOptions(System.Collections.Generic.IReadOnlyList`1<PlayerLineEntry>,System.Action`1<PlayerLineEntry>)') {
        throw 'Snack game entry is not on the expected managed callback path.'
    }
    $begin = Get-UnityMethod $game 'DialogueManager' 'BeginDialogue'
    $path = ($begin.Body.Instructions | ForEach-Object ToString) -join ' '
    if ($path -cnotmatch '::CreateRuntimeNode.+::_currentNode.+::PlayNodeVoice.+::Invoke') {
        throw 'Dialogue node and fixed voice ownership order changed.'
    }
    $writers = [ordered]@{
        'WriteNoteBehavior' = 'Begin Tick'
        'BirthdayNoteBehavior' = 'Begin Tick'
        'AnniversaryNote' = 'Tick'
        'PlaytimeMilestoneNote' = 'Tick'
        'DialogueManager' = 'TrySaveNoteSilently StartDialogueByTrigger'
        'LilithStateManager' = 'TrySaveSleepStartupNote SaveSleepStartupNoteNextFrame TrySaveSecondLaunchNote SaveSecondLaunchNoteNextFrame'
    }
    foreach ($stem in 'SaveSleepStartupNoteNextFrame','SaveSecondLaunchNoteNextFrame') {
        $iterator = @($game.GetType('LilithStateManager').NestedTypes | Where-Object { $_.Name.StartsWith("<$stem>d__", [StringComparison]::Ordinal) })
        if ($iterator.Count -ne 1) { throw "Iterator $stem changed." }
        $writers[$iterator[0].FullName] = 'MoveNext'
    }
    $expectedWriters = foreach ($type in $writers.Keys) {
        foreach ($name in $writers[$type].Split(' ')) { (Get-UnityMethod $game $type $name).FullName }
    }
    $save = Get-UnityMethod $game 'NoteImageSaver' 'SaveNote'
    $callers = foreach ($type in $game.GetTypes()) {
        foreach ($method in $type.Methods) {
            if (!$method.HasBody) { continue }
            foreach ($instruction in $method.Body.Instructions) {
                if ($instruction.Operand -is [Mono.Cecil.MethodReference] -and $instruction.Operand.FullName -ceq $save.FullName) {
                    $method.FullName
                    break
                }
            }
        }
    }
    if ($expectedWriters.Count -ne 14 -or $callers.Count -ne 6 -or @($callers | Where-Object { $_ -cnotin $expectedWriters }).Count) {
        throw 'Native note writer coverage drift.'
    }
    $native = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $gameRoot 'UnityPlayer.dll')))
    $restoredCalls = 0
    foreach ($name in [RestoreStrippedUnity]::TargetDLLs) {
        $live = Open-UnityModule $ManagedRoot $name
        $copy = Open-UnityModule $ReferenceRoot $name
        $present = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($type in $live.GetTypes()) {
            foreach ($method in $type.Methods) { [void]$present.Add($method.FullName) }
        }
        foreach ($type in $copy.GetTypes()) {
            foreach ($method in $type.Methods) {
                if (!$method.IsInternalCall -or $present.Contains($method.FullName)) { continue }
                $symbol = $type.FullName + '::' + $method.Name
                if (!$native.Contains($symbol + [char]0)) { throw "Native Unity binding missing $symbol" }
                $restoredCalls++
            }
        }
    }
    if ($restoredCalls -ne 12) { throw "Unexpected restored method count $restoredCalls" }
    Assert-UnitySource 'Plugin.cs' @('ExpectedTargetCount = 14;', '"StartDialogueByTrigger"', '"<SaveSleepStartupNoteNextFrame>d__"', '"<SaveSecondLaunchNoteNextFrame>d__"', 'MonoUnityIdentity.Of(node)')
    Assert-UnitySource 'NativeNoteWriteProvenance.cs' @('("DialogueManager", "StartDialogueByTrigger") => NativeNoteWriterOrigin.OfficialDialogueTriggeredNote')
    Assert-UnitySource 'FlacMusicPlayerPatches.cs' @('InstallPreparedBranch(harmony);', '(_native as IDisposable)?.Dispose()', '!IsPreparedRequest(path) && FlacDecoder.IsFlacFile(path)', 'string.Equals(_nativeWavePath, _nativeTicket.WavePath,')
    $load = Get-UnityMethod $game 'AudioManager' 'LoadAndPlayBGMRoutine'
    $iter = @($load.CustomAttributes | Where-Object { $_.AttributeType.Name -ceq 'IteratorStateMachineAttribute' })
    if ($iter.Count -ne 1) { throw 'Missing native music iterator.' }
    $step = Get-UnityMethod $game $iter[0].ConstructorArguments[0].Value.FullName 'MoveNext'
    $calls = @($step.Body.Instructions | Where-Object {
        $_.OpCode.Name -ceq 'call' -and $_.Operand.FullName -cmatch ' (FlacDecoder::IsFlacFile|AudioManager::(LoadFlacClipRoutine|BuildLocalFileUrl|GetAudioTypeByExtension))\('
    })
    if (($calls.Operand.Name -join ' ') -cne 'IsFlacFile LoadFlacClipRoutine BuildLocalFileUrl GetAudioTypeByExtension') {
        throw 'Native music loader branches changed.'
    }
    foreach ($index in 0,2,3) {
        if ($calls[$index].Previous.Operand.Name -cne 'filePath') { throw 'Music source path no longer matches the ticket.' }
    }
    $hookCount++
    Assert-UnitySource 'MiniGameDialoguePluginRuntime.cs' @('MonoUnityIdentity.Of(previousNode)', 'source.clip == _miniGameOwnedVoiceClip')
    Assert-UnitySource 'ChessAssets.cs' @('sheet.GetPixels32(0)')
    Assert-UnitySource 'OldMaidSpatialCardVisual.cs' @('_uv2 = (Vector2[])uv2.Clone()', '_vertices = new Vector3[points.Length]')
    foreach ($file in 'ChessPresentation.cs','OldMaidPresentation.Rendering.cs') {
        Assert-UnitySource $file @('RenderPipelineManager.beginCameraRendering +=', 'RenderPipelineManager.beginCameraRendering -=')
    }
    $references = Test-UnityAccess (Join-Path $SourceRoot '..\plugins') $ManagedRoot $ReferenceRoot
    [pscustomobject]@{
        UnityReferences = $references
        PatchTargets = $hookCount
        NoteWriters = $expectedWriters.Count
        NoteCallers = $callers.Count
        RestoredBindings = $restoredCalls
        Verified = 'static metadata and generated code only'
    }
}
finally {
    for ($i = $modules.Count - 1; $i -ge 0; $i--) { $modules[$i].Dispose() }
}
