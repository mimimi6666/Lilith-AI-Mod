using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LilithSetup;

internal static class MiniGameComponentChecks
{
    private static readonly string[] Roots =
        ["BepInEx/plugins/OldMaidCards", "BepInEx/plugins/LilithChess", "BepInEx/plugins/MiniGameVoice"];
    private static readonly string[] Shared =
        ["BepInEx/plugins/ChessLibrary.dll", "BepInEx/plugins/Ardalis.SmartEnum.dll"];

    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        foreach (var component in Roots)
        {
            check(InstallTransaction.IsSupportedTarget(component + "/asset.bin"), "mini-game asset admitted: " + component);
            check(!InstallTransaction.IsSupportedTarget(component + "Other/asset.bin")
                && !InstallTransaction.IsSupportedTarget(component + "/../OtherMod/asset.bin")
                && !InstallTransaction.IsSupportedTarget(component), "mini-game admission retains exact directory boundary");
        }
        foreach (var dependency in Shared)
            check(InstallTransaction.IsSupportedTarget(dependency)
                && !InstallTransaction.IsSupportedTarget(dependency + ".backup")
                && !InstallTransaction.IsSupportedTarget(dependency + "/other.bin"), "shared game dependency admission is exact");

        var game = Directory.CreateDirectory(Path.Combine(root, "mini-game assets 中文")).FullName;
        Write(game, "Lilith.exe", "game");
        Write(game, "BepInEx/plugins/OtherMod/keep.bin", "other mod");
        Write(game, "BepInEx/data/LilithTextInjector/conversation-history-v1/keep.txt", "player fixture");
        foreach (var component in Roots)
        {
            Write(game, component + "/obsolete.bin", "old owned asset");
            Write(game, component + "Other/keep.bin", "adjacent other mod");
        }
        foreach (var dependency in Shared) Write(game, dependency, "shared bytes");
        var first = Stage(root, "mini-first", Assets("first.bin", "first asset", includeShared: true));
        var installed = await FastInstallTransaction.InstallAsync(first.Root, game, first.Files, "1.0.0-Beta.4");
        check(installed.State == TransactionState.Installed && FastInstallTransaction.HasInstallation(game),
            "new mini-game roots commit a recognized receipt");
        check(await SetupExerciseDiagnostics.ValidateMiniGameFilesAsync(game, first.Files, CancellationToken.None) == 5,
            "actual release diagnostic verifies installed mini-game assets and shared dependencies");
        Write(game, Shared[0], "changed byte");
        var changedDependencyRejected = false;
        try { await SetupExerciseDiagnostics.ValidateMiniGameFilesAsync(game, first.Files, CancellationToken.None); }
        catch (SetupFailure error) { changedDependencyRejected = error.Code == "exercise_mini_game_payload_mismatch"; }
        finally { Write(game, Shared[0], "shared bytes"); }
        check(changedDependencyRejected, "release diagnostic rejects same-size changed mini-game DLL");
        foreach (var component in Roots)
            check(File.ReadAllText(SetupPackage.Under(game, component + "/first.bin")) == "first asset"
                && !File.Exists(SetupPackage.Under(game, component + "/obsolete.bin")), "old assets replaced within owned root");

        var second = Stage(root, "mini-second", Assets("second.bin", "second asset", includeShared: true));
        installed = await FastInstallTransaction.InstallAsync(second.Root, game, second.Files, "1.0.0-Beta.4");
        check(installed.State == TransactionState.Installed && FastInstallTransaction.HasInstallation(game),
            "installed mini-game roots update without pre-uninstall");
        foreach (var component in Roots)
            check(File.ReadAllText(SetupPackage.Under(game, component + "/second.bin")) == "second asset"
                && !File.Exists(SetupPackage.Under(game, component + "/first.bin")), "update removes stale mini-game content");

        foreach (var dependency in Shared)
        {
            var contents = Assets("third.bin", "must not install", includeShared: true);
            contents[dependency] = "incompatible shared bytes";
            var conflict = Stage(root, "mini-conflict-" + Path.GetFileName(dependency), contents);
            var rejected = await FastInstallTransaction.InstallAsync(conflict.Root, game, conflict.Files, "1.0.0-Beta.4");
            check(rejected.State == TransactionState.Failed && rejected.ErrorCode == "existing_file_conflict"
                && !FastInstallTransaction.HasPending(game)
                && File.ReadAllText(SetupPackage.Under(game, dependency)) == "shared bytes"
                && Roots.All(component => File.ReadAllText(SetupPackage.Under(game, component + "/second.bin")) == "second asset"),
                "conflicting shared game DLL cannot delete prior assets or overwrite another MOD dependency");
        }
        foreach (var component in Roots)
        {
            var locked = Stage(root, "mini-locked-" + Path.GetFileName(component), Assets("third.bin", "blocked asset"));
            using var held = new FileStream(SetupPackage.Under(game, component + "/second.bin"),
                FileMode.Open, FileAccess.Read, FileShare.Read);
            var rejected = await FastInstallTransaction.InstallAsync(locked.Root, game, locked.Files, "1.0.0-Beta.4");
            check(rejected.State == TransactionState.Failed && !FastInstallTransaction.HasPending(game)
                && Roots.All(candidate => File.Exists(SetupPackage.Under(game, candidate + "/second.bin"))),
                "locked mini-game content is rejected before any owned root removal");
        }
        var removed = await FastInstallTransaction.UninstallAsync(game);
        check(removed.State == TransactionState.Uninstalled && Roots.All(component => !Directory.Exists(SetupPackage.Under(game, component))),
            "uninstall removes the three exact mini-game component roots");
        await SetupExerciseDiagnostics.ValidateMiniGameRemovalAsync(game, second.Files, CancellationToken.None);
        check(true, "actual release removal diagnostic verifies new roots absent and shared DLL bytes retained");
        check(Shared.All(dependency => File.ReadAllText(SetupPackage.Under(game, dependency)) == "shared bytes")
            && Roots.All(component => File.ReadAllText(SetupPackage.Under(game, component + "Other/keep.bin")) == "adjacent other mod")
            && File.ReadAllText(SetupPackage.Under(game, "BepInEx/plugins/OtherMod/keep.bin")) == "other mod"
            && File.Exists(SetupPackage.Under(game, "BepInEx/data/LilithTextInjector/conversation-history-v1/keep.txt"))
            && File.ReadAllText(SetupPackage.Under(game, "Lilith.exe")) == "game", "mini-game uninstall preserves shared DLLs and unrelated data");

