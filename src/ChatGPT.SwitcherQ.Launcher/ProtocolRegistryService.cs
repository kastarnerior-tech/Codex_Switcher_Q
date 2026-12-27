using System.Runtime.InteropServices;
using System.Text;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Security;
using ChatGPT.SwitcherQ.Storage;
using Microsoft.Win32;

namespace ChatGPT.SwitcherQ.Launcher;

/// <summary>
/// Manages per-account dedicated Windows URI protocols (codex-q-&lt;profileId&gt;://) and the optional
/// smart codex:// link router under HKCU (no admin required, never modifies WindowsApps or HKLM).
/// </summary>
public static class ProtocolRegistryService
{
    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint ASSOCSTR_COMMAND = 1;
    private const uint ASSOCSTR_PROGID = 20;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [DllImport("Shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern uint AssocQueryString(uint flags, uint str, string pszAssoc, string? pszExtra, StringBuilder pszOut, ref uint pcchOut);

    public static string GetProfileScheme(string profileId)
    {
        PathGuard.ThrowIfInvalidProfileId(profileId);
        return AppConstants.ProfileProtocolPrefix + profileId.ToLowerInvariant();
    }

    /// <summary>
    /// Validates an incoming URI strictly and converts codex-q-&lt;profileId&gt;://... back to codex://...
    /// Rejects non-codex schemes (http, file, javascript, cmd, etc.) to prevent scheme-injection attacks.
    /// </summary>
    public static string SanitizeToCodexUrl(string rawUrl, string? expectedProfileId = null)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            throw new SwitcherException(Loc.T("Пустая ссылка протокола.", "Empty protocol URL."));

        var trimmed = rawUrl.Trim();
        if (trimmed.Length > 4096 || trimmed.Any(c => char.IsControl(c)))
            throw new SwitcherException(Loc.T("Некорректный формат ссылки протокола.", "Invalid protocol URL format."));

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new SwitcherException(Loc.T("Не удалось разобрать ссылку протокола.", "Could not parse protocol URL."));

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme == "codex")
            return trimmed;

        if (expectedProfileId is not null)
        {
            var expectedScheme = GetProfileScheme(expectedProfileId);
            if (scheme == expectedScheme)
                return "codex" + trimmed[scheme.Length..];
        }
        else if (scheme.StartsWith(AppConstants.ProfileProtocolPrefix, StringComparison.Ordinal))
        {
            var idPart = scheme[AppConstants.ProfileProtocolPrefix.Length..];
            if (PathGuard.IsValidProfileId(idPart))
                return "codex" + trimmed[scheme.Length..];
        }

        throw new SwitcherException(Loc.T(
            $"Неподдерживаемая схема протокола: '{scheme}://'. Разрешены только codex:// и личные схемы codex-q-*://.",
            $"Unsupported protocol scheme: '{scheme}://'. Only codex:// and codex-q-*:// are allowed."));
    }

    /// <summary>Redacts query string and fragment so OAuth codes/states never land in switcher.log.</summary>
    public static string RedactUrlForLog(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return "[INVALID_URL]";
        var basePart = $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";
        return string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
            ? basePart
            : $"{basePart}?[REDACTED]";
    }

    public static bool RegisterProfileScheme(ProfileRecord profile, string launcherExePath, string? iconPath, SwitcherLogger logger, bool notifyShell = true)
    {
        var scheme = GetProfileScheme(profile.Id);
        var keyPath = $@"Software\Classes\{scheme}";
        var cmd = $"\"{launcherExePath}\" --launch {profile.Id} --url \"%1\"";
        var displayVal = $"URL:{profile.DisplayName}";
        var ico = !string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath) ? iconPath : launcherExePath;
        var icoVal = $"\"{ico}\",0";
        var changed = false;

