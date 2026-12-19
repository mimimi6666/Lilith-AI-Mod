using LilithSetup;

namespace LilithSetupIntegrationChecks;

internal static class UnityBootstrapChecks
{
    internal static int Run()
    {
        var count = 0;
        var identity = UnityBootstrap.Identity;
        var entry = new PayloadFile(identity.TargetPath, identity.Length, identity.Sha256, UnityBootstrap.Component);
        MainPayload Payload(params PayloadFile[] files) => new("lilith-main-package/v1", "fixture", "fixture", [.. files]);
        void Check(Action action, string name, string? failure = null)
        {
            try { action(); if (failure is not null) throw new InvalidOperationException(); }
            catch (SetupFailure error) when (error.Code == failure) { }
            catch (Exception error) { error.Data["check"] = name; throw; }
            count++;
        }
        Check(() => UnityBootstrap.RequirePayload(Payload(entry)), "matching bootstrap admitted without voice");
        Check(() => UnityBootstrap.RequirePayload(Payload()), "missing bootstrap rejected", "unity_bootstrap_missing");
        Check(() => UnityBootstrap.RequirePayload(Payload(entry with { Component = "voice-materials" })), "voice component cannot supply bootstrap", "unity_bootstrap_missing");
        Check(() => UnityBootstrap.RequirePayload(Payload(entry with { Sha256 = new string('0', 64) })), "wrong bootstrap digest", "unity_bootstrap_missing");
        Check(() => UnityBootstrap.RequirePayload(Payload(entry, entry)), "duplicate bootstrap", "unity_bootstrap_missing");
        Check(() => UnityBootstrap.RequirePayload(Payload(entry with { Path = "BepInEx/unity-libs/2021.3.44.zip" })), "wrong engine file", "unity_bootstrap_missing");
        Check(() => UnityBootstrap.RequireInstallFiles([new("source", entry.Path, entry.Length, entry.Sha256)]), "prepared bootstrap admitted");
        Check(() => UnityBootstrap.RequireInstallFiles([]), "prepared bootstrap removed", "unity_bootstrap_missing");
        foreach (var version in new[] { identity.UnityVersion, identity.UnityVersion + ".8411390", identity.UnityVersion + "f2c1 (fixture)" })
            Check(() => UnityBootstrap.RequireCompatibleVersion(version), "matching Unity version");
        foreach (var version in new string?[] { null, "", "2021.3.450", "2021.3.44f1", "6000.1.0f1", "junk2021.3.45" })
            Check(() => UnityBootstrap.RequireCompatibleVersion(version), "unsupported version rejected", "unity_version_unsupported");
        foreach (var config in new[] { "", "[Logging.Console]\nEnabled = true", "[IL2CPP]\nUnityBaseLibrariesSource = " + identity.FileName,
            "[IL2CPP]\nUnityBaseLibrariesSource = https://unity.bepinex.dev/libraries/{VERSION}.zip\nIL2CPPInteropAssembliesPath = {BepInEx}\nUpdateInteropAssemblies = true",
            "[IL2CPP]\nUnityBaseLibrariesSource = http://127.0.0.1:1/{VERSION}.zip", "[IL2CPP]\nUpdateInteropAssemblies = false\nUpdateInteropAssemblies = true" })
            Check(() => UnityBootstrap.RequireCompatibleConfiguration(config), "configuration uses supplied local cache");
        foreach (var config in new[] { "[IL2CPP]\nUnityBaseLibrariesSource =", "[IL2CPP]\nUnityBaseLibrariesSource = https://example.invalid/different.zip",
            "[IL2CPP]\nIL2CPPInteropAssembliesPath = ../other", "[IL2CPP]\nUpdateInteropAssemblies = false" })
            Check(() => UnityBootstrap.RequireCompatibleConfiguration(config), "configuration cannot use offline bootstrap", "unity_config_unsupported");
        var root = Path.Combine(Path.GetTempPath(), "LilithUnityBootstrapChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Check(() => UnityBootstrap.RequireCompatibleGame(root), "missing UnityPlayer version", "unity_version_unsupported");
        File.WriteAllText(Path.Combine(root, "UnityPlayer.dll"), "not an executable");
        Check(() => UnityBootstrap.RequireCompatibleGame(root), "invalid UnityPlayer metadata", "unity_version_unsupported");
        var data = Directory.CreateDirectory(Path.Combine(root, "Lilith_Data"));
        var assembly = Path.Combine(root, "GameAssembly.dll");
        var managed = Directory.CreateDirectory(Path.Combine(data.FullName, "Managed"));
        var mono = Directory.CreateDirectory(Path.Combine(root, "MonoBleedingEdge", "EmbedRuntime"));
        var gameScript = Path.Combine(managed.FullName, "Assembly-CSharp.dll");
        var monoRuntime = Path.Combine(mono.FullName, "mono-2.0-bdwgc.dll");
        File.WriteAllText(gameScript, "managed game");
        File.WriteAllText(monoRuntime, "mono runtime");
        Check(() => UnityBootstrap.RequireIl2CppLayout(root), "Mono has a dedicated error even without GameAssembly", "unity_mono_unsupported");
        File.WriteAllText(assembly, "old native assembly");
        var metadata = Directory.CreateDirectory(Path.Combine(data.FullName, "il2cpp_data", "Metadata"));
        var metadataPath = Path.Combine(metadata.FullName, "global-metadata.dat");
        File.WriteAllText(metadataPath, "old IL2CPP metadata");
        Check(() => UnityBootstrap.RequireIl2CppLayout(root), "Mono wins over stale IL2CPP files", "unity_mono_unsupported");
        File.Delete(monoRuntime);
        Check(() => UnityBootstrap.RequireIl2CppLayout(root), "managed game blocks partial update", "unity_mono_unsupported");
        File.Delete(gameScript);
        Check(() => UnityBootstrap.RequireIl2CppLayout(root), "IL2CPP install with empty Mono directories allowed");
        File.WriteAllText(monoRuntime, "mono runtime");
        Check(() => UnityBootstrap.RequireIl2CppLayout(root), "Mono runtime blocks partial update", "unity_mono_unsupported");
        File.Delete(monoRuntime);
        File.Delete(metadataPath);
        Check(() => UnityBootstrap.RequireIl2CppLayout(root), "older IL2CPP fixture remains supported without metadata");
        File.Delete(assembly);
        Check(() => UnityBootstrap.RequireIl2CppLayout(root), "missing game assembly remains invalid", "game_folder_invalid");
        return count;
    }
}
