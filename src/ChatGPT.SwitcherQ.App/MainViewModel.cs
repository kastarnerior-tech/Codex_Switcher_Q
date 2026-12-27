using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Diagnostics;
using ChatGPT.SwitcherQ.Launcher;
using ChatGPT.SwitcherQ.ProcessManager;
using ChatGPT.SwitcherQ.Profiles;
using ChatGPT.SwitcherQ.Security;
using ChatGPT.SwitcherQ.Storage;
using ChatGPT.SwitcherQ.UI;
using ChatGPT.SwitcherQ.Updater;

namespace ChatGPT.SwitcherQ.App;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class DeckItemViewModel : ObservableObject
{
    public bool IsEmptySlot { get; init; }
    private string? _emptyTitle = Loc.T("Добавить аккаунт", "Add account");
    public string EmptyTitle { get => _emptyTitle ?? Loc.T("Добавить аккаунт", "Add account"); set => SetField(ref _emptyTitle, value); }
    private string? _emptyDescription = Loc.T(
        "Создать независимый профиль официального ChatGPT",
        "Create an isolated official ChatGPT profile");
    public string EmptyDescription { get => _emptyDescription ?? string.Empty; set => SetField(ref _emptyDescription, value); }

    private ProfileRecord? _profile;
    public ProfileRecord? Profile
    {
        get => _profile;
        set
        {
            if (SetField(ref _profile, value))
            {
                Raise(nameof(Id));
                Raise(nameof(DisplayName));
                Raise(nameof(AccentColorHex));
                Raise(nameof(IconKey));
                Raise(nameof(IsPinned));
                Raise(nameof(AutoLaunchOnStart));
                Raise(nameof(NotificationsEnabled));
                Raise(nameof(Notes));
                Raise(nameof(HasNotes));
            }
        }
    }
    public string Id => Profile?.Id ?? string.Empty;
    public string DisplayName => Profile?.DisplayName ?? string.Empty;
    public string AccentColorHex => Profile?.AccentColorHex ?? "#FF8A5B";
    public string IconKey => Profile?.IconKey ?? "sparkles";
    public bool IsPinned => Profile?.IsPinned ?? false;
    public bool AutoLaunchOnStart => Profile?.AutoLaunchOnStart ?? false;
    public bool NotificationsEnabled => Profile?.NotificationsEnabled ?? true;
    public string SoundKey => Profile?.SoundKey ?? "sunset";
    public string? Notes => Profile?.Notes;
    public bool HasNotes => !string.IsNullOrWhiteSpace(Notes);

    private long _workingSetMb;
    public long WorkingSetMb
    {
        get => _workingSetMb;
        set { if (SetField(ref _workingSetMb, value)) Raise(nameof(MemoryBadge)); }
    }
    public string? MemoryBadge => IsRunning && WorkingSetMb > 0 ? $"{WorkingSetMb} МБ" : null;

    private int _recentSessions5h;
    public int RecentSessions5h
    {
        get => _recentSessions5h;
        set { if (SetField(ref _recentSessions5h, value)) Raise(nameof(ActivityBadge)); }
    }
    public string? ActivityBadge => RecentSessions5h > 0 ? $"{RecentSessions5h} сес./5ч" : null;

    private string? _reminderBadge;
    public string? ReminderBadge { get => _reminderBadge; set => SetField(ref _reminderBadge, value); }

    public void RefreshLocalizedText()
    {
        if (IsEmptySlot)
        {
            EmptyTitle = Loc.T("Добавить аккаунт", "Add account");
            EmptyDescription = Loc.T(
                "Создать независимый профиль официального ChatGPT",
                "Create an isolated official ChatGPT profile");
        }
        Raise(nameof(StatusText));
        Raise(nameof(PrimaryActionLabel));
        Raise(nameof(SubtitleText));
        Raise(nameof(MemoryBadge));
        Raise(nameof(ActivityBadge));
    }

    private ProfileRuntimeStatus _status;
    public ProfileRuntimeStatus Status
    {
        get => _status;
        set
        {
            if (SetField(ref _status, value))
            {
                Raise(nameof(StatusText));
                Raise(nameof(IsRunning));
                Raise(nameof(PrimaryActionLabel));
            }
        }
    }

    public string StatusText => Loc.StatusText(Status);
    public bool IsRunning => Status == ProfileRuntimeStatus.Running;
    public string PrimaryActionLabel => IsRunning
        ? Loc.T("Показать", "Focus")
        : Loc.T("Открыть", "Launch");

    private string? _email;
    public string? Email { get => _email; set => SetField(ref _email, value); }

    private string? _planBadge;
    public string? PlanBadge { get => _planBadge; set => SetField(ref _planBadge, value); }

    private int? _pid;
    public int? Pid { get => _pid; set { if (SetField(ref _pid, value)) Raise(nameof(PidBadge)); } }
    public string? PidBadge => Pid is int p ? $"PID {p}" : null;

    private string? _duplicateWarning;
    public string? DuplicateWarning { get => _duplicateWarning; set => SetField(ref _duplicateWarning, value); }

    private string? _lastError;
    public string? LastError { get => _lastError; set => SetField(ref _lastError, value); }

    public string ProfileRootPath { get; init; } = string.Empty;
    public string SubtitleText =>
        !string.IsNullOrWhiteSpace(Email)
            ? Email!
            : Status == ProfileRuntimeStatus.AuthRequired
                ? Loc.T("Нажмите для входа в аккаунт", "Click to sign in to this account")
                : Loc.T("Независимый профиль ChatGPT", "Isolated ChatGPT profile");
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppLayout _layout;
    private readonly AtomicStateStore _store;
    private readonly ProfileService _profiles;
    private readonly IChatGptLauncher _launcher;
    private readonly ProfileProcessManager _processManager;
    private readonly DiagnosticsService _diagnostics;
    private readonly UpdateMetadataService _updater;
    private readonly CustomNotificationService _notifications;
    private readonly CodexNotifyHookService _notifyHooks;
    private readonly SwitcherLogger _logger;
    private readonly MainAccountSyncService _mainSync;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _toastTimer;
    private CancellationTokenSource? _wizardWatchCts;

    private AppStateDocument _state = new();
    private bool _disposed;
    private bool _isRefreshing;
    private DateTime _lastInstallCheckUtc = DateTime.MinValue;
    private static readonly TimeSpan InstallCacheTtl = TimeSpan.FromSeconds(30);

    public event EventHandler? StateChanged;
    public event EventHandler? RequestWindowRestore;
    public event EventHandler<int>? UnreadCountChanged;
    public event EventHandler<string>? HotkeyChanged;

    public ObservableCollection<DeckItemViewModel> DeckItems { get; } = new();
    public ObservableCollection<DeckItemViewModel> ProfileCards { get; } = new();
    public ObservableCollection<FileInfo> BackupFiles { get; } = new();
    public ObservableCollection<NotificationHistoryItem> NotificationHistory { get; } = new();
    public ObservableCollection<OrphanProfileInfo> OrphanProfiles { get; } = new();
    public IReadOnlyList<string> AccentOptions => ProfilePalette.DefaultAccents;
    public IReadOnlyList<string> IconOptions => ProfilePalette.IconKeys;
    public IReadOnlyList<string> SoundOptions => ProfilePalette.SoundKeys;
    public IReadOnlyList<string> HotkeyOptions { get; } = new[] { "Ctrl+Alt+Space", "Ctrl+Shift+Q", "Alt+Shift+Q", "None" };

    private readonly Dictionary<string, DateTimeOffset> _reminders = new(StringComparer.OrdinalIgnoreCase);

    private bool _compactViewMode;
    public bool CompactViewMode
    {
        get => _compactViewMode;
        set
        {
            if (SetField(ref _compactViewMode, value))
            {
                DeckItems.Clear();
                RebuildDeckItems();
                Raise(nameof(ViewModeLabel));
            }
        }
    }
    public string ViewModeLabel => CompactViewMode ? Loc.T("Сетка", "Grid") : Loc.T("Список", "List");

    private int _unreadNotificationCount;
    public int UnreadNotificationCount
    {
        get => _unreadNotificationCount;
        set
        {
            if (SetField(ref _unreadNotificationCount, value))
            {
                Raise(nameof(HasUnreadNotifications));
                UnreadCountChanged?.Invoke(this, value);
            }
        }
    }
    public bool HasUnreadNotifications => UnreadNotificationCount > 0;
    public bool HasOrphanProfiles => OrphanProfiles.Count > 0;
    public bool HasNotificationHistory => NotificationHistory.Count > 0;

    private bool _isNotificationsModalOpen;
    public bool IsNotificationsModalOpen { get => _isNotificationsModalOpen; set => SetField(ref _isNotificationsModalOpen, value); }

    public AppPreferences Preferences => _state.Preferences;
    public AppLayout Layout => _layout;

    // UI State
    public string BrandTitle => AppConstants.ProductName;
    public string BrandSubtitle => AppConstants.Subtitle;
    public string VersionText => $"v{AppConstants.AppVersion}";

    private bool _animationsEnabled = true;
    public bool AnimationsEnabled { get => _animationsEnabled; set => SetField(ref _animationsEnabled, value); }

    private string _searchQuery = string.Empty;
    public string SearchQuery
    {
        get => _searchQuery;
        set { if (SetField(ref _searchQuery, value)) RebuildDeckItems(); }
    }

    private int _selectedSortIndex;
    public int SelectedSortIndex
    {
        get => _selectedSortIndex;
        set
        {
            if (SetField(ref _selectedSortIndex, value))
            {
                var mode = value switch
                {
                    1 => ProfileSortMode.NameAsc,
                    2 => ProfileSortMode.RunningFirst,
                    _ => ProfileSortMode.CustomOrder
                };
                if (_state.Preferences.SortMode != mode)
                {
                    _profiles.UpdatePreferences(p => p.SortMode = mode);
                    ReloadStateAndRefresh();
                }
            }
        }
    }

    private bool _mainIsRunning;
    public bool MainIsRunning { get => _mainIsRunning; set { if (SetField(ref _mainIsRunning, value)) Raise(nameof(MainStatusSummary)); } }

    private int? _mainPid;
    public int? MainPid { get => _mainPid; set { if (SetField(ref _mainPid, value)) Raise(nameof(MainStatusSummary)); } }

    private string? _mainEmail;
    public string? MainEmail { get => _mainEmail; set { if (SetField(ref _mainEmail, value)) Raise(nameof(MainStatusSummary)); } }

    private string _chatGptVersionBadge = string.Empty;
    public string ChatGptVersionBadge { get => _chatGptVersionBadge; set => SetField(ref _chatGptVersionBadge, value); }

    private bool _isChatGptInstalled = true;
    public bool IsChatGptInstalled { get => _isChatGptInstalled; set => SetField(ref _isChatGptInstalled, value); }

    private string? _processWarning;
    public string? ProcessWarning { get => _processWarning; set => SetField(ref _processWarning, value); }

    private int _runningManagedCount;
    public int RunningManagedCount { get => _runningManagedCount; set { if (SetField(ref _runningManagedCount, value)) Raise(nameof(ToolbarStatsText)); } }

    public string MainStatusSummary
    {
        get
        {
            if (!IsChatGptInstalled) return Loc.T("ChatGPT не найден", "ChatGPT not found");
            var prefix = MainIsRunning
                ? Loc.T($"Основной ChatGPT: работает (PID {MainPid})", $"Main ChatGPT: running (PID {MainPid})")
                : Loc.T("Основной ChatGPT: не запущен", "Main ChatGPT: not running");
            return string.IsNullOrWhiteSpace(MainEmail) ? prefix : $"{prefix} · {MainEmail}";
        }
    }

    public string ToolbarStatsText => Loc.T(
        $"Профилей: {ProfileCards.Count} · Активно: {RunningManagedCount}",
        $"Profiles: {ProfileCards.Count} · Active: {RunningManagedCount}");

    public bool HasProfiles => ProfileCards.Count > 0;

    // Toast Notification
    private string? _toastMessage;
    public string? ToastMessage { get => _toastMessage; set => SetField(ref _toastMessage, value); }
    private bool _toastIsError;
    public bool ToastIsError { get => _toastIsError; set => SetField(ref _toastIsError, value); }

