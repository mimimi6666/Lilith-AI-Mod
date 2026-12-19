using System.Globalization;
using LilithSetup;

internal static class SetupTextChecks
{
    public static void Run(Action<bool, string> check)
    {
        var expectedLocales = new (string Culture, string Locale)[]
        {
            ("zh-TW", "zh-TW"), ("zh-HK", "zh-TW"), ("zh-MO", "zh-TW"),
            ("zh-Hant", "zh-TW"), ("zh-Hant-CN", "zh-TW"),
            ("zh-CN", "zh-CN"), ("zh-SG", "zh-CN"), ("zh", "zh-CN"),
            ("zh-Hans", "zh-CN"), ("zh-Hans-TW", "zh-CN"),
            ("ja-JP", "ja"), ("ja", "ja"), ("en-US", "en"),
            ("en-GB", "en"), ("fr-FR", "en"), ("ar-SA", "en"), ("", "en")
        };
        foreach (var (culture, locale) in expectedLocales)
            check(new SetupText(CultureInfo.GetCultureInfo(culture)).Locale == locale,
                $"UI locale {culture} resolves to {locale}");

        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalFormatCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            check(new SetupText().Locale == "ja", "default follows UI language, not regional number format");
            check(new SetupText(CultureInfo.GetCultureInfo("zh-TW")).Locale == "zh-TW",
                "explicit diagnostic locale overrides UI language without changing it");
            check(CultureInfo.CurrentUICulture.Name == "ja-JP", "text lookup does not mutate UI language");
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.CurrentCulture = originalFormatCulture;
        }

        foreach (var locale in new[] { "zh-TW", "zh-CN", "ja", "en" })
        {
            var text = new SetupText(CultureInfo.GetCultureInfo(locale));
            check(RequiredKeys.All(key => !string.IsNullOrWhiteSpace(text[key])),
                $"{locale} includes every visible text and status resource");
            check(text.Format("StepFormat", 2).Contains('2') && !text.Format("StepFormat", 2).Contains('{'),
                $"{locale} step counter formats correctly");
            check(text["PickerFilter"].Split('|') is [_, "*.zip"],
                $"{locale} picker keeps the ZIP filter valid");
            check(text["VoiceDescription"].Contains("Beta.4") && text["VoiceDescription"].Contains(text["SourceOffline"])
                && text["VoiceUpgradeTitle"].Contains("v2") && text["ErrorOffline"].Contains("v2")
                && text["ErrorOffline"].Contains("ZIP"),
                $"{locale} describes the offline Beta.4 voice upgrade and v2 ZIP fallback");
            check(!text["SourceTuna"].Contains('（') && !text["SourceTuna"].Contains('(')
                && !text["SourceTuna"].Contains("recommend", StringComparison.OrdinalIgnoreCase),
                $"{locale} mirror label has no recommendation suffix");
            check(RequiredKeys.All(key => !text[key].Contains("私人金鑰", StringComparison.Ordinal)
                && !text[key].Contains("私人金钥", StringComparison.Ordinal)
                && !text[key].Contains("個人聊天", StringComparison.Ordinal)
                && !text[key].Contains("个人聊天", StringComparison.Ordinal)
                && !text[key].Contains("private key", StringComparison.OrdinalIgnoreCase)),
                $"{locale} omits the removed privacy promotion");
            var missingRejected = false;
            try { _ = text["Missing.Resource.Must.Not.Fall.Back"]; }
            catch (KeyNotFoundException) { missingRejected = true; }
            check(missingRejected, $"{locale} missing translation fails visibly");
        }
    }

    private static readonly string[] RequiredKeys =
    [
        "ErrorUnityBootstrap", "ErrorUnityVersion", "ErrorUnityMono", "ErrorUnityConfig",
        "WindowTitle", "Brand", "Tagline", "WelcomeEyebrow", "WelcomeStep", "OptionsStep", "InstallStep",
        "PreviewBadge", "PreviewNote", "Minimize", "Maximize", "Close", "HeroTitle", "HeroSubtitle",
        "WelcomeCard", "ComponentsTitle", "ComponentsSubtitle", "DependenciesTitle", "DependenciesSubtitle",
        "InstallTitle", "InstallSubtitle", "OptionsTitle", "OptionsSubtitle", "MainPackage", "MainDescription",
        "Included", "VoiceTitle", "VoiceDescription", "Optional", "SourceLabel", "SourceTuna", "SourceOfficial",
        "SourceAuto", "SourceOffline", "HintTuna", "HintOfficial", "HintAuto", "HintOffline", "PackageLabel",
        "PackageNone", "PackageNoneOffline", "ChooseFile", "ClearFile", "NextHint", "InstallHeading", "InstallIntro", "PhaseDependencies", "PhaseDeploy",
        "PhaseFinish", "MainSummaryLabel", "MainSummary", "VoiceSummaryLabel", "SourceSummaryLabel", "StepFormat",
        "Begin", "Next", "Back", "Cancel", "CheckAgain", "CheckingButton", "StartInstall", "DownloadPreview",
        "DownloadPreviewDescription", "OfflineMissing", "OfflineMissingDescription", "Pending", "PendingDescription",
        "VoiceUpgradeTitle", "ErrorOffline", "VoiceDisabled", "VoiceDisabledDescription", "VoiceOff", "VoicePending", "VoiceDownload", "VoiceMissing",
        "VoiceChecking", "VoiceVerified", "VoiceCancelled", "VoiceInvalid", "CheckingTitle", "CheckingDescription",
        "VerifiedTitle", "VerifiedDescription", "SizeMismatchTitle", "SizeMismatchDescription", "HashMismatchTitle",
        "HashMismatchDescription", "InvalidPathTitle", "InvalidPathDescription", "CancelledTitle", "CancelledDescription",
        "UnreadableTitle", "UnreadableDescription", "PickerTitle", "PickerFilter",
        "InspectExistingTitle", "InspectExistingDescription", "LegacyReviewTitle", "LegacyReviewDescription",
        "LegacyPathsTitle", "LegacyReviewSummary", "LegacyItemSummary", "BackupContinue", "LegacyReadyDescription",
        "LegacyBlockedTitle", "LegacyBlockedDescription", "ConflictPathsTitle", "ConflictPathCount", "MorePaths",
        "ReturnToOptions", "BackupRetained", "OpenBackup", "BackupOpenFailed", "LegacyBackupPending", "NoManagedTitle",
        "NoManagedDescription", "InspectingExistingButton", "BackingUpTitle", "BackingUpButton", "DownloadingButton",
        "RecoveringButton", "CleaningButton", "RestoringLegacyTitle",
        "DetectGames", "DetectingGames", "DetectedGames", "DiscoveryOne", "DiscoveryMany", "DiscoveryNone", "DiscoveryKept"
    ];
}
