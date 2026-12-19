using System.Diagnostics;
using System.Text.Json;

namespace LilithSetup;

// Release acceptance only. Normal installation keeps its bounded startup probe.
internal static class SetupExerciseDiagnostics
{
    private static readonly string[] SharedMiniGameFiles =
        ["BepInEx/plugins/ChessLibrary.dll", "BepInEx/plugins/Ardalis.SmartEnum.dll"];

    internal static void RequireCleanInstallation(TransactionResult result, string phase)
    {
        if (result.State != TransactionState.Installed || result.ErrorCode is not null)
            throw new SetupFailure("exercise_" + phase + "_" + result.State + "_" + result.ErrorCode);
    }

    internal static async Task<int> ValidateMiniGameFilesAsync(string gameRoot,
        IReadOnlyList<InstallFile> expected, CancellationToken token)
    {
        var files = expected.Where(file => InstallTransaction.GameAssetRoots.Any(root =>
                file.TargetRelativePath.StartsWith(root + "/", StringComparison.Ordinal))
            || SharedMiniGameFiles.Contains(file.TargetRelativePath, StringComparer.Ordinal)).ToArray();
        if (InstallTransaction.GameAssetRoots.Any(root => !files.Any(file => file.TargetRelativePath.StartsWith(root + "/", StringComparison.Ordinal)))
            || SharedMiniGameFiles.Any(path => files.Count(file => file.TargetRelativePath == path) != 1))
            throw new SetupFailure("exercise_mini_game_inventory_missing");
        await VerifyFilesAsync(gameRoot, files, token);
        return files.Length;
    }

    internal static async Task ValidateMiniGameRemovalAsync(string gameRoot,
        IReadOnlyList<InstallFile> expected, CancellationToken token)
    {
        if (InstallTransaction.GameAssetRoots.Any(root => Directory.Exists(SetupPackage.Under(gameRoot, root))
            || File.Exists(SetupPackage.Under(gameRoot, root))))
            throw new SetupFailure("exercise_mini_game_removal_scope");
        var shared = expected.Where(file => SharedMiniGameFiles.Contains(file.TargetRelativePath, StringComparer.Ordinal)).ToArray();
        if (SharedMiniGameFiles.Any(path => shared.Count(file => file.TargetRelativePath == path) != 1))
            throw new SetupFailure("exercise_mini_game_inventory_missing");
        await VerifyFilesAsync(gameRoot, shared, token);
    }

    private static async Task VerifyFilesAsync(string gameRoot, IReadOnlyList<InstallFile> files, CancellationToken token)
    {
        foreach (var file in files)
        {
            var path = SetupPackage.Under(gameRoot, file.TargetRelativePath);
            if (!File.Exists(path) || new FileInfo(path).Length != file.Bytes
                || !file.Sha256.Equals(await SetupPackage.HashAsync(path, token), StringComparison.OrdinalIgnoreCase))
                throw new SetupFailure("exercise_mini_game_payload_mismatch");
        }
    }

    internal static async Task ValidateLocalSceneAsync(string gameRoot, string evidence, CancellationToken token)
    {
        var root = SetupPackage.Under(gameRoot, "BepInEx/data/LilithTextInjector/runtime/LocalSceneAssets/v1");
        var python = SetupPackage.Under(root, "ocr/.venv/Scripts/python.exe");
        if (!File.Exists(python) || !File.Exists(SetupPackage.Under(root, "ocr/.venv/pyvenv.cfg")))
            throw new SetupFailure("exercise_local_scene_binding_missing");
        var home = SetupPackage.Under(evidence, "local-scene-probe 中文");
        Directory.CreateDirectory(home);
        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = home
        };
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "COMSPEC" })
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value) start.Environment[key] = value;
        start.Environment["PATH"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
        start.Environment["USERPROFILE"] = start.Environment["HOME"] = home;
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        start.Environment["HF_HUB_OFFLINE"] = start.Environment["TRANSFORMERS_OFFLINE"] = "1";
        start.Environment["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True";
        foreach (var (key, leaf) in new[] { ("TEMP", "temp"), ("TMP", "temp"), ("LOCALAPPDATA", "local"),
            ("APPDATA", "roaming"), ("HF_HOME", "hf"), ("XDG_CACHE_HOME", "cache"), ("MPLCONFIGDIR", "matplotlib") })
        {
            var folder = SetupPackage.Under(home, leaf);
            Directory.CreateDirectory(folder);
            start.Environment[key] = folder;
        }
        foreach (var argument in new[] { "-I", "-B", "-c", LocalSceneProbe, root }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new SetupFailure("exercise_local_scene_start");
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        var output = await stdout;
        await File.WriteAllTextAsync(Path.Combine(evidence, "local-scene-installed.stdout.json"), output, token);
        await File.WriteAllTextAsync(Path.Combine(evidence, "local-scene-installed.stderr.txt"), await stderr, token);
        await File.WriteAllTextAsync(Path.Combine(evidence, "local-scene-installed.process.json"), JsonSerializer.Serialize(new
        {
            exitCode = process.ExitCode, exitCodeHex = unchecked((uint)process.ExitCode).ToString("X8"),
            pathContainsOnlySystem32 = true, screenCaptured = false, inferencePerformed = false
        }), token);
        if (process.ExitCode != 0) throw new SetupFailure("exercise_local_scene_imports_failed");
        var receipt = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
            ?? throw new SetupFailure("exercise_local_scene_receipt");
        using var result = JsonDocument.Parse(receipt);
        if (result.RootElement.GetProperty("status").GetString() != "Passed"
            || result.RootElement.GetProperty("importsCount").GetInt32() != 4
            || !result.RootElement.GetProperty("installedPrefixesVerified").GetBoolean())
            throw new SetupFailure("exercise_local_scene_receipt");
    }

    private const string LocalSceneProbe = """
        import sys, pathlib, json
        root = pathlib.Path(sys.argv[1]).resolve()
        assert pathlib.Path(sys.executable).resolve() == (root/'ocr/.venv/Scripts/python.exe').resolve()
        assert pathlib.Path(sys.base_prefix).resolve() == (root/'python-base').resolve()
        assert pathlib.Path(sys.prefix).resolve() == (root/'ocr/.venv').resolve()
        import paddleocr, onnxruntime, numpy, PIL
        site = (root/'ocr/.venv/Lib/site-packages').resolve()
        for mod in (paddleocr, onnxruntime, numpy, PIL):
            assert site in pathlib.Path(mod.__file__).resolve().parents
        print(json.dumps({'status':'Passed','importsCount':4,'installedPrefixesVerified':True}))
        """;
}
