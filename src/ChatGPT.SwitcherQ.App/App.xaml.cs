using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Windows;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Diagnostics;
using ChatGPT.SwitcherQ.Launcher;
using ChatGPT.SwitcherQ.ProcessManager;
using ChatGPT.SwitcherQ.Profiles;
using ChatGPT.SwitcherQ.Storage;
using ChatGPT.SwitcherQ.Updater;

namespace ChatGPT.SwitcherQ.App;

public sealed record IpcMessage(string Action, string? ProfileId = null, string? Url = null, string? PayloadJson = null);

public partial class App : System.Windows.Application
{
    private static string GetActivationPipeName() =>
        $"ChatGPTSwitcherQ.IPC.v2.S{Process.GetCurrentProcess().SessionId}";

    private Mutex? _instanceMutex;
    private CancellationTokenSource? _pipeCts;
    private TrayService? _trayService;
    private MainWindow? _mainWindow;
    private MainViewModel? _viewModel;
    private Win32WindowController? _winCtrl;
    private CustomNotificationService? _notifications;
    private SwitcherLogger? _logger;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var layout = AppLayout.Default();
        var logger = new SwitcherLogger(layout);
        _logger = logger;

        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            _logger?.Error("Unhandled UI exception", args.Exception);
            if (_viewModel is not null)
                _viewModel.ShowToast(args.Exception.Message, isError: true);
            else
                System.Windows.MessageBox.Show(args.Exception.Message, AppConstants.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                _logger?.Error("Unhandled AppDomain exception", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _logger?.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        ShellIntegration.SetCurrentProcessAppUserModelId(AppConstants.LauncherAppUserModelId);
        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath) && exePath.EndsWith("ChatGPTSwitcherQ.exe", StringComparison.OrdinalIgnoreCase))
            ProtocolRegistryService.RegisterLauncherAppUserModel(exePath);

