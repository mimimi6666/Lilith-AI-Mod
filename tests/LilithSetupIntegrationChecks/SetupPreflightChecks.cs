using System.Security.Cryptography;
using System.Text;
using LilithSetup;

namespace LilithSetupIntegrationChecks;

internal static class SetupPreflightChecks
{
    internal static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "LilithPreflight-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var count = 0;
        try
        {
            const string product = "BepInEx/data/LilithTextInjector/";
            var host = FileFor(product + "voice-runtime/LilithVoiceHost.exe", "new host");
            var python = FileFor(product + "voice-runtime/python/Lib/site-packages/model.py", "new dependency");
            var config = FileFor(product + "voice-runtime/config/zh-cpu.yaml", "new config");
            Write(host.TargetRelativePath, "old host");
            Write(python.TargetRelativePath, "old dependency");
            Write(config.TargetRelativePath, "old config");
            var all = await SetupPreflight.FindConflictsAsync(root, [host, python, config], null, default);
            Check(all.Count == 3 && all.Contains(host.TargetRelativePath)
                && all.Contains(python.TargetRelativePath) && all.Contains(config.TargetRelativePath),
                "all host and generated dependency conflicts are collected");
            File.Delete(SetupPackage.Under(root, host.TargetRelativePath));
            var partial = await SetupPreflight.FindConflictsAsync(root, [host, python, config], null, default);
            Check(partial.Count == 2 && partial.Contains(python.TargetRelativePath),
                "removing only the executable leaves visible environment conflicts");
            Check(File.ReadAllText(SetupPackage.Under(root, config.TargetRelativePath)) == "old config",
                "preflight preserves legacy bytes");
            var same = FileFor("BepInEx/core/shared.dll", "shared");
            Write(same.TargetRelativePath, "shared");
            Check((await SetupPreflight.FindConflictsAsync(root, [same], null, default)).Count == 0,
                "identical shared files need no replacement");
            var directoryCollision = FileFor(product + "runtime/library.dll", "new");
            Directory.CreateDirectory(SetupPackage.Under(root, directoryCollision.TargetRelativePath));
            Check((await SetupPreflight.FindConflictsAsync(root, [directoryCollision], null, default)).Count == 1,
                "directory at incoming file path is reported");
            Write(product + "runtime/blocked", "existing file");
            var ancestorCollision = FileFor(product + "runtime/blocked/module.dll", "new");
            Check((await SetupPreflight.FindConflictsAsync(root, [ancestorCollision], null, default)).Count == 1,
                "file ancestor is reported before installation");
            Check((await SetupPreflight.FindConflictsAsync(root, [], null, default,
                [product + "runtime/blocked"])).Count == 1, "required empty directory cannot replace a file");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                await SetupPreflight.FindConflictsAsync(root, [same], null, cancelled.Token);
                Check(false, "cancelled preflight stops");
            }
            catch (OperationCanceledException) { Check(true, "cancelled preflight stops"); }
            return count;
        }
        finally
        {
            // This fixture creates no links and never accepts a caller's path.
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
                && Path.GetFileName(root).StartsWith("LilithPreflight-", StringComparison.Ordinal))
                Directory.Delete(root, recursive: true);
        }

        void Write(string relative, string bytes)
        {
            var target = SetupPackage.Under(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, bytes, new UTF8Encoding(false));
        }
        void Check(bool condition, string name)
        {
            if (!condition) { var error = new InvalidOperationException(); error.Data["check"] = name; throw error; }
            count++;
        }
    }

    private static InstallFile FileFor(string path, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new(path, path, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }
}
