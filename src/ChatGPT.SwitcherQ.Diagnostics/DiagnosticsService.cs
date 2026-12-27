using System.Text;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Launcher;
using ChatGPT.SwitcherQ.ProcessManager;
using ChatGPT.SwitcherQ.Profiles;
using ChatGPT.SwitcherQ.Security;
using ChatGPT.SwitcherQ.Storage;
using Microsoft.Win32;

namespace ChatGPT.SwitcherQ.Diagnostics;

public sealed record DiagnosticReport(
    string GeneratedAt,
    bool IsCompatible,
    string SummaryText,
    string ShareSafeReportText,
    string FullLocalReportText);

public sealed class DiagnosticsService
{
    private readonly AppLayout _layout;
    private readonly IChatGptLauncher _launcher;
    private readonly ProfileProcessManager _processManager;
    private readonly SwitcherLogger _logger;

    public DiagnosticsService(AppLayout layout, IChatGptLauncher launcher, ProfileProcessManager processManager, SwitcherLogger logger)
    {
        _layout = layout;
        _launcher = launcher;
        _processManager = processManager;
        _logger = logger;
    }

    public DiagnosticReport Generate(AppStateDocument state, ProfileRecord? focusProfile = null)
    {
        _launcher.RefreshInstallation();
        var install = _launcher.Installation;
        var (main, snapshots, scan) = _processManager.CaptureSnapshot(state);
        var extOwner = BrowserExtensionGuard.InspectManifestOwner(_layout);
        var protocolProgId = ProtocolRegistryService.GetResolvedCodexProgId();
        var routerRegistered = ProtocolRegistryService.IsCodexRouterRegistered();
        var routerActive = ProtocolRegistryService.IsCodexRouterActiveDefault();

        var issues = new List<string>();
        if (!install.IsInstalled) issues.Add("Official OpenAI.Codex app not found.");
        if (scan.InspectionIncomplete) issues.Add(scan.Warning ?? "Process inspection incomplete.");
        if (extOwner == "ManagedProfile") issues.Add("Browser extension manifest currently points to a managed profile.");

        var sb = new StringBuilder();
        sb.AppendLine($"=== ChatGPT Switcher Q Diagnostics (v{AppConstants.AppVersion}) ===");
        sb.AppendLine($"Timestamp: {DateTimeOffset.Now:O}");
        sb.AppendLine($"OS: {Environment.OSVersion} | x64={Environment.Is64BitOperatingSystem}");
        sb.AppendLine($"OpenAI.Codex Installed: {install.IsInstalled}");
        if (install.IsInstalled)
        {
            sb.AppendLine($"  Package: {install.PackageFullName ?? "unknown"}");
            sb.AppendLine($"  Version: {install.Version ?? "unknown"}");
            sb.AppendLine($"  LaunchSource: {install.LaunchSource}");
            sb.AppendLine($"  PreferredPath: {install.PreferredLaunchPath}");
        }
        else
        {
            sb.AppendLine($"  Error: {install.ErrorMessage}");
        }
        sb.AppendLine($"Main ChatGPT Running: {main.IsRunning} (PID={main.Pid?.ToString() ?? "-"})");
        sb.AppendLine($"Main Auth Present: {main.DisplayInfo is not null} (Plan={main.DisplayInfo?.FormattedPlan ?? "-"})");
        sb.AppendLine($"Process Scan Incomplete: {scan.InspectionIncomplete}");
        sb.AppendLine($"Browser Extension Manifest Owner: {extOwner ?? "not configured"}");
        sb.AppendLine($"Protocol codex:// Resolved ProgId: {protocolProgId}");
        sb.AppendLine($"Protocol codex:// Router Registered: {routerRegistered} | ActiveDefault: {routerActive}");
        sb.AppendLine($"Profiles Count: {snapshots.Count}");
        sb.AppendLine();

        var targetList = focusProfile is null
            ? snapshots
            : snapshots.Where(s => string.Equals(s.Profile.Id, focusProfile.Id, StringComparison.OrdinalIgnoreCase)).ToList();

        var notifyHooks = new CodexNotifyHookService(_layout, _logger);
        foreach (var s in targetList)
        {
            var cfgPath = Path.Combine(s.CodexHomePath, "config.toml");
            var cfgExists = File.Exists(cfgPath);
            var hasBom = cfgExists && ProfileService.HasUtf8Bom(cfgPath);
            if (hasBom) issues.Add($"Profile {s.Profile.Id} config.toml has UTF-8 BOM (may break TOML parser).");
            var sizeMb = ProfileService.GetDirectorySizeSafe(s.ProfileRootPath) / (1024.0 * 1024.0);
            var (hookActive, hookChained) = notifyHooks.InspectHook(s.Profile.Id);
            var hasIco = File.Exists(_layout.GetBadgeIconPath(s.Profile.Id));
            var hasPng = File.Exists(_layout.GetBadgePngPath(s.Profile.Id));

            sb.AppendLine($"--- Profile {s.Profile.Id} ({s.Profile.DisplayName}) ---");
            sb.AppendLine($"  Status: {s.Status} | PID: {s.Pid?.ToString() ?? "-"} | Helpers: {s.HelperProcessCount}");
            sb.AppendLine($"  SignedIn: {s.DisplayInfo is not null} | Plan: {s.DisplayInfo?.FormattedPlan ?? "-"}");
            sb.AppendLine($"  config.toml: exists={cfgExists}, utf8Bom={hasBom}");
            sb.AppendLine($"  Protocol: {s.Profile.ProtocolUriExample} (registered={ProtocolRegistryService.IsProfileSchemeRegistered(s.Profile.Id)})");
            sb.AppendLine($"  Taskbar AUMID: {AppConstants.AppUserModelPrefix}{s.Profile.Id} (registered={ProtocolRegistryService.IsProfileAppUserModelRegistered(s.Profile.Id)}, ico={hasIco}, png={hasPng})");
            sb.AppendLine($"  CustomNotifyHook: active={hookActive}, chainedOriginal={hookChained}, profileEnabled={s.Profile.NotificationsEnabled}");
            sb.AppendLine($"  Size: {sizeMb:F1} MB");
            sb.AppendLine($"  DuplicateWarning: {s.DuplicateWarning ?? "none"}");
            sb.AppendLine($"  LastError: {s.LastError ?? "none"}");
            sb.AppendLine($"  Root: {s.ProfileRootPath}");
        }

        var recentLogs = _logger.ReadRecentRedacted(40);
        if (!string.IsNullOrWhiteSpace(recentLogs))
        {
            sb.AppendLine();
            sb.AppendLine("--- Recent Redacted Log ---");
            sb.AppendLine(recentLogs);
        }

        var full = SecretRedactor.Redact(sb.ToString(), redactUserProfilePath: false);
        var shareSafe = SecretRedactor.Redact(sb.ToString(), redactUserProfilePath: true);
        var summary = issues.Count == 0
            ? Loc.T("Проверка пройдена: проблем совместимости не обнаружено.", "All checks passed: no compatibility issues detected.")
            : Loc.T($"Обнаружено замечаний: {issues.Count}.", $"Issues detected: {issues.Count}.");

        return new DiagnosticReport(DateTimeOffset.Now.ToString("O"), issues.Count == 0, summary, shareSafe, full);
    }
}
