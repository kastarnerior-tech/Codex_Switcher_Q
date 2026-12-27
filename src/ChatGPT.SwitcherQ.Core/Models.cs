namespace ChatGPT.SwitcherQ.Core;

public enum ProfileRuntimeStatus
{
    NotRunning,
    Starting,
    Running,
    AuthRequired,
    LaunchError
}

public enum ProfileSortMode
{
    CustomOrder,
    NameAsc,
    RunningFirst
}

public enum AppLanguage
{
    Ru,
    En
}

public enum ProfileIconStyle
{
    ProfileSymbol,
    ChatGptBadge,
    CustomImage
}

public sealed class ProfileRecord
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string AccentColorHex { get; set; } = "#FF8A5B";
    public string IconKey { get; set; } = "sparkles";
    public ProfileIconStyle TaskbarIconStyle { get; set; } = ProfileIconStyle.ProfileSymbol;
    public string? CustomIconPath { get; set; }
    public bool IsPinned { get; set; }
    public bool AutoLaunchOnStart { get; set; }
    public int SortOrder { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastLaunchedAt { get; set; }
    public string? Notes { get; set; }
    public bool NotificationsEnabled { get; set; } = true;
    public string SoundKey { get; set; } = "sunset";
    public string ProtocolScheme => AppConstants.ProfileProtocolPrefix + Id.ToLowerInvariant();
    public string ProtocolUriExample => $"{ProtocolScheme}://";
}

public sealed class AppPreferences
{
    public bool StartMinimizedToTray { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool ReducedMotion { get; set; }
    public bool DisableTelemetryEnv { get; set; } = true;
    public bool RestoreBrowserExtensionOnClose { get; set; } = true;
    public bool EnableCustomNotifications { get; set; } = true;
    public bool CustomNotificationSound { get; set; } = true;
    public int NotificationDurationSeconds { get; set; } = 6;
    public bool SyncCodexNotifyHook { get; set; } = true;
    public bool SuppressNotificationWhenFocused { get; set; } = true;
    public bool TintProfileWindowBorder { get; set; } = true;
    public bool RenameProfileWindowTitle { get; set; } = true;
    public string QuickSwitcherHotkey { get; set; } = "Ctrl+Alt+Space";
    public bool CompactViewMode { get; set; }
    public ProfileSortMode SortMode { get; set; } = ProfileSortMode.CustomOrder;
    public AppLanguage Language { get; set; } = AppLanguage.Ru;
}

public sealed class AppStateDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<ProfileRecord> Profiles { get; set; } = new();
    public AppPreferences Preferences { get; set; } = new();
    /// <summary>Tracks the profile currently awaiting OAuth sign-in (non-secret ID + expiry) so the codex:// router highlights it.</summary>
    public string? PendingAuthProfileId { get; set; }
    public DateTimeOffset? PendingAuthExpiresAt { get; set; }
    public string? LastKnownCodexVersion { get; set; }
}

/// <summary>
/// Non-secret account display metadata decoded in memory from a profile's auth.json ID token claims.
/// Raw tokens are NEVER stored, logged, or exposed outside this transient model.
/// </summary>
public sealed record AccountDisplayInfo(
    string AuthMode,
    string? Email,
    string? Name,
    string? PlanType,
    string? IdentityFingerprintHash)
{
    public string? FormattedPlan =>
        AuthMode == "apikey"
            ? "API Key"
            : string.IsNullOrWhiteSpace(PlanType)
                ? null
                : char.ToUpperInvariant(PlanType[0]) + PlanType[1..];
}

public sealed record ChatGptInstallation(
    bool IsInstalled,
    string? PackageFullName,
    string? PackageFamilyName,
    string? Version,
    string? InstallLocation,
    string? ExecutionAliasPath,
    string? DirectChatGptExePath,
    string? PreferredLaunchPath,
    string? LaunchSource,
    string? ErrorMessage)
{
    public static ChatGptInstallation Missing(string reason) =>
        new(false, null, null, null, null, null, null, null, null, reason);
}

public sealed record MainInstanceState(
    bool IsRunning,
    int? Pid,
    AccountDisplayInfo? DisplayInfo,
    bool InspectionIncomplete);

public sealed record ProfileLiveSnapshot(
    ProfileRecord Profile,
    ProfileRuntimeStatus Status,
    int? Pid,
    int HelperProcessCount,
    AccountDisplayInfo? DisplayInfo,
    string ProfileRootPath,
    string CodexHomePath,
    string ElectronDataPath,
    string ConfigDirPath,
    string? DuplicateWarning,
    string? LastError,
    long WorkingSetMb = 0,
    int RecentSessions5h = 0);

public sealed record ProfileNotificationPayload(
    string? ProfileId,
    string Title,
    string Message,
    string AccentHex,
    string? IconPngPath,
    string? BadgeLabel,
    bool PlaySound,
    string? EventType = null,
    string SoundKey = "sunset");

public sealed record OrphanProfileInfo(
    string ProfileId,
    string RootPath,
    long SizeBytes,
    string? DetectedEmail,
    string? DetectedPlan);

public sealed record SyncOptions(
    bool CopyPlugins = true,
    bool MergeMcpServers = true,
    bool CopySkills = false,
    bool CopyAgentsMd = false);

public sealed class SwitcherException : Exception
{
    public SwitcherException(string message, Exception? inner = null) : base(message, inner) { }
}

public static class ProfilePalette
{
    public static readonly IReadOnlyList<string> DefaultAccents = new[]
    {
        "#FF8A5B", // Sunset Orange
        "#FF6478", // Warm Coral
        "#9467E8", // Sunset Purple
        "#B59BFF", // Soft Lavender
        "#FFAE79", // Peach
        "#38BDF8", // Sky
        "#34D399", // Emerald
        "#FBBF24", // Amber
    };

    public static readonly IReadOnlyList<string> IconKeys = new[]
    {
        "sparkles", "briefcase", "user", "code", "rocket", "shield", "globe", "layers", "flame", "star", "terminal", "bot"
    };

    public static readonly IReadOnlyList<string> SoundKeys = new[]
    {
        "sunset", "aurora", "pulse", "crystal", "ember", "mute"
    };
}
