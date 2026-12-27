namespace ChatGPT.SwitcherQ.Core;

public sealed class AppLayout
{
    public string RootDirectory { get; }
    public string ProfilesDirectory => Path.Combine(RootDirectory, "profiles");
    public string LogsDirectory => Path.Combine(RootDirectory, "logs");
    public string CacheDirectory => Path.Combine(RootDirectory, "cache");
    public string BackupsDirectory => Path.Combine(RootDirectory, "backups");
    public string RuntimeDirectory => Path.Combine(RootDirectory, "runtime");
    public string RuntimeCacheDirectory => Path.Combine(RuntimeDirectory, "cache");
    public string RuntimeLaunchersDirectory => Path.Combine(RuntimeDirectory, "launchers");
    public string SettingsPath => Path.Combine(RootDirectory, "settings.json");
    public string SettingsBackupPath => Path.Combine(RootDirectory, "settings.json.bak");
    public string LockPath => Path.Combine(RootDirectory, ".lock");
    public string LogFilePath => Path.Combine(LogsDirectory, "switcher.log");

    public string MainCodexHome { get; }
    public string MainElectronDataCandidate { get; }
    public string LocalAppData { get; }
    public string DesktopDirectory { get; }
    public string StartupDirectory { get; }
    public string StartMenuProgramsDirectory { get; }