        var launchProfileArg = ParseArgValue(e.Args, "--launch");
        var urlArg = ParseArgValue(e.Args, "--url");
        var routeUrlArg = ParseArgValue(e.Args, "--route");
        var notifyArgIndex = FindArgIndex(e.Args, "--notify");
        var unregisterRouter = e.Args.Any(a => string.Equals(a, "--unregister-router", StringComparison.OrdinalIgnoreCase));
        var uninstallCleanup = e.Args.Any(a => string.Equals(a, "--uninstall-cleanup", StringComparison.OrdinalIgnoreCase));
        var startInTray = e.Args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));

        var store = new AtomicStateStore(layout, logger);
        var profiles = new ProfileService(layout, store, logger);
        var detector = new PackageDetector(layout);
        var launcher = new ChatGptLauncher(detector, logger);
        var inspector = new NativeProcessInspector(layout.RuntimeLaunchersDirectory);
        _winCtrl = new Win32WindowController();
        var processManager = new ProfileProcessManager(layout, profiles, launcher, inspector, _winCtrl, logger);
        var diagnostics = new DiagnosticsService(layout, launcher, processManager, logger);
        var updater = new UpdateMetadataService();
        var notifyHooks = new CodexNotifyHookService(layout, logger);
        _notifications = new CustomNotificationService();

        if (uninstallCleanup)
        {
            ProtocolRegistryService.UnregisterAllForUninstall(logger);
            ShellIntegration.RemoveAllStartMenuShortcuts(layout);
            try { ShellIntegration.SetAutoStart(layout, false, string.Empty); } catch { }
            Shutdown(0);
            return;
        }

        if (unregisterRouter)
        {
            ProtocolRegistryService.UnregisterCodexRouter(logger);
            Shutdown(0);
            return;
        }

        // Handle Codex notify hook: --notify <profileId> [payloadArgs...]
        if (notifyArgIndex >= 0 && notifyArgIndex + 1 < e.Args.Length)
        {
            var profileId = e.Args[notifyArgIndex + 1];
            var trailingArgs = e.Args.Skip(notifyArgIndex + 2).ToArray();
            _ = HandleNotifyHookAsync(profileId, trailingArgs, layout, profiles, processManager, notifyHooks, _notifications, logger);
            return;
        }

        // Handle direct per-account launch (including codex-q-<id>:// links).
        if (!string.IsNullOrWhiteSpace(launchProfileArg))
        {
            if (TrySendIpc(new IpcMessage("LAUNCH", ProfileId: launchProfileArg, Url: urlArg)))
            {
                Shutdown(0);
                return;
            }
            _ = HandleDirectProfileLaunchAsync(launchProfileArg, urlArg, profiles, processManager, logger);
            return;
        }

        // Handle smart codex:// router links.
        if (!string.IsNullOrWhiteSpace(routeUrlArg))
        {
            if (TrySendIpc(new IpcMessage("ROUTE", Url: routeUrlArg)))
            {
                Shutdown(0);
                return;
            }
            _ = HandleRouteCodexUrlAsync(routeUrlArg, profiles, processManager, logger);
            return;
        }

        // Single-instance check for the main launcher & tray icon.
        _instanceMutex = new Mutex(true, AppConstants.SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            TrySendIpc(new IpcMessage("SHOW"));
            Shutdown(0);
            return;
        }

        _viewModel = new MainViewModel(layout, store, profiles, launcher, processManager, diagnostics, updater, _notifications, notifyHooks, logger);
        _mainWindow = new MainWindow(_viewModel);
        MainWindow = _mainWindow;

        _trayService = new TrayService(
            _viewModel,
            onShowWindow: ShowAndActivateMainWindow,
            onExitApp: ExitApplication);

        _viewModel.RequestWindowRestore += (_, _) => ShowAndActivateMainWindow();
        _viewModel.UnreadCountChanged += (_, count) => _trayService?.UpdateTooltipUnreadCount(count);

        StartActivationListener();

        if (!startInTray && !_viewModel.Preferences.StartMinimizedToTray)
        {
            _mainWindow.Show();
            _viewModel.SetWindowVisibility(true);
        }
        else
        {
            _viewModel.SetWindowVisibility(false);
            _trayService.ShowBalloon(AppConstants.ProductName, Loc.T(
                "Работает в области уведомлений.",
                "Running in the system tray."));
        }

        _ = _viewModel.InitializeAsync(runAutoLaunch: true);
    }

    private async Task HandleNotifyHookAsync(
        string profileId,
        string[] trailingArgs,
        AppLayout layout,
        ProfileService profiles,
        ProfileProcessManager pm,
        CodexNotifyHookService notifyHooks,
        CustomNotificationService notifications,
        SwitcherLogger logger)
    {
        try
        {
            // Hard recursion guard: never re-enter --notify when spawned from our own chained hook.
            if (string.Equals(Environment.GetEnvironmentVariable(AppConstants.EnvNotifyActive), "1", StringComparison.Ordinal))
            {
                Shutdown(0);
                return;
            }

            // Always chain the original pre-existing notify command (e.g. codex-computer-use.exe turn-ended).
            // ReadChainedCommand strips any recursive --previous-notify wrapper automatically.
            var chained = notifyHooks.ReadChainedCommand(profileId);
            if (chained is not null && chained.Length > 0)
            {
                try
                {
                    var psi = new ProcessStartInfo(chained[0])
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    psi.Environment[AppConstants.EnvNotifyActive] = "1";
                    for (var i = 1; i < chained.Length; i++) psi.ArgumentList.Add(chained[i]);
                    foreach (var extra in trailingArgs) psi.ArgumentList.Add(extra);
                    using var _ = Process.Start(psi);
                }
                catch (Exception ex)
                {
                    logger.Warn($"Failed chaining notify command for {profileId}: {ex.Message}");
                }
            }

            var loaded = profiles.LoadState();
            var doc = loaded.Document;
            Loc.Current = doc.Preferences.Language;
            var profile = doc.Profiles.FirstOrDefault(p =>
                string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));

            if (profile is null || !doc.Preferences.EnableCustomNotifications || !profile.NotificationsEnabled)
            {
                Shutdown(0);
                return;
            }

            var rawPayload = trailingArgs.Length > 0 ? trailingArgs[^1] : null;
            if (TrySendIpc(new IpcMessage("NOTIFY", ProfileId: profile.Id, PayloadJson: rawPayload)))
            {
                Shutdown(0);
                return;
            }

            // Standalone fallback if Switcher Q main launcher is closed.
            var (title, message, eventType) = CustomNotificationService.ParseCodexNotifyEvent(rawPayload);
            var pngPath = layout.GetActiveBadgePngPath(profile.Id);
            var payload = new ProfileNotificationPayload(
                profile.Id,
                title,
                message,
                profile.AccentColorHex,
                File.Exists(pngPath) ? pngPath : null,
                profile.DisplayName,
                doc.Preferences.CustomNotificationSound,
                eventType,
                profile.SoundKey);

            var tcs = new TaskCompletionSource<bool>();
            var win = notifications.ShowStandaloneAndWait(
                payload,
                doc.Preferences.NotificationDurationSeconds,
                onActivate: () =>
                {
                    _ = Task.Run(async () =>
                    {
                        try { await pm.OpenOrFocusProfileAsync(profile, doc.Preferences); }
                        catch (Exception ex) { logger.Warn($"Notification click focus failed: {ex.Message}"); }
                        finally { tcs.TrySetResult(true); }
                    });
                });
            win.Closed += (_, _) => _ = Task.Delay(500).ContinueWith(_ => tcs.TrySetResult(true));
            await tcs.Task;
            Shutdown(0);
        }
        catch (Exception ex)
        {
            logger.Warn($"Notify hook failed for {profileId}: {ex.Message}");
            Shutdown(0);
        }
    }

    private async Task HandleDirectProfileLaunchAsync(
        string profileId,
        string? rawUrl,
        ProfileService profiles,
        ProfileProcessManager pm,
        SwitcherLogger logger)
    {
        try
        {
            var loaded = profiles.LoadState();
            var profile = loaded.Document.Profiles.FirstOrDefault(p =>
                string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
            if (profile is null)
            {
                System.Windows.MessageBox.Show(
                    Loc.T($"Профиль '{profileId}' не найден в ChatGPT Switcher Q.", $"Profile '{profileId}' was not found."),
                    AppConstants.ProductName,
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }

            string? sanitizedUrl = null;
            if (!string.IsNullOrWhiteSpace(rawUrl))
                sanitizedUrl = ProtocolRegistryService.SanitizeToCodexUrl(rawUrl, expectedProfileId: profile.Id);

            var pid = await pm.OpenOrFocusProfileAsync(profile, loaded.Document.Preferences, protocolUrl: sanitizedUrl);
            // Wait briefly so the window becomes visible and gets its custom taskbar icon/AUMID/title before this helper exits.
            _ = await pm.TagWindowWhenReadyAsync(pid, profile, loaded.Document.Preferences, TimeSpan.FromSeconds(6));
            Shutdown(0);
        }
        catch (Exception ex)
        {
            logger.Error($"Direct launch failed for {profileId}", ex);
            System.Windows.MessageBox.Show(ex.Message, AppConstants.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async Task HandleRouteCodexUrlAsync(
        string rawUrl,
        ProfileService profiles,
        ProfileProcessManager pm,
        SwitcherLogger logger)
    {
        try
        {
            await ShowRouterDialogAsync(rawUrl, profiles, pm);
            Shutdown(0);
        }
        catch (Exception ex)
        {
            logger.Error("codex:// routing failed", ex);
            System.Windows.MessageBox.Show(ex.Message, AppConstants.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static async Task ShowRouterDialogAsync(string rawUrl, ProfileService profiles, ProfileProcessManager pm)
    {
        var sanitizedUrl = ProtocolRegistryService.SanitizeToCodexUrl(rawUrl);
        var loaded = profiles.LoadState();
        var doc = loaded.Document;
        Loc.Current = doc.Preferences.Language;

        var (main, snapshots, _) = pm.CaptureSnapshot(doc);
        var pendingId = (doc.PendingAuthExpiresAt is DateTimeOffset exp && exp > DateTimeOffset.UtcNow)
            ? doc.PendingAuthProfileId
            : null;

        var targets = new List<RouterTargetItem>();
        var hotkey = 1;

        var orderedSnapshots = snapshots
            .OrderByDescending(s => string.Equals(s.Profile.Id, pendingId, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(s => s.Status == ProfileRuntimeStatus.Running)
            .ToList();

        foreach (var s in orderedSnapshots)
        {
            var isPending = string.Equals(s.Profile.Id, pendingId, StringComparison.OrdinalIgnoreCase);
            targets.Add(new RouterTargetItem(
                hotkey <= 9 ? hotkey.ToString() : "·",
                IsMain: false,
                Profile: s.Profile,
                Title: s.Profile.DisplayName,
                Subtitle: !string.IsNullOrWhiteSpace(s.DisplayInfo?.Email) ? s.DisplayInfo!.Email! : s.Profile.ProtocolUriExample,
                AccentHex: s.Profile.AccentColorHex,
                IsRunning: s.Status == ProfileRuntimeStatus.Running,
                IsPendingAuth: isPending));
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

        if (orderedSnapshots.Count == 0)
        {
            pm.OpenOrFocusMain(sanitizedUrl);
            return;
        }

        var dialog = new ProtocolRouterWindow(sanitizedUrl, targets);
        if (dialog.ShowDialog() == true && dialog.SelectedTarget is { } chosen)
        {
            if (chosen.IsMain)
                pm.OpenOrFocusMain(sanitizedUrl);
            else if (chosen.Profile is not null)
                await pm.OpenOrFocusProfileAsync(chosen.Profile, doc.Preferences, protocolUrl: sanitizedUrl);
        }
    }

    public void ShowAndActivateMainWindow()
    {
        Dispatcher.Invoke(() =>
        {
            if (_mainWindow is null) return;
            if (!_mainWindow.IsVisible) _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
            _mainWindow.Topmost = true;
            _mainWindow.Topmost = false;
            _mainWindow.Focus();
            _viewModel?.SetWindowVisibility(true);
        });
    }

    public void ExitApplication()
    {
        _pipeCts?.Cancel();
        _trayService?.Dispose();
        _trayService = null;
        _notifications?.Dispose();
        _notifications = null;
        _viewModel?.Dispose();
        _winCtrl?.Dispose();
        _winCtrl = null;
        _mainWindow?.AllowRealClose();
        _mainWindow?.Close();
        if (_instanceMutex is not null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }
        Shutdown(0);
    }

    private void StartActivationListener()
    {
        _pipeCts = new CancellationTokenSource();
        var ct = _pipeCts.Token;
        var pipeName = GetActivationPipeName();
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var reader = new StreamReader(server);
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    IpcMessage? msg = null;
                    if (string.Equals(line, "SHOW", StringComparison.OrdinalIgnoreCase))
                    {
                        msg = new IpcMessage("SHOW");
                    }
                    else
                    {
                        try { msg = JsonSerializer.Deserialize<IpcMessage>(line); }
                        catch { continue; }
                    }

                    if (msg is null) continue;
                    HandleIpcMessage(msg);
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(250, ct).ConfigureAwait(false); }
            }
        }, ct);
    }

    private void HandleIpcMessage(IpcMessage msg)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            if (_viewModel is null) return;
            switch (msg.Action.ToUpperInvariant())
            {
                case "SHOW":
                    ShowAndActivateMainWindow();
                    break;
                case "LAUNCH" when !string.IsNullOrWhiteSpace(msg.ProfileId):
                    await _viewModel.HandleIpcLaunchAsync(msg.ProfileId, msg.Url);
                    break;
                case "ROUTE" when !string.IsNullOrWhiteSpace(msg.Url):
                    await _viewModel.HandleIpcRouteAsync(msg.Url);
                    break;
                case "NOTIFY" when !string.IsNullOrWhiteSpace(msg.ProfileId):
                    _viewModel.HandleIpcNotify(msg.ProfileId, msg.PayloadJson);
                    break;
            }
        });
    }

    private static bool TrySendIpc(IpcMessage message)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", GetActivationPipeName(), PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(timeout: 800);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine(JsonSerializer.Serialize(message));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int FindArgIndex(string[] args, string flag)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static string? ParseArgValue(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pipeCts?.Cancel();
        _trayService?.Dispose();
        _notifications?.Dispose();
        _winCtrl?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
