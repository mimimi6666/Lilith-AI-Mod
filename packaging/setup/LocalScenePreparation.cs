using System.Security.Cryptography;
using System.Text;

namespace LilithSetup;

internal static class LocalScenePreparation
{
    internal static async Task AddBindingsAsync(string work, string gameRoot, List<InstallFile> files,
        IReadOnlySet<string> reusedRoots, CancellationToken token)
    {
        const string root = SetupCoordinator.ProductRoot + "/runtime/LocalSceneAssets/v1";
        if (reusedRoots.Contains(root) || !files.Any(file => file.TargetRelativePath == root + "/local-scene-package.json")) return;
        var target = root + "/ocr/.venv/pyvenv.cfg";
        var home = SetupPackage.Under(gameRoot, root + "/python-base");
        var bytes = Encoding.UTF8.GetBytes("home = " + home + "\ninclude-system-site-packages = false\nversion = 3.11.15\n");
        var relative = "generated/" + target;
        var path = SetupPackage.Under(work, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes, token);
        files.Add(new(relative, target, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))));
    }
}