    public AppLayout(
        string rootDirectory,
        string mainCodexHome,
        string mainElectronDataCandidate,
        string localAppData,
        string? desktopDirectory = null,
        string? startupDirectory = null,
        string? startMenuProgramsDirectory = null)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        MainCodexHome = Path.GetFullPath(mainCodexHome);
        MainElectronDataCandidate = Path.GetFullPath(mainElectronDataCandidate);
        LocalAppData = Path.GetFullPath(localAppData);
        DesktopDirectory = desktopDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        StartupDirectory = startupDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        StartMenuProgramsDirectory = startMenuProgramsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ChatGPT Switcher Q");
    }

    public static AppLayout Default()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var mainData = Path.Combine(roaming, "Codex", "web", "Codex");
        if (!Directory.Exists(mainData))
        {
            mainData = Path.Combine(roaming, "Codex");
        }
        return new AppLayout(
            rootDirectory: Path.Combine(local, "ChatGPTSwitcherQ"),
            mainCodexHome: Path.Combine(user, ".codex"),
            mainElectronDataCandidate: mainData,
            localAppData: local);
    }

    public void EnsureBaseDirectories()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(ProfilesDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(BackupsDirectory);
    }

    public string GetProfileRoot(string profileId) => Path.Combine(ProfilesDirectory, profileId);
    public string GetCodexHome(string profileId) => Path.Combine(GetProfileRoot(profileId), "codex");
    public string GetElectronData(string profileId) => Path.Combine(GetProfileRoot(profileId), "electron");
    public string GetProfileConfigDir(string profileId) => Path.Combine(GetProfileRoot(profileId), "config");
    public string GetBadgeIconPath(string profileId) => Path.Combine(GetProfileConfigDir(profileId), "badge.ico");
    public string GetBadgePngPath(string profileId) => Path.Combine(GetProfileConfigDir(profileId), "badge.png");
    public string GetBadgeMetaPath(string profileId) => Path.Combine(GetProfileConfigDir(profileId), "badge.meta");
    public string GetNotifyChainPath(string profileId) => Path.Combine(GetProfileConfigDir(profileId), "notify-chain.json");

    public string GetActiveBadgeIconPath(string profileId)
    {
        var meta = GetBadgeMetaPath(profileId);
        if (File.Exists(meta))
        {
            try
            {
                var lines = File.ReadAllLines(meta);
                if (lines.Length >= 2 && !string.IsNullOrWhiteSpace(lines[1]))
                {
                    var candidate = Path.Combine(GetProfileConfigDir(profileId), lines[1].Trim());
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch { }
        }
        return GetBadgeIconPath(profileId);
    }

    public string GetActiveBadgePngPath(string profileId)
    {
        var meta = GetBadgeMetaPath(profileId);
        if (File.Exists(meta))
        {
            try
            {
                var lines = File.ReadAllLines(meta);
                if (lines.Length >= 3 && !string.IsNullOrWhiteSpace(lines[2]))
                {
                    var candidate = Path.Combine(GetProfileConfigDir(profileId), lines[2].Trim());
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch { }
        }
        return GetBadgePngPath(profileId);
    }

    public string GetCustomIconSourcePath(string profileId, string extension) =>
        Path.Combine(GetProfileConfigDir(profileId), "custom-source" + extension.ToLowerInvariant());

    public string GetRuntimeVersionDir(string packageVersion) =>
        Path.Combine(RuntimeCacheDirectory, SanitizePathSegment(packageVersion));

    public string GetProfileLauncherRoot(string profileId) =>
        Path.Combine(RuntimeLaunchersDirectory, profileId);

    public static string SanitizePathSegment(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var cleaned = new string((raw ?? string.Empty).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "current" : cleaned;
    }

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string SanitizeExeFileName(string displayName, string profileId)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var sb = new System.Text.StringBuilder();
        var prevSpace = false;
        foreach (var ch in (displayName ?? string.Empty))
        {
            if (invalid.Contains(ch)) continue;
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        var clean = sb.ToString().Trim().TrimEnd('.');
        if (clean.Length > 48) clean = clean[..48].Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(clean) || ReservedWindowsNames.Contains(clean))
            clean = profileId;
        else if (string.Equals(clean, "ChatGPT", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(clean, "Codex", StringComparison.OrdinalIgnoreCase))
            clean = $"{clean}-{profileId}";
        return clean + ".exe";
    }
}

public static class AppConstants
{
    public const string ProductName = "ChatGPT Switcher Q";
    public const string Subtitle = "Your accounts. Your workspaces. One launcher.";
    public const string AppVersion = "1.6.2";
    public const string PackageName = "OpenAI.Codex";
    public const string ExecutionAlias = "chatgpt-desktop.exe";
    public const string TargetExecutableName = "ChatGPT.exe";
    public const string SingleInstanceMutexName = @"Local\ChatGPTSwitcherQ.SingleInstance.v1";
    public const string AppUserModelPrefix = "ChatGPTSwitcherQ.";
    public const string LauncherAppUserModelId = "ChatGPTSwitcherQ.Launcher";
    public const string ProfileProtocolPrefix = "codex-q-";
    public const string CodexRouterProgId = "ChatGPTSwitcherQ.CodexRouter";
    public const string CodexRouterCapabilitiesKey = @"Software\ChatGPTSwitcherQ\Capabilities";

    public const string EnvCodexHome = "CODEX_HOME";
    public const string EnvElectronUserData = "CODEX_ELECTRON_USER_DATA_PATH";
    public const string EnvSparkleEnabled = "CODEX_SPARKLE_ENABLED";
    public const string EnvNotifyActive = "CSQ_NOTIFY_ACTIVE";
    public const string SwitchUserDataDir = "--user-data-dir=";
}

public static class Loc
{
    public static AppLanguage Current { get; set; } = AppLanguage.Ru;
    public static bool IsRu => Current == AppLanguage.Ru;

    public static string StatusText(ProfileRuntimeStatus s) => (s, IsRu) switch
    {
        (ProfileRuntimeStatus.NotRunning, true) => "Не запущен",
        (ProfileRuntimeStatus.NotRunning, false) => "Not running",
        (ProfileRuntimeStatus.Starting, true) => "Запускается",
        (ProfileRuntimeStatus.Starting, false) => "Starting",
        (ProfileRuntimeStatus.Running, true) => "Работает",
        (ProfileRuntimeStatus.Running, false) => "Running",
        (ProfileRuntimeStatus.AuthRequired, true) => "Требуется авторизация",
        (ProfileRuntimeStatus.AuthRequired, false) => "Sign-in required",
        (ProfileRuntimeStatus.LaunchError, true) => "Ошибка запуска",
        (ProfileRuntimeStatus.LaunchError, false) => "Launch error",
        _ => s.ToString()
    };

    public static string T(string ru, string en) => IsRu ? ru : en;
}