    // Modal visibility
    private bool _isAddWizardOpen;
    public bool IsAddWizardOpen { get => _isAddWizardOpen; set => SetField(ref _isAddWizardOpen, value); }

    private int _wizardStep = 1;
    public int WizardStep
    {
        get => _wizardStep;
        set
        {
            if (SetField(ref _wizardStep, value))
            {
                Raise(nameof(IsWizardStep1));
                Raise(nameof(IsWizardStep2));
                Raise(nameof(IsWizardStep3));
            }
        }
    }
    public bool IsWizardStep1 => WizardStep == 1;
    public bool IsWizardStep2 => WizardStep == 2;
    public bool IsWizardStep3 => WizardStep == 3;

    private string _wizardName = string.Empty;
    public string WizardName { get => _wizardName; set { if (SetField(ref _wizardName, value)) RefreshWizardIconPreview(); } }
    private string _wizardAccent = ProfilePalette.DefaultAccents[0];
    public string WizardAccent { get => _wizardAccent; set { if (SetField(ref _wizardAccent, value)) RefreshWizardIconPreview(); } }
    private string _wizardIcon = ProfilePalette.IconKeys[0];
    public string WizardIcon { get => _wizardIcon; set { if (SetField(ref _wizardIcon, value)) RefreshWizardIconPreview(); } }
    private int _wizardIconStyleIndex;
    public int WizardIconStyleIndex
    {
        get => _wizardIconStyleIndex;
        set
        {
            if (SetField(ref _wizardIconStyleIndex, value))
            {
                Raise(nameof(IsWizardCustomIconStyle));
                RefreshWizardIconPreview();
            }
        }
    }
    public bool IsWizardCustomIconStyle => WizardIconStyleIndex == 2;
    private string? _wizardCustomIconPath;
    public string? WizardCustomIconPath
    {
        get => _wizardCustomIconPath;
        set { if (SetField(ref _wizardCustomIconPath, value)) { Raise(nameof(WizardCustomIconFileName)); RefreshWizardIconPreview(); } }
    }
    public string? WizardCustomIconFileName => string.IsNullOrWhiteSpace(WizardCustomIconPath) ? null : Path.GetFileName(WizardCustomIconPath);
    private System.Windows.Media.ImageSource? _wizardIconPreview;
    public System.Windows.Media.ImageSource? WizardIconPreview { get => _wizardIconPreview; set => SetField(ref _wizardIconPreview, value); }
    private bool _wizardCreateShortcut = true;
    public bool WizardCreateShortcut { get => _wizardCreateShortcut; set => SetField(ref _wizardCreateShortcut, value); }
    private bool _wizardAutoLaunch;
    public bool WizardAutoLaunch { get => _wizardAutoLaunch; set => SetField(ref _wizardAutoLaunch, value); }
    private string _wizardStatusText = string.Empty;
    public string WizardStatusText { get => _wizardStatusText; set => SetField(ref _wizardStatusText, value); }
    private string? _wizardError;
    public string? WizardError { get => _wizardError; set => SetField(ref _wizardError, value); }
    private string? _wizardCreatedProfileId;
    private string? _wizardDetectedEmail;
    public string? WizardDetectedEmail { get => _wizardDetectedEmail; set => SetField(ref _wizardDetectedEmail, value); }

    // Edit Modal
    private bool _isEditModalOpen;
    public bool IsEditModalOpen { get => _isEditModalOpen; set => SetField(ref _isEditModalOpen, value); }
    private ProfileRecord? _editingProfile;
    private string _editName = string.Empty;
    public string EditName { get => _editName; set { if (SetField(ref _editName, value)) RefreshEditIconPreview(); } }
    private string _editAccent = ProfilePalette.DefaultAccents[0];
    public string EditAccent { get => _editAccent; set { if (SetField(ref _editAccent, value)) RefreshEditIconPreview(); } }
    private string _editIcon = ProfilePalette.IconKeys[0];
    public string EditIcon { get => _editIcon; set { if (SetField(ref _editIcon, value)) RefreshEditIconPreview(); } }
    private int _editIconStyleIndex;
    public int EditIconStyleIndex
    {
        get => _editIconStyleIndex;
        set
        {
            if (SetField(ref _editIconStyleIndex, value))
            {
                Raise(nameof(IsEditCustomIconStyle));
                RefreshEditIconPreview();
            }
        }
    }
    public bool IsEditCustomIconStyle => EditIconStyleIndex == 2;
    private string? _editCustomIconPath;
    private bool _editClearCustomIcon;
    public string? EditCustomIconPath
    {
        get => _editCustomIconPath;
        set { if (SetField(ref _editCustomIconPath, value)) { Raise(nameof(EditCustomIconFileName)); RefreshEditIconPreview(); } }
    }
    public string? EditCustomIconFileName => string.IsNullOrWhiteSpace(EditCustomIconPath) ? null : Path.GetFileName(EditCustomIconPath);
    private System.Windows.Media.ImageSource? _editIconPreview;
    public System.Windows.Media.ImageSource? EditIconPreview { get => _editIconPreview; set => SetField(ref _editIconPreview, value); }
    private bool _editAutoLaunch;
    public bool EditAutoLaunch { get => _editAutoLaunch; set => SetField(ref _editAutoLaunch, value); }
    private bool _editNotificationsEnabled = true;
    public bool EditNotificationsEnabled { get => _editNotificationsEnabled; set => SetField(ref _editNotificationsEnabled, value); }
    private string _editSoundKey = "sunset";
    public string EditSoundKey { get => _editSoundKey; set => SetField(ref _editSoundKey, value); }
    private string _editNotes = string.Empty;
    public string EditNotes { get => _editNotes; set => SetField(ref _editNotes, value); }
    private string _editProtocolUri = string.Empty;
    public string EditProtocolUri { get => _editProtocolUri; set => SetField(ref _editProtocolUri, value); }
    private string? _editError;
    public string? EditError { get => _editError; set => SetField(ref _editError, value); }

    // Delete Modal
    private bool _isDeleteModalOpen;
    public bool IsDeleteModalOpen { get => _isDeleteModalOpen; set => SetField(ref _isDeleteModalOpen, value); }
    private DeckItemViewModel? _deletingCard;
    public string DeletingProfileName => _deletingCard?.DisplayName ?? string.Empty;
    public string DeletingProfilePath => _deletingCard?.ProfileRootPath ?? string.Empty;
    private bool _deleteAlsoData;
    public bool DeleteAlsoData { get => _deleteAlsoData; set => SetField(ref _deleteAlsoData, value); }
    private string? _deleteError;
    public string? DeleteError { get => _deleteError; set => SetField(ref _deleteError, value); }

    // Settings Modal
    private bool _isSettingsModalOpen;
    public bool IsSettingsModalOpen { get => _isSettingsModalOpen; set => SetField(ref _isSettingsModalOpen, value); }
    private bool _optMinToTray = true;
    public bool OptMinToTray { get => _optMinToTray; set => SetField(ref _optMinToTray, value); }
    private bool _optStartMin;
    public bool OptStartMin { get => _optStartMin; set => SetField(ref _optStartMin, value); }
    private bool _optStartWithWin;
    public bool OptStartWithWin { get => _optStartWithWin; set => SetField(ref _optStartWithWin, value); }
    private bool _optReducedMotion;
    public bool OptReducedMotion { get => _optReducedMotion; set => SetField(ref _optReducedMotion, value); }
    private bool _optDisableTelemetry = true;
    public bool OptDisableTelemetry { get => _optDisableTelemetry; set => SetField(ref _optDisableTelemetry, value); }
    private bool _optRestoreExt = true;
    public bool OptRestoreExt { get => _optRestoreExt; set => SetField(ref _optRestoreExt, value); }
    private bool _optEnableCustomNotif = true;
    public bool OptEnableCustomNotif { get => _optEnableCustomNotif; set => SetField(ref _optEnableCustomNotif, value); }
    private bool _optCustomNotifSound = true;
    public bool OptCustomNotifSound { get => _optCustomNotifSound; set => SetField(ref _optCustomNotifSound, value); }
    private bool _optSyncNotifyHook = true;
    public bool OptSyncNotifyHook { get => _optSyncNotifyHook; set => SetField(ref _optSyncNotifyHook, value); }
    private int _optNotifDurationIndex = 1; // 0=3s, 1=6s, 2=10s
    public int OptNotifDurationIndex { get => _optNotifDurationIndex; set => SetField(ref _optNotifDurationIndex, value); }
    private bool _optSuppressWhenFocused = true;
    public bool OptSuppressWhenFocused { get => _optSuppressWhenFocused; set => SetField(ref _optSuppressWhenFocused, value); }
    private bool _optTintWindowBorder = true;
    public bool OptTintWindowBorder { get => _optTintWindowBorder; set => SetField(ref _optTintWindowBorder, value); }
    private bool _optRenameWindowTitle = true;
    public bool OptRenameWindowTitle { get => _optRenameWindowTitle; set => SetField(ref _optRenameWindowTitle, value); }
    private int _optHotkeyIndex;
    public int OptHotkeyIndex { get => _optHotkeyIndex; set => SetField(ref _optHotkeyIndex, value); }
    private bool _syncCopyPlugins = true;
    public bool SyncCopyPlugins { get => _syncCopyPlugins; set => SetField(ref _syncCopyPlugins, value); }
    private bool _syncMergeMcp = true;
    public bool SyncMergeMcp { get => _syncMergeMcp; set => SetField(ref _syncMergeMcp, value); }
    private bool _syncCopySkills = true;
    public bool SyncCopySkills { get => _syncCopySkills; set => SetField(ref _syncCopySkills, value); }
    private bool _syncCopyAgentsMd = true;
    public bool SyncCopyAgentsMd { get => _syncCopyAgentsMd; set => SetField(ref _syncCopyAgentsMd, value); }
    private int _optLanguageIndex;
    public int OptLanguageIndex { get => _optLanguageIndex; set => SetField(ref _optLanguageIndex, value); }
    private string _compatibilitySummary = string.Empty;
    public string CompatibilitySummary { get => _compatibilitySummary; set => SetField(ref _compatibilitySummary, value); }
    private string _codexRouterStatusText = string.Empty;
    public string CodexRouterStatusText { get => _codexRouterStatusText; set => SetField(ref _codexRouterStatusText, value); }
    private bool _isCodexRouterRegistered;
    public bool IsCodexRouterRegistered { get => _isCodexRouterRegistered; set => SetField(ref _isCodexRouterRegistered, value); }
    private bool _isCodexRouterActiveDefault;
    public bool IsCodexRouterActiveDefault { get => _isCodexRouterActiveDefault; set => SetField(ref _isCodexRouterActiveDefault, value); }
    private string _mainSyncSummaryText = string.Empty;
    public string MainSyncSummaryText { get => _mainSyncSummaryText; set => SetField(ref _mainSyncSummaryText, value); }
    private string? _mainSyncResultText;
    public string? MainSyncResultText { get => _mainSyncResultText; set => SetField(ref _mainSyncResultText, value); }
    private bool _isSyncingMain;
    public bool IsSyncingMain { get => _isSyncingMain; set => SetField(ref _isSyncingMain, value); }

    // Diagnostics Modal
    private bool _isDiagnosticsModalOpen;
    public bool IsDiagnosticsModalOpen { get => _isDiagnosticsModalOpen; set => SetField(ref _isDiagnosticsModalOpen, value); }
    private string _diagnosticsSummary = string.Empty;
    public string DiagnosticsSummary { get => _diagnosticsSummary; set => SetField(ref _diagnosticsSummary, value); }
    private string _diagnosticsReportText = string.Empty;
    public string DiagnosticsReportText { get => _diagnosticsReportText; set => SetField(ref _diagnosticsReportText, value); }
    private string _shareSafeReportText = string.Empty;
    private bool _extRestoreAvailable;
    public bool ExtRestoreAvailable { get => _extRestoreAvailable; set => SetField(ref _extRestoreAvailable, value); }

