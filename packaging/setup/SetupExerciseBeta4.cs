using System.Security.Cryptography;
using System.Text.Json;

namespace LilithSetup;

// Opt-in fixture only. Neither of these archives is an input to the upgrade.
internal static class SetupExerciseBeta4
{
    private const string Runtime = SetupCoordinator.ProductRoot + "/voice-runtime";
    private static readonly SetupRelease Beta4 = new(1, "Lilith-AI-Mod-1.0.0-Beta.4", "1.0.0-Beta.4",
        new("Lilith-AI-Mod-1.0.0-Beta.4-Main.zip", 4826168253,
            "c749eb2ca3d58229fab5a26754b760bb81ce9a13ddb0b98719cd75bb70501bf4"),
        "e2762c5b165b3891c42923f04f2ea07e1e6d9d07328faa79ecf936c8695440b7",
        "b0c7c3b36d708b78f0f9eeff90d6640481c9d630f7abdd4d0a5f0feb4d726c52",
        new("LilithDependencies-voice-cu128-prebuilt-20261008.zip", 3704435802,
            "d682ad33514fe1336d27acc2cccdbf97a8a8e75c01a530113063aceaf1dd3f18"),
        "ea4fabe6d4774e3f798a5e9926db44b7be5f82171d2ca8b41134ad05946b1e1d");

    private static async Task VerifyAsync(FileStream file, ReleaseArchive pin, CancellationToken token)
    {
        if (Path.GetFileName(file.Name) != pin.FileName || file.Length != pin.Bytes
            || !Convert.ToHexString(await SHA256.HashDataAsync(file, token)).Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("exercise_beta4_archive_mismatch");
    }

    internal static async Task<TransactionResult> SeedAsync(string evidence, string game, string dependencies,
        IProgress<SetupProgress> progress, CancellationToken token)
    {
        if (SetupPackage.LocalPath(game) != SetupPackage.Under(evidence, "fixture-game 中文")
            || FastInstallTransaction.HasInstallation(game))
            throw new SetupFailure("exercise_beta4_fixture_invalid");
        var stage = SetupPackage.Under(evidence, "beta4-seed");
        if (Directory.Exists(stage)) throw new SetupFailure("exercise_beta4_fixture_invalid");
        var oldMain = SetupPackage.Under(Path.GetDirectoryName(dependencies)!, Beta4.MainPackage.FileName);
        var main = Path.Combine(stage, "main");
        var prebuilt = Path.Combine(stage, "dependencies");
        progress.Report(new("Beta4Verify"));
        // Hold both inputs against replacement throughout extraction. The normal
        // extractors also check both signed-off manifests and every selected entry.
        await using var mainFile = File.OpenRead(SetupPackage.LocalPath(oldMain));
        await using var voiceFile = File.OpenRead(SetupPackage.LocalPath(dependencies));
        await VerifyAsync(mainFile, Beta4.MainPackage, token);
        await VerifyAsync(voiceFile, Beta4.VoiceDependencies, token);
        Directory.CreateDirectory(stage);
        progress.Report(new("Beta4Extract"));
        var payload = await SetupPackage.ExtractMainAsync(oldMain, Beta4, main, null, token,
            _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "dotnet", "changelog.txt", "BepInEx/data", "BepInEx/unity-libs",
                "BepInEx/plugins/LilithChess", "BepInEx/plugins/MiniGameVoice", "BepInEx/plugins/OldMaidCards"
            });
        var files = payload.Files.Where(f => (f.Component is "loader" or "game-plugin" or "cursor-guard")
                && !f.Path.StartsWith("dotnet/", StringComparison.OrdinalIgnoreCase) && f.Path != "changelog.txt")
            .Select(f => new InstallFile("main/" + f.Path, f.Path, f.Length, f.Sha256)).ToList();
        if (files.Count != 51) throw new SetupFailure("exercise_beta4_loader_inventory");
        await SetupPackage.ExtractDependenciesAsync(dependencies, Beta4, prebuilt, null, token);
        // Use the real prebuilt path for the v1 marker, generated lock, .ready,
        // and absolute pyvenv home bound to this specific fixture's python-base.
        files.AddRange(await VoicePreparation.PrepareAsync(main, prebuilt, stage, game,
            Beta4.VoiceSplitManifestSha256, "offline", progress, token));
        progress.Report(new("Beta4Seed"));
        var result = await FastInstallTransaction.InstallAsync(stage, game, files, Beta4.Version, token: token);
        SetupExerciseDiagnostics.RequireCleanInstallation(result, "seed_beta4");
        if (!FastInstallTransaction.HasInstallation(game)) throw new SetupFailure("exercise_beta4_receipt_missing");
        CheckVoice(game, upgraded: false);
        return result;
    }

    internal static void CheckPrepared(PreparedSetup setup, bool upgrade)
    {
        var cache = Path.Combine(Path.GetDirectoryName(setup.WorkRoot)!, "download-cache");
        if (setup.VoiceDependenciesMigrated != upgrade || setup.LegacyVoiceDependenciesReused
            || setup.LegacyDependencyArtifactsImported != 0 || setup.ReusedRoots.Contains(Runtime + "/python") == upgrade
            || Directory.Exists(cache) || File.Exists(cache))
            throw new SetupFailure("exercise_beta4_offline_upgrade_failed");
        // Preparation must leave the installed tree alone until commit.
        CheckVoice(setup.GameRoot, upgraded: !upgrade);
    }

    internal static void CheckVoice(string game, bool upgraded)
    {
        var runtime = SetupPackage.Under(game, Runtime);
        using var marker = JsonDocument.Parse(File.ReadAllBytes(SetupPackage.Under(runtime, "python/lilith-component.json")));
        var component = upgraded ? VoicePreparation.PreparedDependencyComponentId : VoicePreparation.LegacyDependencyComponentId;
        if (marker.RootElement.GetProperty("componentId").GetString() != component
            || VoicePreparation.InstalledUsesSharedMedia(game) != upgraded
            || File.Exists(Path.Combine(runtime, "python/Lib/site-packages/torch/lib/dnnl.lib")) == upgraded
            || !File.Exists(Path.Combine(runtime, ".ready"))
            || !File.ReadLines(Path.Combine(runtime, "python/pyvenv.cfg")).Contains("home = " + Path.Combine(runtime, "python-base")))
            throw new SetupFailure("exercise_beta4_voice_state_invalid");
    }
}
