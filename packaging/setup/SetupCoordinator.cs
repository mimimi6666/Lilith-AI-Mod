using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LilithGameBridgeContracts;

namespace LilithSetup;

public sealed record PreparedSetup(string WorkRoot, string GameRoot, string GameSha256,
    SetupRelease Release, bool VoiceEnabled, IReadOnlyList<InstallFile> Files, IReadOnlyList<string> Directories,
    SetupWorkToken WorkToken, LegacyPlan? LegacyPlan = null)
{
    public string? LegacyBackupPath { get; internal set; }
    public IReadOnlySet<string> ReusedRoots { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<InstallFile> ReusedFiles { get; init; } = [];
    public bool LegacyVoiceDependenciesReused { get; init; }
    public bool VoiceDependenciesMigrated { get; init; }
    public int LegacyDependencyArtifactsImported { get; init; }
}

public static class SetupCoordinator
{
    public const string ProductRoot = "BepInEx/data/LilithTextInjector";
    public const string InstalledSetup = ProductRoot + "/setup/Lilith-AI-Mod-1.0.0-Beta.5-Setup.exe";

    public static string ValidateGameRoot(string path)
    {
        var root = ResolveSelectedGameRoot(path);
        if (!Directory.Exists(root) || !File.Exists(SetupPackage.Under(root, "Lilith.exe"))
            || !Directory.Exists(SetupPackage.Under(root, "Lilith_Data")))
            throw new SetupFailure("game_folder_invalid");
        MonoGameBootstrap.RequireMonoLayout(root);
        RequireStopped(root);
        return root;
    }

    public static string ResolveSelectedGameRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':')
            throw new SetupFailure("path_invalid");
        path = Path.GetFullPath(path);
        SetupPackage.SafeRelative(path[3..].TrimEnd('\\', '/').Replace('\\', '/'));
        // Resolve only the game directory explicitly selected by the player.
        // Junctions encountered inside its MOD payload remain rejected by LocalPath.
        for (var attempts = 0; attempts < 16; attempts++)
        {
            var parts = path[3..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            var cursor = Path.GetPathRoot(path)!;
            var resolved = false;
            for (var index = 0; index < parts.Length; index++)
            {
                cursor = Path.Combine(cursor, parts[index]);
                if (!Directory.Exists(cursor)) break;
                var info = new DirectoryInfo(cursor);
                if ((info.Attributes & FileAttributes.ReparsePoint) == 0) continue;
                var target = info.ResolveLinkTarget(returnFinalTarget: true)
                    ?? throw new SetupFailure("path_linked");
                path = Path.Combine([target.FullName, .. parts.Skip(index + 1)]);
                resolved = true;
                break;
            }
            if (!resolved) return SetupPackage.LocalPath(path);
        }
        throw new SetupFailure("path_linked");
    }

    public static void RequireStopped(string gameRoot)
    {
        foreach (var name in new[] { "Lilith", "LilithRuntime", "LilithControlCenter", "LilithVoiceHost", "python", "pythonw" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        var location = process.MainModule?.FileName;
                        if (location is not null && location.StartsWith(gameRoot + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase))
                            throw new SetupFailure("close_game");
                    }
                    catch (System.ComponentModel.Win32Exception) { /* Unrelated/inaccessible processes are not evidence of a destination lock. */ }
                    catch (InvalidOperationException) { /* Process exited before inspection. */ }
                }
            }
        }
    }

    public static async Task<LegacyPlan> InspectExistingAsync(string gameRoot, bool voiceEnabled,
        IProgress<SetupProgress>? progress, CancellationToken token)
    {
        gameRoot = ValidateGameRoot(gameRoot);
        EnsureNoPendingInstallation(gameRoot);
        MonoGameBootstrap.RequireCompatibleGame(gameRoot);
        progress?.Report(new("InspectExisting"));
        await Task.CompletedTask;
        token.ThrowIfCancellationRequested();
        // Updates use scoped replacement; no legacy inventory, hash scan or backup prompt.
        return new LegacyPlan(LegacyPlanState.None, gameRoot, [], 0, [], voiceEnabled: voiceEnabled);
    }

    private static void EnsureNoPendingInstallation(string gameRoot)
    {
        if (LegacyInstallation.HasPending(gameRoot)
            || File.Exists(SetupPackage.Under(gameRoot, InstallTransaction.StateDirectoryName + "/transaction.jsonl")))
            throw new SetupFailure("interrupted_transaction");
    }

    private static IProgress<LegacyProgress> LegacyProgressAdapter(IProgress<SetupProgress>? progress) =>
        new InlineProgress<LegacyProgress>(value => progress?.Report(new(value.Phase, null,
            value.TotalBytes > 0 ? Math.Clamp((double)value.CompletedBytes / value.TotalBytes, 0, 1) : null)));

    public static async Task<PreparedSetup> PrepareAsync(SetupRelease release, string mainArchive,
        string? dependencyArchive, string gameRoot, bool voiceEnabled, string preset,
        IProgress<SetupProgress>? progress, CancellationToken token, LegacyPlan? acceptedLegacy = null)
    {
        gameRoot = ValidateGameRoot(gameRoot);
        MonoGameBootstrap.RequireCompatibleGame(gameRoot);
        if (preset is not ("mainland" or "global" or "auto" or "offline"))
            throw new SetupFailure("source_invalid");
        EnsureNoPendingInstallation(gameRoot);
        var reuseVoiceDependencies = voiceEnabled && !FastInstallTransaction.HasPending(gameRoot)
            && VoicePreparation.InstalledUsesSharedMedia(gameRoot)
            && FastInstallTransaction.HasInstallation(gameRoot)
            && await VoicePreparation.TryReusePreparedDependenciesAsync(gameRoot, token);
        var self = SetupPackage.LocalPath(Environment.ProcessPath ?? throw new SetupFailure("setup_path_missing"));
        var setupBytes = new FileInfo(self).Length;
        var parent = Path.GetDirectoryName(gameRoot) ?? throw new SetupFailure("game_folder_invalid");
        var rootKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(gameRoot.ToUpperInvariant())))[..16];
        var workspace = SetupPackage.Under(parent, ".LilithAI-Setup-" + rootKey);
        Directory.CreateDirectory(workspace);
        SetupPackage.LocalPath(workspace);
        var work = SetupPackage.Under(workspace, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        await File.WriteAllTextAsync(Path.Combine(work, ".lilith-work"), release.ReleaseName, token);
        var workToken = SetupWorkCleanup.Capture(work, release.ReleaseName);
        try
        {
        var gameDigest = MonoGameBootstrap.GameSha256.ToLowerInvariant();
        var main = Path.Combine(work, "main");
        progress?.Report(new("PackageCheck"));
        var reusedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var payload = await SetupPackage.ExtractMainAsync(mainArchive, release, main, progress, token, value =>
        {
            MonoGameBootstrap.RequirePayload(value);
            if (voiceEnabled)
            {
                var shared = VoicePreparation.UsesSharedMedia(value);
                if (reuseVoiceDependencies && VoicePreparation.InstalledUsesSharedMedia(gameRoot) != shared)
                    reuseVoiceDependencies = false;
            }
            reusedRoots.UnionWith(FastInstallTransaction.GetReusableRoots(gameRoot, value));
            if (!voiceEnabled || !reuseVoiceDependencies)
                reusedRoots.RemoveWhere(root => root.StartsWith(ProductRoot + "/voice", StringComparison.OrdinalIgnoreCase));
            var archiveSkips = new HashSet<string>(reusedRoots.Select(FastInstallTransaction.PayloadRoot), StringComparer.OrdinalIgnoreCase);
            if (!voiceEnabled)
            {
                // Archive-only omission; do not claim existing installed voice data
                // as an owned reused component when voice was not selected.
                archiveSkips.Add("voice-materials");
                archiveSkips.UnionWith(value.Files.Where(file => file.Component == "voice-host").Select(file => file.Path));
            }
            return archiveSkips;
        }, additionalOutputBytes: checked(setupBytes + MonoGameBootstrap.CorlibBytes));
        var files = new List<InstallFile>();
        await AddGeneratedAsync(work, files, MonoGameBootstrap.CorlibTarget,
            MonoGameBootstrap.ReadPlayerCorlib(gameRoot), token);
        var reusedFiles = new List<InstallFile>();
        var legacyVoiceDependenciesReused = false;
        var migratedVoiceDependencies = false;
        var legacyDependencyArtifactsImported = 0;
        if (voiceEnabled && !reuseVoiceDependencies && !FastInstallTransaction.HasPending(gameRoot))
        {
            progress?.Report(new("VoicePrepare"));
            var legacyFiles = await VoicePreparation.TryReuseLegacyDependenciesAsync(gameRoot, main, work,
                release.VoiceSplitManifestSha256, token);
            if (legacyFiles is not null)
            {
                reuseVoiceDependencies = legacyVoiceDependenciesReused = true;
                reusedFiles.AddRange(legacyFiles);
            }
        }
        foreach (var file in payload.Files)
        {
            if (file.Path.StartsWith("voice-materials/", StringComparison.Ordinal)) continue;
            // The clean loader's changelog stays in the archive as documentation;
            // it is not a runtime input and must not claim the game's root file.
            if (file.Component == "loader" && file.Path == "changelog.txt") continue;
            if (!voiceEnabled && file.Component == "voice-host") continue;
            if (!InstallTransaction.IsSupportedTarget(file.Path)) throw new SetupFailure("main_target_scope");
            if (reusedRoots.Any(root => file.Path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)))
            {
                reusedFiles.Add(new("", file.Path, file.Length, file.Sha256));
                continue;
            }
            var source = SetupPackage.Under(main, file.Path);
            files.Add(new(Path.GetRelativePath(work, source).Replace('\\', '/'), file.Path, file.Length, file.Sha256));
        }
        if (voiceEnabled)
        {
            string? dependencies = null;
            var voicePreset = preset;
            if (dependencyArchive is null && !reuseVoiceDependencies && !FastInstallTransaction.HasPending(gameRoot)
                && VoicePreparation.UsesSharedMedia(payload))
            {
                dependencies = await VoiceDependencyUpgrade.TryStageAsync(gameRoot, work, release, setupBytes, progress, token);
                migratedVoiceDependencies = dependencies is not null;
            }
            if (dependencyArchive is not null && !reuseVoiceDependencies)
            {
                if (LegacyVoiceArchive.IsPrebuiltArchive(dependencyArchive))
                {
                    dependencies = Path.Combine(work, "dependencies");
                    await SetupPackage.ExtractDependenciesAsync(dependencyArchive, release, dependencies, progress, token,
                        additionalOutputBytes: setupBytes);
                }
                else
                {
                    var imported = await LegacyVoiceArchive.ImportAsync(dependencyArchive, main,
                        release.VoiceSplitManifestSha256, Path.Combine(workspace, "download-cache"), progress, token);
                    legacyDependencyArtifactsImported = imported.ImportedArtifacts + imported.ReusedArtifacts;
                    if (imported.Complete) voicePreset = "offline";
                    else if (preset == "offline") throw new SetupFailure("offline_dependencies_missing");
                }
            }
            if (voicePreset == "offline" && dependencies is null && !reuseVoiceDependencies
                && !Directory.Exists(Path.Combine(workspace, "download-cache")))
                throw new SetupFailure("offline_dependencies_missing");
            progress?.Report(new(dependencies is null && !reuseVoiceDependencies && voicePreset != "offline" ? "DownloadDependencies" : "VoicePrepare"));
            var voiceFiles = await VoicePreparation.PrepareAsync(main, dependencies, work, gameRoot,
                release.VoiceSplitManifestSha256, voicePreset, progress, token, reuseVoiceDependencies);
            if (reuseVoiceDependencies) reusedRoots.Add(ProductRoot + "/voice-runtime/python");
            var coreTargets = files.ToDictionary(file => file.TargetRelativePath, StringComparer.OrdinalIgnoreCase);
            foreach (var voiceFile in voiceFiles)
            {
                if (reusedRoots.Any(root => voiceFile.TargetRelativePath.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)))
                {
                    reusedFiles.Add(voiceFile with { SourceRelativePath = "" });
                    continue;
                }
                if (!coreTargets.TryGetValue(voiceFile.TargetRelativePath, out var coreFile)) files.Add(voiceFile);
                else if (coreFile.Bytes != voiceFile.Bytes || !coreFile.Sha256.Equals(voiceFile.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new SetupFailure("voice_payload_collision");
            }
        }
        await LocalScenePreparation.AddBindingsAsync(work, gameRoot, files, reusedRoots, token);
        var plugin = files.SingleOrDefault(file => file.TargetRelativePath == "BepInEx/plugins/LilithTextInjector.dll")
            ?? throw new SetupFailure("plugin_missing");
        var trust = LilithGameBridgeTrustManifest.CreateCanonicalBytes(gameRoot, "Lilith.exe", gameDigest,
            plugin.TargetRelativePath, plugin.Sha256);
        await AddGeneratedAsync(work, files, ProductRoot + "/runtime/" + LilithGameBridgeTrustManifest.ManifestFileName, trust, token);
        await AddGeneratedAsync(work, files, ProductRoot + "/runtime/" + LilithGameBridgeTrustManifest.DigestFileName,
            LilithGameBridgeTrustManifest.CreateDigestFileBytes(trust), token);
        // The running self-contained setup is retained for Windows uninstall.
        var setupCopy = SetupPackage.Under(work, "generated/setup.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(setupCopy)!);
        await using (var input = new FileStream(SetupPackage.LocalPath(self), FileMode.Open, FileAccess.Read, FileShare.Read))
        await using (var output = new FileStream(setupCopy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await input.CopyToAsync(output, token);
        files.Add(new("generated/setup.exe", InstalledSetup, new FileInfo(setupCopy).Length,
            await SetupPackage.HashAsync(setupCopy, token)));
        progress?.Report(new("CheckDestination"));
        progress?.Report(new("ReadyToInstall", null, 1));
        return new(work, gameRoot, gameDigest, release, voiceEnabled, files, payload.Directories ?? [], workToken)
            { ReusedRoots = reusedRoots, ReusedFiles = reusedFiles,
                VoiceDependenciesMigrated = migratedVoiceDependencies,
                LegacyVoiceDependenciesReused = legacyVoiceDependenciesReused,
                LegacyDependencyArtifactsImported = legacyDependencyArtifactsImported };
        }
        catch
        {
            progress?.Report(new("Cleanup"));
            await SetupWorkCleanup.CleanupAsync(workToken);
            throw;
        }
    }

    private static async Task AddGeneratedAsync(string work, List<InstallFile> files, string target,
        byte[] bytes, CancellationToken token)
    {
        var relative = "generated/" + target;
        var path = SetupPackage.Under(work, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await stream.WriteAsync(bytes, token);
        files.Add(new(relative, target, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()));
    }

    public static async Task<TransactionResult> InstallAsync(PreparedSetup prepared,
        IProgress<SetupProgress>? progress, CancellationToken token, bool integrateWindows = true)
    {
        TransactionResult result;
        try
        {
            result = await InstallCoreAsync(prepared, progress, token, integrateWindows);
        }
        catch
        {
            if (!LegacyInstallation.HasPending(prepared.GameRoot)
                && !File.Exists(SetupPackage.Under(prepared.GameRoot, InstallTransaction.StateDirectoryName + "/transaction.jsonl")))
            {
                progress?.Report(new("Cleanup"));
                await SetupWorkCleanup.CleanupAsync(prepared.WorkToken);
            }
            throw;
        }
        if (result.State != TransactionState.RecoveryRequired)
        {
            progress?.Report(new("Cleanup"));
            var cleanup = await SetupWorkCleanup.CleanupAsync(prepared.WorkToken);
            if (!cleanup.Removed && result.State == TransactionState.Installed && result.ErrorCode is null)
                result = result with { ErrorCode = "staging_cleanup_incomplete" };
        }
        return result;
    }

    public static Task<SetupWorkCleanupResult> DiscardAsync(PreparedSetup prepared) =>
        SetupWorkCleanup.CleanupAsync(prepared.WorkToken);

    private static async Task<TransactionResult> InstallCoreAsync(PreparedSetup prepared,
        IProgress<SetupProgress>? progress, CancellationToken token, bool integrateWindows)
    {
        ValidateGameRoot(prepared.GameRoot);
        await MonoGameBootstrap.RequireInstallFilesAsync(prepared.WorkRoot, prepared.Files, token);
        MonoGameBootstrap.RequireCompatibleGame(prepared.GameRoot);
        RequireStopped(prepared.GameRoot);
        var adapter = new InlineProgress<InstallProgress>(value => progress?.Report(new("InstallFiles", null,
            value.TotalFiles == 0 ? 0 : (double)value.CompletedFiles / value.TotalFiles)));
        var result = await FastInstallTransaction.InstallAsync(prepared.WorkRoot, prepared.GameRoot,
            prepared.Files, prepared.Release.Version, prepared.ReusedRoots, prepared.ReusedFiles,
            prepared.Directories, adapter, token);
        if (result.State != TransactionState.Installed) return result;
        try { UnityBootstrap.DisableConsole(prepared.GameRoot); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SetupFailure)
        { result = result with { ErrorCode = "console_configuration_incomplete" }; }
        // Optional voice readiness never rolls back a successful core installation.
        // The full dependency/import audit already ran on the publisher's clean build.
        if (prepared.VoiceEnabled)
        {
            try
            {
                progress?.Report(new("VerifyVoice"));
                if (!await VoicePreparation.TryReusePreparedDependenciesAsync(prepared.GameRoot, CancellationToken.None))
                    result = result with { ErrorCode = "voice_setup_incomplete" };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SetupFailure
                or InvalidOperationException or System.ComponentModel.Win32Exception)
            { result = result with { ErrorCode = "voice_setup_incomplete" }; }
        }
        if (integrateWindows)
        {
            try { SetupRegistration.Register(prepared.GameRoot, prepared.Release); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
                or System.Security.SecurityException or InvalidOperationException or SetupFailure)
            { result = result with { ErrorCode = "windows_registration_incomplete" }; }
        }
        return result;
    }
    public static async Task<TransactionResult> RecoverAsync(string gameRoot,
        IProgress<SetupProgress>? progress, CancellationToken token, bool integrateWindows = true)
    {
        gameRoot = SetupPackage.LocalPath(gameRoot);
        RequireStopped(gameRoot);
        if (FastInstallTransaction.HasPending(gameRoot))
            return new(TransactionState.RecoveryRequired, 0, 0, [], "reinstall_required");
        TransactionResult result;
        if (!LegacyInstallation.HasPending(gameRoot))
            result = await InstallTransaction.RecoverInterruptedAsync(gameRoot, cancellationToken: token);
        else
        {
            progress?.Report(new("RestoreLegacy"));
            var legacy = await LegacyInstallation.RecoverOrRestoreAsync(gameRoot, LegacyProgressAdapter(progress), token);
            result = new(legacy.State switch
            {
                LegacyState.Restored => TransactionState.RolledBack,
                LegacyState.Committed => TransactionState.Installed,
                LegacyState.None => TransactionState.NoInstallation,
                LegacyState.Cancelled => TransactionState.Cancelled,
                _ => TransactionState.RecoveryRequired
            }, 0, 0, legacy.BlockedPaths, legacy.ErrorCode)
                { LegacyBackupPath = legacy.Token?.BackupRoot };
        }
        if (result.State == TransactionState.Installed && integrateWindows)
        {
            try
            {
                SetupRegistration.Register(gameRoot, SetupPackage.LoadEmbeddedRelease()
                    ?? throw new SetupFailure("release_missing"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SetupFailure
                or System.Runtime.InteropServices.COMException or System.Security.SecurityException or InvalidOperationException)
            { return result with { ErrorCode = "windows_registration_incomplete" }; }
        }
        return result;
    }

    public static async Task<TransactionResult> UninstallAsync(string gameRoot,
        IProgress<SetupProgress>? progress, CancellationToken token, bool integrateWindows = true)
    {
        gameRoot = SetupPackage.LocalPath(gameRoot);
        RequireStopped(gameRoot);
        if (LegacyInstallation.HasPending(gameRoot))
        {
            var recovered = await RecoverAsync(gameRoot, progress, token, integrateWindows: false);
            if (recovered.State is not (TransactionState.Installed or TransactionState.RolledBack or TransactionState.NoInstallation))
                return recovered;
        }
        var adapter = new InlineProgress<InstallProgress>(value => progress?.Report(new("UninstallFiles", null,
            value.TotalFiles == 0 ? 0 : (double)value.CompletedFiles / value.TotalFiles)));
        var result = FastInstallTransaction.HasInstallation(gameRoot) || FastInstallTransaction.HasPending(gameRoot)
            ? await FastInstallTransaction.UninstallAsync(gameRoot, token)
            : await InstallTransaction.UninstallAsync(gameRoot, adapter, token);
        if (result.State == TransactionState.Uninstalled && integrateWindows)
        {
            try { SetupRegistration.Unregister(gameRoot); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException
                or InvalidOperationException or SetupFailure)
            { return result with { ErrorCode = "windows_registration_incomplete" }; }
        }
        return result;
    }

    private sealed class InlineProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
