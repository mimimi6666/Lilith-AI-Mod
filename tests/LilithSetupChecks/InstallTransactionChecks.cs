using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LilithSetup;

internal static class InstallTransactionChecks
{
    private const string Version = "Lilith-AI-Mod-1.0.0-Beta.1";
    private const string Product = "BepInEx/data/LilithTextInjector/runtime/app.bin";

    internal static async Task RunAsync(Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Each test owns a fresh small fixture. Leave crash/recovery evidence in
        // temporary storage; production removal is never exercised on live data.
        var root = Path.Combine(Path.GetTempPath(), "LilithInstallTransactionChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var happy = Fixture(root, "happy");
        File.WriteAllText(Path.Combine(happy.Game, "game.exe"), "original game");
        var files = new[] { Write(happy.Stage, "app.bin", Product, "product bytes"),
            Write(happy.Stage, "loader.dll", "winhttp.dll", "loader bytes") };
        var result = await InstallTransaction.InstallAsync(happy.Stage, happy.Game, files, Version);
        check(result.State == TransactionState.Installed && result.InstalledFiles == 2, "transaction installs checked product and loader");
        check(File.ReadAllText(Target(happy.Game, Product)) == "product bytes", "installed bytes match source");
        check(File.Exists(Path.Combine(happy.Game, InstallTransaction.StateDirectoryName, "installed.json")), "ownership receipt committed");
        check(InstallTransaction.HasInstallation(happy.Game), "validated receipt enables read-only installed detection");
        check(!File.Exists(Path.Combine(happy.Game, InstallTransaction.StateDirectoryName, "transaction.jsonl")), "completed journal archived");
        result = await InstallTransaction.InstallAsync(happy.Stage, happy.Game, files, Version);
        check(result.State == TransactionState.Conflict && result.ErrorCode == "already_installed", "existing managed install is not silently overwritten");
        var userFile = Target(happy.Game, "BepInEx/data/LilithTextInjector/history/user-chat.json");
        Directory.CreateDirectory(Path.GetDirectoryName(userFile)!);
        File.WriteAllText(userFile, "fixture personal content");
        result = await InstallTransaction.UninstallAsync(happy.Game);
        check(result.State == TransactionState.Uninstalled && result.RemovedFiles == 1, "uninstall removes owned product file");
        check(!File.Exists(Target(happy.Game, Product)) && File.ReadAllText(Path.Combine(happy.Game, "winhttp.dll")) == "loader bytes",
            "uninstall preserves shared loader");
        check(File.ReadAllText(userFile) == "fixture personal content" && File.ReadAllText(Path.Combine(happy.Game, "game.exe")) == "original game",
            "uninstall preserves chat and game files");
        check(!InstallTransaction.HasInstallation(happy.Game), "removed receipt disables installed detection");

        var unity = Fixture(root, "unity-offline");
        const string unityPath = "BepInEx/unity-libs/2021.3.45.zip";
        files = [Write(unity.Stage, "unity.zip", unityPath, "sealed Unity fixture"), Write(unity.Stage, "app.bin", Product, "product")];
        result = await InstallTransaction.InstallAsync(unity.Stage, unity.Game, files, Version);
        check(result.State == TransactionState.Installed && File.Exists(Target(unity.Game, unityPath)), "main-only install supplies Unity cache");
        result = await InstallTransaction.UninstallAsync(unity.Game);
        check(result.State == TransactionState.Uninstalled && File.ReadAllText(Target(unity.Game, unityPath)) == "sealed Unity fixture"
            && !File.Exists(Target(unity.Game, Product)), "uninstall preserves shared Unity cache and validates parent receipt");
        foreach (var unsupported in new[] { "BepInEx/unity-libs/private.txt", "BepInEx/unity-libs/UnityEngine.dll", "BepInEx/interop/Assembly-CSharp.dll" })
            check(!InstallTransaction.IsSupportedTarget(unsupported), "Unity admission does not grant arbitrary cache or game assembly writes");

        var unityRollback = Fixture(root, "unity-rollback");
        files = [Write(unityRollback.Stage, "unity.zip", unityPath, "cache"), Write(unityRollback.Stage, "bad.bin", Product, "expected")];
        File.WriteAllText(Path.Combine(unityRollback.Stage, "bad.bin"), "tampered");
        result = await InstallTransaction.InstallAsync(unityRollback.Stage, unityRollback.Game, files, Version);
        check(result.State == TransactionState.Failed && !File.Exists(Target(unityRollback.Game, unityPath)), "failed transaction rolls back newly created Unity cache");

        var existing = Fixture(root, "existing");
        files = [Write(existing.Stage, "app.bin", Product, "same")];
        Directory.CreateDirectory(Path.GetDirectoryName(Target(existing.Game, Product))!);
        File.WriteAllText(Target(existing.Game, Product), "same");
        result = await InstallTransaction.InstallAsync(existing.Stage, existing.Game, files, Version);
        check(result.State == TransactionState.Installed && result.InstalledFiles == 0, "identical preexisting file is unowned");
        result = await InstallTransaction.UninstallAsync(existing.Game);
        check(result.State == TransactionState.Uninstalled && File.ReadAllText(Target(existing.Game, Product)) == "same",
            "uninstall retains identical preexisting file");

        var conflict = Fixture(root, "conflict");
        files = [Write(conflict.Stage, "app.bin", Product, "new"), Write(conflict.Stage, "loader.dll", "winhttp.dll", "new loader")];
        File.WriteAllText(Path.Combine(conflict.Game, "winhttp.dll"), "different loader");
        result = await InstallTransaction.InstallAsync(conflict.Stage, conflict.Game, files, Version);
        check(result.State == TransactionState.Conflict && !File.Exists(Target(conflict.Game, Product))
            && File.ReadAllText(Path.Combine(conflict.Game, "winhttp.dll")) == "different loader", "all collisions checked before payload mutation");

        var badHash = Fixture(root, "bad-hash");
        files = [Write(badHash.Stage, "loader.dll", "winhttp.dll", "loader"), Write(badHash.Stage, "app.bin", Product, "expected")];
        File.WriteAllText(Path.Combine(badHash.Stage, "app.bin"), "tampered");
        result = await InstallTransaction.InstallAsync(badHash.Stage, badHash.Game, files, Version);
        check(result.State == TransactionState.Failed && result.ErrorCode == "source_hash_mismatch"
            && !File.Exists(Path.Combine(badHash.Game, "winhttp.dll")) && !File.Exists(Target(badHash.Game, Product)),
            "hash failure rolls back newly introduced shared loader");
        check(!Directory.EnumerateFiles(Path.Combine(badHash.Game, InstallTransaction.StateDirectoryName), "*.part").Any(),
            "partial copy removed by recorded identity");

        var cancel = Fixture(root, "cancel");
        files = [Write(cancel.Stage, "app.bin", Product, "cancel me"), Write(cancel.Stage, "loader.dll", "winhttp.dll", "loader")];
        using (var cancellation = new CancellationTokenSource())
        {
            result = await InstallTransaction.InstallAsync(cancel.Stage, cancel.Game, files, Version,
                new ProgressSink(value => { if (value.Phase == "install") cancellation.Cancel(); }), cancellation.Token);
        }
        check(result.State == TransactionState.Cancelled && !File.Exists(Target(cancel.Game, Product))
            && !File.Exists(Path.Combine(cancel.Game, "winhttp.dll")), "cancellation rolls back actual copied file");

        var preCancel = Fixture(root, "pre-cancel");
        files = [Write(preCancel.Stage, "app.bin", Product, "bytes")];
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            result = await InstallTransaction.InstallAsync(preCancel.Stage, preCancel.Game, files, Version, cancellationToken: cancellation.Token);
        }
        check(result.State == TransactionState.Cancelled && !Directory.EnumerateFileSystemEntries(preCancel.Game).Any(),
            "pre-cancel mutates no destination");

        var validation = Fixture(root, "validation");
        files = [Write(validation.Stage, "app.bin", Product, "validated input")];
        var validatorSawActualFile = false;
        result = await InstallTransaction.InstallAsync(validation.Stage, validation.Game, files, Version, validateInstalled: token =>
        {
            validatorSawActualFile = File.Exists(Target(validation.Game, Product));
            throw new InvalidOperationException("fixture probe failure");
        });
        check(validatorSawActualFile && result.State == TransactionState.Failed && !File.Exists(Target(validation.Game, Product)),
            "installed validation failure remains inside rollback transaction");

        var emptyDirectories = Fixture(root, "empty-directories");
        files = [Write(emptyDirectories.Stage, "app.bin", Product, "runtime")];
        const string emptyHermes = "BepInEx/data/LilithTextInjector/runtime/hermes/source";
        const string existingSkills = "BepInEx/data/LilithTextInjector/runtime/hermes/optional-skills";
        Directory.CreateDirectory(Target(emptyDirectories.Game, existingSkills));
        File.WriteAllText(Path.Combine(Target(emptyDirectories.Game, existingSkills), "user-skill.md"), "user skill");
        var emptyVisibleToValidator = false;
        result = await InstallTransaction.InstallAsync(emptyDirectories.Stage, emptyDirectories.Game, files, Version,
            validateInstalled: token =>
            {
                emptyVisibleToValidator = Directory.Exists(Target(emptyDirectories.Game, emptyHermes))
                    && !Directory.EnumerateFileSystemEntries(Target(emptyDirectories.Game, emptyHermes)).Any();
                return Task.CompletedTask;
            }, emptyDirectories: [emptyHermes, existingSkills]);
        check(result.State == TransactionState.Installed && emptyVisibleToValidator,
            "exact empty product directories exist before installed validation without marker files");
        result = await InstallTransaction.UninstallAsync(emptyDirectories.Game);
        check(result.State == TransactionState.Uninstalled && !Directory.Exists(Target(emptyDirectories.Game, emptyHermes))
            && File.ReadAllText(Path.Combine(Target(emptyDirectories.Game, existingSkills), "user-skill.md")) == "user skill",
            "uninstall removes owned empty directory and preserves preexisting user skill");
        var directoryConflict = Fixture(root, "empty-conflict");
        files = [Write(directoryConflict.Stage, "app.bin", Product, "bytes")];
        result = await InstallTransaction.InstallAsync(directoryConflict.Stage, directoryConflict.Game, files, Version,
            emptyDirectories: [Product + "/child"]);
        check(result.State == TransactionState.InvalidInput && !Directory.EnumerateFileSystemEntries(directoryConflict.Game).Any(),
            "empty directory cannot descend through manifest file");

        var validatorChange = Fixture(root, "validator-change");
        files = [Write(validatorChange.Stage, "app.bin", Product, "original bytes")];
        result = await InstallTransaction.InstallAsync(validatorChange.Stage, validatorChange.Game, files, Version, validateInstalled: token =>
        {
            File.WriteAllText(Target(validatorChange.Game, Product), "changed during probe");
            return Task.CompletedTask;
        });
        check(result.State == TransactionState.Failed && result.PreservedPaths.Contains(Product)
            && File.ReadAllText(Target(validatorChange.Game, Product)) == "changed during probe",
            "post-probe validation detects mutation and preserves changed bytes during rollback");

        var changed = Fixture(root, "changed");
        files = [Write(changed.Stage, "app.bin", Product, "original")];
        await InstallTransaction.InstallAsync(changed.Stage, changed.Game, files, Version);
        File.WriteAllText(Target(changed.Game, Product), "user changed contents");
        result = await InstallTransaction.UninstallAsync(changed.Game);
        check(result.State == TransactionState.Uninstalled && result.PreservedPaths.Contains(Product)
            && File.ReadAllText(Target(changed.Game, Product)) == "user changed contents", "changed installed file is retained");

        var replaced = Fixture(root, "replaced");
        files = [Write(replaced.Stage, "app.bin", Product, "original")];
        await InstallTransaction.InstallAsync(replaced.Stage, replaced.Game, files, Version);
        File.Move(Target(replaced.Game, Product), Path.Combine(replaced.Game, "original.backup"));
        File.WriteAllText(Target(replaced.Game, Product), "original");
        result = await InstallTransaction.UninstallAsync(replaced.Game);
        check(result.State == TransactionState.Uninstalled && result.PreservedPaths.Contains(Product)
            && File.Exists(Target(replaced.Game, Product)), "same-byte replacement with another identity is retained");

        var uninstallCancel = Fixture(root, "uninstall-cancel");
        files = [Write(uninstallCancel.Stage, "one.bin", Product, "one"),
            Write(uninstallCancel.Stage, "two.bin", "BepInEx/data/LilithTextInjector/runtime/two.bin", "two")];
        await InstallTransaction.InstallAsync(uninstallCancel.Stage, uninstallCancel.Game, files, Version);
        using (var cancellation = new CancellationTokenSource())
            result = await InstallTransaction.UninstallAsync(uninstallCancel.Game,
                new ProgressSink(_ => cancellation.Cancel()), cancellation.Token);
        check(result.State == TransactionState.Cancelled && InstallTransaction.HasInstallation(uninstallCancel.Game),
            "cancelled uninstall retains receipt for continuation");
        result = await InstallTransaction.UninstallAsync(uninstallCancel.Game);
        check(result.State == TransactionState.Uninstalled && !File.Exists(Target(uninstallCancel.Game, Product)),
            "interrupted uninstall resumes after already removed files");

        foreach (var invalid in new[] { "../escape.dll", "game.exe", "BepInEx/plugins/OtherMod.dll", "BepInEx/data/LilithTextInjector/../../game.exe",
            "BepInEx/data/LilithTextInjector/NUL.txt", "BepInEx/data/LilithTextInjector/a:stream", "BepInEx/data/LilithTextInjector/file.",
            "BepInEx/data/LilithTextInjector/memory.json", "BepInEx/data/LilithTextInjector/conversation-history-v1/chat.json",
            "BepInEx/data/LilithTextInjector/history/user-chat.json", "BepInEx/data/LilithTextInjector/runtime-private/key.json"
        })
        {
            var fixture = Fixture(root, "invalid-" + Guid.NewGuid().ToString("N"));
            var file = Write(fixture.Stage, "app.bin", Product, "bytes") with { TargetRelativePath = invalid };
            result = await InstallTransaction.InstallAsync(fixture.Stage, fixture.Game, [file], Version);
            check(result.State == TransactionState.InvalidInput && !Directory.EnumerateFileSystemEntries(fixture.Game).Any(),
                "unsafe target rejected before destination mutation: " + invalid);
        }

        var duplicate = Fixture(root, "duplicate");
        files = [Write(duplicate.Stage, "app.bin", Product, "bytes")];
        result = await InstallTransaction.InstallAsync(duplicate.Stage, duplicate.Game,
            [files[0], files[0] with { TargetRelativePath = Product.ToUpperInvariant() }], Version);
        check(result.State == TransactionState.InvalidInput, "case-insensitive duplicate target rejected");
        result = await InstallTransaction.InstallAsync(duplicate.Stage, duplicate.Stage, files, Version);
        check(result.State == TransactionState.InvalidInput, "staging and game overlap rejected");

        var junction = Fixture(root, "junction");
        var outside = Directory.CreateDirectory(Path.Combine(junction.Game, "outside")).FullName;
        JunctionFixture.Create(Path.Combine(junction.Game, "BepInEx"), outside);
        files = [Write(junction.Stage, "app.bin", Product, "bytes")];
        result = await InstallTransaction.InstallAsync(junction.Stage, junction.Game, files, Version);
        check(result.State == TransactionState.InvalidInput && !Directory.EnumerateFileSystemEntries(outside).Any(),
            "real junction target ancestor rejected without following");

        var recovery = Fixture(root, "recovery");
        files = [Write(recovery.Stage, "app.bin", Product, "recover installed file")];
        await InstallTransaction.InstallAsync(recovery.Stage, recovery.Game, files, Version);
        MakeInterrupted(recovery.Game);
        result = await InstallTransaction.RecoverInterruptedAsync(recovery.Game);
        check(result.State == TransactionState.RolledBack && !File.Exists(Target(recovery.Game, Product)),
            "interrupted rename recovered from durable prepared identity");
        check((await InstallTransaction.RecoverInterruptedAsync(recovery.Game)).State == TransactionState.NoInstallation,
            "completed recovery is repeatable without new deletions");

        var receiptCommit = Fixture(root, "receipt-commit");
        files = [Write(receiptCommit.Stage, "app.bin", Product, "committed")];
        await InstallTransaction.InstallAsync(receiptCommit.Stage, receiptCommit.Game, files, Version);
        var commitState = Path.Combine(receiptCommit.Game, InstallTransaction.StateDirectoryName);
        File.Move(Directory.GetFiles(commitState, "*.closed.jsonl").Single(), Path.Combine(commitState, "transaction.jsonl"));
        result = await InstallTransaction.RecoverInterruptedAsync(receiptCommit.Game);
        check(result.State == TransactionState.Installed && File.Exists(Target(receiptCommit.Game, Product)),
            "durable receipt is commit authority after interruption before journal archival");

        var torn = Fixture(root, "torn-journal");
        files = [Write(torn.Stage, "app.bin", Product, "recover")];
        await InstallTransaction.InstallAsync(torn.Stage, torn.Game, files, Version);
        MakeInterrupted(torn.Game);
        File.AppendAllText(Path.Combine(torn.Game, InstallTransaction.StateDirectoryName, "transaction.jsonl"), "{\"Kind\":\"par");
        result = await InstallTransaction.RecoverInterruptedAsync(torn.Game);
        check(result.State == TransactionState.RolledBack && !File.Exists(Target(torn.Game, Product)),
            "torn final journal line grants no new authority but prior flushed records recover");

        var recoveryChanged = Fixture(root, "recovery-changed");
        files = [Write(recoveryChanged.Stage, "app.bin", Product, "before")];
        await InstallTransaction.InstallAsync(recoveryChanged.Stage, recoveryChanged.Game, files, Version);
        MakeInterrupted(recoveryChanged.Game);
        File.WriteAllText(Target(recoveryChanged.Game, Product), "changed while interrupted");
        result = await InstallTransaction.RecoverInterruptedAsync(recoveryChanged.Game);
        check(result.State == TransactionState.RolledBack && result.PreservedPaths.Contains(Product)
            && File.ReadAllText(Target(recoveryChanged.Game, Product)) == "changed while interrupted",
            "interrupted recovery preserves modified installed file");

        var forged = Fixture(root, "forged");
        files = [Write(forged.Stage, "app.bin", Product, "owned")];
        await InstallTransaction.InstallAsync(forged.Stage, forged.Game, files, Version);
        File.WriteAllText(Path.Combine(forged.Game, "game.exe"), "safe");
        var receiptPath = Path.Combine(forged.Game, InstallTransaction.StateDirectoryName, "installed.json");
        var receipt = JsonNode.Parse(File.ReadAllText(receiptPath))!;
        receipt["Files"]![0]!["RelativePath"] = "game.exe";
        File.WriteAllText(receiptPath, receipt.ToJsonString());
        result = await InstallTransaction.UninstallAsync(forged.Game);
        check(result.State == TransactionState.RecoveryRequired && File.ReadAllText(Path.Combine(forged.Game, "game.exe")) == "safe"
            && File.Exists(Target(forged.Game, Product)), "tampered receipt cannot expand uninstall into game files");

        foreach (var privatePath in new[] { "BepInEx/data/LilithTextInjector/memory.json",
            "BepInEx/data/LilithTextInjector/conversation-history-v1/chat.json", "BepInEx/data/LilithTextInjector/history/user-chat.json" })
        {
            var privateReceipt = Fixture(root, "private-receipt-" + Guid.NewGuid().ToString("N"));
            files = [Write(privateReceipt.Stage, "app.bin", Product, "fixture personal content")];
            await InstallTransaction.InstallAsync(privateReceipt.Stage, privateReceipt.Game, files, Version);
            Directory.CreateDirectory(Path.GetDirectoryName(Target(privateReceipt.Game, privatePath))!);
            File.Move(Target(privateReceipt.Game, Product), Target(privateReceipt.Game, privatePath));
            var privateReceiptPath = Path.Combine(privateReceipt.Game, InstallTransaction.StateDirectoryName, "installed.json");
            var privateDocument = JsonNode.Parse(File.ReadAllText(privateReceiptPath))!;
            privateDocument["Files"]![0]!["RelativePath"] = privatePath;
            File.WriteAllText(privateReceiptPath, privateDocument.ToJsonString());
            result = await InstallTransaction.UninstallAsync(privateReceipt.Game);
            check(result.State == TransactionState.RecoveryRequired && File.ReadAllText(Target(privateReceipt.Game, privatePath)) == "fixture personal content",
                "private receipt target rejected even with matching owned identity/hash: " + privatePath);
        }

        var privateJournal = Fixture(root, "private-journal");
        const string privateJournalPath = "BepInEx/data/LilithTextInjector/memory.json";
        files = [Write(privateJournal.Stage, "app.bin", Product, "fixture private bytes")];
        await InstallTransaction.InstallAsync(privateJournal.Stage, privateJournal.Game, files, Version);
        MakeInterrupted(privateJournal.Game);
        File.Move(Target(privateJournal.Game, Product), Target(privateJournal.Game, privateJournalPath));
        var pendingJournal = Path.Combine(privateJournal.Game, InstallTransaction.StateDirectoryName, "transaction.jsonl");
        var privateRecords = File.ReadAllLines(pendingJournal).Select(line =>
        {
            var record = JsonNode.Parse(line)!;
            if (record["File"] is JsonNode entry) entry["RelativePath"] = privateJournalPath;
            return record.ToJsonString();
        });
        File.WriteAllText(pendingJournal, string.Join('\n', privateRecords) + "\n");
        result = await InstallTransaction.RecoverInterruptedAsync(privateJournal.Game);
        check(result.State == TransactionState.RecoveryRequired && File.ReadAllText(Target(privateJournal.Game, privateJournalPath)) == "fixture private bytes",
            "forged interrupted journal cannot claim legacy private memory");

        var transplanted = Fixture(root, "transplanted");
        files = [Write(transplanted.Stage, "app.bin", Product, "owned")];
        await InstallTransaction.InstallAsync(transplanted.Stage, transplanted.Game, files, Version);
        var alienGame = Directory.CreateDirectory(Path.Combine(root, "alien-game")).FullName;
        var alienState = Directory.CreateDirectory(Path.Combine(alienGame, InstallTransaction.StateDirectoryName)).FullName;
        File.Copy(Path.Combine(transplanted.Game, InstallTransaction.StateDirectoryName, "installed.json"), Path.Combine(alienState, "installed.json"));
        result = await InstallTransaction.UninstallAsync(alienGame);
        check(result.State == TransactionState.RecoveryRequired && result.ErrorCode == "invalid_receipt", "receipt is bound to destination directory identity");

        var longPaths = Fixture(root, "long-paths");
        var deepRelative = "BepInEx/data/LilithTextInjector/runtime/" + string.Join('/',
            Enumerable.Range(0, 6).Select(index => "segment-" + index + "-" + new string('x', 48))) + "/payload.bin";
        var deepDirectory = Path.GetDirectoryName(Target(longPaths.Stage, deepRelative))!;
        Directory.CreateDirectory(deepDirectory);
        var longDirectoryOpened = false;
        string? longDirectoryError = null;
        try
        {
            using var handle = InstallTransaction.Native.OpenDirectory(deepDirectory);
            longDirectoryOpened = !handle.IsInvalid;
        }
        catch (IOException error) { longDirectoryError = error.Message + " / " + error.HResult; }
        check(deepDirectory.Length > 400 && longDirectoryOpened,
            "native handle supports >400-character guarded local directory" + (longDirectoryError is null ? "" : ": " + longDirectoryError));
        files = [Write(longPaths.Stage, deepRelative, deepRelative, "long-path payload")];
        result = await InstallTransaction.InstallAsync(longPaths.Stage, longPaths.Game, files, Version);
        check(result.State == TransactionState.Installed && File.ReadAllText(Target(longPaths.Game, deepRelative)) == "long-path payload",
            "long-path source and target install succeeds");
        result = await InstallTransaction.UninstallAsync(longPaths.Game);
        check(result.State == TransactionState.Uninstalled && !File.Exists(Target(longPaths.Game, deepRelative)),
            "long-path owned file uninstall succeeds");
        foreach (var invalidNative in new[] { @"\\server\share\file", @"\\?\C:\device", @"C:\folder\file:stream", @"C:\folder\..\other" })
        {
            var rejected = false;
            try { _ = InstallTransaction.Native.ExtendedLocalPath(invalidNative); }
            catch (Exception) { rejected = true; }
            check(rejected, "native extended-path conversion rejects caller namespace/alias: " + invalidNative);
        }
    }

    private static (string Stage, string Game) Fixture(string root, string name)
    {
        var container = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        return (Directory.CreateDirectory(Path.Combine(container, "stage")).FullName,
            Directory.CreateDirectory(Path.Combine(container, "game")).FullName);
    }

    private static InstallFile Write(string root, string source, string destination, string text)
    {
        var path = Target(root, source);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        var bytes = File.ReadAllBytes(path);
        return new(source, destination, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private static string Target(string root, string relative) => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static void MakeInterrupted(string gameRoot)
    {
        var state = Path.Combine(gameRoot, InstallTransaction.StateDirectoryName);
        var closed = Directory.GetFiles(state, "*.closed.jsonl").Single();
        var lines = File.ReadAllLines(closed).Where(line => JsonNode.Parse(line)?["Kind"]?.GetValue<string>() != "committed");
        File.WriteAllText(Path.Combine(state, "transaction.jsonl"), string.Join('\n', lines) + "\n");
        File.Move(Path.Combine(state, "installed.json"), Path.Combine(state, "fixture-receipt-evidence.json"));
        File.Move(closed, closed + ".fixture-evidence");
    }

    private sealed class ProgressSink(Action<InstallProgress> callback) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value) => callback(value);
    }
}
