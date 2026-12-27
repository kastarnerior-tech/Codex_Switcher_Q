using ChatGPT.SwitcherQ.Core;

namespace ChatGPT.SwitcherQ.Updater;

public sealed record UpdateStatusInfo(
    string CurrentVersion,
    string MinimumTestedChatGptVersion,
    string MaximumTestedChatGptVersion,
    string Summary);

/// <summary>
/// Safe offline release metadata service. Never downloads or executes unverified remote scripts.
/// Supports local version reporting and compatibility assessment after official ChatGPT updates.
/// </summary>
public sealed class UpdateMetadataService
{
    public const string TestedChatGptVersion = "26.1218.6710.0";

    public UpdateStatusInfo GetLocalStatus(ChatGptInstallation installation)
    {
        var summary = installation.IsInstalled
            ? installation.Version == TestedChatGptVersion
                ? Loc.T(
                    $"ChatGPT Switcher Q v{AppConstants.AppVersion}. Совместимость с OpenAI.Codex {installation.Version} подтверждена.",
                    $"ChatGPT Switcher Q v{AppConstants.AppVersion}. Compatibility with OpenAI.Codex {installation.Version} verified.")
                : Loc.T(
                    $"ChatGPT Switcher Q v{AppConstants.AppVersion}. Установлена версия OpenAI.Codex {installation.Version ?? "unknown"} (протестирована {TestedChatGptVersion}).",
                    $"ChatGPT Switcher Q v{AppConstants.AppVersion}. Installed OpenAI.Codex {installation.Version ?? "unknown"} (tested with {TestedChatGptVersion}).")
            : Loc.T(
                $"ChatGPT Switcher Q v{AppConstants.AppVersion}. Официальное приложение ChatGPT не найдено.",
                $"ChatGPT Switcher Q v{AppConstants.AppVersion}. Official ChatGPT desktop app not found.");

        return new UpdateStatusInfo(AppConstants.AppVersion, "26.1103.0.0", TestedChatGptVersion, summary);
    }
}
