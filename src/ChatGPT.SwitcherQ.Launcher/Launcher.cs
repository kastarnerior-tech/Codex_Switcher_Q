using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Security;
using ChatGPT.SwitcherQ.Storage;
using Microsoft.Win32;

namespace ChatGPT.SwitcherQ.Launcher;

public interface IChatGptPackageDetector
{
    ChatGptInstallation Detect();
}

public interface IChatGptLauncher
{
    ChatGptInstallation Installation { get; }
    void RefreshInstallation();
    void LaunchMain(string? protocolUrl = null);
    void LaunchIsolated(string codexHome, string electronDataDir, bool disableTelemetry, string? protocolUrl = null, string? overrideExePath = null);
}

public sealed partial class PackageDetector : IChatGptPackageDetector
{
    private const string PackagesRegPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
    private readonly AppLayout _layout;

    [GeneratedRegex(@"^OpenAI\.Codex_(\d+\.\d+\.\d+\.\d+)_(?:x64|arm64|neutral)__", RegexOptions.IgnoreCase)]
    private static partial Regex MainPackageRegex();

    public PackageDetector(AppLayout layout)
    {
        _layout = layout;
    }

    public ChatGptInstallation Detect()
    {
        var aliasPath = Path.Combine(_layout.LocalAppData, "Microsoft", "WindowsApps", AppConstants.ExecutionAlias);
        var aliasExists = File.Exists(aliasPath);

        string? bestFullName = null;
        string? bestVersionStr = null;
        Version? bestVersion = null;
        string? bestRoot = null;
        string? bestFamily = null;

        try
        {
            using var rootKey = Registry.CurrentUser.OpenSubKey(PackagesRegPath, writable: false);
            if (rootKey is not null)
            {
                foreach (var subName in rootKey.GetSubKeyNames())
                {
                    var match = MainPackageRegex().Match(subName);
                    if (!match.Success) continue;
                    using var sub = rootKey.OpenSubKey(subName, writable: false);
                    var pkgRoot = sub?.GetValue("PackageRootFolder") as string;
                    if (string.IsNullOrWhiteSpace(pkgRoot) || !Directory.Exists(pkgRoot)) continue;

                    var verText = match.Groups[1].Value;
                    _ = Version.TryParse(verText, out var parsed);
                    if (bestVersion is null || (parsed is not null && parsed > bestVersion))
                    {
                        bestVersion = parsed;
                        bestVersionStr = verText;
                        bestFullName = subName;
                        bestRoot = pkgRoot;
                        var suffixIdx = subName.LastIndexOf("__", StringComparison.Ordinal);
                        var familySuffix = suffixIdx >= 0 ? subName[(suffixIdx + 2)..] : "";
                        bestFamily = string.IsNullOrEmpty(familySuffix) ? null : $"{AppConstants.PackageName}_{familySuffix}";
                    }
                }
            }
        }
        catch
        {
            // Fall through to alias check if registry lookup is unavailable.
        }

        string? directExe = null;
        if (!string.IsNullOrWhiteSpace(bestRoot))
        {
            // IMPORTANT: Always prefer app\ChatGPT.exe (Electron runtime), never app\Codex.exe wrapper.
            var candidate = Path.Combine(bestRoot, "app", AppConstants.TargetExecutableName);
            if (File.Exists(candidate)) directExe = candidate;
        }

        if (aliasExists)
        {
            return new ChatGptInstallation(
                IsInstalled: true,
                PackageFullName: bestFullName,
                PackageFamilyName: bestFamily,
                Version: bestVersionStr,
                InstallLocation: bestRoot,
                ExecutionAliasPath: aliasPath,
                DirectChatGptExePath: directExe,
                PreferredLaunchPath: aliasPath,
                LaunchSource: "ExecutionAlias",
                ErrorMessage: null);
        }

        if (!string.IsNullOrWhiteSpace(directExe))
        {
            return new ChatGptInstallation(
                IsInstalled: true,
                PackageFullName: bestFullName,
                PackageFamilyName: bestFamily,
                Version: bestVersionStr,
                InstallLocation: bestRoot,
                ExecutionAliasPath: null,
                DirectChatGptExePath: directExe,
                PreferredLaunchPath: directExe,
                LaunchSource: "DirectPackageExe",
                ErrorMessage: null);
        }

        return ChatGptInstallation.Missing(Loc.T(
            "Официальное приложение ChatGPT/Codex (OpenAI.Codex) не найдено. Установите его из Microsoft Store и запустите один раз.",
            "Official ChatGPT/Codex desktop app (OpenAI.Codex) was not found. Install it from Microsoft Store and open it once."));
    }
}

public sealed class ChatGptLauncher : IChatGptLauncher
{
    private static readonly string[] StrippedPrefixes =
    {
        "CODEX_", "ELECTRON_", "OPENAI_", "CHATGPT_", "OTEL_", "CSQ_", "CMA_"
    };

