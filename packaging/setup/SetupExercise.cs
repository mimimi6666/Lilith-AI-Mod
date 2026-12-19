using System.Diagnostics;
using System.Text.Json;

namespace LilithSetup;

// Explicit diagnostic: the destination must be a newly created evidence directory.
// It never accepts an existing game root or registers a fixture with Windows.
internal static class SetupExercise
{
    public static async Task RunAsync(string evidence, string mainArchive, string dependencies,
        string unityPlayerFixture, bool legacy = false, bool legacyDependencies = false, bool beta4 = false)
    {
        var release = SetupPackage.LoadEmbeddedRelease() ?? throw new SetupFailure("release_missing");
        var game = SetupPackage.Under(evidence, "fixture-game 中文");
        if (beta4 && (legacy || legacyDependencies || dependencies is "none" or "online"
            || Directory.Exists(game) || File.Exists(game))) throw new SetupFailure("exercise_beta4_fixture_invalid");
        Directory.CreateDirectory(game);
#if LILITH_MONO_SETUP
        var source = Path.GetDirectoryName(SetupPackage.LocalPath(unityPlayerFixture))!;
        MonoGameBootstrap.RequireCompatibleGame(source);
        foreach (var relative in new[] { "Lilith.exe", "UnityPlayer.dll", "MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll",
            "Lilith_Data/Managed/Assembly-CSharp.dll", "Lilith_Data/Managed/spine-unity.dll", "Lilith_Data/Managed/mscorlib.dll" })
        {
            var destination = SetupPackage.Under(game, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(SetupPackage.Under(source, relative), destination, overwrite: false);
        }
        MonoGameBootstrap.RequireCompatibleGame(game);
#else
        Directory.CreateDirectory(Path.Combine(game, "Lilith_Data"));
        await File.WriteAllTextAsync(Path.Combine(game, "Lilith.exe"), "ISOLATED INSTALLER FIXTURE; NOT AN EXECUTABLE");
        await File.WriteAllTextAsync(Path.Combine(game, "GameAssembly.dll"), "ISOLATED GAME ASSEMBLY FIXTURE");
        // Explicit fixture input preserves the real version admission; no production bypass.
        var unityFixture = SetupPackage.LocalPath(unityPlayerFixture);
        UnityBootstrap.RequireCompatibleVersion(FileVersionInfo.GetVersionInfo(unityFixture).FileVersion);
        File.Copy(unityFixture, Path.Combine(game, "UnityPlayer.dll"), overwrite: false);
#endif
        var voice = dependencies != "none";
        var oldFiles = legacy ? await SeedLegacyAsync(game, voice) : new Dictionary<string, string>();
        var otherMod = SetupPackage.Under(game, "BepInEx/plugins/OtherMod.fixture");
        Directory.CreateDirectory(Path.GetDirectoryName(otherMod)!);
        await File.WriteAllTextAsync(otherMod, "synthetic other MOD remains");
        var dependencyArchive = dependencies is "none" or "online" ? null : SetupPackage.LocalPath(dependencies);
        if (legacyDependencies && (dependencyArchive is null || LegacyVoiceArchive.IsPrebuiltArchive(dependencyArchive)))
            throw new SetupFailure("exercise_legacy_dependency_archive_required");
        var phases = new List<string>();
        var stopwatch = Stopwatch.StartNew();
        var phaseTimings = new List<object>();
        var installationResults = new List<(string Phase, TransactionResult Result)>();
        var voiceDependenciesMigrated = false;
        bool? voiceFullImportsPassed = null;
        bool? localSceneInstalledImportsPassed = null;
        object[] InstalledWarnings() => installationResults.Where(item => item.Result.ErrorCode is not null)
            .Select(item => (object)new { phase = item.Phase, code = item.Result.ErrorCode }).ToArray();
        async Task WriteDiagnosticsAsync() => await File.WriteAllTextAsync(Path.Combine(evidence, "installed-diagnostics.json"),
            JsonSerializer.Serialize(new
            {
                installedWarnings = InstalledWarnings(),
                installationResults = installationResults.Select(item => new
                { phase = item.Phase, state = item.Result.State.ToString(), errorCode = item.Result.ErrorCode }),
                beta4, voiceDependenciesMigrated, voiceFullImportsPassed, localSceneInstalledImportsPassed,
                screenCaptured = false, inferencePerformed = false
            }, new JsonSerializerOptions { WriteIndented = true }));
        var progress = new ImmediateProgress(value =>
        {
            if (beta4 && value.Phase == "DownloadDependencies")
                throw new SetupFailure("exercise_beta4_unexpected_download");
            if (phases.LastOrDefault() == value.Phase) return;
            phases.Add(value.Phase);
            phaseTimings.Add(new { phase = value.Phase, elapsedSeconds = stopwatch.Elapsed.TotalSeconds });
            File.AppendAllText(Path.Combine(evidence, "progress.txt"), value.Phase + Environment.NewLine);
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromHours(2));
        if (beta4)
        {
            var seed = await SetupExerciseBeta4.SeedAsync(evidence, game, dependencyArchive!, progress, timeout.Token);
            installationResults.Add(("seed_beta4", seed));
            dependencyArchive = null;
            await WriteDiagnosticsAsync();
        }
        var prepared = await SetupCoordinator.PrepareAsync(release, mainArchive, dependencyArchive, game,
            voice, dependencies == "online" ? "mainland" : "offline", progress, timeout.Token);
        voiceDependenciesMigrated = prepared.VoiceDependenciesMigrated;
        if (beta4)
        {
            SetupExerciseBeta4.CheckPrepared(prepared, upgrade: true);
            if (!phases.Contains("VoiceUpgrade")) throw new SetupFailure("exercise_beta4_upgrade_phase_missing");
        }
        if (legacyDependencies && prepared.LegacyDependencyArtifactsImported == 0)
            throw new SetupFailure("exercise_legacy_archive_not_imported");
        foreach (var old in oldFiles)
            if (await SetupPackage.HashAsync(SetupPackage.Under(game, old.Key), timeout.Token) != old.Value)
                throw new SetupFailure("exercise_legacy_changed_during_prepare");
        var installed = await SetupCoordinator.InstallAsync(prepared, progress, timeout.Token, integrateWindows: false);
        installationResults.Add(("install", installed));
        await WriteDiagnosticsAsync();
        SetupExerciseDiagnostics.RequireCleanInstallation(installed, "install");
        if (beta4) SetupExerciseBeta4.CheckVoice(game, upgraded: true);
#if LILITH_MONO_SETUP
        await CheckInstalledMonoAsync(game, prepared.Files, timeout.Token);
#endif
        var miniGameFilesVerifiedAfterInstall = await SetupExerciseDiagnostics.ValidateMiniGameFilesAsync(game, prepared.Files, timeout.Token);
        if (legacy && InstallTransaction.GameAssetRoots.Any(root => File.Exists(SetupPackage.Under(game, root + "/obsolete.fixture"))))
            throw new SetupFailure("exercise_mini_game_obsolete_asset_retained");
        if (Directory.Exists(prepared.WorkRoot)) throw new SetupFailure("exercise_stage_cleanup_incomplete");
        if (prepared.LegacyBackupPath is not null || installed.LegacyBackupPath is not null
            || Directory.EnumerateDirectories(evidence).Any(path => Path.GetFileName(path).StartsWith(".LilithAI-Backups-")))
            throw new SetupFailure("exercise_unexpected_legacy_backup");
        var firstInstallSeconds = stopwatch.Elapsed.TotalSeconds;
        var dependency = SetupPackage.Under(game, SetupCoordinator.ProductRoot + "/voice-runtime/python/Lib/site-packages/torch/__init__.py");
        var dependencyTime = voice ? File.GetLastWriteTimeUtc(dependency) : default;
        var dependencyDll = SetupPackage.Under(game, SetupCoordinator.ProductRoot + "/voice-runtime/python/Lib/site-packages/torch/lib/torch_cpu.dll");
        var dependencyDllTime = voice ? File.GetLastWriteTimeUtc(dependencyDll) : default;
        if (legacyDependencies)
        {
            // Synthetic September shape: no new markers or fast receipt. An
            // unrelated old lock cannot authorize reuse; this release's Main does.
            foreach (var relative in new[] { SetupCoordinator.ProductRoot + "/voice-runtime/python/lilith-component.json",
                SetupCoordinator.ProductRoot + "/voice-runtime/" + VoicePreparation.ReusedDependencyMarker,
                InstallTransaction.StateDirectoryName + "/" + FastInstallTransaction.ReceiptName })
                File.Delete(SetupPackage.Under(game, relative));
            await File.WriteAllTextAsync(SetupPackage.Under(game, SetupCoordinator.ProductRoot + "/voice-runtime/voice-packages.lock.json"),
                "{\"syntheticObsoleteLock\":true}", timeout.Token);
        }
        var updatePhaseIndex = phases.Count;
        var update = await SetupCoordinator.PrepareAsync(release, mainArchive, legacyDependencies ? null : dependencyArchive, game,
            voice, "offline", progress, timeout.Token);
        if (beta4)
        {
            SetupExerciseBeta4.CheckPrepared(update, upgrade: false);
            if (phases.Skip(updatePhaseIndex).Contains("VoiceUpgrade")) throw new SetupFailure("exercise_beta4_duplicate_upgrade");
        }
        if (legacyDependencies && (!update.LegacyVoiceDependenciesReused || update.LegacyDependencyArtifactsImported != 0
            || phases.Skip(updatePhaseIndex).Contains("DownloadDependencies")
            || File.Exists(SetupPackage.Under(game, SetupCoordinator.ProductRoot + "/voice-runtime/" + VoicePreparation.ReusedDependencyMarker))))
            throw new SetupFailure("exercise_legacy_dependency_reuse_failed");
        if (legacyDependencies)
            await ValidateLegacyRejectionsAsync(game, evidence, update.WorkRoot, release.VoiceSplitManifestSha256, timeout.Token);
        if (voice && !update.ReusedRoots.Contains(SetupCoordinator.ProductRoot + "/voice-runtime/python"))
            throw new SetupFailure("exercise_dependency_not_reused");
        var updated = await SetupCoordinator.InstallAsync(update, progress, timeout.Token, integrateWindows: false);
        installationResults.Add(("update", updated));
        await WriteDiagnosticsAsync();
        SetupExerciseDiagnostics.RequireCleanInstallation(updated, "update");
        if (beta4) SetupExerciseBeta4.CheckVoice(game, upgraded: true);
#if LILITH_MONO_SETUP
        await CheckInstalledMonoAsync(game, update.Files, timeout.Token);
#endif
        var miniGameFilesVerifiedAfterUpdate = await SetupExerciseDiagnostics.ValidateMiniGameFilesAsync(game, update.Files, timeout.Token);
        if (Directory.Exists(update.WorkRoot)) throw new SetupFailure("exercise_update_stage_cleanup_incomplete");
        if (voice && (File.GetLastWriteTimeUtc(dependency) != dependencyTime || File.GetLastWriteTimeUtc(dependencyDll) != dependencyDllTime))
            throw new SetupFailure("exercise_dependency_rewritten");
        if (legacyDependencies && !await VoicePreparation.TryReusePreparedDependenciesAsync(game, timeout.Token))
            throw new SetupFailure("exercise_legacy_dependency_marker_upgrade_failed");
        var updateSeconds = stopwatch.Elapsed.TotalSeconds - firstInstallSeconds;
        var diagnosticsStarted = stopwatch.Elapsed.TotalSeconds;
        if (voice)
        {
            voiceFullImportsPassed = false;
            await WriteDiagnosticsAsync();
            var voiceProbeWork = SetupPackage.Under(evidence, "voice-validation");
            Directory.CreateDirectory(voiceProbeWork);
            await VoicePreparation.ValidateInstalledAsync(game, voiceProbeWork, timeout.Token);
            voiceFullImportsPassed = true;
            await WriteDiagnosticsAsync();
        }
        localSceneInstalledImportsPassed = false;
        await WriteDiagnosticsAsync();
        await SetupExerciseDiagnostics.ValidateLocalSceneAsync(game, evidence, timeout.Token);
        localSceneInstalledImportsPassed = true;
        await WriteDiagnosticsAsync();
        var installedDiagnosticsSeconds = stopwatch.Elapsed.TotalSeconds - diagnosticsStarted;
        var runtime = SetupPackage.Under(game, SetupCoordinator.ProductRoot + "/runtime/LilithRuntime.exe");
        var temporary = SetupPackage.Under(evidence, "runtime-temp");
        Directory.CreateDirectory(temporary);
        var start = new ProcessStartInfo(runtime) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(runtime)! };
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "COMSPEC" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        start.Environment["PATH"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
        start.Environment["TEMP"] = start.Environment["TMP"] = temporary;
        var processHome = Path.Combine(temporary, "process-home");
        Directory.CreateDirectory(processHome);
        start.Environment["USERPROFILE"] = processHome;
        foreach (var (name, relative) in new[] { ("LOCALAPPDATA", "AppData/Local"), ("APPDATA", "AppData/Roaming") })
        {
            var folder = Path.Combine(processHome, relative);
            Directory.CreateDirectory(folder);
            start.Environment[name] = folder;
        }
        start.ArgumentList.Add("smoke"); start.ArgumentList.Add("--compact");
        start.ArgumentList.Add("--profile-root"); start.ArgumentList.Add(Path.Combine(temporary, "new-profile"));
        using var process = Process.Start(start) ?? throw new SetupFailure("exercise_runtime_start");
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        var output = await stdout;
        var errors = await stderr;
        if (process.ExitCode != 0)
        {
            // Private opt-in fixture evidence, never embedded in a distribution.
            await File.WriteAllTextAsync(Path.Combine(evidence, "runtime-smoke.stdout.json"), output);
            await File.WriteAllTextAsync(Path.Combine(evidence, "runtime-smoke.stderr.txt"), errors);
            throw new SetupFailure("exercise_runtime_failed");
        }
        using var report = JsonDocument.Parse(output);
        var probe = report.RootElement.GetProperty("probe");
        var shutdown = report.RootElement.GetProperty("shutdown");
        if (!probe.GetProperty("noPromptSubmitted").GetBoolean() || !probe.GetProperty("catalogSurfaceValid").GetBoolean()
            || !shutdown.GetProperty("processExited").GetBoolean() || !shutdown.GetProperty("readySentinelRemoved").GetBoolean())
            throw new SetupFailure("exercise_runtime_receipt");
        var privateSentinel = SetupPackage.Under(game, SetupCoordinator.ProductRoot + "/conversation-history-v1/fixture.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(privateSentinel)!);
        await File.WriteAllTextAsync(privateSentinel, "synthetic personal data must survive removal");
        var uninstalled = await SetupCoordinator.UninstallAsync(game, progress, timeout.Token, integrateWindows: false);
        if (uninstalled.State != TransactionState.Uninstalled) throw new SetupFailure("exercise_uninstall_" + uninstalled.State);
        await SetupExerciseDiagnostics.ValidateMiniGameRemovalAsync(game, update.Files, timeout.Token);
#if LILITH_MONO_SETUP
        MonoGameBootstrap.RequireCompatibleGame(game);
        if (File.Exists(SetupPackage.Under(game, InstallTransaction.MonoPatcher)))
            throw new SetupFailure("exercise_mono_patcher_not_removed");
#endif
        if (!File.Exists(privateSentinel) || !File.Exists(Path.Combine(game, "Lilith.exe"))
            || !File.Exists(Path.Combine(game, "winhttp.dll")) || File.Exists(runtime)
            || await File.ReadAllTextAsync(otherMod) != "synthetic other MOD remains"
            || File.Exists(SetupPackage.Under(game, SetupCoordinator.InstalledSetup)))
            throw new SetupFailure("exercise_removal_scope");
        if (legacy)
        {
            if (prepared.LegacyBackupPath is not null) throw new SetupFailure("exercise_unexpected_legacy_backup");
            if (await File.ReadAllTextAsync(SetupPackage.Under(game,
                    SetupCoordinator.ProductRoot + "/conversation-history-v1/old-fixture.txt"), timeout.Token)
                != "synthetic preexisting history remains in place")
                throw new SetupFailure("exercise_legacy_personal_data_changed");
        }
        await File.WriteAllTextAsync(Path.Combine(evidence, "integration-evidence.json"), JsonSerializer.Serialize(new
        {
            release = release.ReleaseName, voice, legacy, mainSha256 = release.MainPackage.Sha256,
            beta4, voiceDependenciesMigrated, beta4OfflineUpgradeAndReuseVerified = beta4,
            installedFiles = installed.InstalledFiles, removedFiles = uninstalled.RemovedFiles,
            gameAndPersonalDataPreserved = true, sharedLoaderPreserved = true, otherModsPreserved = true,
#if LILITH_MONO_SETUP
            monoInstallAndUpdateVerified = true, monoPatcherRemoved = true,
#endif
            realRuntimeStarted = true, nativeCatalogValid = true, noPromptSubmitted = true,
            voiceQuickStartupChecked = voice, voiceQuickStartupPassed = voice ? true : (bool?)null,
            voiceFullImportsPassed, localSceneInstalledImportsPassed, installedWarnings = InstalledWarnings(),
            miniGameFilesVerifiedAfterInstall, miniGameFilesVerifiedAfterUpdate,
            miniGameOwnedRootsRemoved = true, miniGameSharedDependenciesPreserved = true,
            installedDiagnosticsSeconds, windowsRegistrationExercised = false,
            ownedStageRemoved = true,
            legacyBackupPreserved = false, legacyFiles = oldFiles.Count,
            updateCompleted = true, dependencyReused = voice, firstInstallSeconds, updateSeconds, phaseTimings,
            legacyDependencyArchiveArtifacts = prepared.LegacyDependencyArtifactsImported,
            legacyInstalledDependenciesReused = legacyDependencies && update.LegacyVoiceDependenciesReused,
            legacyUpdateArchiveOmitted = legacyDependencies,
            legacyUpdateOfflineRequired = legacyDependencies,
            legacyUpdatePythonFilesUnchanged = legacyDependencies,
            legacyMissingDependencyRejected = legacyDependencies,
            legacyWrongVersionRejected = legacyDependencies,
            legacyBrokenImportRejected = legacyDependencies,
            partialLegacyVoiceWithoutHost = legacy && voice,
            liveGameOrSynthesisAcceptance = false, phases
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task ValidateLegacyRejectionsAsync(string game, string evidence, string preparedWork,
        string splitManifestSha256, CancellationToken token)
    {
        // This test intentionally damages only the newly created fixture, then
        // restores the same bytes before its normal update transaction starts.
        game = SetupPackage.LocalPath(game);
        evidence = SetupPackage.LocalPath(evidence);
        if (!game.StartsWith(Path.TrimEndingDirectorySeparator(evidence) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("exercise_legacy_probe_scope");
        var probeWork = SetupPackage.Under(evidence, "legacy-rejection-probes");
        Directory.CreateDirectory(probeWork);
        var results = new Dictionary<string, bool>();
        async Task RequireRejected(string scenario)
        {
            var reused = await VoicePreparation.TryReuseLegacyDependenciesAsync(game, Path.Combine(preparedWork, "main"),
                probeWork, splitManifestSha256, token);
            results[scenario] = reused is null;
            await File.WriteAllTextAsync(Path.Combine(evidence, "legacy-rejection-evidence.json"),
                JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }), CancellationToken.None);
            if (reused is not null) throw new SetupFailure("exercise_legacy_" + scenario + "_accepted");
        }
        var site = SetupPackage.Under(game, SetupCoordinator.ProductRoot + "/voice-runtime/python/Lib/site-packages");
        var dll = SetupPackage.Under(site, "torch/lib/torch_cpu.dll");
        var heldDll = SetupPackage.Under(probeWork, "held-torch_cpu.dll");
        File.Move(dll, heldDll);
        try { await RequireRejected("missing_dependency"); }
        finally { File.Move(heldDll, dll); }

        var metadataDirectory = Directory.EnumerateDirectories(site, "numpy-*.dist-info").Single();
        var metadata = SetupPackage.Under(metadataDirectory, "METADATA");
        var originalMetadata = await File.ReadAllBytesAsync(metadata, token);
        try
        {
            var text = System.Text.Encoding.UTF8.GetString(originalMetadata);
            var changed = System.Text.RegularExpressions.Regex.Replace(text, "(?m)^Version: [^\\r\\n]+", "Version: 0.0.invalid");
            if (changed == text) throw new SetupFailure("exercise_legacy_metadata_fixture");
            await File.WriteAllTextAsync(metadata, changed, token);
            await RequireRejected("wrong_version");
        }
        finally { await File.WriteAllBytesAsync(metadata, originalMetadata, CancellationToken.None); }

        var module = SetupPackage.Under(site, "numpy/__init__.py");
        var originalModule = await File.ReadAllBytesAsync(module, token);
        try
        {
            await File.AppendAllTextAsync(module, "\nraise RuntimeError('synthetic broken installed dependency')\n", token);
            await RequireRejected("broken_import");
        }
        finally { await File.WriteAllBytesAsync(module, originalModule, CancellationToken.None); }
    }

#if LILITH_MONO_SETUP
    private static async Task CheckInstalledMonoAsync(string game, IReadOnlyList<InstallFile> files, CancellationToken token)
    {
        MonoGameBootstrap.RequireCompatibleGame(game);
        foreach (var relative in new[] { "winhttp.dll", "doorstop_config.ini", "BepInEx/core/BepInEx.dll",
            MonoGameBootstrap.CorlibTarget, InstallTransaction.MonoPatcher, "BepInEx/plugins/LilithTextInjector.dll",
            "BepInEx/plugins/LilithCursorGuard/LilithCursorGuard.dll" })
        {
            var pin = files.SingleOrDefault(file => file.TargetRelativePath == relative);
            if (pin is null || !await InstallTransaction.MatchesAsync(SetupPackage.Under(game, relative), pin.Bytes, pin.Sha256, token))
                throw new SetupFailure("exercise_mono_install_mismatch");
        }
    }
#endif

    private static async Task<Dictionary<string, string>> SeedLegacyAsync(string game, bool voice)
    {
        var product = SetupCoordinator.ProductRoot + "/";
        var contents = new Dictionary<string, string>
        {
            ["BepInEx/plugins/LilithTextInjector.dll"] = "synthetic old plugin, never executed",
            [product + "runtime/LilithRuntime.exe"] = "synthetic old runtime, never executed",
            [product + "runtime/LilithRuntime.dll"] = "synthetic old runtime library",
            [product + "runtime/custom-user-file.txt"] = "synthetic obsolete program data removed on update",
            [product + "control-center/LilithControlCenter.exe"] = "synthetic old center, never executed",
            [product + "control-center/LilithControlCenter.dll"] = "synthetic old center library"
        };
        foreach (var root in InstallTransaction.GameAssetRoots)
            contents[root + "/obsolete.fixture"] = "synthetic obsolete mini-game asset, never loaded";
        if (voice)
        {
            // Reproduce the report after the old VoiceHost EXE was already removed.
            foreach (var path in new[] { "python/Scripts/python.exe", "gpt-sovits/api_v2.py",
                "requirements-inference.txt", "config/zh-cpu.yaml", "config/ja-cpu.yaml", ".ready",
                "logs/old.log", "custom-model/private.bin" })
                contents[product + "voice-runtime/" + path] = "synthetic old voice fixture: " + path;
            contents[product + "voice/reference.wav"] = "synthetic old reference, never played";
        }
        var manifest = product + "installed-files.json";
        contents[manifest] = JsonSerializer.Serialize(new
        {
            version = "legacy-fixture", files = new Dictionary<string, string[]> { ["core"] = contents.Keys.ToArray() }
        });
        var hashes = new Dictionary<string, string>();
        foreach (var item in contents)
        {
            var path = SetupPackage.Under(game, item.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, item.Value);
            hashes[item.Key] = await SetupPackage.HashAsync(path);
        }
        var personal = SetupPackage.Under(game, product + "conversation-history-v1/old-fixture.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(personal)!);
        await File.WriteAllTextAsync(personal, "synthetic preexisting history remains in place");
        return hashes;
    }

    private sealed class ImmediateProgress(Action<SetupProgress> report) : IProgress<SetupProgress>
    { public void Report(SetupProgress value) => report(value); }
}