        var interruptedGame = Directory.CreateDirectory(Path.Combine(root, "mini-interrupted")).FullName;
        var partial = Stage(root, "mini-partial", Assets("partial.bin", "partial asset", includeShared: true));
        var failure = await FastInstallTransaction.InstallAsync(partial.Root, interruptedGame, partial.Files, "1.0.0-Beta.4",
            phaseHook: phase => { if (phase == "moved") throw new IOException("synthetic interruption"); });
        check(failure.State == TransactionState.RecoveryRequired && FastInstallTransaction.HasPending(interruptedGame)
            && !FastInstallTransaction.HasInstallation(interruptedGame), "interrupted mini-game installation records bounded new roots");
        removed = await FastInstallTransaction.UninstallAsync(interruptedGame);
        check(removed.State == TransactionState.Uninstalled
            && Roots.All(component => !Directory.Exists(SetupPackage.Under(interruptedGame, component)))
            && Shared.All(dependency => File.Exists(SetupPackage.Under(interruptedGame, dependency)))
            && !FastInstallTransaction.HasPending(interruptedGame), "pending-only mini-game uninstall removes owned assets and keeps shared DLLs");

        var forged = Directory.CreateDirectory(Path.Combine(root, "mini-forged-scope")).FullName;
        Write(forged, "BepInEx/plugins/OtherMod/keep.bin", "keep");
        Write(forged, InstallTransaction.StateDirectoryName + "/" + FastInstallTransaction.PendingName,
            JsonSerializer.Serialize(new { SchemaVersion = "lilith-fast-install/v1", GameRoot = forged,
                Version = "1.0.0-Beta.4", Targets = new[] { "BepInEx/plugins" } }));
        removed = await FastInstallTransaction.UninstallAsync(forged);
        check(removed.State == TransactionState.Failed && removed.ErrorCode == "pending_invalid"
            && File.ReadAllText(SetupPackage.Under(forged, "BepInEx/plugins/OtherMod/keep.bin")) == "keep",
            "new pending scope cannot claim the whole plugins directory");

        var legacy = Directory.CreateDirectory(Path.Combine(root, "mini-journaled-transaction")).FullName;
        var legacyStage = Stage(root, "mini-legacy-stage", Assets("asset.bin", "owned asset", includeShared: true));
        installed = await InstallTransaction.InstallAsync(legacyStage.Root, legacy, legacyStage.Files, "1.0.0-Beta.4");
        check(installed.State == TransactionState.Installed && InstallTransaction.HasInstallation(legacy),
            "journaled transaction also admits new mini-game payload");
        removed = await InstallTransaction.UninstallAsync(legacy);
        check(removed.State == TransactionState.Uninstalled && removed.RemovedFiles == Roots.Length
            && Shared.All(dependency => File.ReadAllText(SetupPackage.Under(legacy, dependency)) == "shared bytes")
            && Roots.All(component => !File.Exists(SetupPackage.Under(legacy, component + "/asset.bin"))),
            "journaled uninstall treats both generic game DLLs as shared");
    }

    private static Dictionary<string, string> Assets(string fileName, string content, bool includeShared = false)
    {
        var files = Roots.ToDictionary(component => component + "/" + fileName, _ => content);
        if (includeShared) foreach (var dependency in Shared) files.Add(dependency, "shared bytes");
        return files;
    }
    private static void Write(string root, string relative, string content)
    {
        var path = SetupPackage.Under(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }
    private static (string Root, List<InstallFile> Files) Stage(string root, string name, Dictionary<string, string> contents)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var files = new List<InstallFile>();
        foreach (var pair in contents)
        {
            var source = "payload/" + pair.Key;
            Write(directory, source, pair.Value);
            var bytes = Encoding.UTF8.GetBytes(pair.Value);
            files.Add(new(source, pair.Key, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))));
        }
        return (directory, files);
    }
}