    private readonly IChatGptPackageDetector _detector;
    private readonly SwitcherLogger _logger;
    private ChatGptInstallation _cached;

    public ChatGptLauncher(IChatGptPackageDetector detector, SwitcherLogger logger)
    {
        _detector = detector;
        _logger = logger;
        _cached = _detector.Detect();
    }

    public ChatGptInstallation Installation => _cached;

    public void RefreshInstallation() => _cached = _detector.Detect();

    public void LaunchMain(string? protocolUrl = null)
    {
        RefreshInstallation();
        var path = RequireLaunchPath();
        var psi = CreateCleanStartInfo(path);
        if (!string.IsNullOrWhiteSpace(protocolUrl))
        {
            var sanitized = ProtocolRegistryService.SanitizeToCodexUrl(protocolUrl);
            psi.ArgumentList.Add("--single-argument");
            psi.ArgumentList.Add(sanitized);
        }
        StartProcess(psi, protocolUrl is null ? "Main ChatGPT" : $"Main ChatGPT ({ProtocolRegistryService.RedactUrlForLog(protocolUrl)})");
    }

    public static string ResolveIsolatedLaunchPath(ChatGptInstallation installation)
    {
        // Launch app\ChatGPT.exe directly (unpackaged) for isolated profiles so Windows 11's taskbar
        // honors per-profile AppUserModelID, RelaunchIconResource, RelaunchDisplayName, and WM_SETICON
        // instead of forcing the MSIX manifest's "ChatGPT" icon/name.
        if (!string.IsNullOrWhiteSpace(installation.DirectChatGptExePath) && File.Exists(installation.DirectChatGptExePath))
            return installation.DirectChatGptExePath;

        if (installation.IsInstalled && !string.IsNullOrWhiteSpace(installation.PreferredLaunchPath) && File.Exists(installation.PreferredLaunchPath))
            return installation.PreferredLaunchPath;

        throw new SwitcherException(installation.ErrorMessage ?? Loc.T(
            "Не найден исполняемый файл официального ChatGPT.",
            "Official ChatGPT executable not found."));
    }

    public void LaunchIsolated(string codexHome, string electronDataDir, bool disableTelemetry, string? protocolUrl = null, string? overrideExePath = null)
    {
        RefreshInstallation();
        var fallbackPath = ResolveIsolatedLaunchPath(_cached);
        var path = !string.IsNullOrWhiteSpace(overrideExePath) && File.Exists(overrideExePath)
            ? overrideExePath
            : fallbackPath;

        Directory.CreateDirectory(codexHome);
        Directory.CreateDirectory(electronDataDir);

        ProcessStartInfo BuildPsi(string launchPath)
        {
            var psi = CreateCleanStartInfo(launchPath);
            psi.Environment[AppConstants.EnvCodexHome] = codexHome;
            psi.Environment[AppConstants.EnvElectronUserData] = electronDataDir;
            psi.Environment[AppConstants.EnvSparkleEnabled] = "false";
            if (disableTelemetry)
            {
                psi.Environment["CODEX_DISABLE_ANALYTICS"] = "1";
                psi.Environment["OPENAI_TELEMETRY_DISABLED"] = "1";
                psi.Environment["OTEL_SDK_DISABLED"] = "true";
                psi.Environment["OTEL_TRACES_EXPORTER"] = "none";
                psi.Environment["OTEL_METRICS_EXPORTER"] = "none";
                psi.Environment["OTEL_LOGS_EXPORTER"] = "none";
                psi.Environment["DO_NOT_TRACK"] = "1";
            }
            psi.ArgumentList.Add(AppConstants.SwitchUserDataDir + electronDataDir);
            if (!string.IsNullOrWhiteSpace(protocolUrl))
            {
                var sanitized = ProtocolRegistryService.SanitizeToCodexUrl(protocolUrl);
                psi.ArgumentList.Add("--single-argument");
                psi.ArgumentList.Add(sanitized);
            }
            return psi;
        }

        var profileLabel = Path.GetFileName(Path.GetDirectoryName(codexHome));
        var label = protocolUrl is null
            ? $"isolated profile ({profileLabel})"
            : $"isolated profile ({profileLabel}, {ProtocolRegistryService.RedactUrlForLog(protocolUrl)})";

        var attempts = new List<string> { path };
        if (!string.IsNullOrWhiteSpace(_cached.DirectChatGptExePath) &&
            File.Exists(_cached.DirectChatGptExePath) &&
            !attempts.Any(a => string.Equals(a, _cached.DirectChatGptExePath, StringComparison.OrdinalIgnoreCase)))
            attempts.Add(_cached.DirectChatGptExePath);
        if (!string.IsNullOrWhiteSpace(_cached.ExecutionAliasPath) &&
            File.Exists(_cached.ExecutionAliasPath) &&
            !attempts.Any(a => string.Equals(a, _cached.ExecutionAliasPath, StringComparison.OrdinalIgnoreCase)))
            attempts.Add(_cached.ExecutionAliasPath);

        SwitcherException? lastError = null;
        for (var i = 0; i < attempts.Count; i++)
        {
            var attemptPath = attempts[i];
            try
            {
                StartProcess(BuildPsi(attemptPath), label);
                return;
            }
            catch (SwitcherException ex)
            {
                lastError = ex;
                if (i + 1 < attempts.Count)
                    _logger.Warn($"Launch failed via {Path.GetFileName(attemptPath)} for {profileLabel}; retrying via {Path.GetFileName(attempts[i + 1])}");
            }
        }
        throw lastError!;
    }

