using System.Security.Cryptography;

namespace LilithSetup;

// Unity 2021.3.45 is shared by the old IL2CPP and new Mono players. Check
// the actual binaries used to build and validate the Mono bindings instead.
internal static class MonoGameBootstrap
{
    private const string AssemblyPath = "Lilith_Data/Managed/Assembly-CSharp.dll";
    private const string RuntimePath = "MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll";
    private const string CorlibSource = "Lilith_Data/Managed/mscorlib.dll";
    internal const string CorlibTarget = "BepInEx/corlib/mscorlib.dll";
    internal const int CorlibBytes = 4571136;
    private const string CorlibSha256 = "0B856E17678C837A4D248F407032FF6084E7F546739E0489F37C4251CF2FFB14";
    internal const string GameSha256 = "330246C6A75C6C743FB0FDEDA3076999B5669F04615D63DDC9F07D41C0694CE9";

    private readonly record struct Pin(string Path, long Bytes, string Sha256)
    {
        internal bool Matches(long bytes, string hash) =>
            bytes == Bytes && Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase);
    }

    // Build-Mono.ps1 and RestoreStrippedUnity.ValidatePlayer use the same
    // assembly, spine and UnityPlayer identities. Do not load game code here.
    private static readonly Pin[] Player =
    [
        new("Lilith.exe", 653824, GameSha256),
        new("UnityPlayer.dll", 29579088, "3013DD2D66EF1C4E5B564BFD4CC6C9CCE55A51A1F4B866D76501A2B5BEC38452"),
        new(RuntimePath, 7901520, "AB609BD04C1F3C52C4EA3C5B3871A689367D8D29300A41FBF510EAD061015F7A"),
        new(AssemblyPath, 1825280, "6674A8C2B65363CEC86856E6E7390F6CDAEBEF6FC8FF41E7FE8301E3243B6209"),
        new("Lilith_Data/Managed/spine-unity.dll", 181760, "4B10CB5A38DB440CCDEDA1EABB0ECB03F66D2FCC042CBE0E3DB3788FA5F4931C"),
        new(CorlibSource, CorlibBytes, CorlibSha256)
    ];

    // Required even on a core-only install. The sealed main manifest covers
    // the rest of the distribution, including the remaining profile libraries.
    private static readonly Pin[] Loader =
    [
        new("winhttp.dll", 26624, "0F39399EBA05DEA9419781187AE2A6B0555AFCDF1859F1319B6213BE7729013B"),
        new(".doorstop_version", 5, "AAB86E1DB7618EE7D82B374862D73B7494E0267FA201410012A775DE66F5EABA"),
        new("doorstop_config.ini", 1498, "7AB11900BE5979E262BA46E81D33FB2882A9F5BE5F1E3DBDACBC845FE80FA45B"),
        new("BepInEx/core/BepInEx.dll", 129024, "780F175821781C14FDC349BF214603B7BAB594AC556AECB1F6679B80248133F0"),
        new("BepInEx/core/BepInEx.Preloader.dll", 46592, "80ABC22C8D77622F1AF422686749F572A8EE6606B922B8346FE110C0F628817C"),
        new("BepInEx/patchers/LilithBindings.dll", 20480, "37B30CE7C447779BFA895F3D05FD934A0AE3E57AD76DA1AFBB730C5C3BE88355"),
        new("BepInEx/corlib/System.dll", 2641920, "335DA294B98BC7A2B7B1BEF3AD47C2023C366660E800F1FBD23E52F525A59464"),
        new("BepInEx/corlib/System.Core.dll", 1113088, "D7ACDD810B2BE97861665B5EBD8D8FCC9C38B613AE0EBF9A2CA961305BE97B49"),
        new("BepInEx/corlib/Facades/netstandard.dll", 90112, "6AE62E082DC494A2433984177F60CA4DB5FAE69B1F360A8B33754172B310B8C5")
    ];

    internal static void RequireMonoLayout(string gameRoot)
    {
        var assembly = File.Exists(SetupPackage.Under(gameRoot, AssemblyPath));
        var runtime = File.Exists(SetupPackage.Under(gameRoot, RuntimePath));
        if (assembly && runtime) return; // An old GameAssembly.dll may remain after Steam updates.
        if (!assembly && !runtime && File.Exists(SetupPackage.Under(gameRoot, "GameAssembly.dll")))
            throw new SetupFailure("unity_il2cpp_unsupported");
        throw new SetupFailure("unity_version_unsupported");
    }

    internal static void RequireCompatibleGame(string gameRoot)
    {
        RequireMonoLayout(gameRoot);
        foreach (var pin in Player)
        {
            var path = SetupPackage.Under(gameRoot, pin.Path);
            if (!File.Exists(path)) throw new SetupFailure("unity_version_unsupported");
            using var file = File.OpenRead(path);
            if (file.Length != pin.Bytes || !pin.Matches(file.Length, Convert.ToHexString(SHA256.HashData(file))))
                throw new SetupFailure("unity_version_unsupported");
        }
    }

    internal static byte[] ReadPlayerCorlib(string gameRoot)
    {
        // Verify the exact bytes being staged, even if Steam updated the
        // player while the main archive was being extracted.
        using var input = File.OpenRead(SetupPackage.Under(gameRoot, CorlibSource));
        if (input.Length != CorlibBytes) throw new SetupFailure("unity_version_unsupported");
        var bytes = new byte[CorlibBytes];
        input.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != CorlibSha256)
            throw new SetupFailure("unity_version_unsupported");
        return bytes;
    }

    internal static void RequirePayload(MainPayload payload)
    {
        var required = Loader.ToDictionary(pin => pin.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var file in payload.Files)
        {
            // The self-contained .NET services have their own framework
            // facades. Never accept a game runtime or Unity copy as a loader.
            var name = Path.GetFileName(file.Path);
            var loaderPath = file.Path.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase)
                && !file.Path.StartsWith("BepInEx/data/", StringComparison.OrdinalIgnoreCase);
            if (Player.Any(pin => pin.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                || (loaderPath && (name.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("spine-unity.dll", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("UnityEngine.", StringComparison.OrdinalIgnoreCase)))
                || file.Path.StartsWith("BepInEx/unity-libs/", StringComparison.OrdinalIgnoreCase)
                || file.Path.StartsWith("BepInEx/core/BepInEx.Unity.IL2CPP", StringComparison.OrdinalIgnoreCase)
                || file.Component == "unity-base-libraries")
                throw new SetupFailure("unity_bootstrap_invalid");
            if (required.Remove(file.Path, out var pin)
                && (pin.Path != file.Path || file.Component != "loader" || !pin.Matches(file.Length, file.Sha256)))
                throw new SetupFailure("unity_bootstrap_invalid");
        }
        if (required.Count != 0) throw new SetupFailure("unity_bootstrap_missing");
    }

    internal static async Task RequireInstallFilesAsync(string work, IReadOnlyList<InstallFile> files,
        CancellationToken token)
    {
        var required = Loader.Append(new Pin(CorlibTarget, CorlibBytes, CorlibSha256))
            .ToDictionary(pin => pin.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (!required.Remove(file.TargetRelativePath, out var pin)) continue;
            var prefix = pin.Path == CorlibTarget ? "generated/" : "main/";
            if (file.TargetRelativePath != pin.Path || file.SourceRelativePath != prefix + pin.Path
                || !pin.Matches(file.Bytes, file.Sha256))
                throw new SetupFailure("unity_bootstrap_invalid");
            var source = SetupPackage.Under(work, file.SourceRelativePath);
            if (!File.Exists(source) || new FileInfo(source).Length != pin.Bytes
                || !pin.Sha256.Equals(await SetupPackage.HashAsync(source, token), StringComparison.OrdinalIgnoreCase))
                throw new SetupFailure("unity_bootstrap_invalid");
        }
        if (required.Count != 0) throw new SetupFailure("unity_bootstrap_missing");
    }
}