    // Localized labels (re-notified on language change)
    public string LblSearchPlaceholder => Loc.T("Поиск аккаунтов… (Ctrl+F)", "Search accounts… (Ctrl+F)");
    public string LblOpenAll => Loc.T("Открыть все", "Open All");
    public string LblCloseAll => Loc.T("Закрыть управляемые", "Close Managed");
    public string LblAdd => Loc.T("Добавить", "Add");
    public string LblSortCustom => Loc.T("Свой порядок", "Custom order");
    public string LblSortName => Loc.T("По имени", "By name");
    public string LblSortRunning => Loc.T("Сначала активные", "Running first");

    // Commands
    public RelayCommand OpenAddWizardCommand { get; }
    public RelayCommand CloseAllModalsCommand { get; }
    public AsyncRelayCommand WizardCreateAndLaunchCommand { get; }
    public RelayCommand WizardFinishCommand { get; }
    public RelayCommand<object> SelectWizardAccentCommand { get; }
    public RelayCommand<object> SelectWizardIconCommand { get; }
    public RelayCommand SelectEditAccentCommand { get; }
    public RelayCommand SelectEditIconCommand { get; }
    public RelayCommand BrowseWizardCustomIconCommand { get; }
    public RelayCommand ClearWizardCustomIconCommand { get; }
    public RelayCommand BrowseEditCustomIconCommand { get; }
    public RelayCommand ClearEditCustomIconCommand { get; }
    public RelayCommand SaveEditCommand { get; }
    public RelayCommand ConfirmDeleteCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand SaveSettingsCommand { get; }
    public RelayCommand CreateBackupCommand { get; }
    public RelayCommand RestoreBackupCommand { get; }
    public RelayCommand OpenDiagnosticsCommand { get; }
    public RelayCommand OpenProfileDiagnosticsCommand { get; }
    public RelayCommand CopyDiagnosticsCommand { get; }
    public RelayCommand RestoreExtensionCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand OpenMainCommand { get; }
    public AsyncRelayCommand OpenAllCommand { get; }
    public AsyncRelayCommand CloseAllCommand { get; }
    public KeyedAsyncRelayCommand LaunchOrFocusProfileCommand { get; }
    public KeyedAsyncRelayCommand RestartProfileCommand { get; }
    public KeyedAsyncRelayCommand CloseProfileCommand { get; }
    public KeyedAsyncRelayCommand ForceCloseProfileCommand { get; }
    public RelayCommand TestProfileNotificationCommand { get; }
    public RelayCommand OpenEditCommand { get; }
    public RelayCommand OpenDeleteCommand { get; }
    public RelayCommand TogglePinCommand { get; }
    public RelayCommand MoveLeftCommand { get; }
    public RelayCommand MoveRightCommand { get; }
    public RelayCommand CreateShortcutCommand { get; }
    public RelayCommand CopyProfileProtocolCommand { get; }
    public RelayCommand RegisterCodexRouterCommand { get; }
    public RelayCommand UnregisterCodexRouterCommand { get; }
    public RelayCommand OpenDefaultAppsCommand { get; }
    public AsyncRelayCommand SyncPluginsAndMcpCommand { get; }
    public KeyedAsyncRelayCommand SyncSingleProfileFromMainCommand { get; }
    public RelayCommand OpenProfileTerminalCommand { get; }
    public RelayCommand ClearProfileCacheCommand { get; }
    public RelayCommand SetProfileReminderCommand { get; }
    public RelayCommand ToggleCompactViewCommand { get; }
    public RelayCommand OpenQuickSwitcherCommand { get; }
    public RelayCommand OpenNotificationsModalCommand { get; }
    public RelayCommand MarkAllNotificationsReadCommand { get; }
    public RelayCommand ClearNotificationHistoryCommand { get; }
    public RelayCommand ActivateHistoryItemCommand { get; }
    public RelayCommand RestoreOrphanProfileCommand { get; }
    public RelayCommand DeleteOrphanProfileCommand { get; }
    public RelayCommand OpenProfileFolderCommand { get; }
    public RelayCommand OpenDataRootFolderCommand { get; }
    public RelayCommand DismissToastCommand { get; }

    public MainViewModel(
        AppLayout layout,
        AtomicStateStore store,
        ProfileService profiles,
        IChatGptLauncher launcher,
        ProfileProcessManager processManager,
        DiagnosticsService diagnostics,
        UpdateMetadataService updater,
        CustomNotificationService notifications,
        CodexNotifyHookService notifyHooks,
        SwitcherLogger logger)
    {
        _layout = layout;
        _store = store;
        _profiles = profiles;
        _launcher = launcher;
        _processManager = processManager;
        _diagnostics = diagnostics;
        _updater = updater;
        _notifications = notifications;
        _notifyHooks = notifyHooks;
        _logger = logger;
        _mainSync = new MainAccountSyncService(layout, logger);

        OpenAddWizardCommand = new RelayCommand(OpenAddWizard);
        CloseAllModalsCommand = new RelayCommand(CloseAllModals);
        WizardCreateAndLaunchCommand = new AsyncRelayCommand(WizardCreateAndLaunchAsync, onError: ex => ShowToast(ex.Message, isError: true));
        WizardFinishCommand = new RelayCommand(CloseAddWizard);
        SelectWizardAccentCommand = new RelayCommand<object>(o => { if (o is string h) WizardAccent = h; });
        SelectWizardIconCommand = new RelayCommand<object>(o => { if (o is string k) WizardIcon = k; });
        SelectEditAccentCommand = new RelayCommand(o => { if (o is string h) EditAccent = h; });
        SelectEditIconCommand = new RelayCommand(o => { if (o is string k) EditIcon = k; });
        BrowseWizardCustomIconCommand = new RelayCommand(BrowseWizardCustomIcon);
        ClearWizardCustomIconCommand = new RelayCommand(() => { WizardCustomIconPath = null; WizardIconStyleIndex = 0; });
        BrowseEditCustomIconCommand = new RelayCommand(BrowseEditCustomIcon);
        ClearEditCustomIconCommand = new RelayCommand(() => { EditCustomIconPath = null; _editClearCustomIcon = true; EditIconStyleIndex = 0; });
        SaveEditCommand = new RelayCommand(SaveEdit);
        ConfirmDeleteCommand = new RelayCommand(ConfirmDelete);
        OpenSettingsCommand = new RelayCommand(OpenSettings);
        SaveSettingsCommand = new RelayCommand(SaveSettings);
        CreateBackupCommand = new RelayCommand(CreateBackup);
        RestoreBackupCommand = new RelayCommand(o => { if (o is FileInfo fi) RestoreBackup(fi); });
        OpenDiagnosticsCommand = new RelayCommand(() => OpenDiagnostics(null));
        OpenProfileDiagnosticsCommand = new RelayCommand(o => { if (o is DeckItemViewModel c && c.Profile is not null) OpenDiagnostics(c.Profile); });
        CopyDiagnosticsCommand = new RelayCommand(CopyDiagnostics);
        RestoreExtensionCommand = new RelayCommand(RestoreExtensionManifest);
        RefreshCommand = new RelayCommand(() => _ = RefreshSnapshotAsync(forceInstallRefresh: true));
        OpenMainCommand = new RelayCommand(OpenMain);
        OpenAllCommand = new AsyncRelayCommand(OpenAllAsync, onError: ex => ShowToast(ex.Message, isError: true));
        CloseAllCommand = new AsyncRelayCommand(CloseAllAsync, onError: ex => ShowToast(ex.Message, isError: true));
        LaunchOrFocusProfileCommand = new KeyedAsyncRelayCommand(
            async o => { if (o is DeckItemViewModel c && c.Profile is not null) await LaunchOrFocusAsync(c.Profile); },
            o => (o as DeckItemViewModel)?.Id,
            onError: ex => ShowToast(ex.Message, isError: true));
        RestartProfileCommand = new KeyedAsyncRelayCommand(
            async o => { if (o is DeckItemViewModel c && c.Profile is not null) await RestartAsync(c.Profile); },
            o => (o as DeckItemViewModel)?.Id,
            onError: ex => ShowToast(ex.Message, isError: true));
        CloseProfileCommand = new KeyedAsyncRelayCommand(
            async o => { if (o is DeckItemViewModel c && c.Profile is not null) await CloseAsync(c.Profile); },
            o => (o as DeckItemViewModel)?.Id,
            onError: ex => ShowToast(ex.Message, isError: true));
        ForceCloseProfileCommand = new KeyedAsyncRelayCommand(
            async o => { if (o is DeckItemViewModel c && c.Profile is not null) await ForceCloseAsync(c.Profile); },
            o => (o as DeckItemViewModel)?.Id,
            onError: ex => ShowToast(ex.Message, isError: true));
        TestProfileNotificationCommand = new RelayCommand(TestProfileNotification);
        OpenEditCommand = new RelayCommand(o => { if (o is DeckItemViewModel c && c.Profile is not null) OpenEdit(c.Profile); });
        OpenDeleteCommand = new RelayCommand(o => { if (o is DeckItemViewModel c && c.Profile is not null) OpenDelete(c); });
        TogglePinCommand = new RelayCommand(o => { if (o is DeckItemViewModel c && c.Profile is not null) TogglePin(c.Profile); });
        MoveLeftCommand = new RelayCommand(o => { if (o is DeckItemViewModel c && c.Profile is not null) MoveProfile(c.Profile.Id, -1); });
        MoveRightCommand = new RelayCommand(o => { if (o is DeckItemViewModel c && c.Profile is not null) MoveProfile(c.Profile.Id, +1); });
        CreateShortcutCommand = new RelayCommand(o => { if (o is DeckItemViewModel c && c.Profile is not null) CreateDesktopShortcut(c.Profile); });
        CopyProfileProtocolCommand = new RelayCommand(o =>
        {
            if (o is DeckItemViewModel c && c.Profile is not null) CopyProtocolUri(c.Profile.ProtocolUriExample);
            else if (o is string uri) CopyProtocolUri(uri);
        });
        RegisterCodexRouterCommand = new RelayCommand(RegisterCodexRouter);
        UnregisterCodexRouterCommand = new RelayCommand(UnregisterCodexRouter);
        OpenDefaultAppsCommand = new RelayCommand(OpenDefaultAppsSettings);
        SyncPluginsAndMcpCommand = new AsyncRelayCommand(SyncPluginsAndMcpAsync, () => !IsSyncingMain, ex => ShowToast(ex.Message, isError: true));
        SyncSingleProfileFromMainCommand = new KeyedAsyncRelayCommand(
            async o => { if (o is DeckItemViewModel c && c.Profile is not null) await SyncSingleProfileAsync(c.Profile); },
            o => (o as DeckItemViewModel)?.Id,
            onError: ex => ShowToast(ex.Message, isError: true));
        OpenProfileTerminalCommand = new RelayCommand(o => { if (o is DeckItemViewModel c && c.Profile is not null) OpenProfileTerminal(c.Profile); });
        ClearProfileCacheCommand = new RelayCommand(o => { if (o is DeckItemViewModel c && c.Profile is not null) ClearProfileCache(c.Profile); });
        SetProfileReminderCommand = new RelayCommand(SetProfileReminder);
        ToggleCompactViewCommand = new RelayCommand(ToggleCompactView);
        OpenQuickSwitcherCommand = new RelayCommand(OpenQuickSwitcher);
        OpenNotificationsModalCommand = new RelayCommand(OpenNotificationsModal);
        MarkAllNotificationsReadCommand = new RelayCommand(MarkAllNotificationsRead);
        ClearNotificationHistoryCommand = new RelayCommand(ClearNotificationHistory);
        ActivateHistoryItemCommand = new RelayCommand(ActivateHistoryItem);
        RestoreOrphanProfileCommand = new RelayCommand(o => { if (o is OrphanProfileInfo info) RestoreOrphanProfile(info); });
        DeleteOrphanProfileCommand = new RelayCommand(o => { if (o is OrphanProfileInfo info) DeleteOrphanProfile(info); });
        OpenProfileFolderCommand = new RelayCommand(o => { if (o is DeckItemViewModel c) OpenFolder(c.ProfileRootPath); });
        OpenDataRootFolderCommand = new RelayCommand(() => OpenFolder(_layout.RootDirectory));
        DismissToastCommand = new RelayCommand(() => ToastMessage = null);

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _pollTimer.Tick += (_, _) => _ = RefreshSnapshotAsync(forceInstallRefresh: false);

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastMessage = null; };