    public static ProcessStartInfo CreateCleanStartInfo(string executablePath)
    {
        var psi = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        foreach (var key in psi.Environment.Keys.ToList())
        {
            if (StrippedPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                psi.Environment.Remove(key);
        }
        return psi;
    }

    private string RequireLaunchPath()
    {
        if (!_cached.IsInstalled || string.IsNullOrWhiteSpace(_cached.PreferredLaunchPath) || !File.Exists(_cached.PreferredLaunchPath))
            throw new SwitcherException(_cached.ErrorMessage ?? Loc.T(
                "Не найден исполняемый файл официального ChatGPT.",
                "Official ChatGPT executable not found."));
        return _cached.PreferredLaunchPath;
    }

    private void StartProcess(ProcessStartInfo psi, string label)
    {
        try
        {
            using var proc = Process.Start(psi);
            _logger.Info($"Launched {label} via {Path.GetFileName(psi.FileName)}");
        }
        catch (Exception ex)
        {
            _logger.Error($"Failed to launch {label}", ex);
            throw new SwitcherException(Loc.T(
                $"Не удалось запустить ChatGPT: {ex.Message}",
                $"Failed to launch ChatGPT: {ex.Message}"), ex);
        }
    }
}

/// <summary>
/// Read-only diagnostics and optional safe restoration of the browser extension manifest
/// if a secondary profile temporarily re-pointed it into ChatGPT Switcher Q's data directory.
/// Never touches the Windows Registry.
/// </summary>
public static class BrowserExtensionGuard
{
    private const string ManifestFileName = "com.openai.codexextension.json";
    private const string SharedRegistryFileName = "chrome-native-hosts-v2.json";

    public static string ManifestPath(AppLayout layout) =>
        Path.Combine(layout.LocalAppData, "OpenAI", "extension", ManifestFileName);

    public static string SharedRegistryPath(AppLayout layout) =>
        Path.Combine(layout.LocalAppData, "OpenAI", "Codex", SharedRegistryFileName);

    public static string? InspectManifestOwner(AppLayout layout)
    {
        var manifest = ManifestPath(layout);
        if (!File.Exists(manifest)) return null;
        try
        {
            var json = JsonNode.Parse(File.ReadAllText(manifest)) as JsonObject;
            var hostPath = json?["path"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(hostPath)) return null;
            return PathGuard.IsStrictlyInside(hostPath, layout.RootDirectory) ? "ManagedProfile" : "MainOrExternal";
        }
        catch
        {
            return null;
        }
    }

    public static bool TryRestoreMainOwner(AppLayout layout, SwitcherLogger logger)
    {
        var manifest = ManifestPath(layout);
        var mainRegistry = Path.Combine(layout.MainCodexHome, SharedRegistryFileName);
        if (!File.Exists(manifest) || !File.Exists(mainRegistry)) return false;

        try
        {
            var current = JsonNode.Parse(File.ReadAllText(manifest)) as JsonObject;
            var currentPath = current?["path"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(currentPath) || !PathGuard.IsStrictlyInside(currentPath, layout.RootDirectory))
                return false;

            var mainJson = JsonNode.Parse(File.ReadAllText(mainRegistry)) as JsonObject;
            var entries = mainJson?["entries"] as JsonArray;
            if (entries is null) return false;

            var hostName = current?["name"]?.GetValue<string>();
            string? mainHost = null;
            foreach (var entry in entries.OfType<JsonObject>())
            {
                var names = (entry["nativeHostNames"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList();
                if (names is null || (hostName is not null && !names.Contains(hostName))) continue;
                var candidate = (entry["paths"] as JsonObject)?["extensionHostPath"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    mainHost = candidate;
                    break;
                }
            }
            if (mainHost is null || current is null) return false;

            current["path"] = mainHost;
            File.WriteAllText(manifest, current.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            logger.Info("Restored browser extension manifest path to Main ChatGPT.");
            return true;
        }
        catch (Exception ex)
        {
            logger.Warn($"Could not restore browser extension manifest: {ex.Message}");
            return false;
        }
    }
}