        using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
        {
            changed |= SetStringIfChanged(key, "", displayVal);
            changed |= SetStringIfChanged(key, "URL Protocol", "");
        }
        using (var icoKey = Registry.CurrentUser.CreateSubKey($@"{keyPath}\DefaultIcon"))
            changed |= SetStringIfChanged(icoKey, "", icoVal);
        using (var cmdKey = Registry.CurrentUser.CreateSubKey($@"{keyPath}\shell\open\command"))
            changed |= SetStringIfChanged(cmdKey, "", cmd);

        if (changed)
        {
            if (notifyShell) SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
            logger.Info($"Registered per-account protocol {scheme}:// for {profile.Id}");
        }
        return changed;
    }

    private static bool SetStringIfChanged(RegistryKey key, string valueName, string desired)
    {
        var current = key.GetValue(valueName) as string;
        if (string.Equals(current, desired, StringComparison.Ordinal))
            return false;
        key.SetValue(valueName, desired, RegistryValueKind.String);
        return true;
    }

    public static void UnregisterProfileScheme(string profileId, SwitcherLogger logger)
    {
        var scheme = GetProfileScheme(profileId);
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{scheme}", throwOnMissingSubKey: false);
            SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
            logger.Info($"Unregistered per-account protocol {scheme}://");
        }
        catch (Exception ex)
        {
            logger.Warn($"Failed to unregister {scheme}://: {ex.Message}");
        }
    }

    public static bool IsProfileSchemeRegistered(string profileId)
    {
        try
        {
            var scheme = GetProfileScheme(profileId);
            using var key = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{scheme}\shell\open\command", writable: false);
            var val = key?.GetValue("") as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SyncAllProfileSchemes(IEnumerable<ProfileRecord> profiles, AppLayout layout, string launcherExePath, SwitcherLogger logger)
    {
        var anyChanged = false;
        foreach (var profile in profiles)
        {
            try
            {
                var icon = layout.GetActiveBadgeIconPath(profile.Id);
                anyChanged |= RegisterProfileScheme(profile, launcherExePath, icon, logger, notifyShell: false);
            }
            catch (Exception ex)
            {
                logger.Warn($"Could not sync protocol for {profile.Id}: {ex.Message}");
            }
        }
        if (anyChanged)
            SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
    }

    public static bool RegisterProfileAppUserModel(ProfileRecord profile, string iconPath, SwitcherLogger logger, bool notifyShell = true)
    {
        var aumid = AppConstants.AppUserModelPrefix + profile.Id;
        var keyPath = $@"Software\Classes\AppUserModelId\{aumid}";
        var displayName = profile.DisplayName;
        var accent = (profile.AccentColorHex ?? "#FF8A5B").TrimStart('#').ToUpperInvariant();
        if (accent.Length != 6) accent = "FF8A5B";
        var bgColor = "FF" + accent;

        var changed = false;
        using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
        {
            changed |= SetStringIfChanged(key, "DisplayName", displayName);
            changed |= SetStringIfChanged(key, "IconUri", iconPath);
            changed |= SetStringIfChanged(key, "IconBackgroundColor", bgColor);
        }
        if (changed)
        {
            if (notifyShell) SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
            logger.Info($"Registered AppUserModelId {aumid}");
        }
        return changed;
    }

    public static void RegisterLauncherAppUserModel(string iconPath)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppConstants.LauncherAppUserModelId}");
            _ = SetStringIfChanged(key, "DisplayName", AppConstants.ProductName);
            if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
                _ = SetStringIfChanged(key, "IconUri", iconPath);
        }
        catch { }
    }

    public static void UnregisterProfileAppUserModel(string profileId, SwitcherLogger logger)
    {
        try
        {
            PathGuard.ThrowIfInvalidProfileId(profileId);
            var aumid = AppConstants.AppUserModelPrefix + profileId;
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\AppUserModelId\{aumid}", throwOnMissingSubKey: false);
            logger.Info($"Unregistered AppUserModelId {aumid}");
        }
        catch (Exception ex)
        {
            logger.Warn($"Failed to unregister AppUserModelId for {profileId}: {ex.Message}");
        }
    }

    public static bool IsProfileAppUserModelRegistered(string profileId)
    {
        try
        {
            PathGuard.ThrowIfInvalidProfileId(profileId);
            var aumid = AppConstants.AppUserModelPrefix + profileId;
            using var key = Registry.CurrentUser.OpenSubKey($@"Software\Classes\AppUserModelId\{aumid}", writable: false);
            return !string.IsNullOrWhiteSpace(key?.GetValue("DisplayName") as string);
        }
        catch
        {
            return false;
        }
    }

    public static void PruneUnusedAppUserModels(IEnumerable<ProfileRecord> activeProfiles, SwitcherLogger logger)
    {
        var active = activeProfiles
            .Select(p => AppConstants.AppUserModelPrefix + p.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        active.Add(AppConstants.LauncherAppUserModelId);
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Software\Classes\AppUserModelId", writable: true);
            if (root is null) return;
            foreach (var sub in root.GetSubKeyNames())
            {
                if (!sub.StartsWith(AppConstants.AppUserModelPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!active.Contains(sub))
                {
                    root.DeleteSubKeyTree(sub, throwOnMissingSubKey: false);
                    logger.Info($"Pruned orphaned AppUserModelId {sub}");
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn($"Could not prune orphaned AppUserModelIds: {ex.Message}");
        }
    }

    public static void UnregisterAllForUninstall(SwitcherLogger logger)
    {
        UnregisterCodexRouter(logger);
        try
        {
            using var classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes", writable: true);
            if (classes is not null)
            {
                foreach (var sub in classes.GetSubKeyNames())
                {
                    if (sub.StartsWith(AppConstants.ProfileProtocolPrefix, StringComparison.OrdinalIgnoreCase))
                        classes.DeleteSubKeyTree(sub, throwOnMissingSubKey: false);
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn($"Failed removing profile protocols during uninstall: {ex.Message}");
        }

        try
        {
            using var aumids = Registry.CurrentUser.OpenSubKey(@"Software\Classes\AppUserModelId", writable: true);
            if (aumids is not null)
            {
                foreach (var sub in aumids.GetSubKeyNames())
                {
                    if (sub.StartsWith(AppConstants.AppUserModelPrefix, StringComparison.OrdinalIgnoreCase))
                        aumids.DeleteSubKeyTree(sub, throwOnMissingSubKey: false);
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn($"Failed removing AppUserModelIds during uninstall: {ex.Message}");
        }

        SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
    }

    public static void RegisterCodexRouter(string launcherExePath, SwitcherLogger logger)
    {
        var progId = AppConstants.CodexRouterProgId;
        var cmd = $"\"{launcherExePath}\" --route \"%1\"";
        var iconVal = $"\"{launcherExePath}\",0";

        using (var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}"))
        {
            k.SetValue("", "ChatGPT Switcher Q Router");
            k.SetValue("URL Protocol", "");
        }
        using (var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}\DefaultIcon"))
            k.SetValue("", iconVal);
        using (var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}\Application"))
        {
            k.SetValue("ApplicationName", "ChatGPT Switcher Q Router");
            k.SetValue("ApplicationDescription", "Выбор изолированного профиля ChatGPT для ссылок codex://");
            k.SetValue("ApplicationIcon", iconVal);
        }
        using (var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}\shell\open"))
            k.SetValue("FriendlyAppName", "ChatGPT Switcher Q Router");
        using (var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}\shell\open\command"))
            k.SetValue("", cmd);

        // Add ourselves to OpenWithProgids and RegisteredApplications so Windows 11 Default Apps shows the router cleanly.
        using (var ow = Registry.CurrentUser.CreateSubKey(@"Software\Classes\codex\OpenWithProgids"))
            ow.SetValue(progId, "", RegistryValueKind.String);

        using (var cap = Registry.CurrentUser.CreateSubKey(AppConstants.CodexRouterCapabilitiesKey))
        {
            cap.SetValue("ApplicationName", "ChatGPT Switcher Q Router");
            cap.SetValue("ApplicationDescription", "Выбор изолированного профиля ChatGPT для ссылок codex://");
            cap.SetValue("ApplicationIcon", iconVal);
        }
        using (var urlAssoc = Registry.CurrentUser.CreateSubKey($@"{AppConstants.CodexRouterCapabilitiesKey}\URLAssociations"))
            urlAssoc.SetValue("codex", progId);

        using (var regApps = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
            regApps.SetValue("ChatGPTSwitcherQ", AppConstants.CodexRouterCapabilitiesKey);

        SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
        logger.Info("Registered ChatGPT Switcher Q codex:// router in HKCU.");
    }

    public static void UnregisterCodexRouter(SwitcherLogger logger)
    {
        var progId = AppConstants.CodexRouterProgId;
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{progId}", throwOnMissingSubKey: false);
            using (var ow = Registry.CurrentUser.OpenSubKey(@"Software\Classes\codex\OpenWithProgids", writable: true))
                ow?.DeleteValue(progId, throwOnMissingValue: false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\ChatGPTSwitcherQ", throwOnMissingSubKey: false);
            using (var regApps = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", writable: true))
                regApps?.DeleteValue("ChatGPTSwitcherQ", throwOnMissingValue: false);

            SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
            logger.Info("Unregistered ChatGPT Switcher Q codex:// router from HKCU.");
        }
        catch (Exception ex)
        {
            logger.Warn($"Failed to unregister codex:// router: {ex.Message}");
        }
    }

    public static bool IsCodexRouterRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{AppConstants.CodexRouterProgId}\shell\open\command", writable: false);
            return !string.IsNullOrWhiteSpace(key?.GetValue("") as string);
        }
        catch
        {
            return false;
        }
    }

    public static string GetResolvedCodexProgId()
    {
        try
        {
            uint len = 512;
            var sb = new StringBuilder((int)len);
            var hr = AssocQueryString(0, ASSOCSTR_PROGID, "codex", "open", sb, ref len);
            if (hr == 0 && sb.Length > 0) return sb.ToString();
        }
        catch { }

        try
        {
            using var uc = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\codex\UserChoice", writable: false);
            if (uc?.GetValue("ProgId") is string p && !string.IsNullOrWhiteSpace(p)) return p;
        }
        catch { }
        return "OpenAI.Codex (MSIX default)";
    }

    public static string GetResolvedCodexCommand()
    {
        try
        {
            uint len = 1024;
            var sb = new StringBuilder((int)len);
            var hr = AssocQueryString(0, ASSOCSTR_COMMAND, "codex", "open", sb, ref len);
            if (hr == 0 && sb.Length > 0) return sb.ToString();
        }
        catch { }
        return string.Empty;
    }

    public static bool IsCodexRouterActiveDefault() =>
        string.Equals(GetResolvedCodexProgId(), AppConstants.CodexRouterProgId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Cleanly removes orphaned codex-q-* keys that no longer belong to any registered profile.</summary>
    public static void PruneUnusedProfileSchemes(IEnumerable<ProfileRecord> activeProfiles, SwitcherLogger logger)
    {
        var activeSchemes = activeProfiles.Select(p => GetProfileScheme(p.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes", writable: true);
            if (classes is null) return;
            foreach (var sub in classes.GetSubKeyNames())
            {
                if (!sub.StartsWith(AppConstants.ProfileProtocolPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!activeSchemes.Contains(sub))
                {
                    classes.DeleteSubKeyTree(sub, throwOnMissingSubKey: false);
                    logger.Info($"Pruned orphaned protocol scheme {sub}://");
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn($"Could not prune orphaned profile schemes: {ex.Message}");
        }
    }
}