        LoadInitialState();
    }

    private void LoadInitialState()
    {
        try
        {
            var loaded = _profiles.LoadState();
            _state = loaded.Document;
            LocalizationManager.ApplyLanguage(_state.Preferences.Language);
            _compactViewMode = _state.Preferences.CompactViewMode;
            UpdateMotionPreference();
            _selectedSortIndex = _state.Preferences.SortMode switch
            {
                ProfileSortMode.NameAsc => 1,
                ProfileSortMode.RunningFirst => 2,
                _ => 0
            };
            if (loaded.RecoveredFromBackup && !string.IsNullOrEmpty(loaded.Warning))
                ShowToast(loaded.Warning, isError: false);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed loading initial state", ex);
            ShowToast(ex.Message, isError: true);
        }
    }

    public void SetWindowVisibility(bool visible)
    {
        if (_disposed) return;
        _pollTimer.Interval = visible ? TimeSpan.FromSeconds(2.5) : TimeSpan.FromSeconds(10);
        if (visible)
            _ = RefreshSnapshotAsync(forceInstallRefresh: false);
    }

    public async Task InitializeAsync(bool runAutoLaunch)
    {
        SyncProfileIntegrations();
        RefreshProtocolStatus();
        await RefreshSnapshotAsync(forceInstallRefresh: true);
        CheckCodexPackageUpdate();
        _pollTimer.Start();

        if (runAutoLaunch)
        {
            var autoProfiles = _state.Profiles.Where(p => p.AutoLaunchOnStart).ToList();
            if (autoProfiles.Count > 0)
            {
                var (opened, errors) = await _processManager.OpenAllProfilesAsync(autoProfiles, _state.Preferences);
                await RefreshSnapshotAsync(forceInstallRefresh: false);
                if (errors.Count > 0)
                    ShowToast(string.Join(" | ", errors), isError: true);
                else if (opened > 0)
                    ShowToast(Loc.T($"Автозапуск выполнен: {opened} проф.", $"Auto-launched {opened} profile(s)."));
            }
        }
    }

    public void ReloadStateAndRefresh()
    {
        try
        {
            _state = _profiles.LoadState().Document;
            LocalizationManager.ApplyLanguage(_state.Preferences.Language);
            _compactViewMode = _state.Preferences.CompactViewMode;
            UpdateMotionPreference();
            RaiseLanguageLabels();
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
        RefreshSnapshot();
    }

    public void RefreshSnapshot()
    {
        if (_disposed || _isRefreshing) return;
        _isRefreshing = true;
        try
        {
            if (DateTime.UtcNow - _lastInstallCheckUtc > InstallCacheTtl)
            {
                _launcher.RefreshInstallation();
                _lastInstallCheckUtc = DateTime.UtcNow;
            }
            var install = _launcher.Installation;
            var snap = _processManager.CaptureSnapshot(_state);
            ApplySnapshotToUi(install, snap.Main, snap.Profiles, snap.Scan);
        }
        catch (Exception ex)
        {
            _logger.Error("RefreshSnapshot failed", ex);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    public async Task RefreshSnapshotAsync(bool forceInstallRefresh = false)
    {
        if (_disposed || _isRefreshing) return;
        _isRefreshing = true;
        try
        {
            var stateSnapshot = _state;
            var needInstallRefresh = forceInstallRefresh || (DateTime.UtcNow - _lastInstallCheckUtc > InstallCacheTtl);
            var (install, snap) = await Task.Run(() =>
            {
                if (needInstallRefresh)
                {
                    _launcher.RefreshInstallation();
                    _lastInstallCheckUtc = DateTime.UtcNow;
                }
                return (_launcher.Installation, _processManager.CaptureSnapshot(stateSnapshot));
            });

            if (_disposed) return;
            ApplySnapshotToUi(install, snap.Main, snap.Profiles, snap.Scan);
        }
        catch (Exception ex)
        {
            _logger.Error("RefreshSnapshotAsync failed", ex);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void ApplySnapshotToUi(
        ChatGptInstallation install,
        MainInstanceState main,
        IReadOnlyList<ProfileLiveSnapshot> snapshots,
        ProcessScanResult scan)
    {
        IsChatGptInstalled = install.IsInstalled;
        ChatGptVersionBadge = install.IsInstalled
            ? $"ChatGPT {install.Version ?? "MSIX"}"
            : Loc.T("ChatGPT не установлен", "ChatGPT not installed");

        MainIsRunning = main.IsRunning;
        MainPid = main.Pid;
        MainEmail = main.DisplayInfo?.Email;
        ProcessWarning = scan.InspectionIncomplete ? scan.Warning : null;

        // Diff-reconcile ProfileCards in place so ContextMenus, Drag & Drop, focus, and hover animations stay intact!
        var existingById = ProfileCards.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var desiredIds = snapshots.Select(s => s.Profile.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var i = ProfileCards.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(ProfileCards[i].Id))
                ProfileCards.RemoveAt(i);
        }

        var active = 0;
        for (var i = 0; i < snapshots.Count; i++)
        {
            var s = snapshots[i];
            if (s.Status == ProfileRuntimeStatus.Running) active++;

            if (existingById.TryGetValue(s.Profile.Id, out var card))
            {
                card.Profile = s.Profile;
                card.Status = s.Status;
                card.Pid = s.Pid;
                card.Email = s.DisplayInfo?.Email;
                card.PlanBadge = s.DisplayInfo?.FormattedPlan;
                card.DuplicateWarning = s.DuplicateWarning;
                card.LastError = s.LastError;
                card.WorkingSetMb = s.WorkingSetMb;
                card.RecentSessions5h = s.RecentSessions5h;
                card.ReminderBadge = FormatReminderBadge(s.Profile.Id);

                var currentIdx = ProfileCards.IndexOf(card);
                if (currentIdx >= 0 && currentIdx != i)
                    ProfileCards.Move(currentIdx, i);
            }
            else
            {
                var created = new DeckItemViewModel
                {
                    IsEmptySlot = false,
                    Profile = s.Profile,
                    Status = s.Status,
                    Pid = s.Pid,
                    Email = s.DisplayInfo?.Email,
                    PlanBadge = s.DisplayInfo?.FormattedPlan,
                    DuplicateWarning = s.DuplicateWarning,
                    LastError = s.LastError,
                    ProfileRootPath = s.ProfileRootPath,
                    WorkingSetMb = s.WorkingSetMb,
                    RecentSessions5h = s.RecentSessions5h,
                    ReminderBadge = FormatReminderBadge(s.Profile.Id)
                };
                if (i < ProfileCards.Count) ProfileCards.Insert(i, created);
                else ProfileCards.Add(created);
            }
        }

        RunningManagedCount = active;
        Raise(nameof(HasProfiles));
        Raise(nameof(ToolbarStatsText));
        CheckDueReminders();
        RebuildDeckItems();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildDeckItems()
    {
        var query = _searchQuery.Trim();
        var desired = string.IsNullOrEmpty(query)
            ? ProfileCards.ToList()
            : ProfileCards.Where(c =>
                c.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (c.Email?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (c.Notes?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                c.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        if (string.IsNullOrEmpty(query))
        {
            var emptyCount = ProfileCards.Count == 0 ? 2 : 1;
            var existingEmpties = DeckItems.Where(d => d.IsEmptySlot).ToList();
            for (var i = 0; i < emptyCount; i++)
            {
                if (i < existingEmpties.Count)
                {
                    existingEmpties[i].RefreshLocalizedText();
                    desired.Add(existingEmpties[i]);
                }
                else
                {
                    desired.Add(new DeckItemViewModel { IsEmptySlot = true });
                }
            }
        }

        // Fast-path: skip modifying DeckItems if exact same object sequence.
        if (DeckItems.Count == desired.Count)
        {
            var same = true;
            for (var i = 0; i < desired.Count; i++)
            {
                if (!ReferenceEquals(DeckItems[i], desired[i])) { same = false; break; }
            }
            if (same) return;
        }

        // Minimal reconciliation preserving existing card instances.
        for (var i = DeckItems.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(DeckItems[i]))
                DeckItems.RemoveAt(i);
        }
        for (var i = 0; i < desired.Count; i++)
        {
            var item = desired[i];
            if (i < DeckItems.Count && ReferenceEquals(DeckItems[i], item)) continue;
            var existingIdx = DeckItems.IndexOf(item);
            if (existingIdx >= 0) DeckItems.Move(existingIdx, i);
            else DeckItems.Insert(i, item);
        }
    }

    // ---- Add Account Wizard ----
    private void OpenAddWizard()
    {
        CloseAllModals();
        _wizardWatchCts?.Cancel();
        var suggestedIndex = ProfileCards.Count + 1;
        WizardName = Loc.T($"Аккаунт {suggestedIndex}", $"Account {suggestedIndex}");
        WizardAccent = ProfilePalette.DefaultAccents[ProfileCards.Count % ProfilePalette.DefaultAccents.Count];
        WizardIcon = ProfilePalette.IconKeys[ProfileCards.Count % ProfilePalette.IconKeys.Count];
        WizardIconStyleIndex = 0;
        WizardCustomIconPath = null;
        WizardCreateShortcut = false;
        WizardAutoLaunch = false;
        WizardError = null;
        WizardDetectedEmail = null;
        WizardStatusText = string.Empty;
        _wizardCreatedProfileId = null;
        WizardStep = 1;
        RefreshWizardIconPreview();
        IsAddWizardOpen = true;
    }

    private async Task WizardCreateAndLaunchAsync()
    {
        WizardError = null;
        ProfileRecord created;
        try
        {
            var chosenStyle = IndexToIconStyle(WizardIconStyleIndex);
            created = _profiles.CreateProfile(
                WizardName, WizardAccent, WizardIcon, WizardAutoLaunch,
                notes: null, taskbarIconStyle: chosenStyle, customIconSourcePath: WizardCustomIconPath);
            _wizardCreatedProfileId = created.Id;
            var iconPath = _processManager.EnsureBadgeIcon(created, forceRegenerate: true);
            var pngPath = _layout.GetActiveBadgePngPath(created.Id);
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe) && exe.EndsWith("ChatGPTSwitcherQ.exe", StringComparison.OrdinalIgnoreCase))
            {
                ProtocolRegistryService.RegisterProfileScheme(created, exe, iconPath, _logger);
                ProtocolRegistryService.RegisterProfileAppUserModel(created, File.Exists(pngPath) ? pngPath : iconPath, _logger);
                try { ShellIntegration.SyncProfileStartMenuShortcut(_layout, created, exe, iconPath); } catch { }
                try { _notifyHooks.EnsureNotifyHook(created.Id, exe, _state.Preferences.SyncCodexNotifyHook); } catch { }
            }
            if (WizardCreateShortcut)
                CreateDesktopShortcut(created);
        }
        catch (Exception ex)
        {
            WizardError = ex.Message;
            return;
        }

        ReloadStateAndRefresh();
        WizardStep = 2;
        WizardStatusText = Loc.T(
            "Изолированная среда создана. Запускаем официальное окно ChatGPT…",
            "Isolated environment created. Launching official ChatGPT window…");

        try
        {
            _profiles.SetPendingAuthProfile(created.Id, TimeSpan.FromMinutes(10));
            await _processManager.OpenOrFocusProfileAsync(created, _state.Preferences);
            RefreshSnapshot();
            WizardStep = 3;
            WizardStatusText = Loc.T(
                $"Окно входа ChatGPT открыто. Личный протокол профиля: {created.ProtocolUriExample}. Войдите через официальный интерфейс.",
                $"ChatGPT sign-in window is open. Profile protocol: {created.ProtocolUriExample}. Sign in using the official interface.");
            StartWatchingWizardSignIn(created.Id);
        }
        catch (Exception ex)
        {
            WizardError = ex.Message;
            WizardStep = 3;
            WizardStatusText = Loc.T(
                "Профиль создан, но автоматический запуск не удался. Вы можете запустить его с карточки позже.",
                "Profile created, but launch failed. You can retry launching from the card later.");
            RefreshSnapshot();
        }
    }

    private void StartWatchingWizardSignIn(string profileId)
    {
        _wizardWatchCts?.Cancel();
        _wizardWatchCts = new CancellationTokenSource();
        var ct = _wizardWatchCts.Token;
        var codexHome = _layout.GetCodexHome(profileId);
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 180 && !ct.IsCancellationRequested; i++)
            {
                await Task.Delay(1200, ct).ConfigureAwait(false);
                var info = AuthClaimsReader.ReadDisplayInfo(codexHome);
                if (info is not null)
                {
                    try { _profiles.SetPendingAuthProfile(null); } catch { }
                    System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                    {
                        var detected = info.Email ?? info.Name ?? Loc.T("Аккаунт подключён", "Account connected");
                        WizardDetectedEmail = detected;
                        WizardStatusText = Loc.T(
                            "Авторизация успешно обнаружена! Карточка профиля готова.",
                            "Sign-in detected! Your profile card is ready.");
                        var prof = _state.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
                        if (prof is not null && _state.Preferences.EnableCustomNotifications && prof.NotificationsEnabled)
                        {
                            ShowCustomNotificationForProfile(prof, Loc.T("Аккаунт подключён", "Account connected"), detected);
                        }
                        RefreshSnapshot();
                    });
                    break;
                }
            }
        }, ct);
    }

    private void CloseAddWizard()
    {
        _wizardWatchCts?.Cancel();
        if (!string.IsNullOrEmpty(_wizardCreatedProfileId))
        {
            try { _profiles.SetPendingAuthProfile(null); } catch { }
        }
        IsAddWizardOpen = false;
        RefreshSnapshot();
    }

    // ---- Profile Operations ----
    private async Task LaunchOrFocusAsync(ProfileRecord profile)
    {
        try
        {
            await _processManager.OpenOrFocusProfileAsync(profile, _state.Preferences);
            RefreshSnapshot();
        }
        catch (Exception ex)
        {
            RefreshSnapshot();
            ShowToast(ex.Message, isError: true);
        }
    }

    private async Task RestartAsync(ProfileRecord profile)
    {
        try
        {
            ShowToast(Loc.T($"Перезапуск «{profile.DisplayName}»…", $"Restarting \"{profile.DisplayName}\"…"));
            await _processManager.RestartProfileAsync(profile, _state.Preferences);
            RefreshSnapshot();
            ShowToast(Loc.T($"«{profile.DisplayName}» перезапущен.", $"\"{profile.DisplayName}\" restarted."));
        }
        catch (Exception ex)
        {
            RefreshSnapshot();
            ShowToast(ex.Message, isError: true);
        }
    }

    private async Task CloseAsync(ProfileRecord profile)
    {
        try
        {
            var ok = await _processManager.CloseProfileAsync(profile, _state.Preferences.RestoreBrowserExtensionOnClose);
            RefreshSnapshot();
            ShowToast(ok
                ? Loc.T($"«{profile.DisplayName}» закрыт. Сессия сохранена.", $"\"{profile.DisplayName}\" closed. Session kept.")
                : Loc.T($"«{profile.DisplayName}» не ответил на мягкое закрытие.", $"\"{profile.DisplayName}\" did not close gracefully."),
                isError: !ok);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private async Task ForceCloseAsync(ProfileRecord profile)
    {
        var confirm = System.Windows.MessageBox.Show(
            Loc.T(
                $"Принудительно завершить все процессы профиля «{profile.DisplayName}»? Несохранённые данные в окне могут быть потеряны. Основной ChatGPT не затрагивается.",
                $"Force terminate all processes of \"{profile.DisplayName}\"? Unsaved state may be lost. Main ChatGPT is not affected."),
            AppConstants.ProductName,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            var ok = await _processManager.ForceCloseProfileAsync(profile, _state.Preferences.RestoreBrowserExtensionOnClose);
            RefreshSnapshot();
            ShowToast(ok
                ? Loc.T($"«{profile.DisplayName}» принудительно завершён.", $"\"{profile.DisplayName}\" force-terminated.")
                : Loc.T($"Не удалось завершить все процессы «{profile.DisplayName}».", $"Could not terminate all processes of \"{profile.DisplayName}\"."),
                isError: !ok);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private void OpenMain()
    {
        try
        {
            _processManager.OpenOrFocusMain();
            Task.Delay(600).ContinueWith(_ => System.Windows.Application.Current?.Dispatcher.Invoke(RefreshSnapshot));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private async Task OpenAllAsync()
    {
        if (_state.Profiles.Count == 0)
        {
            ShowToast(Loc.T("Нет сохранённых профилей для запуска.", "No saved profiles to launch."));
            return;
        }
        var (opened, errors) = await _processManager.OpenAllProfilesAsync(
            _state.Profiles,
            _state.Preferences,
            msg => System.Windows.Application.Current?.Dispatcher.Invoke(() => ShowToast(msg)));
        RefreshSnapshot();
        if (errors.Count > 0) ShowToast(string.Join(" · ", errors), isError: true);
        else ShowToast(Loc.T($"Открыто профилей: {opened}.", $"Opened {opened} profile(s)."));
    }

    private async Task CloseAllAsync()
    {
        try
        {
            var (closed, stuck) = await _processManager.CloseAllManagedAsync(
                _state.Profiles,
                _state.Preferences.RestoreBrowserExtensionOnClose,
                msg => System.Windows.Application.Current?.Dispatcher.Invoke(() => ShowToast(msg)));
            RefreshSnapshot();
            if (stuck.Count > 0)
                ShowToast(Loc.T($"Не удалось закрыть: {string.Join(", ", stuck)}", $"Could not close: {string.Join(", ", stuck)}"), isError: true);
            else if (closed == 0)
                ShowToast(Loc.T("Нет запущенных управляемых профилей.", "No managed profiles are currently running."));
            else
                ShowToast(Loc.T($"Закрыто управляемых окон: {closed}. Основной ChatGPT не затронут.", $"Closed {closed} managed window(s). Main ChatGPT left running."));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    // ---- Edit / Delete / Reorder ----
    private void OpenEdit(ProfileRecord profile)
    {
        CloseAllModals();
        _editingProfile = profile;
        EditName = profile.DisplayName;
        EditAccent = profile.AccentColorHex;
        EditIcon = profile.IconKey;
        EditIconStyleIndex = IconStyleToIndex(profile.TaskbarIconStyle);
        _editClearCustomIcon = false;
        EditCustomIconPath = !string.IsNullOrWhiteSpace(profile.CustomIconPath)
            ? Path.Combine(_layout.GetProfileConfigDir(profile.Id), profile.CustomIconPath)
            : null;
        EditAutoLaunch = profile.AutoLaunchOnStart;
        EditNotificationsEnabled = profile.NotificationsEnabled;
        EditSoundKey = ProfilePalette.SoundKeys.Contains(profile.SoundKey) ? profile.SoundKey : "sunset";
        EditNotes = profile.Notes ?? string.Empty;
        EditProtocolUri = profile.ProtocolUriExample;
        EditError = null;
        RefreshEditIconPreview();
        IsEditModalOpen = true;
    }

    private void SaveEdit()
    {
        if (_editingProfile is null) return;
        EditError = null;
        try
        {
            var chosenStyle = IndexToIconStyle(EditIconStyleIndex);
            var updated = _profiles.UpdateProfile(
                _editingProfile.Id, EditName, EditAccent, EditIcon, EditAutoLaunch,
                EditNotes, EditNotificationsEnabled, EditSoundKey,
                taskbarIconStyle: chosenStyle,
                customIconSourcePath: EditCustomIconPath,
                clearCustomIcon: _editClearCustomIcon);
            var iconPath = _processManager.EnsureBadgeIcon(updated, forceRegenerate: true);
            var pngPath = _layout.GetActiveBadgePngPath(updated.Id);
            _processManager.InvalidateWindowTag(updated.Id);
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe) && exe.EndsWith("ChatGPTSwitcherQ.exe", StringComparison.OrdinalIgnoreCase))
            {
                ProtocolRegistryService.RegisterProfileScheme(updated, exe, iconPath, _logger);
                ProtocolRegistryService.RegisterProfileAppUserModel(updated, File.Exists(pngPath) ? pngPath : iconPath, _logger);
                try { ShellIntegration.SyncProfileStartMenuShortcut(_layout, updated, exe, iconPath); } catch { }
                try { ShellIntegration.MigrateDesktopShortcutsIfPresent(_layout, updated, exe, iconPath); } catch { }
            }
            IsEditModalOpen = false;
            ReloadStateAndRefresh();
            ShowToast(Loc.T("Профиль обновлён. Значок на панели задач обновлён.", "Profile updated. Taskbar icon refreshed."));
        }
        catch (Exception ex)
        {
            EditError = ex.Message;
        }
    }

    private void OpenDelete(DeckItemViewModel card)
    {
        CloseAllModals();
        _deletingCard = card;
        DeleteAlsoData = false;
        DeleteError = null;
        Raise(nameof(DeletingProfileName));
        Raise(nameof(DeletingProfilePath));
        IsDeleteModalOpen = true;
    }

    private void ConfirmDelete()
    {
        if (_deletingCard?.Profile is null) return;
        DeleteError = null;
        try
        {
            var isRunning = _processManager.IsProfileRunning(_deletingCard.Profile.Id, includeHelpers: DeleteAlsoData);
            if (DeleteAlsoData && isRunning)
            {
                DeleteError = Loc.T(
                    "Сначала закройте окно ChatGPT этого профиля (включая фоновые процессы).",
                    "Close this profile's ChatGPT window first (including helper processes).");
                return;
            }
            var profileId = _deletingCard.Profile.Id;
            var name = _deletingCard.DisplayName;
            // Remove profile transactionally FIRST (deletes folder before removing registry record).
            _profiles.RemoveProfile(profileId, DeleteAlsoData, isRunning);
            if (DeleteAlsoData)
                ProfileExecutableBuilder.SafeDeleteProfileLaunchers(_layout, profileId);
            ShellIntegration.RemoveProfileShortcuts(_layout, profileId);
            ShellIntegration.RemoveProfileStartMenuShortcuts(_layout, profileId);
            ProtocolRegistryService.UnregisterProfileScheme(profileId, _logger);
            ProtocolRegistryService.UnregisterProfileAppUserModel(profileId, _logger);
            IsDeleteModalOpen = false;
            ReloadStateAndRefresh();
            ShowToast(DeleteAlsoData
                ? Loc.T($"Профиль «{name}» и его данные удалены.", $"Profile \"{name}\" and its data deleted.")
                : Loc.T($"Карточка «{name}» убрана. Данные сохранены на диске.", $"Card \"{name}\" removed. Data preserved on disk."));
        }
        catch (Exception ex)
        {
            DeleteError = ex.Message;
        }
    }

    private void TogglePin(ProfileRecord profile)
    {
        _profiles.TogglePinned(profile.Id);
        ReloadStateAndRefresh();
    }

    private void MoveProfile(string profileId, int delta)
    {
        _profiles.MoveProfile(profileId, delta);
        ReloadStateAndRefresh();
    }

    public void ReorderProfile(string sourceId, string targetId)
    {
        if (string.IsNullOrEmpty(sourceId) || string.IsNullOrEmpty(targetId) || sourceId == targetId) return;
        _profiles.ReorderProfileTo(sourceId, targetId);
        _profiles.UpdatePreferences(p => p.SortMode = ProfileSortMode.CustomOrder);
        _selectedSortIndex = 0;
        Raise(nameof(SelectedSortIndex));
        ReloadStateAndRefresh();
    }

    private void CreateDesktopShortcut(ProfileRecord profile)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            var icon = _processManager.EnsureBadgeIcon(profile);
            var lnk = ShellIntegration.GetProfileShortcutPath(_layout, profile);
            ShellIntegration.CreateShortcut(
                lnk,
                exe,
                $"--launch {profile.Id}",
                profile.DisplayName,
                icon,
                AppConstants.AppUserModelPrefix + profile.Id);
            ShowToast(Loc.T($"Ярлык создан на рабочем столе.", "Desktop shortcut created."));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    // ---- Settings & Backups ----
    private void OpenSettings()
    {
        CloseAllModals();
        OptMinToTray = _state.Preferences.MinimizeToTrayOnClose;
        OptStartMin = _state.Preferences.StartMinimizedToTray;
        OptStartWithWin = ShellIntegration.IsAutoStartEnabled(_layout);
        OptReducedMotion = _state.Preferences.ReducedMotion;
        OptDisableTelemetry = _state.Preferences.DisableTelemetryEnv;
        OptRestoreExt = _state.Preferences.RestoreBrowserExtensionOnClose;
        OptEnableCustomNotif = _state.Preferences.EnableCustomNotifications;
        OptCustomNotifSound = _state.Preferences.CustomNotificationSound;
        OptSyncNotifyHook = _state.Preferences.SyncCodexNotifyHook;
        OptSuppressWhenFocused = _state.Preferences.SuppressNotificationWhenFocused;
        OptTintWindowBorder = _state.Preferences.TintProfileWindowBorder;
        OptRenameWindowTitle = _state.Preferences.RenameProfileWindowTitle;
        OptHotkeyIndex = HotkeyOptions.ToList().FindIndex(h => string.Equals(h, _state.Preferences.QuickSwitcherHotkey, StringComparison.OrdinalIgnoreCase));
        if (OptHotkeyIndex < 0) OptHotkeyIndex = 0;
        OptNotifDurationIndex = _state.Preferences.NotificationDurationSeconds switch
        {
            <= 3 => 0,
            >= 9 => 2,
            _ => 1
        };
        OptLanguageIndex = _state.Preferences.Language == AppLanguage.En ? 1 : 0;
        CompatibilitySummary = _updater.GetLocalStatus(_launcher.Installation).Summary;
        RefreshProtocolStatus();
        RefreshMainSyncPreview();
        RefreshOrphanProfiles();
        MainSyncResultText = null;
        RefreshBackupList();
        IsSettingsModalOpen = true;
    }

    private void SaveSettings()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
                ShellIntegration.SetAutoStart(_layout, OptStartWithWin, exe);

            var chosenHotkey = HotkeyOptions[Math.Clamp(OptHotkeyIndex, 0, HotkeyOptions.Count - 1)];
            _profiles.UpdatePreferences(p =>
            {
                p.MinimizeToTrayOnClose = OptMinToTray;
                p.StartMinimizedToTray = OptStartMin;
                p.StartWithWindows = OptStartWithWin;
                p.ReducedMotion = OptReducedMotion;
                p.DisableTelemetryEnv = OptDisableTelemetry;
                p.RestoreBrowserExtensionOnClose = OptRestoreExt;
                p.EnableCustomNotifications = OptEnableCustomNotif;
                p.CustomNotificationSound = OptCustomNotifSound;
                p.SyncCodexNotifyHook = OptSyncNotifyHook;
                p.SuppressNotificationWhenFocused = OptSuppressWhenFocused;
                p.TintProfileWindowBorder = OptTintWindowBorder;
                p.RenameProfileWindowTitle = OptRenameWindowTitle;
                p.QuickSwitcherHotkey = chosenHotkey;
                p.NotificationDurationSeconds = OptNotifDurationIndex switch { 0 => 3, 2 => 10, _ => 6 };
                p.Language = OptLanguageIndex == 1 ? AppLanguage.En : AppLanguage.Ru;
            });
            HotkeyChanged?.Invoke(this, chosenHotkey);
            IsSettingsModalOpen = false;
            ReloadStateAndRefresh();
            SyncProfileIntegrations();
            ShowToast(Loc.T("Настройки сохранены.", "Settings saved."));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private void CreateBackup()
    {
        try
        {
            _store.SaveBackupSnapshot("manual");
            RefreshBackupList();
            ShowToast(Loc.T("Резервная копия конфигурации создана.", "Configuration backup created."));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private void RestoreBackup(FileInfo backup)
    {
        try
        {
            _store.RestoreBackup(backup.FullName);
            ReloadStateAndRefresh();
            ShowToast(Loc.T("Конфигурация восстановлена из резервной копии.", "Configuration restored from backup."));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private void RefreshBackupList()
    {
        BackupFiles.Clear();
        foreach (var fi in _store.ListBackups())
            BackupFiles.Add(fi);
    }

    // ---- Diagnostics ----
    private void OpenDiagnostics(ProfileRecord? focusProfile)
    {
        CloseAllModals();
        var report = _diagnostics.Generate(_state, focusProfile);
        DiagnosticsSummary = report.SummaryText;
        DiagnosticsReportText = report.FullLocalReportText;
        _shareSafeReportText = report.ShareSafeReportText;
        ExtRestoreAvailable = BrowserExtensionGuard.InspectManifestOwner(_layout) == "ManagedProfile";
        IsDiagnosticsModalOpen = true;
    }

    private void CopyDiagnostics()
    {
        try
        {
            System.Windows.Clipboard.SetText(_shareSafeReportText);
            ShowToast(Loc.T("Безопасный отчёт (без личных путей и токенов) скопирован.", "Redacted report copied to clipboard."));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private void RestoreExtensionManifest()
    {
        var ok = BrowserExtensionGuard.TryRestoreMainOwner(_layout, _logger);
        ExtRestoreAvailable = BrowserExtensionGuard.InspectManifestOwner(_layout) == "ManagedProfile";
        ShowToast(ok
            ? Loc.T("Манифест расширения браузера возвращён основному ChatGPT.", "Browser extension manifest restored to Main ChatGPT.")
            : Loc.T("Не удалось восстановить манифест (основной ChatGPT ещё не настраивал расширение).", "Could not restore manifest."),
            isError: !ok);
    }

    private void RefreshMainSyncPreview()
    {
        try
        {
            var preview = _mainSync.InspectMain();
            var agentsLabel = preview.HasAgentsMd ? Loc.T("есть", "yes") : Loc.T("нет", "no");
            MainSyncSummaryText = Loc.T(
                $"В основном .codex найдено: маркетплейсов — {preview.MarketplaceCount}, плагинов — {preview.PluginCount} ({preview.PluginFileCount} файлов), MCP — {preview.UserMcpServerCount}, Skills — {preview.SkillFileCount} файлов, AGENTS.md — {agentsLabel}. " +
                "auth.json и node_repl никогда не копируются.",
                $"Found in Main .codex: {preview.MarketplaceCount} marketplace(s), {preview.PluginCount} plugin(s) ({preview.PluginFileCount} files), {preview.UserMcpServerCount} MCP, {preview.SkillFileCount} skill file(s), AGENTS.md: {agentsLabel}. " +
                "auth.json and node_repl are never copied.");
        }
        catch (Exception ex)
        {
            MainSyncSummaryText = ex.Message;
        }
    }

    private async Task SyncPluginsAndMcpAsync()
    {
        if (_state.Profiles.Count == 0)
        {
            MainSyncResultText = Loc.T(
                "Сначала создайте хотя бы один профиль аккаунта.",
                "Create at least one account profile first.");
            return;
        }

        var syncOptions = new SyncOptions(SyncCopyPlugins, SyncMergeMcp, SyncCopySkills, SyncCopyAgentsMd);
        if (!syncOptions.CopyPlugins && !syncOptions.MergeMcpServers && !syncOptions.CopySkills && !syncOptions.CopyAgentsMd)
        {
            MainSyncResultText = Loc.T("Выберите хотя бы один пункт для синхронизации.", "Select at least one item to sync.");
            return;
        }

        IsSyncingMain = true;
        MainSyncResultText = Loc.T("Копирование выбранных данных из Main…", "Copying selected items from Main…");
        try
        {
            var targets = _state.Profiles.ToList();
            var report = await Task.Run(() => _mainSync.SyncToProfiles(targets, syncOptions));
            var failed = report.Results.Where(r => !r.Success).ToList();
            if (failed.Count == 0)
            {
                var runningHint = RunningManagedCount > 0
                    ? Loc.T(" Перезапустите открытые окна профилей ChatGPT, чтобы они подхватили изменения.", " Restart open profile windows to apply changes.")
                    : string.Empty;
                MainSyncResultText = Loc.T(
                    $"Готово! Обновлено профилей: {report.SucceededProfiles}/{report.TotalProfiles} · файлов плагинов: {report.TotalCopiedFiles} · секций config.toml: {report.TotalMergedSections}.{runningHint}",
                    $"Done! Updated {report.SucceededProfiles}/{report.TotalProfiles} profile(s) · plugin files: {report.TotalCopiedFiles} · config.toml sections: {report.TotalMergedSections}.{runningHint}");
                ShowToast(Loc.T("Плагины и настройки MCP скопированы из основного аккаунта.", "Plugins and MCP settings copied from Main account."));
            }
            else
            {
                var errList = string.Join("; ", failed.Select(f => $"{f.DisplayName}: {f.Error}"));
                MainSyncResultText = Loc.T(
                    $"Обновлено {report.SucceededProfiles}/{report.TotalProfiles}. Ошибки: {errList}",
                    $"Updated {report.SucceededProfiles}/{report.TotalProfiles}. Errors: {errList}");
                ShowToast(MainSyncResultText, isError: true);
            }
            RefreshMainSyncPreview();
        }
        catch (Exception ex)
        {
            MainSyncResultText = ex.Message;
            ShowToast(ex.Message, isError: true);
        }
        finally
        {
            IsSyncingMain = false;
        }
    }

    private void RefreshProtocolStatus()
    {
        IsCodexRouterRegistered = ProtocolRegistryService.IsCodexRouterRegistered();
        IsCodexRouterActiveDefault = ProtocolRegistryService.IsCodexRouterActiveDefault();
        var resolved = ProtocolRegistryService.GetResolvedCodexProgId();
        CodexRouterStatusText = IsCodexRouterActiveDefault
            ? Loc.T(
                "Активен маршрутизатор ChatGPT Switcher Q — ссылки codex:// предлагают выбор аккаунта.",
                "ChatGPT Switcher Q router is active — codex:// links prompt you to choose an account.")
            : IsCodexRouterRegistered
                ? Loc.T(
                    $"Маршрутизатор зарегистрирован, но сейчас по умолчанию: {resolved}. Выберите «ChatGPT Switcher Q Router» в Приложениях по умолчанию → CODEX.",
                    $"Router is registered, current default: {resolved}. Pick \"ChatGPT Switcher Q Router\" under Default Apps → CODEX.")
                : Loc.T(
                    $"Личные схемы codex-q-<id>:// создаются автоматически. Общий codex:// сейчас: {resolved}.",
                    $"Per-account codex-q-<id>:// schemes are registered automatically. Shared codex:// currently: {resolved}.");
    }

    private void SyncProfileProtocols() => SyncProfileIntegrations();

    private void SyncProfileIntegrations()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !exe.EndsWith("ChatGPTSwitcherQ.exe", StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var profile in _state.Profiles)
        {
            try
            {
                var ico = _processManager.EnsureBadgeIcon(profile);
                var png = _layout.GetActiveBadgePngPath(profile.Id);
                ProtocolRegistryService.RegisterProfileAppUserModel(profile, File.Exists(png) ? png : ico, _logger, notifyShell: false);
                ShellIntegration.SyncProfileStartMenuShortcut(_layout, profile, exe, ico);
                ShellIntegration.MigrateDesktopShortcutsIfPresent(_layout, profile, exe, ico);
                _notifyHooks.EnsureNotifyHook(profile.Id, exe, _state.Preferences.SyncCodexNotifyHook);
            }
            catch (Exception ex)
            {
                _logger.Warn($"Could not sync integrations for {profile.Id}: {ex.Message}");
            }
        }
        ProtocolRegistryService.SyncAllProfileSchemes(_state.Profiles, _layout, exe, _logger);
        ProtocolRegistryService.PruneUnusedProfileSchemes(_state.Profiles, _logger);
        ProtocolRegistryService.PruneUnusedAppUserModels(_state.Profiles, _logger);
    }

    public async Task HandleIpcLaunchAsync(string profileId, string? rawUrl)
    {
        var profile = _state.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            ShowToast(Loc.T($"Профиль '{profileId}' не найден.", $"Profile '{profileId}' not found."), isError: true);
            return;
        }
        try
        {
            string? sanitized = null;
            if (!string.IsNullOrWhiteSpace(rawUrl))
                sanitized = ProtocolRegistryService.SanitizeToCodexUrl(rawUrl, expectedProfileId: profile.Id);
            await _processManager.OpenOrFocusProfileAsync(profile, _state.Preferences, protocolUrl: sanitized);
            await RefreshSnapshotAsync(forceInstallRefresh: false);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    public async Task HandleIpcRouteAsync(string rawUrl)
    {
        try
        {
            var sanitized = ProtocolRegistryService.SanitizeToCodexUrl(rawUrl);
            var (main, snapshots, _) = await Task.Run(() => _processManager.CaptureSnapshot(_state));
            var pendingId = (_state.PendingAuthExpiresAt is DateTimeOffset exp && exp > DateTimeOffset.UtcNow)
                ? _state.PendingAuthProfileId
                : null;

            var targets = new List<RouterTargetItem>();
            var hotkey = 1;
            foreach (var s in snapshots
                .OrderByDescending(x => string.Equals(x.Profile.Id, pendingId, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(x => x.Status == ProfileRuntimeStatus.Running))
            {
                targets.Add(new RouterTargetItem(
                    hotkey <= 9 ? hotkey.ToString() : "·",
                    IsMain: false,
                    Profile: s.Profile,
                    Title: s.Profile.DisplayName,
                    Subtitle: !string.IsNullOrWhiteSpace(s.DisplayInfo?.Email) ? s.DisplayInfo!.Email! : s.Profile.ProtocolUriExample,
                    AccentHex: s.Profile.AccentColorHex,
                    IsRunning: s.Status == ProfileRuntimeStatus.Running,
                    IsPendingAuth: string.Equals(s.Profile.Id, pendingId, StringComparison.OrdinalIgnoreCase)));
                hotkey++;
            }
            targets.Add(new RouterTargetItem(
                hotkey <= 9 ? hotkey.ToString() : "·",
                IsMain: true,
                Profile: null,
                Title: Loc.T("Основной ChatGPT", "Main ChatGPT"),
                Subtitle: !string.IsNullOrWhiteSpace(main.DisplayInfo?.Email) ? main.DisplayInfo!.Email! : Loc.T("Стандартный профиль Microsoft Store", "Default Microsoft Store profile"),
                AccentHex: "#B59BFF",
                IsRunning: main.IsRunning,
                IsPendingAuth: false));

            if (snapshots.Count == 0)
            {
                _processManager.OpenOrFocusMain(sanitized);
                return;
            }
            var dialog = new ProtocolRouterWindow(sanitized, targets);
            if (dialog.ShowDialog() == true && dialog.SelectedTarget is { } chosen)
            {
                if (chosen.IsMain) _processManager.OpenOrFocusMain(sanitized);
                else if (chosen.Profile is not null)
                    await _processManager.OpenOrFocusProfileAsync(chosen.Profile, _state.Preferences, protocolUrl: sanitized);
            }
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private readonly Dictionary<string, DateTimeOffset> _recentNotifyKeys = new(StringComparer.OrdinalIgnoreCase);

    public void HandleIpcNotify(string profileId, string? rawJsonPayload)
    {
        var profile = _state.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (profile is null) return;

        var (title, message, eventType) = CustomNotificationService.ParseCodexNotifyEvent(rawJsonPayload);
        var dedupKey = BuildNotifyDedupKey(profile.Id, rawJsonPayload, title, message);
        if (!ShouldShowNotifyEvent(_recentNotifyKeys, dedupKey, DateTimeOffset.UtcNow))
            return;

        var suppressed = _state.Preferences.SuppressNotificationWhenFocused && _processManager.IsProfileWindowForeground(profile.Id);

        RecordNotificationHistory(profile, title, message, markAsRead: suppressed);

        if (!_state.Preferences.EnableCustomNotifications || !profile.NotificationsEnabled || suppressed)
            return;

        ShowCustomNotificationForProfile(profile, title, message, eventType);
    }

    public static string BuildNotifyDedupKey(string profileId, string? rawJsonPayload, string title, string message)
    {
        if (!string.IsNullOrWhiteSpace(rawJsonPayload))
        {
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(rawJsonPayload) as System.Text.Json.Nodes.JsonObject;
                var threadId = node?["thread-id"]?.GetValue<string>() ?? node?["thread_id"]?.GetValue<string>();
                var turnId = node?["turn-id"]?.GetValue<string>() ?? node?["turn_id"]?.GetValue<string>();
                var type = node?["type"]?.GetValue<string>() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(turnId))
                    return $"{profileId}|{type}|{threadId}|{turnId}";
            }
            catch { }
        }
        return $"{profileId}|{title}|{message}";
    }

    public static bool ShouldShowNotifyEvent(
        Dictionary<string, DateTimeOffset> cache,
        string key,
        DateTimeOffset nowUtc,
        int ttlSeconds = 30)
    {
        if (cache.Count > 64)
        {
            var cutoff = nowUtc.AddSeconds(-ttlSeconds);
            foreach (var oldKey in cache.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                cache.Remove(oldKey);
        }
        if (cache.TryGetValue(key, out var seenAt) && (nowUtc - seenAt).TotalSeconds < ttlSeconds)
            return false;
        cache[key] = nowUtc;
        return true;
    }

    private void RecordNotificationHistory(ProfileRecord? profile, string title, string message, bool markAsRead = false)
    {
        var item = new NotificationHistoryItem
        {
            ProfileId = profile?.Id,
            ProfileName = profile?.DisplayName ?? AppConstants.ProductName,
            AccentHex = profile?.AccentColorHex ?? "#FF8A5B",
            Title = title,
            Message = message,
            Timestamp = DateTimeOffset.Now,
            IsRead = markAsRead
        };
        NotificationHistory.Insert(0, item);
        while (NotificationHistory.Count > 30)
            NotificationHistory.RemoveAt(NotificationHistory.Count - 1);
        UnreadNotificationCount = NotificationHistory.Count(x => !x.IsRead);
        Raise(nameof(HasNotificationHistory));
    }

    private void ShowCustomNotificationForProfile(ProfileRecord profile, string title, string message, string? eventType = null)
    {
        var icoPath = _processManager.EnsureBadgeIcon(profile);
        var pngPath = _layout.GetActiveBadgePngPath(profile.Id);
        var payload = new ProfileNotificationPayload(
            profile.Id,
            title,
            message,
            profile.AccentColorHex,
            File.Exists(pngPath) ? pngPath : icoPath,
            profile.DisplayName,
            _state.Preferences.CustomNotificationSound,
            eventType,
            profile.SoundKey);

        _notifications.Show(payload, _state.Preferences.NotificationDurationSeconds, onActivate: () =>
        {
            _ = LaunchOrFocusAsync(profile);
        });
    }

    private void TestProfileNotification(object? parameter)
    {
        ProfileRecord? profile = parameter switch
        {
            DeckItemViewModel card => card.Profile,
            ProfileRecord p => p,
            _ when IsEditModalOpen && _editingProfile is not null => new ProfileRecord
            {
                Id = _editingProfile.Id,
                DisplayName = string.IsNullOrWhiteSpace(EditName) ? _editingProfile.DisplayName : EditName,
                AccentColorHex = EditAccent,
                IconKey = EditIcon,
                SoundKey = EditSoundKey,
                NotificationsEnabled = true
            },
            _ => _state.Profiles.FirstOrDefault()
        };

        if (profile is not null)
        {
            _ = _processManager.EnsureBadgeIcon(profile, forceRegenerate: IsEditModalOpen);
            var png = _layout.GetActiveBadgePngPath(profile.Id);
            var payload = new ProfileNotificationPayload(
                profile.Id,
                Loc.T("Ответ готов (тест)", "Response ready (test)"),
                Loc.T(
                    $"Так будут выглядеть кастомные уведомления профиля «{profile.DisplayName}». Нажмите, чтобы открыть окно.",
                    $"This is how custom notifications for \"{profile.DisplayName}\" will look. Click to focus the window."),
                profile.AccentColorHex,
                File.Exists(png) ? png : null,
                profile.DisplayName,
                OptCustomNotifSound,
                SoundKey: profile.SoundKey);
            _notifications.Show(payload, OptNotifDurationIndex switch { 0 => 3, 2 => 10, _ => 6 }, onActivate: () =>
            {
                var real = _state.Profiles.FirstOrDefault(p => string.Equals(p.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
                if (real is not null) _ = LaunchOrFocusAsync(real);
            });
        }
        else
        {
            _notifications.Show(new ProfileNotificationPayload(
                null,
                Loc.T("Тест уведомления", "Notification preview"),
                Loc.T("Каждый аккаунт получит свой цвет, значок ChatGPT и отдельный звук.", "Each account gets its own color, ChatGPT badge icon, and distinct chime."),
                "#FF8A5B",
                null,
                AppConstants.ProductName,
                OptCustomNotifSound,
                SoundKey: "sunset"), 5);
        }
    }

    // ---- v1.4.0 Power-User Commands ----
    private void ToggleCompactView()
    {
        CompactViewMode = !CompactViewMode;
        _profiles.UpdatePreferences(p => p.CompactViewMode = CompactViewMode);
    }

    private void OpenProfileTerminal(ProfileRecord profile)
    {
        try
        {
            _processManager.LaunchProfileTerminal(profile);
            ShowToast(Loc.T($"Открыт терминал Codex для «{profile.DisplayName}».", $"Opened Codex terminal for \"{profile.DisplayName}\"."));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private async Task SyncSingleProfileAsync(ProfileRecord profile)
    {
        var opts = new SyncOptions(SyncCopyPlugins, SyncMergeMcp, SyncCopySkills, SyncCopyAgentsMd);
        var report = await Task.Run(() => _mainSync.SyncToProfiles(new[] { profile }, opts));
        var res = report.Results.FirstOrDefault();
        if (res is { Success: true })
        {
            ShowToast(Loc.T(
                $"«{profile.DisplayName}» синхронизирован: файлов — {res.CopiedPluginFiles}, секций — {res.MergedConfigSections}.",
                $"\"{profile.DisplayName}\" synced: files={res.CopiedPluginFiles}, sections={res.MergedConfigSections}."));
        }
        else
        {
            ShowToast(res?.Error ?? Loc.T("Ошибка синхронизации.", "Sync failed."), isError: true);
        }
    }

    private void ClearProfileCache(ProfileRecord profile)
    {
        try
        {
            var running = _processManager.IsProfileRunning(profile.Id, includeHelpers: true);
            var freed = _profiles.ClearElectronCache(profile.Id, running);
            var mb = freed / (1024.0 * 1024.0);
            ShowToast(Loc.T(
                $"Кэш Electron «{profile.DisplayName}» очищен (освобождено {mb:F1} МБ). Вход и чаты сохранены.",
                $"Cleared Electron cache for \"{profile.DisplayName}\" (freed {mb:F1} MB). Sign-in and chats preserved."));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private void SetProfileReminder(object? parameter)
    {
        if (parameter is not string raw) return;
        var parts = raw.Split('|');
        if (parts.Length != 2) return;
        var profileId = parts[0];
        if (!int.TryParse(parts[1], out var minutes)) return;

        if (minutes <= 0)
        {
            _reminders.Remove(profileId);
            ShowToast(Loc.T("Напоминание отменено.", "Reminder cancelled."));
        }
        else
        {
            var due = DateTimeOffset.Now.AddMinutes(minutes);
            _reminders[profileId] = due;
            ShowToast(Loc.T($"Напомним о профиле в {due:HH:mm}.", $"Reminder set for {due:HH:mm}."));
        }
        var card = ProfileCards.FirstOrDefault(c => string.Equals(c.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (card is not null) card.ReminderBadge = FormatReminderBadge(profileId);
    }

    private string? FormatReminderBadge(string profileId) =>
        _reminders.TryGetValue(profileId, out var due) ? $"⏰ {due:HH:mm}" : null;

    private void CheckDueReminders()
    {
        if (_reminders.Count == 0) return;
        var now = DateTimeOffset.Now;
        var dueIds = _reminders.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList();
        foreach (var id in dueIds)
        {
            _reminders.Remove(id);
            var profile = _state.Profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
            if (profile is null) continue;
            var title = Loc.T("Пора вернуться к аккаунту", "Reminder: account ready");
            var msg = Loc.T($"Напоминание для «{profile.DisplayName}». Нажмите, чтобы открыть окно.", $"Reminder for \"{profile.DisplayName}\". Click to focus.");
            RecordNotificationHistory(profile, title, msg);
            if (_state.Preferences.EnableCustomNotifications && profile.NotificationsEnabled)
                ShowCustomNotificationForProfile(profile, title, msg, "reminder");
        }
    }

    private void OpenQuickSwitcher()
    {
        var items = new List<QuickSwitcherItem>();
        var idx = 1;
        foreach (var c in ProfileCards.OrderByDescending(x => x.IsRunning).ThenByDescending(x => x.IsPinned))
        {
            items.Add(new QuickSwitcherItem(
                idx <= 9 ? idx.ToString() : "·",
                IsMain: false,
                Profile: c.Profile,
                Title: c.DisplayName,
                Subtitle: !string.IsNullOrWhiteSpace(c.Email) ? c.Email! : (c.Notes ?? c.Id),
                AccentHex: c.AccentColorHex,
                IsRunning: c.IsRunning,
                MemoryBadge: c.MemoryBadge));
            idx++;
        }
        items.Add(new QuickSwitcherItem(
            idx <= 9 ? idx.ToString() : "·",
            IsMain: true,
            Profile: null,
            Title: Loc.T("Основной ChatGPT", "Main ChatGPT"),
            Subtitle: MainEmail ?? Loc.T("Стандартный профиль Microsoft Store", "Default Microsoft Store profile"),
            AccentHex: "#B59BFF",
            IsRunning: MainIsRunning,
            MemoryBadge: null));

        var win = new QuickSwitcherWindow(items);
        if (win.ShowDialog() == true && win.SelectedTarget is { } chosen)
        {
            if (chosen.IsMain) OpenMain();
            else if (chosen.Profile is not null) _ = LaunchOrFocusAsync(chosen.Profile);
        }
    }

    private void OpenNotificationsModal()
    {
        CloseAllModals();
        IsNotificationsModalOpen = true;
        Raise(nameof(HasNotificationHistory));
    }

    private void MarkAllNotificationsRead()
    {
        foreach (var item in NotificationHistory) item.IsRead = true;
        UnreadNotificationCount = 0;
    }

    private void ClearNotificationHistory()
    {
        NotificationHistory.Clear();
        UnreadNotificationCount = 0;
        Raise(nameof(HasNotificationHistory));
    }

    private void ActivateHistoryItem(object? parameter)
    {
        if (parameter is not NotificationHistoryItem item) return;
        item.IsRead = true;
        UnreadNotificationCount = NotificationHistory.Count(x => !x.IsRead);
        IsNotificationsModalOpen = false;
        if (!string.IsNullOrWhiteSpace(item.ProfileId))
        {
            var prof = _state.Profiles.FirstOrDefault(p => string.Equals(p.Id, item.ProfileId, StringComparison.OrdinalIgnoreCase));
            if (prof is not null) _ = LaunchOrFocusAsync(prof);
        }
    }

    private void RefreshOrphanProfiles()
    {
        OrphanProfiles.Clear();
        foreach (var o in _profiles.DiscoverOrphanProfiles())
            OrphanProfiles.Add(o);
        Raise(nameof(HasOrphanProfiles));
    }

    private void RestoreOrphanProfile(OrphanProfileInfo info)
    {
        try
        {
            var restored = _profiles.RestoreOrphanProfile(info.ProfileId);
            ReloadStateAndRefresh();
            SyncProfileIntegrations();
            RefreshOrphanProfiles();
            ShowToast(Loc.T($"Профиль «{restored.DisplayName}» восстановлен.", $"Profile \"{restored.DisplayName}\" reconnected."));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private void DeleteOrphanProfile(OrphanProfileInfo info)
    {
        var confirm = System.Windows.MessageBox.Show(
            Loc.T($"Навсегда удалить папку {info.ProfileId} с диска ({info.SizeBytes / (1024.0 * 1024.0):F1} МБ)?",
                  $"Permanently delete folder {info.ProfileId} from disk ({info.SizeBytes / (1024.0 * 1024.0):F1} MB)?"),
            AppConstants.ProductName,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            _profiles.DeleteOrphanProfileData(info.ProfileId);
            ProfileExecutableBuilder.SafeDeleteProfileLaunchers(_layout, info.ProfileId);
            RefreshOrphanProfiles();
            ShowToast(Loc.T($"Папка {info.ProfileId} удалена.", $"Deleted folder {info.ProfileId}."));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
    }

    private void CheckCodexPackageUpdate()
    {
        var install = _launcher.Installation;
        if (!install.IsInstalled || string.IsNullOrWhiteSpace(install.Version)) return;

        var previous = _state.LastKnownCodexVersion;
        if (string.Equals(previous, install.Version, StringComparison.OrdinalIgnoreCase))
            return;

        var refreshedChains = 0;
        if (!string.IsNullOrWhiteSpace(install.InstallLocation))
        {
            foreach (var p in _state.Profiles)
            {
                if (_notifyHooks.TryRefreshChainedCodexPath(p.Id, install.InstallLocation))
                    refreshedChains++;
                _ = _processManager.EnsureBadgeIcon(p, forceRegenerate: true);
            }
        }

        _store.Mutate(doc => { doc.LastKnownCodexVersion = install.Version; return true; });
        _state.LastKnownCodexVersion = install.Version;

        if (!string.IsNullOrWhiteSpace(previous))
        {
            var title = Loc.T("ChatGPT обновился", "ChatGPT updated");
            var msg = Loc.T(
                $"Обнаружена версия {install.Version} (была {previous}). Обновлено хуков: {refreshedChains}.",
                $"Detected version {install.Version} (was {previous}). Updated notify hooks: {refreshedChains}.");
            RecordNotificationHistory(null, title, msg);
            if (_state.Preferences.EnableCustomNotifications)
            {
                _notifications.Show(new ProfileNotificationPayload(
                    null, title, msg, "#B59BFF", null, AppConstants.ProductName, _state.Preferences.CustomNotificationSound), 7);
            }
        }
    }

    private void CopyProtocolUri(string uri)
    {
        try
        {
            System.Windows.Clipboard.SetText(uri);
            ShowToast(Loc.T($"Скопировано: {uri}", $"Copied: {uri}"));
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    private void RegisterCodexRouter()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            ProtocolRegistryService.RegisterCodexRouter(exe, _logger);
            SyncProfileProtocols();
            RefreshProtocolStatus();
            if (!IsCodexRouterActiveDefault)
            {
                OpenDefaultAppsSettings();
                ShowToast(Loc.T(
                    "Маршрутизатор зарегистрирован. В открывшемся окне выберите CODEX → ChatGPT Switcher Q Router.",
                    "Router registered. In Default Apps, select CODEX → ChatGPT Switcher Q Router."));
            }
            else
            {
                ShowToast(Loc.T("Маршрутизатор codex:// активен.", "codex:// router is active."));
            }
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    private void UnregisterCodexRouter()
    {
        ProtocolRegistryService.UnregisterCodexRouter(_logger);
        RefreshProtocolStatus();
        ShowToast(Loc.T("Маршрутизатор codex:// отключён.", "codex:// router unregistered."));
    }

    private void OpenDefaultAppsSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    public void CloseAllModals()
    {
        if (IsAddWizardOpen)
            CloseAddWizard();
        _wizardWatchCts?.Cancel();
        IsAddWizardOpen = false;
        IsEditModalOpen = false;
        IsDeleteModalOpen = false;
        IsSettingsModalOpen = false;
        IsDiagnosticsModalOpen = false;
        IsNotificationsModalOpen = false;
    }

    public void ShowToast(string message, bool isError = false)
    {
        ToastIsError = isError;
        ToastMessage = message;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void RequestRestore() => RequestWindowRestore?.Invoke(this, EventArgs.Empty);

    private void UpdateMotionPreference() =>
        AnimationsEnabled = !_state.Preferences.ReducedMotion && SystemParameters.ClientAreaAnimation;

    private void RaiseLanguageLabels()
    {
        Raise(nameof(LblSearchPlaceholder));
        Raise(nameof(LblOpenAll));
        Raise(nameof(LblCloseAll));
        Raise(nameof(LblAdd));
        Raise(nameof(LblSortCustom));
        Raise(nameof(LblSortName));
        Raise(nameof(LblSortRunning));
        Raise(nameof(MainStatusSummary));
        Raise(nameof(ToolbarStatsText));
        Raise(nameof(ViewModeLabel));
        foreach (var item in DeckItems)
            item.RefreshLocalizedText();
    }

    private static int IconStyleToIndex(ProfileIconStyle style) => style switch
    {
        ProfileIconStyle.ChatGptBadge => 1,
        ProfileIconStyle.CustomImage => 2,
        _ => 0
    };

    private static ProfileIconStyle IndexToIconStyle(int idx) => idx switch
    {
        1 => ProfileIconStyle.ChatGptBadge,
        2 => ProfileIconStyle.CustomImage,
        _ => ProfileIconStyle.ProfileSymbol
    };

    private void BrowseWizardCustomIcon()
    {
        var path = PickCustomIconFile();
        if (path is null) return;
        WizardCustomIconPath = path;
        WizardIconStyleIndex = 2;
    }

    private void BrowseEditCustomIcon()
    {
        var path = PickCustomIconFile();
        if (path is null) return;
        _editClearCustomIcon = false;
        EditCustomIconPath = path;
        EditIconStyleIndex = 2;
    }

    private static string? PickCustomIconFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("Выберите иконку профиля", "Choose profile icon"),
            Filter = "Images & Icons (*.png;*.ico;*.jpg;*.bmp)|*.png;*.ico;*.jpg;*.jpeg;*.bmp",
            CheckFileExists = true
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    private void RefreshWizardIconPreview() =>
        WizardIconPreview = BuildIconPreviewImage(WizardAccent, WizardName, WizardIcon, IndexToIconStyle(WizardIconStyleIndex), WizardCustomIconPath);

    private void RefreshEditIconPreview() =>
        EditIconPreview = BuildIconPreviewImage(EditAccent, EditName, EditIcon, IndexToIconStyle(EditIconStyleIndex), EditCustomIconPath);

    private System.Windows.Media.ImageSource? BuildIconPreviewImage(
        string accentHex,
        string displayName,
        string iconKey,
        ProfileIconStyle style,
        string? customImagePath)
    {
        try
        {
            using var bmp = ProfileIconRenderer.RenderPreviewBitmap(
                96, accentHex, displayName, _launcher.Installation.InstallLocation, iconKey, style, customImagePath);
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            ms.Position = 0;
            var img = new System.Windows.Media.Imaging.BitmapImage();
            img.BeginInit();
            img.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Stop();
        _toastTimer.Stop();
        _wizardWatchCts?.Cancel();
        _wizardWatchCts?.Dispose();
    }
}

public sealed class NotificationHistoryItem : ObservableObject
{
    public string? ProfileId { get; init; }
    public string ProfileName { get; init; } = string.Empty;
    public string AccentHex { get; init; } = "#FF8A5B";
    public string Title { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public string TimeText => Timestamp.ToString("HH:mm");

    private bool _isRead;
    public bool IsRead { get => _isRead; set => SetField(ref _isRead, value); }
}

public sealed class RelayCommand<T> : System.Windows.Input.ICommand
{
    private readonly Action<T?> _execute;
    public RelayCommand(Action<T?> execute) => _execute = execute;
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => _execute(parameter is T t ? t : default);
}
