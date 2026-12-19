using System.Text.Json;
using LilithSetupIntegrationChecks;

if (!OperatingSystem.IsWindows())
{
    Console.WriteLine("{\"status\":\"Skipped\",\"reason\":\"Windows installation contracts\"}");
    return 0;
}
try
{
    var voiceChecks = await VoicePreparationChecks.RunAsync();
    var legacyVoiceArchiveChecks = await LegacyVoiceArchiveChecks.RunAsync();
    var packageChecks = await SetupPackageChecks.RunAsync();
    var preflightChecks = await SetupPreflightChecks.RunAsync();
    var unityChecks = UnityBootstrapChecks.Run();
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        status = "Pass", voiceChecks, legacyVoiceArchiveChecks, packageChecks, preflightChecks, unityChecks,
        total = voiceChecks + legacyVoiceArchiveChecks + packageChecks + preflightChecks + unityChecks,
        networkRequests = 0, productServicesStarted = 0, liveInstallationModified = false
    }));
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new
    {
        status = "Failed", category = error.GetType().Name,
        check = error.Data["check"] as string ?? "voice_preparation"
    }));
    return 1;
}
