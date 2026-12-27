using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Launcher;
using ChatGPT.SwitcherQ.Profiles;
using ChatGPT.SwitcherQ.Security;
using ChatGPT.SwitcherQ.Storage;

namespace ChatGPT.SwitcherQ.ProcessManager;

public sealed record ChatGptProcessInfo(
    int Pid,
    string? ExecutablePath,
    string? NormalizedUserDataDir,
    bool IsHelper,
    bool CommandLineUnreadable,
    long WorkingSetBytes = 0)
{
    public bool IsMain(string mainCandidate) =>
        NormalizedUserDataDir is null ||
        string.Equals(NormalizedUserDataDir, PathGuard.NormalizePath(mainCandidate), StringComparison.OrdinalIgnoreCase);
}

public sealed record ProcessScanResult(
    IReadOnlyList<ChatGptProcessInfo> Processes,
    bool InspectionIncomplete,
    string? Warning);

public interface IProcessInspector
{
    ProcessScanResult Scan();
}

public interface IWindowController
{
    bool GracefulQuit(int pid);
    bool BringForward(int pid);
    bool TagWindowForProfile(
        int pid,
        string profileId,
        string displayName,
        string iconPath,
        string launcherExePath,
        string accentColorHex,
        bool tintBorder,
        bool renameTitle,
        bool forceRetag = false);
    int? GetForegroundProcessId();
    void InvalidateProfileIcon(string profileId);
}

public static partial class CommandLineParser
{
    [GeneratedRegex("\"\\s*--user-data-dir=([^\"]+)\"|\"--user-data-dir=([^\"]+)\"|--user-data-dir=\"([^\"]+)\"|--user-data-dir=(\\S+)")]
    private static partial Regex UserDataDirRegex();

    public static string? ExtractUserDataDir(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        var m = UserDataDirRegex().Match(commandLine);
        if (!m.Success) return null;
        for (var i = 1; i <= 4; i++)
        {
            if (m.Groups[i].Success && !string.IsNullOrWhiteSpace(m.Groups[i].Value))
                return m.Groups[i].Value;
        }
        return null;
    }

    public static bool IsHelperProcess(string? commandLine) =>
        !string.IsNullOrEmpty(commandLine) && commandLine.Contains("--type=", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Fast zero-dependency process inspector using NtQueryInformationProcess(ProcessCommandLineInformation).
/// Operates fail-closed: if a target ChatGPT.exe command line cannot be read, InspectionIncomplete is true.
/// </summary>
public sealed class NativeProcessInspector : IProcessInspector
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);
    private const int StatusBufferTooSmall = unchecked((int)0xC0000023);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        IntPtr processInformation,
        int processInformationLength,
        out int returnLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    private readonly string _runtimeLaunchersDir;

    public NativeProcessInspector(string? runtimeLaunchersDir = null)
    {
        _runtimeLaunchersDir = Path.GetFullPath(
            string.IsNullOrWhiteSpace(runtimeLaunchersDir)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChatGPTSwitcherQ", "runtime", "launchers")
                : runtimeLaunchersDir);
    }

    public ProcessScanResult Scan()
    {
        var results = new List<ChatGptProcessInfo>();
        var incomplete = false;
        string? warning = null;

        var candidateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFileNameWithoutExtension(AppConstants.TargetExecutableName)
        };
        try
        {
            if (Directory.Exists(_runtimeLaunchersDir))
            {
                foreach (var profileDir in Directory.EnumerateDirectories(_runtimeLaunchersDir))
                {
                    foreach (var hashDir in Directory.EnumerateDirectories(profileDir))
                    {
                        foreach (var exe in Directory.EnumerateFiles(hashDir, "*.exe"))
                        {
                            var name = Path.GetFileNameWithoutExtension(exe);
                            if (!string.IsNullOrWhiteSpace(name))
                                candidateNames.Add(name);
                        }
                    }
                }
            }
        }
        catch { }

        var byPid = new Dictionary<int, Process>();
        try
        {
            foreach (var name in candidateNames)
            {
                foreach (var proc in Process.GetProcessesByName(name))
                {
                    if (!byPid.TryAdd(proc.Id, proc))
                        proc.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            foreach (var p in byPid.Values) p.Dispose();
            return new ProcessScanResult(Array.Empty<ChatGptProcessInfo>(), true,
                Loc.T($"Не удалось опросить процессы: {ex.Message}", $"Failed to enumerate processes: {ex.Message}"));
        }

        var candidates = byPid.Values.ToArray();

        foreach (var proc in candidates)
        {
            using (proc)
            {
                IntPtr handle = IntPtr.Zero;
                try
                {
                    handle = OpenProcess(ProcessQueryLimitedInformation, false, proc.Id);
                    if (handle == IntPtr.Zero)
                    {
                        // Process may have exited between GetProcessesByName and OpenProcess.
                        if (!HasExitedSafe(proc))
                        {
                            incomplete = true;
                            warning = Loc.T(
                                "Часть процессов ChatGPT недоступна для чтения командной строки — деструктивные действия ограничены.",
                                "Some ChatGPT process command lines could not be inspected — destructive actions are blocked.");
                        }
                        continue;
                    }

                    var exePath = QueryImagePath(handle);
                    if (!IsTargetChatGptBinary(exePath))
                        continue;

                    var cmdLine = QueryCommandLine(handle);
                    if (cmdLine is null)
                    {
                        if (!HasExitedSafe(proc))
                        {
                            incomplete = true;
                            warning = Loc.T(
                                "Не удалось прочитать командную строку процесса ChatGPT — состояние может быть неполным.",
                                "Could not read ChatGPT process command line — status may be incomplete.");
                            results.Add(new ChatGptProcessInfo(proc.Id, exePath, null, false, CommandLineUnreadable: true));
                        }
                        continue;
                    }

                    var rawDir = CommandLineParser.ExtractUserDataDir(cmdLine);
                    string? normalizedDir = null;
                    if (!string.IsNullOrWhiteSpace(rawDir))
                    {
                        try { normalizedDir = PathGuard.NormalizePath(rawDir); }
                        catch { normalizedDir = rawDir.TrimEnd('\\', '/'); }
                    }

                    long workingSet = 0;
                    try { workingSet = proc.WorkingSet64; } catch { }

                    results.Add(new ChatGptProcessInfo(
                        proc.Id,
                        exePath,
                        normalizedDir,
                        CommandLineParser.IsHelperProcess(cmdLine),
                        CommandLineUnreadable: false,
                        workingSet));
                }
                catch
                {
                    if (!HasExitedSafe(proc))
                        incomplete = true;
                }
                finally
                {
                    if (handle != IntPtr.Zero) CloseHandle(handle);
                }
            }
        }

        return new ProcessScanResult(results, incomplete, warning);
    }

    private bool IsTargetChatGptBinary(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        if (exePath.Contains(@"\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)
            || exePath.EndsWith(@"\" + AppConstants.ExecutionAlias, StringComparison.OrdinalIgnoreCase))
            return true;
        try
        {
            return PathGuard.IsStrictlyInside(exePath, _runtimeLaunchersDir);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasExitedSafe(Process p)
    {
        try { return p.HasExited; }
        catch { return false; }
    }

    private static string? QueryImagePath(IntPtr handle)
    {
        var sb = new StringBuilder(1024);
        uint size = (uint)sb.Capacity;
        return QueryFullProcessImageName(handle, 0, sb, ref size) ? sb.ToString(0, (int)size) : null;
    }

    private static string? QueryCommandLine(IntPtr handle)
    {
        var bufferSize = 2048;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var ptr = Marshal.AllocHGlobal(bufferSize);
            try
            {
                var status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, ptr, bufferSize, out var required);
                if (status == StatusInfoLengthMismatch || status == StatusBufferOverflow || status == StatusBufferTooSmall)
                {
                    bufferSize = Math.Max(required + 64, bufferSize * 2);
                    continue;
                }
                if (status != 0) return null;
                var us = Marshal.PtrToStructure<UnicodeString>(ptr);
                if (us.Buffer == IntPtr.Zero || us.Length == 0) return string.Empty;
                return Marshal.PtrToStringUni(us.Buffer, us.Length / 2);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        return null;
    }
}

public sealed class Win32WindowController : IWindowController, IDisposable
{
    private const uint WM_QUERYENDSESSION = 0x0011;
    private const uint WM_ENDSESSION = 0x0016;
    private const uint WM_SETTEXT = 0x000C;
    private const uint WM_GETICON = 0x007F;
    private const uint WM_SETICON = 0x0080;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_COLOR_DEFAULT = unchecked((int)0xFFFFFFFF);
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int ENDSESSION_CLOSEAPP = 0x00000001;
    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;
    private const uint GW_OWNER = 4;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x10;
    private const int ICON_SMALL = 0;
    private const int ICON_BIG = 1;
    private const int ICON_SMALL2 = 2;
    private const int SM_CXICON = 11;
    private const int SM_CYICON = 12;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;

    private sealed record CachedIconPair(IntPtr Small, IntPtr Big, string IconPath, DateTime LastWriteUtc);
    private readonly Dictionary<string, CachedIconPair> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CachedIconPair> _retiredIcons = new();
    private readonly object _iconGate = new();
    private bool _disposed;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr hInst, string path, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public int? GetForegroundProcessId()
    {
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return null;
            GetWindowThreadProcessId(fg, out var pid);
            return pid == 0 ? null : (int)pid;
        }
        catch
        {
            return null;
        }
    }

    public bool GracefulQuit(int pid)
    {
        var windows = GetTopLevelChromeWindows(pid, visibleOnly: false);
        if (windows.Count == 0) return false;
        foreach (var h in windows)
            SendMessageTimeout(h, WM_QUERYENDSESSION, IntPtr.Zero, (IntPtr)ENDSESSION_CLOSEAPP, SMTO_ABORTIFHUNG, 5000, out _);
        foreach (var h in windows)
            SendMessageTimeout(h, WM_ENDSESSION, (IntPtr)1, (IntPtr)ENDSESSION_CLOSEAPP, SMTO_ABORTIFHUNG, 5000, out _);
        return true;
    }

    public bool BringForward(int pid)
    {
        var windows = GetTopLevelChromeWindows(pid, visibleOnly: true);
        if (windows.Count == 0) return false;
        foreach (var h in windows)
        {
            if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
            else ShowWindow(h, SW_SHOW);
            SetForegroundWindow(h);
        }
        return true;
    }

    public bool TagWindowForProfile(
        int pid,
        string profileId,
        string displayName,
        string iconPath,
        string launcherExePath,
        string accentColorHex,
        bool tintBorder,
        bool renameTitle,
        bool forceRetag = false)
    {
        var windows = GetTopLevelChromeWindows(pid, visibleOnly: false)
            .Where(h =>
                GetWindow(h, GW_OWNER) == IntPtr.Zero &&
                (GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) == 0 &&
                (IsWindowVisible(h) || (GetWindowLong(h, GWL_STYLE) & WS_CAPTION) == WS_CAPTION))
            .ToList();
        if (windows.Count == 0) return false;

        var aumid = AppConstants.AppUserModelPrefix + profileId;
        var relaunchCmd = $"\"{launcherExePath}\" --launch {profileId}";
        var pair = GetOrLoadIconPair(profileId, iconPath);
        var taggedAny = false;

        foreach (var hwnd in windows)
        {
            var existingAumid = ShellIntegration.GetWindowAppUserModelId(hwnd);
            var existingRelaunchIcon = ShellIntegration.GetWindowRelaunchIcon(hwnd);
            var desiredRelaunchIcon = $"{iconPath},0";

            var aumidChanged = !string.Equals(existingAumid, aumid, StringComparison.OrdinalIgnoreCase);
            var relaunchIconChanged = !string.Equals(existingRelaunchIcon, desiredRelaunchIcon, StringComparison.OrdinalIgnoreCase);

            // Live WM_GETICON check catches whenever Electron silently overwrites our HICON!
            var iconOverwritten = false;
            if (pair is not null)
            {
                SendMessageTimeout(hwnd, WM_GETICON, (IntPtr)ICON_BIG, IntPtr.Zero, SMTO_ABORTIFHUNG, 300, out var curBig);
                SendMessageTimeout(hwnd, WM_GETICON, (IntPtr)ICON_SMALL, IntPtr.Zero, SMTO_ABORTIFHUNG, 300, out var curSmall);
                iconOverwritten = (pair.Big != IntPtr.Zero && curBig != pair.Big) ||
                                  (pair.Small != IntPtr.Zero && curSmall != pair.Small);
            }

            if (forceRetag || aumidChanged || relaunchIconChanged || iconOverwritten)
            {
                // DisplayName is strictly the account name (no "ChatGPT · " prefix).
                ShellIntegration.SetWindowAppUserModelProperties(hwnd, aumid, relaunchCmd, displayName, iconPath);
                if (pair is not null)
                {
                    if (pair.Small != IntPtr.Zero)
                    {
                        SendMessageTimeout(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, pair.Small, SMTO_ABORTIFHUNG, 1000, out _);
                        SendMessageTimeout(hwnd, WM_SETICON, (IntPtr)ICON_SMALL2, pair.Small, SMTO_ABORTIFHUNG, 1000, out _);
                    }
                    if (pair.Big != IntPtr.Zero)
                        SendMessageTimeout(hwnd, WM_SETICON, (IntPtr)ICON_BIG, pair.Big, SMTO_ABORTIFHUNG, 1000, out _);
                }

                if (IsWindowVisible(hwnd))
                    ShellIntegration.RefreshTaskbarTab(hwnd);
            }

            ApplyWindowBorderColor(hwnd, accentColorHex, tintBorder);
            if (renameTitle)
                ApplyWindowTitle(hwnd, displayName);

            taggedAny = true;
        }
        return taggedAny;
    }

    public static string FormatAccountWindowTitle(string accountName, string? currentTitle)
    {
        var name = (accountName ?? string.Empty).Trim();
        var title = (currentTitle ?? string.Empty).Trim();
        if (name.Length == 0) return title;
        if (title.Length == 0 ||
            string.Equals(title, "ChatGPT", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(title, "Codex", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(title, name, StringComparison.OrdinalIgnoreCase))
        {
            return name;
        }

        if (title.StartsWith(name + " — ", StringComparison.OrdinalIgnoreCase) ||
            title.StartsWith(name + " · ", StringComparison.OrdinalIgnoreCase) ||
            title.StartsWith(name + " - ", StringComparison.OrdinalIgnoreCase))
        {
            return title;
        }

        // Strip trailing default product suffixes so the title stays crisp and account-first.
        string[] suffixes = { " — ChatGPT", " - ChatGPT", " — Codex", " - Codex" };
        foreach (var suffix in suffixes)
        {
            if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                title = title[..^suffix.Length].Trim();
        }
        if (title.Length == 0 || string.Equals(title, name, StringComparison.OrdinalIgnoreCase))
            return name;

        return $"{name} — {title}";
    }

    private static void ApplyWindowTitle(IntPtr hwnd, string accountName)
    {
        try
        {
            var len = GetWindowTextLength(hwnd);
            var sb = new StringBuilder(Math.Max(64, len + 2));
            GetWindowText(hwnd, sb, sb.Capacity);
            var current = sb.ToString();
            var desired = FormatAccountWindowTitle(accountName, current);
            if (!string.Equals(current, desired, StringComparison.Ordinal))
                SendMessageTimeout(hwnd, WM_SETTEXT, IntPtr.Zero, desired, SMTO_ABORTIFHUNG, 500, out _);
        }
        catch { }
    }

    private static void ApplyWindowBorderColor(IntPtr hwnd, string accentHex, bool enabled)
    {
        try
        {
            if (!enabled)
            {
                var def = DWMWA_COLOR_DEFAULT;
                _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref def, sizeof(int));
                return;
            }
            var c = ColorTranslator.FromHtml(accentHex);
            // COLORREF format: 0x00BBGGRR
            var colorRef = (c.B << 16) | (c.G << 8) | c.R;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));
        }
        catch { }
    }

    public void InvalidateProfileIcon(string profileId)
    {
        lock (_iconGate)
        {
            if (_iconCache.Remove(profileId, out var old))
            {
                // Defer DestroyIcon so no live HWND ever references a freed handle (avoids err=1402).
                _retiredIcons.Add(old);
            }
        }
    }

    private CachedIconPair? GetOrLoadIconPair(string profileId, string iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath) || !File.Exists(iconPath))
            return null;

        DateTime writeUtc;
        try { writeUtc = File.GetLastWriteTimeUtc(iconPath); }
        catch { writeUtc = DateTime.MinValue; }

        lock (_iconGate)
        {
            if (_iconCache.TryGetValue(profileId, out var existing) &&
                string.Equals(existing.IconPath, iconPath, StringComparison.OrdinalIgnoreCase) &&
                existing.LastWriteUtc == writeUtc)
            {
                return existing;
            }

            if (existing is not null)
            {
                _retiredIcons.Add(existing);
                _iconCache.Remove(profileId);
            }

            var smW = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
            var smH = Math.Max(16, GetSystemMetrics(SM_CYSMICON));
            var bgW = Math.Max(32, GetSystemMetrics(SM_CXICON));
            var bgH = Math.Max(32, GetSystemMetrics(SM_CYICON));

            var small = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, smW, smH, LR_LOADFROMFILE);
            var big = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, bgW, bgH, LR_LOADFROMFILE);
            if (small == IntPtr.Zero && big == IntPtr.Zero) return null;

            var created = new CachedIconPair(small, big, iconPath, writeUtc);
            _iconCache[profileId] = created;
            return created;
        }
    }

    private static void DestroyIconSafe(IntPtr hIcon)
    {
        if (hIcon != IntPtr.Zero)
        {
            try { DestroyIcon(hIcon); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_iconGate)
        {
            foreach (var pair in _iconCache.Values)
            {
                DestroyIconSafe(pair.Small);
                DestroyIconSafe(pair.Big);
            }
            foreach (var pair in _retiredIcons)
            {
                DestroyIconSafe(pair.Small);
                DestroyIconSafe(pair.Big);
            }
            _iconCache.Clear();
            _retiredIcons.Clear();
        }
    }

    private static List<IntPtr> GetTopLevelChromeWindows(int pid, bool visibleOnly)
    {
        var found = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var owner);
            if (owner != pid) return true;
            if (visibleOnly && !IsWindowVisible(h)) return true;
            var sb = new StringBuilder(128);
            GetClassName(h, sb, sb.Capacity);
            if (string.Equals(sb.ToString(), "Chrome_WidgetWin_1", StringComparison.Ordinal))
                found.Add(h);
            return true;
        }, IntPtr.Zero);
        return found;
    }
}

public sealed class ProfileProcessManager
{
    private readonly AppLayout _layout;
    private readonly ProfileService _profiles;
    private readonly IChatGptLauncher _launcher;
    private readonly IProcessInspector _inspector;
    private readonly IWindowController _windows;
    private readonly SwitcherLogger _logger;

    private sealed record CachedAuthEntry(DateTime WriteUtc, long Length, AccountDisplayInfo? Info);
    private sealed record CachedActivityEntry(DateTime CheckedUtc, int Sessions5h);

    private readonly Dictionary<string, string> _lastErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _startingIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, (string ProfileId, long IconVersion)> _taggedPids = new();
    private readonly Dictionary<string, long> _profileIconVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedAuthEntry> _authCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedActivityEntry> _activityCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _stateGate = new();

    public TimeSpan LaunchTimeout { get; set; } = TimeSpan.FromSeconds(20);
    public TimeSpan QuitTimeout { get; set; } = TimeSpan.FromSeconds(20);
    public TimeSpan OpenAllSpacing { get; set; } = TimeSpan.FromMilliseconds(1200);

    public ProfileProcessManager(
        AppLayout layout,
        ProfileService profiles,
        IChatGptLauncher launcher,
        IProcessInspector inspector,
        IWindowController windows,
        SwitcherLogger logger)
    {
        _layout = layout;
        _profiles = profiles;
        _launcher = launcher;
        _inspector = inspector;
        _windows = windows;
        _logger = logger;
    }

    public (MainInstanceState Main, IReadOnlyList<ProfileLiveSnapshot> Profiles, ProcessScanResult Scan) CaptureSnapshot(AppStateDocument state)
    {
        var scan = _inspector.Scan();
        var activePids = scan.Processes.Select(p => p.Pid).ToHashSet();
        lock (_stateGate)
        {
            foreach (var stalePid in _taggedPids.Keys.Where(pid => !activePids.Contains(pid)).ToList())
                _taggedPids.Remove(stalePid);
        }

        var mainProc = scan.Processes.FirstOrDefault(p => !p.IsHelper && !p.CommandLineUnreadable && p.IsMain(_layout.MainElectronDataCandidate));
        var mainDisplay = ReadDisplayInfoCached(_layout.MainCodexHome);
        var mainState = new MainInstanceState(mainProc is not null, mainProc?.Pid, mainDisplay, scan.InspectionIncomplete);

        var ordered = _profiles.GetOrderedProfiles(state.Profiles, state.Preferences, id => IsProfileRunning(scan, id));
        var rawSnapshots = new List<ProfileLiveSnapshot>(ordered.Count);

        foreach (var profile in ordered)
        {
            var electronNorm = PathGuard.NormalizePath(_layout.GetElectronData(profile.Id));
            var codexHome = _layout.GetCodexHome(profile.Id);
            var rootProc = scan.Processes.FirstOrDefault(p =>
                !p.IsHelper && !p.CommandLineUnreadable &&
                string.Equals(p.NormalizedUserDataDir, electronNorm, StringComparison.OrdinalIgnoreCase));
            var helperCount = scan.Processes.Count(p =>
                p.IsHelper && !p.CommandLineUnreadable &&
                string.Equals(p.NormalizedUserDataDir, electronNorm, StringComparison.OrdinalIgnoreCase));
            var workingSetBytes = scan.Processes
                .Where(p => !p.CommandLineUnreadable && string.Equals(p.NormalizedUserDataDir, electronNorm, StringComparison.OrdinalIgnoreCase))
                .Sum(p => p.WorkingSetBytes);
            var workingSetMb = (long)Math.Round(workingSetBytes / (1024.0 * 1024.0));
            var recentSessions = ReadRecentSessionsCached(codexHome);

            var displayInfo = ReadDisplayInfoCached(codexHome);
            ProfileRuntimeStatus status;
            string? lastErr;
            bool isStarting;
            lock (_stateGate)
            {
                _lastErrors.TryGetValue(profile.Id, out lastErr);
                isStarting = _startingIds.Contains(profile.Id);
            }

            if (rootProc is not null)
            {
                status = ProfileRuntimeStatus.Running;
                lock (_stateGate) { _lastErrors.Remove(profile.Id); }
                lastErr = null;
                TryTagWindowOnce(rootProc.Pid, profile, state.Preferences);
            }
            else if (isStarting)
            {
                status = ProfileRuntimeStatus.Starting;
            }
            else if (!string.IsNullOrEmpty(lastErr))
            {
                status = ProfileRuntimeStatus.LaunchError;
            }
            else if (displayInfo is null)
            {
                status = ProfileRuntimeStatus.AuthRequired;
            }
            else
            {
                status = ProfileRuntimeStatus.NotRunning;
            }

            rawSnapshots.Add(new ProfileLiveSnapshot(
                profile,
                status,
                rootProc?.Pid,
                helperCount,
                displayInfo,
                _layout.GetProfileRoot(profile.Id),
                codexHome,
                _layout.GetElectronData(profile.Id),
                _layout.GetProfileConfigDir(profile.Id),
                DuplicateWarning: null,
                lastErr,
                workingSetMb,
                recentSessions));
        }

        // Annotate duplicate signed-in account warnings without copying or exposing tokens.
        var finalSnapshots = new List<ProfileLiveSnapshot>(rawSnapshots.Count);
        for (var i = 0; i < rawSnapshots.Count; i++)
        {
            var cur = rawSnapshots[i];
            string? dup = null;
            var fp = cur.DisplayInfo?.IdentityFingerprintHash;
            if (!string.IsNullOrEmpty(fp))
            {
                if (fp == mainDisplay?.IdentityFingerprintHash)
                    dup = Loc.T("Тот же аккаунт, что и основной ChatGPT", "Same account as Main ChatGPT");
                else
                {
                    var earlier = rawSnapshots.Take(i).FirstOrDefault(s => s.DisplayInfo?.IdentityFingerprintHash == fp);
                    if (earlier is not null)
                        dup = Loc.T($"Тот же аккаунт, что и «{earlier.Profile.DisplayName}»", $"Same account as \"{earlier.Profile.DisplayName}\"");
                }
            }
            finalSnapshots.Add(dup is null ? cur : cur with { DuplicateWarning = dup });
        }

        return (mainState, finalSnapshots, scan);
    }

    public bool IsProfileRunning(string profileId, bool includeHelpers = false) =>
        IsProfileRunning(_inspector.Scan(), profileId, includeHelpers);

    private bool IsProfileRunning(ProcessScanResult scan, string profileId, bool includeHelpers = false)
    {
        var norm = PathGuard.NormalizePath(_layout.GetElectronData(profileId));
        return scan.Processes.Any(p =>
            (includeHelpers || !p.IsHelper) && !p.CommandLineUnreadable &&
            string.Equals(p.NormalizedUserDataDir, norm, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<int> OpenOrFocusProfileAsync(ProfileRecord profile, AppPreferences prefs, string? protocolUrl = null, CancellationToken ct = default)
    {
        PathGuard.ThrowIfInvalidProfileId(profile.Id);
        var scan = _inspector.Scan();
        if (scan.InspectionIncomplete)
            throw new SwitcherException(scan.Warning ?? Loc.T("Невозможно безопасно проверить запущенные процессы.", "Cannot safely inspect running processes."));

        var electronNorm = PathGuard.NormalizePath(_layout.GetElectronData(profile.Id));
        var existing = scan.Processes.FirstOrDefault(p =>
            !p.IsHelper && !p.CommandLineUnreadable &&
            string.Equals(p.NormalizedUserDataDir, electronNorm, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(protocolUrl))
            {
                // Forward --single-argument codex://... to the already-running instance via Chromium single-instance handoff.
                _launcher.LaunchIsolated(_layout.GetCodexHome(profile.Id), _layout.GetElectronData(profile.Id), prefs.DisableTelemetryEnv, protocolUrl);
                _windows.BringForward(existing.Pid);
                _logger.Info($"Forwarded protocol URL to running profile {profile.Id} (PID {existing.Pid})");
                return existing.Pid;
            }
            var brought = _windows.BringForward(existing.Pid);
            if (!brought)
            {
                // Window might be hidden to ChatGPT's tray icon; re-invoking with the same folders asks Chromium singleton to show it.
                _launcher.LaunchIsolated(_layout.GetCodexHome(profile.Id), _layout.GetElectronData(profile.Id), prefs.DisableTelemetryEnv);
            }
            _logger.Info($"Focused running profile {profile.Id} (PID {existing.Pid})");
            return existing.Pid;
        }

        lock (_stateGate)
        {
            _startingIds.Add(profile.Id);
            _lastErrors.Remove(profile.Id);
        }

        try
        {
            _profiles.EnsureProfileDirectories(profile.Id);
            var iconPath = EnsureBadgeIcon(profile);
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe) && exe.EndsWith("ChatGPTSwitcherQ.exe", StringComparison.OrdinalIgnoreCase))
            {
                try { ShellIntegration.SyncProfileStartMenuShortcut(_layout, profile, exe, iconPath); } catch { }
            }
            string? brandedExe = null;
            try
            {
                brandedExe = ProfileExecutableBuilder.EnsureProfileExecutable(_layout, _launcher.Installation, profile, iconPath, _logger);
            }
            catch (Exception ex)
            {
                _logger.Warn($"Could not prepare branded executable for {profile.Id}; falling back to direct ChatGPT.exe: {ex.Message}");
            }
            _launcher.LaunchIsolated(_layout.GetCodexHome(profile.Id), _layout.GetElectronData(profile.Id), prefs.DisableTelemetryEnv, protocolUrl, overrideExePath: brandedExe);

            var deadline = DateTime.UtcNow + LaunchTimeout;
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(250, ct).ConfigureAwait(false);
                var fresh = _inspector.Scan();
                var found = fresh.Processes.FirstOrDefault(p =>
                    !p.IsHelper && !p.CommandLineUnreadable &&
                    string.Equals(p.NormalizedUserDataDir, electronNorm, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                {
                    _profiles.MarkLaunched(profile.Id);
                    TryTagWindowOnce(found.Pid, profile, prefs);
                    _ = TagWindowWhenReadyAsync(found.Pid, profile, prefs, TimeSpan.FromSeconds(15));
                    return found.Pid;
                }
            }

            throw new SwitcherException(Loc.T(
                $"Профиль «{profile.DisplayName}» не появился в списке процессов за {(int)LaunchTimeout.TotalSeconds} с.",
                $"Profile \"{profile.DisplayName}\" did not appear in running processes within {(int)LaunchTimeout.TotalSeconds}s."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_stateGate) { _lastErrors[profile.Id] = ex.Message; }
            _logger.Error($"Launch error for {profile.Id}", ex);
            throw;
        }
        finally
        {
            lock (_stateGate) { _startingIds.Remove(profile.Id); }
        }
    }

    public async Task<bool> CloseProfileAsync(ProfileRecord profile, bool restoreExtensionIfNeeded, CancellationToken ct = default)
    {
        PathGuard.ThrowIfInvalidProfileId(profile.Id);
        var scan = _inspector.Scan();
        if (scan.InspectionIncomplete)
            throw new SwitcherException(scan.Warning ?? Loc.T("Проверка процессов неполная — закрытие заблокировано.", "Process inspection incomplete — close aborted."));

        var electronNorm = PathGuard.NormalizePath(_layout.GetElectronData(profile.Id));
        var root = scan.Processes.FirstOrDefault(p =>
            !p.IsHelper && !p.CommandLineUnreadable &&
            string.Equals(p.NormalizedUserDataDir, electronNorm, StringComparison.OrdinalIgnoreCase));

        if (root is null) return true;

        if (!_windows.GracefulQuit(root.Pid))
            return false;

        var deadline = DateTime.UtcNow + QuitTimeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(300, ct).ConfigureAwait(false);
            var fresh = _inspector.Scan();
            var remaining = fresh.Processes.Any(p =>
                p.Pid == root.Pid ||
                (!p.CommandLineUnreadable && string.Equals(p.NormalizedUserDataDir, electronNorm, StringComparison.OrdinalIgnoreCase)));
            if (!remaining)
            {
                lock (_stateGate) { _taggedPids.Remove(root.Pid); }
                _logger.Info($"Gracefully closed profile {profile.Id} (PID {root.Pid})");
                if (restoreExtensionIfNeeded)
                    BrowserExtensionGuard.TryRestoreMainOwner(_layout, _logger);
                return true;
            }
        }
        return false;
    }

    public async Task<bool> ForceCloseProfileAsync(ProfileRecord profile, bool restoreExtensionIfNeeded, CancellationToken ct = default)
    {
        PathGuard.ThrowIfInvalidProfileId(profile.Id);
        var scan = _inspector.Scan();
        if (scan.InspectionIncomplete)
            throw new SwitcherException(scan.Warning ?? Loc.T("Проверка процессов неполная — принудительное закрытие заблокировано.", "Process inspection incomplete — force-close aborted."));

        var electronNorm = PathGuard.NormalizePath(_layout.GetElectronData(profile.Id));
        // Strictly match only processes explicitly owned by this profile's --user-data-dir (NEVER Main).
        var targets = scan.Processes
            .Where(p => !p.CommandLineUnreadable && string.Equals(p.NormalizedUserDataDir, electronNorm, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Pid)
            .Distinct()
            .ToList();

        if (targets.Count == 0) return true;

        foreach (var pid in targets)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                proc.Kill(entireProcessTree: false);
            }
            catch (ArgumentException) { /* Already exited */ }
            catch (Exception ex)
            {
                _logger.Warn($"Could not force-terminate PID {pid} for {profile.Id}: {ex.Message}");
            }
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(200, ct).ConfigureAwait(false);
            var fresh = _inspector.Scan();
            var remaining = fresh.Processes.Any(p =>
                !p.CommandLineUnreadable && string.Equals(p.NormalizedUserDataDir, electronNorm, StringComparison.OrdinalIgnoreCase));
            if (!remaining)
            {
                lock (_stateGate)
                {
                    foreach (var pid in targets) _taggedPids.Remove(pid);
                }
                _logger.Warn($"Force-closed profile {profile.Id} ({targets.Count} process(es))");
                if (restoreExtensionIfNeeded)
                    BrowserExtensionGuard.TryRestoreMainOwner(_layout, _logger);
                return true;
            }
        }
        return false;
    }

    public async Task<int> RestartProfileAsync(ProfileRecord profile, AppPreferences prefs, CancellationToken ct = default)
    {
        var closed = await CloseProfileAsync(profile, restoreExtensionIfNeeded: false, ct).ConfigureAwait(false);
        if (!closed)
            throw new SwitcherException(Loc.T(
                $"Не удалось мягко закрыть «{profile.DisplayName}». Закройте окно вручную и попробуйте снова.",
                $"Could not gracefully close \"{profile.DisplayName}\". Close its window manually and retry."));
        await Task.Delay(400, ct).ConfigureAwait(false);
        return await OpenOrFocusProfileAsync(profile, prefs, protocolUrl: null, ct: ct).ConfigureAwait(false);
    }

    public void OpenOrFocusMain(string? protocolUrl = null)
    {
        var scan = _inspector.Scan();
        var main = scan.Processes.FirstOrDefault(p => !p.IsHelper && !p.CommandLineUnreadable && p.IsMain(_layout.MainElectronDataCandidate));
        if (main is not null && string.IsNullOrWhiteSpace(protocolUrl) && _windows.BringForward(main.Pid))
        {
            _logger.Info($"Focused Main ChatGPT (PID {main.Pid})");
            return;
        }
        _launcher.LaunchMain(protocolUrl);
        if (main is not null) _windows.BringForward(main.Pid);
    }

    public async Task<(int Opened, List<string> Errors)> OpenAllProfilesAsync(
        IReadOnlyList<ProfileRecord> profiles,
        AppPreferences prefs,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var opened = 0;
        var errors = new List<string>();
        foreach (var profile in profiles)
        {
            ct.ThrowIfCancellationRequested();
            onProgress?.Invoke(Loc.T($"Запуск «{profile.DisplayName}»…", $"Starting \"{profile.DisplayName}\"…"));
            try
            {
                await OpenOrFocusProfileAsync(profile, prefs, protocolUrl: null, ct: ct).ConfigureAwait(false);
                opened++;
            }
            catch (Exception ex)
            {
                errors.Add($"{profile.DisplayName}: {ex.Message}");
            }
            if (OpenAllSpacing > TimeSpan.Zero && profile != profiles[^1])
                await Task.Delay(OpenAllSpacing, ct).ConfigureAwait(false);
        }
        return (opened, errors);
    }

    public async Task<(int Closed, List<string> Stuck)> CloseAllManagedAsync(
        IReadOnlyList<ProfileRecord> profiles,
        bool restoreExtensionIfNeeded,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var closed = 0;
        var stuck = new List<string>();
        var scan = _inspector.Scan();
        if (scan.InspectionIncomplete)
            throw new SwitcherException(scan.Warning ?? Loc.T("Проверка процессов неполная.", "Process inspection incomplete."));

        foreach (var profile in profiles)
        {
            var norm = PathGuard.NormalizePath(_layout.GetElectronData(profile.Id));
            var running = scan.Processes.Any(p =>
                !p.IsHelper && !p.CommandLineUnreadable &&
                string.Equals(p.NormalizedUserDataDir, norm, StringComparison.OrdinalIgnoreCase));
            if (!running) continue;

            onProgress?.Invoke(Loc.T($"Закрытие «{profile.DisplayName}»…", $"Closing \"{profile.DisplayName}\"…"));
            try
            {
                var ok = await CloseProfileAsync(profile, restoreExtensionIfNeeded: false, ct).ConfigureAwait(false);
                if (ok) closed++;
                else stuck.Add(profile.DisplayName);
            }
            catch (Exception ex)
            {
                stuck.Add($"{profile.DisplayName} ({ex.Message})");
            }
        }
        if (restoreExtensionIfNeeded && closed > 0)
            BrowserExtensionGuard.TryRestoreMainOwner(_layout, _logger);
        return (closed, stuck);
    }

    public string EnsureBadgeIcon(ProfileRecord profile, bool forceRegenerate = false)
    {
        var configDir = _layout.GetProfileConfigDir(profile.Id);
        Directory.CreateDirectory(configDir);
        var metaPath = _layout.GetBadgeMetaPath(profile.Id);
        var installLocation = _launcher.Installation.InstallLocation;
        var hasGlyph = ProfileIconRenderer.ResolveOfficialGlyphPath(installLocation) is not null;

        string? customFullPath = null;
        string customSig = "none";
        if (!string.IsNullOrWhiteSpace(profile.CustomIconPath))
        {
            var candidate = Path.IsPathRooted(profile.CustomIconPath)
                ? profile.CustomIconPath
                : Path.Combine(configDir, profile.CustomIconPath);
            if (File.Exists(candidate))
            {
                customFullPath = candidate;
                try
                {
                    var fi = new FileInfo(candidate);
                    customSig = $"{fi.Name}:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
                }
                catch { customSig = candidate; }
            }
        }

        var spec = $"{profile.AccentColorHex}|{profile.DisplayName}|{profile.IconKey}|{profile.TaskbarIconStyle}|{customSig}|{hasGlyph}|v3";
        var hash = ProfileIconRenderer.ComputeShortHash(spec);
        var hashedIcoName = $"badge-{hash}.ico";
        var hashedPngName = $"badge-{hash}.png";
        var hashedIcoPath = Path.Combine(configDir, hashedIcoName);
        var hashedPngPath = Path.Combine(configDir, hashedPngName);
        var legacyIcoPath = _layout.GetBadgeIconPath(profile.Id);
        var legacyPngPath = _layout.GetBadgePngPath(profile.Id);

        if (!forceRegenerate && File.Exists(hashedIcoPath) && File.Exists(hashedPngPath) && File.Exists(metaPath))
        {
            try
            {
                var lines = File.ReadAllLines(metaPath);
                if (lines.Length >= 3 && string.Equals(lines[0], spec, StringComparison.Ordinal))
                    return hashedIcoPath;
            }
            catch { }
        }

        ProfileIconRenderer.SaveBadgeIcon(
            hashedIcoPath,
            hashedPngPath,
            profile.AccentColorHex,
            profile.DisplayName,
            installLocation,
            profile.IconKey,
            profile.TaskbarIconStyle,
            customFullPath);

        // Mirror to legacy badge.ico / badge.png for compatibility, while returning content-hashed path to bust Explorer cache!
        try { File.Copy(hashedIcoPath, legacyIcoPath, overwrite: true); } catch { }
        try { File.Copy(hashedPngPath, legacyPngPath, overwrite: true); } catch { }
        try { File.WriteAllText(metaPath, $"{spec}\n{hashedIcoName}\n{hashedPngName}"); } catch { }

        // Keep only the newest 2 hashed badge pairs so Windows Explorer doesn't hit a missing file mid-refresh.
        PruneOldHashedBadges(configDir, hashedIcoName, hashedPngName);
        return hashedIcoPath;
    }

    private static void PruneOldHashedBadges(string configDir, string keepIco, string keepPng)
    {
        try
        {
            var oldIcos = new DirectoryInfo(configDir)
                .GetFiles("badge-*.ico")
                .Where(f => !string.Equals(f.Name, keepIco, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(1);
            foreach (var f in oldIcos)
            {
                try { f.Delete(); } catch { }
            }
            var oldPngs = new DirectoryInfo(configDir)
                .GetFiles("badge-*.png")
                .Where(f => !string.Equals(f.Name, keepPng, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(1);
            foreach (var f in oldPngs)
            {
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }

    public void InvalidateWindowTag(string profileId)
    {
        _windows.InvalidateProfileIcon(profileId);
        lock (_stateGate)
        {
            _profileIconVersions.TryGetValue(profileId, out var ver);
            _profileIconVersions[profileId] = ver + 1;
        }
    }

    public async Task<bool> TagWindowWhenReadyAsync(int pid, ProfileRecord profile, AppPreferences prefs, TimeSpan maxWait, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + maxWait;
        var tagged = false;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (TryTagWindowOnce(pid, profile, prefs))
            {
                tagged = true;
                break;
            }
            try { await Task.Delay(150, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }

        if (!tagged) return false;

        // Follow-up reinforcement passes catch post-show icon resets performed by Electron after ShowWindow.
        int[] delaysMs = { 600, 1200 };
        foreach (var delay in delaysMs)
        {
            if (ct.IsCancellationRequested) break;
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            TryTagWindowOnce(pid, profile, prefs);
        }
        return true;
    }

    public bool IsProfileWindowForeground(string profileId)
    {
        try
        {
            var fgPid = _windows.GetForegroundProcessId();
            if (fgPid is null) return false;
            var scan = _inspector.Scan();
            var norm = PathGuard.NormalizePath(_layout.GetElectronData(profileId));
            return scan.Processes.Any(p =>
                p.Pid == fgPid.Value &&
                !p.CommandLineUnreadable &&
                string.Equals(p.NormalizedUserDataDir, norm, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    public void LaunchProfileTerminal(ProfileRecord profile)
    {
        PathGuard.ThrowIfInvalidProfileId(profile.Id);
        _profiles.EnsureProfileDirectories(profile.Id);
        var codexHome = _layout.GetCodexHome(profile.Id);
        var safeTitle = profile.DisplayName.Replace("'", "''");
        var psScript = $"$Host.UI.RawUI.WindowTitle = '{safeTitle}'; Write-Host 'Codex Profile: {safeTitle} ({profile.Id})' -ForegroundColor Cyan";

        var wtPath = Path.Combine(_layout.LocalAppData, "Microsoft", "WindowsApps", "wt.exe");
        ProcessStartInfo psi;
        if (File.Exists(wtPath))
        {
            psi = ChatGptLauncher.CreateCleanStartInfo(wtPath);
            psi.CreateNoWindow = false;
            psi.ArgumentList.Add("-w");
            psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("new-tab");
            psi.ArgumentList.Add("--title");
            psi.ArgumentList.Add(profile.DisplayName);
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add("powershell.exe");
            psi.ArgumentList.Add("-NoExit");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(psScript);
        }
        else
        {
            psi = ChatGptLauncher.CreateCleanStartInfo("powershell.exe");
            psi.CreateNoWindow = false;
            psi.ArgumentList.Add("-NoExit");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(psScript);
        }
        psi.Environment[AppConstants.EnvCodexHome] = codexHome;
        psi.Environment["CODEX_DISABLE_ANALYTICS"] = "1";
        psi.Environment["DO_NOT_TRACK"] = "1";

        using var _ = Process.Start(psi);
        _logger.Info($"Opened terminal for profile {profile.Id}");
    }

    private int ReadRecentSessionsCached(string codexHome)
    {
        lock (_stateGate)
        {
            if (_activityCache.TryGetValue(codexHome, out var cached) &&
                DateTime.UtcNow - cached.CheckedUtc < TimeSpan.FromSeconds(30))
            {
                return cached.Sessions5h;
            }
        }
        var count = ProfileService.CountRecentSessionFiles(codexHome, TimeSpan.FromHours(5));
        lock (_stateGate)
        {
            _activityCache[codexHome] = new CachedActivityEntry(DateTime.UtcNow, count);
        }
        return count;
    }

    public void ClearLastError(string profileId)
    {
        lock (_stateGate) { _lastErrors.Remove(profileId); }
    }

    private AccountDisplayInfo? ReadDisplayInfoCached(string codexHome)
    {
        var authPath = Path.Combine(codexHome, "auth.json");
        if (!File.Exists(authPath))
        {
            lock (_stateGate) { _authCache.Remove(codexHome); }
            return null;
        }
        try
        {
            var fi = new FileInfo(authPath);
            var writeUtc = fi.LastWriteTimeUtc;
            var len = fi.Length;
            lock (_stateGate)
            {
                if (_authCache.TryGetValue(codexHome, out var cached) &&
                    cached.WriteUtc == writeUtc && cached.Length == len)
                {
                    return cached.Info;
                }
            }
            var fresh = AuthClaimsReader.ReadDisplayInfo(codexHome);
            lock (_stateGate)
            {
                _authCache[codexHome] = new CachedAuthEntry(writeUtc, len, fresh);
            }
            return fresh;
        }
        catch
        {
            return AuthClaimsReader.ReadDisplayInfo(codexHome);
        }
    }

    private bool TryTagWindowOnce(int pid, ProfileRecord profile, AppPreferences prefs, bool forceRetag = false)
    {
        long currentVersion;
        bool alreadyTagged;
        lock (_stateGate)
        {
            _profileIconVersions.TryGetValue(profile.Id, out currentVersion);
            alreadyTagged = _taggedPids.TryGetValue(pid, out var existing) &&
                            string.Equals(existing.ProfileId, profile.Id, StringComparison.OrdinalIgnoreCase) &&
                            existing.IconVersion == currentVersion;
        }
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return false;
            var ico = EnsureBadgeIcon(profile);
            var needForce = forceRetag || (!alreadyTagged && currentVersion > 0);
            var tagged = _windows.TagWindowForProfile(
                pid,
                profile.Id,
                profile.DisplayName,
                ico,
                exePath,
                profile.AccentColorHex,
                prefs.TintProfileWindowBorder,
                prefs.RenameProfileWindowTitle,
                forceRetag: needForce);
            if (tagged)
            {
                lock (_stateGate)
                {
                    _taggedPids[pid] = (profile.Id, currentVersion);
                }
            }
            return tagged;
        }
        catch
        {
            return false;
        }
    }
}

public static class ProfileIconRenderer
{
    private static readonly int[] Sizes = { 16, 24, 32, 48, 64, 128, 256 };
    private const string OfficialGlyphRelative = @"assets\Square44x44Logo.targetsize-256_altform-unplated.png";

    public static string ComputeShortHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input ?? string.Empty));
        return Convert.ToHexStringLower(bytes)[..8];
    }

    public static string? ResolveOfficialGlyphPath(string? chatGptInstallLocation)
    {
        if (string.IsNullOrWhiteSpace(chatGptInstallLocation)) return null;
        var candidate = Path.Combine(chatGptInstallLocation, OfficialGlyphRelative);
        return File.Exists(candidate) ? candidate : null;
    }

    public static void SaveBadgeIcon(string destinationPath, string accentHex, string displayName) =>
        SaveBadgeIcon(destinationPath, pngDestinationPath: null, accentHex, displayName, chatGptInstallLocation: null);

    public static void SaveBadgeIcon(
        string icoDestinationPath,
        string? pngDestinationPath,
        string accentHex,
        string displayName,
        string? chatGptInstallLocation = null,
        string iconKey = "sparkles",
        ProfileIconStyle style = ProfileIconStyle.ProfileSymbol,
        string? customImagePath = null)
    {
        Color bg;
        try { bg = ColorTranslator.FromHtml(accentHex); }
        catch { bg = Color.FromArgb(255, 138, 91); }

        var initials = ExtractInitials(displayName);
        var glyphPath = ResolveOfficialGlyphPath(chatGptInstallLocation);

        using var master = RenderMaster(256, bg, initials, glyphPath, iconKey, style, customImagePath);

        var pngs = new List<byte[]>(Sizes.Length);
        foreach (var size in Sizes)
        {
            using var resized = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                g.DrawImage(master, 0, 0, size, size);
            }
            using var ms = new MemoryStream();
            resized.Save(ms, ImageFormat.Png);
            pngs.Add(ms.ToArray());
        }

        var icoTmp = icoDestinationPath + $".{Guid.NewGuid():N}.tmp";
        using (var fs = new FileStream(icoTmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)Sizes.Length);
            var offset = 6 + 16 * Sizes.Length;
            for (var i = 0; i < Sizes.Length; i++)
            {
                var sz = Sizes[i];
                bw.Write((byte)(sz >= 256 ? 0 : sz));
                bw.Write((byte)(sz >= 256 ? 0 : sz));
                bw.Write((byte)0);
                bw.Write((byte)0);
                bw.Write((ushort)1);
                bw.Write((ushort)32);
                bw.Write(pngs[i].Length);
                bw.Write(offset);
                offset += pngs[i].Length;
            }
            foreach (var data in pngs) bw.Write(data);
        }
        File.Move(icoTmp, icoDestinationPath, overwrite: true);

        if (!string.IsNullOrWhiteSpace(pngDestinationPath))
        {
            using var notifBmp = new Bitmap(96, 96, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(notifBmp))
            {
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                g.DrawImage(master, 0, 0, 96, 96);
            }
            var pngTmp = pngDestinationPath + $".{Guid.NewGuid():N}.tmp";
            notifBmp.Save(pngTmp, ImageFormat.Png);
            File.Move(pngTmp, pngDestinationPath, overwrite: true);
        }
    }

    public static Bitmap RenderPreviewBitmap(
        int size,
        string accentHex,
        string displayName,
        string? chatGptInstallLocation,
        string iconKey,
        ProfileIconStyle style,
        string? customImagePath)
    {
        Color bg;
        try { bg = ColorTranslator.FromHtml(accentHex); }
        catch { bg = Color.FromArgb(255, 138, 91); }
        return RenderMaster(size, bg, ExtractInitials(displayName), ResolveOfficialGlyphPath(chatGptInstallLocation), iconKey, style, customImagePath);
    }

    public static string ExtractInitials(string name)
    {
        var words = (name ?? string.Empty).Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2) return $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[1][0])}";
        if (words.Length == 1 && words[0].Length >= 1) return words[0][..1].ToUpperInvariant();
        return "Q";
    }

    private static Bitmap RenderMaster(
        int size,
        Color accent,
        string initials,
        string? glyphPath,
        string iconKey,
        ProfileIconStyle style,
        string? customImagePath)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        var pad = size * 0.055f;
        var rectSize = size - pad * 2;
        var radius = rectSize * 0.27f;
        using var path = RoundedRect(pad, pad, rectSize, rectSize, radius);

        if (style == ProfileIconStyle.CustomImage && !string.IsNullOrWhiteSpace(customImagePath) && File.Exists(customImagePath))
        {
            if (TryDrawCustomImage(g, path, customImagePath, size, pad, rectSize))
            {
                using var customRim = new Pen(Color.FromArgb(145, 255, 255, 255), size * 0.02f);
                g.DrawPath(customRim, path);
                return bmp;
            }
        }

        // Rich sunset-tinted rounded gradient tile
        using var grad = new LinearGradientBrush(
            new PointF(pad, pad),
            new PointF(pad + rectSize, pad + rectSize),
            ControlPaint.Light(accent, 0.22f),
            ControlPaint.Dark(accent, 0.25f));
        g.FillPath(grad, path);

        // Soft glossy specular top sheen
        using (var sheenPath = RoundedRect(pad + size * 0.02f, pad + size * 0.02f, rectSize - size * 0.04f, rectSize * 0.48f, radius * 0.85f))
        using (var sheen = new LinearGradientBrush(
            new PointF(0, pad),
            new PointF(0, pad + rectSize * 0.49f),
            Color.FromArgb(68, 255, 255, 255),
            Color.FromArgb(0, 255, 255, 255)))
        {
            sheen.WrapMode = WrapMode.TileFlipX;
            g.FillPath(sheen, sheenPath);
        }

        using var rim = new Pen(Color.FromArgb(170, 255, 255, 255), size * 0.025f);
        g.DrawPath(rim, path);

        if (style == ProfileIconStyle.ChatGptBadge)
        {
            var drewGlyph = false;
            if (!string.IsNullOrWhiteSpace(glyphPath) && File.Exists(glyphPath))
            {
                try
                {
                    using var glyph = Image.FromFile(glyphPath);
                    var gPad = size * 0.14f;
                    g.DrawImage(glyph, new RectangleF(gPad, gPad, size - gPad * 2, size - gPad * 2));
                    drewGlyph = true;
                }
                catch { drewGlyph = false; }
            }
            if (drewGlyph)
            {
                var pillSize = size * 0.36f;
                var px = size - pillSize - size * 0.04f;
                var py = size - pillSize - size * 0.04f;
                using var pillBg = new SolidBrush(Color.FromArgb(235, 18, 15, 28));
                using var pillBorder = new Pen(Color.FromArgb(230, 255, 255, 255), size * 0.02f);
                g.FillEllipse(pillBg, px, py, pillSize, pillSize);
                g.DrawEllipse(pillBorder, px, py, pillSize, pillSize);

                var fSize = initials.Length == 1 ? pillSize * 0.56f : pillSize * 0.44f;
                using var font = new Font("Segoe UI", fSize, FontStyle.Bold, GraphicsUnit.Pixel);
                using var textBrush = new SolidBrush(Color.White);
                using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(initials, font, textBrush, new RectangleF(px, py + size * 0.008f, pillSize, pillSize), sf);
                return bmp;
            }
        }

        // Default: ProfileSymbol — draw bold, unmistakable vector symbol unique to this profile!
        try
        {
            DrawProfileSymbol(g, iconKey, size);
        }
        catch
        {
            var fontSize = initials.Length == 1 ? size * 0.48f : size * 0.36f;
            using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.White);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(initials, font, textBrush, new RectangleF(0, 0, size, size), sf);
        }

        return bmp;
    }

    private static bool TryDrawCustomImage(Graphics g, GraphicsPath clipPath, string filePath, int size, float pad, float rectSize)
    {
        try
        {
            var ext = Path.GetExtension(filePath);
            using Bitmap src = string.Equals(ext, ".ico", StringComparison.OrdinalIgnoreCase)
                ? LoadBestIcoBitmap(filePath, size)
                : new Bitmap(filePath);

            var state = g.Save();
            g.SetClip(clipPath);
            // Aspect-fill centered crop
            var scale = Math.Max(rectSize / src.Width, rectSize / src.Height);
            var w = src.Width * scale;
            var h = src.Height * scale;
            var x = pad + (rectSize - w) / 2f;
            var y = pad + (rectSize - h) / 2f;
            g.DrawImage(src, new RectangleF(x, y, w, h));
            g.Restore(state);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Bitmap LoadBestIcoBitmap(string icoPath, int size)
    {
        using var ico = new Icon(icoPath, new Size(size, size));
        return ico.ToBitmap();
    }

    private static void DrawProfileSymbol(Graphics g, string iconKey, int size)
    {
        var key = (iconKey ?? "sparkles").ToLowerInvariant();
        // Coordinate space: 0..100 scaled cleanly to inner canvas so strokes look razor-sharp at 16–256px.
        var state = g.Save();
        var margin = size * 0.19f;
        var scale = (size - margin * 2) / 100f;

        void RenderPass(Brush fill, Pen pen)
        {
            switch (key)
            {
                case "briefcase":
                    using (var body = RoundedRect(10, 32, 80, 56, 10))
                    {
                        g.DrawPath(pen, body);
                        using var handle = new GraphicsPath();
                        handle.AddArc(34, 14, 32, 26, 180, 180);
                        g.DrawPath(pen, handle);
                        g.DrawLine(pen, 10, 58, 90, 58);
                        g.FillEllipse(fill, 44, 52, 12, 12);
                    }
                    break;

                case "user":
                    g.FillEllipse(fill, 30, 12, 40, 40);
                    using (var shoulders = new GraphicsPath())
                    {
                        shoulders.AddArc(12, 58, 76, 68, 180, 180);
                        shoulders.CloseFigure();
                        g.FillPath(fill, shoulders);
                    }
                    break;

                case "code":
                    g.DrawLines(pen, new PointF[] { new(32, 28), new(10, 50), new(32, 72) });
                    g.DrawLines(pen, new PointF[] { new(68, 28), new(90, 50), new(68, 72) });
                    g.DrawLine(pen, 58, 18, 42, 82);
                    break;

                case "rocket":
                    using (var hull = new GraphicsPath())
                    {
                        hull.StartFigure();
                        hull.AddBezier(50, 6, 68, 20, 72, 46, 68, 70);
                        hull.AddLine(68, 70, 32, 70);
                        hull.AddBezier(32, 70, 28, 46, 32, 20, 50, 6);
                        hull.CloseFigure();
                        // Subtract circular porthole window
                        hull.AddEllipse(40, 30, 20, 20);
                        hull.FillMode = FillMode.Alternate;
                        g.FillPath(fill, hull);
                    }
                    using (var leftFin = new GraphicsPath())
                    {
                        leftFin.AddPolygon(new PointF[] { new(32, 50), new(12, 72), new(32, 70) });
                        g.FillPath(fill, leftFin);
                    }
                    using (var rightFin = new GraphicsPath())
                    {
                        rightFin.AddPolygon(new PointF[] { new(68, 50), new(88, 72), new(68, 70) });
                        g.FillPath(fill, rightFin);
                    }
                    using (var exhaust = new GraphicsPath())
                    {
                        exhaust.AddPolygon(new PointF[] { new(41, 74), new(59, 74), new(50, 94) });
                        g.FillPath(fill, exhaust);
                    }
                    break;

                case "shield":
                    using (var sh = new GraphicsPath())
                    {
                        sh.AddPolygon(new PointF[]
                        {
                            new(50, 8), new(86, 22), new(84, 54),
                            new(50, 92), new(16, 54), new(14, 22)
                        });
                        g.DrawPath(pen, sh);
                    }
                    g.DrawLines(pen, new PointF[] { new(34, 50), new(46, 62), new(68, 38) });
                    break;

                case "globe":
                    g.DrawEllipse(pen, 10, 10, 80, 80);
                    g.DrawEllipse(pen, 30, 10, 40, 80);
                    g.DrawLine(pen, 10, 50, 90, 50);
                    g.DrawLine(pen, 17, 30, 83, 30);
                    g.DrawLine(pen, 17, 70, 83, 70);
                    break;

                case "layers":
                    using (var l1 = new GraphicsPath())
                    {
                        l1.AddPolygon(new PointF[] { new(50, 12), new(90, 32), new(50, 52), new(10, 32) });
                        g.FillPath(fill, l1);
                    }
                    g.DrawLines(pen, new PointF[] { new(12, 52), new(50, 72), new(88, 52) });
                    g.DrawLines(pen, new PointF[] { new(12, 72), new(50, 92), new(88, 72) });
                    break;

                case "flame":
                    using (var fl = new GraphicsPath())
                    {
                        fl.FillMode = FillMode.Alternate;
                        // Outer flame silhouette
                        fl.StartFigure();
                        fl.AddBezier(50, 6, 62, 24, 86, 40, 84, 62);
                        fl.AddBezier(84, 62, 82, 84, 68, 94, 50, 94);
                        fl.AddBezier(50, 94, 32, 94, 18, 84, 16, 62);
                        fl.AddBezier(16, 62, 14, 42, 34, 30, 36, 18);
                        fl.AddBezier(36, 18, 40, 28, 46, 30, 50, 6);
                        fl.CloseFigure();
                        // Inner cutout so it reads unmistakably as a flame at small taskbar sizes
                        fl.StartFigure();
                        fl.AddBezier(50, 48, 60, 58, 65, 67, 63, 76);
                        fl.AddBezier(63, 76, 61, 84, 56, 87, 50, 87);
                        fl.AddBezier(50, 87, 44, 87, 39, 84, 37, 76);
                        fl.AddBezier(37, 76, 35, 67, 40, 58, 50, 48);
                        fl.CloseFigure();
                        g.FillPath(fill, fl);
                    }
                    break;

                case "star":
                    using (var st = new GraphicsPath())
                    {
                        var pts = new PointF[10];
                        for (var i = 0; i < 10; i++)
                        {
                            var angle = -Math.PI / 2 + i * Math.PI / 5;
                            var r = (i % 2 == 0) ? 45f : 20f;
                            pts[i] = new PointF(50 + (float)(Math.Cos(angle) * r), 52 + (float)(Math.Sin(angle) * r));
                        }
                        st.AddPolygon(pts);
                        g.FillPath(fill, st);
                    }
                    break;

                case "terminal":
                    using (var box = RoundedRect(8, 16, 84, 68, 12))
                        g.DrawPath(pen, box);
                    g.DrawLines(pen, new PointF[] { new(24, 38), new(42, 52), new(24, 66) });
                    g.DrawLine(pen, 50, 66, 74, 66);
                    break;

                case "bot":
                    g.DrawLine(pen, 50, 10, 50, 26);
                    g.FillEllipse(fill, 42, 4, 16, 16);
                    using (var head = RoundedRect(14, 28, 72, 56, 16))
                        g.DrawPath(pen, head);
                    g.FillEllipse(fill, 29, 46, 14, 14);
                    g.FillEllipse(fill, 57, 46, 14, 14);
                    g.DrawLine(pen, 34, 70, 66, 70);
                    break;

                default: // sparkles
                    using (var sp = new GraphicsPath())
                    {
                        sp.AddPolygon(new PointF[]
                        {
                            new(50, 6), new(62, 38), new(94, 50), new(62, 62),
                            new(50, 94), new(38, 62), new(6, 50), new(38, 38)
                        });
                        g.FillPath(fill, sp);
                    }
                    break;
            }
        }

        // Subtle dark drop shadow pass
        g.TranslateTransform(margin, margin + size * 0.025f);
        g.ScaleTransform(scale, scale);
        using (var shadowBrush = new SolidBrush(Color.FromArgb(65, 10, 8, 18)))
        using (var shadowPen = new Pen(Color.FromArgb(65, 10, 8, 18), 10.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            RenderPass(shadowBrush, shadowPen);
        }
        g.Restore(state);

        // Crisp pure-white foreground symbol pass
        state = g.Save();
        g.TranslateTransform(margin, margin);
        g.ScaleTransform(scale, scale);
        using (var whiteBrush = new SolidBrush(Color.FromArgb(250, 255, 255, 255)))
        using (var whitePen = new Pen(Color.FromArgb(250, 255, 255, 255), 10.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            RenderPass(whiteBrush, whitePen);
        }
        g.Restore(state);
    }

    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var d = r * 2;
        var p = new GraphicsPath();
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

public static class ShellIntegration
{
    private static readonly Guid AppUserModelFmt = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private const uint PropRelaunchCommand = 2;
    private const uint PropRelaunchIconResource = 3;
    private const uint PropRelaunchDisplayName = 4;
    private const uint PropAppUserModelId = 5;
    private const ushort VT_LPWSTR = 31;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
        public PropertyKey(Guid fmt, uint id) { FormatId = fmt; PropertyId = id; }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Value;
        [FieldOffset(16)] public IntPtr Reserved;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, IntPtr pfd, uint flags);
        void GetIDList(out IntPtr pidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int cmd);
        void SetShowCmd(int cmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid classId);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string file, bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string file);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
    }

    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    private class TaskbarList { }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

    public static void SetCurrentProcessAppUserModelId(string aumid) =>
        _ = SetCurrentProcessExplicitAppUserModelID(aumid);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    private const int SHCNE_UPDATEITEM = 0x00002000;
    private const uint SHCNF_PATHW = 0x0005;

    public static string? GetWindowAppUserModelId(IntPtr hwnd) => GetWindowStringProp(hwnd, PropAppUserModelId);
    public static string? GetWindowRelaunchIcon(IntPtr hwnd) => GetWindowStringProp(hwnd, PropRelaunchIconResource);

    private static string? GetWindowStringProp(IntPtr hwnd, uint propId)
    {
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0) return null;
            try
            {
                var key = new PropertyKey(AppUserModelFmt, propId);
                if (store.GetValue(ref key, out var pv) != 0) return null;
                try
                {
                    return pv.Type == VT_LPWSTR && pv.Value != IntPtr.Zero
                        ? Marshal.PtrToStringUni(pv.Value)
                        : null;
                }
                finally
                {
                    PropVariantClear(ref pv);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(store);
            }
        }
        catch
        {
            return null;
        }
    }

    public static void SetWindowAppUserModelProperties(IntPtr hwnd, string aumid, string relaunchCmd, string displayName, string iconPath)
    {
        var iid = typeof(IPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(hwnd, ref iid, out var store));
        try
        {
            SetStringProp(store, PropRelaunchCommand, relaunchCmd);
            SetStringProp(store, PropRelaunchIconResource, $"{iconPath},0");
            SetStringProp(store, PropRelaunchDisplayName, displayName);
            SetStringProp(store, PropAppUserModelId, aumid);
            _ = store.Commit();
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    public static void RefreshTaskbarTab(IntPtr hwnd)
    {
        var tb = (ITaskbarList)new TaskbarList();
        try
        {
            tb.HrInit();
            tb.DeleteTab(hwnd);
            Thread.Sleep(40);
            tb.AddTab(hwnd);
            if (GetForegroundWindow() == hwnd)
                tb.ActivateTab(hwnd);
        }
        finally
        {
            Marshal.ReleaseComObject(tb);
        }
    }

    public static void TagWindowAppUserModel(IntPtr hwnd, string aumid, string relaunchCmd, string displayName, string iconPath)
    {
        SetWindowAppUserModelProperties(hwnd, aumid, relaunchCmd, displayName, iconPath);
        RefreshTaskbarTab(hwnd);
    }

    public static string CreateShortcut(string lnkPath, string targetExe, string arguments, string description, string iconPath, string aumid)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lnkPath)!);
        var link = new ShellLink();
        try
        {
            var sl = (IShellLinkW)link;
            sl.SetPath(targetExe);
            sl.SetArguments(arguments);
            sl.SetDescription(description);
            sl.SetWorkingDirectory(Path.GetDirectoryName(targetExe) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            if (File.Exists(iconPath)) sl.SetIconLocation(iconPath, 0);

            var store = (IPropertyStore)link;
            SetStringProp(store, PropAppUserModelId, aumid);
            Marshal.ThrowExceptionForHR(store.Commit());

            ((IPersistFile)link).Save(lnkPath, true);
        }
        finally
        {
            Marshal.ReleaseComObject(link);
        }
        try { SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, lnkPath, IntPtr.Zero); } catch { }
        return lnkPath;
    }

    public static string? GetShortcutAppUserModelId(string lnkPath)
    {
        if (!File.Exists(lnkPath)) return null;
        try
        {
            var link = new ShellLink();
            try
            {
                ((IPersistFile)link).Load(lnkPath, 0); // STGM_READ
                var store = (IPropertyStore)link;
                var key = new PropertyKey(AppUserModelFmt, PropAppUserModelId);
                if (store.GetValue(ref key, out var pv) != 0) return null;
                try
                {
                    return pv.Type == VT_LPWSTR && pv.Value != IntPtr.Zero
                        ? Marshal.PtrToStringUni(pv.Value)
                        : null;
                }
                finally
                {
                    PropVariantClear(ref pv);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(link);
            }
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeShortcutBaseName(ProfileRecord profile)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var safeName = string.Concat(profile.DisplayName.Select(ch => invalid.Contains(ch) ? '-' : ch)).Trim();
        return string.IsNullOrEmpty(safeName) ? profile.Id : safeName;
    }

    private static void RemoveShortcutsForProfileInDir(string directory, string profileId, string? keepExactPath = null)
    {
        if (!Directory.Exists(directory)) return;
        var targetAumid = AppConstants.AppUserModelPrefix + profileId;
        foreach (var file in Directory.GetFiles(directory, "*.lnk"))
        {
            if (keepExactPath is not null && string.Equals(file, keepExactPath, StringComparison.OrdinalIgnoreCase))
                continue;
            var matchesLegacy = file.EndsWith($"({profileId}).lnk", StringComparison.OrdinalIgnoreCase);
            var matchesAumid = !matchesLegacy && string.Equals(GetShortcutAppUserModelId(file), targetAumid, StringComparison.OrdinalIgnoreCase);
            if (matchesLegacy || matchesAumid)
            {
                try { File.Delete(file); } catch { }
            }
        }
    }

    public static string GetProfileShortcutPath(AppLayout layout, ProfileRecord profile) =>
        Path.Combine(layout.DesktopDirectory, $"{SanitizeShortcutBaseName(profile)}.lnk");

    public static string GetProfileStartMenuShortcutPath(AppLayout layout, ProfileRecord profile) =>
        Path.Combine(layout.StartMenuProgramsDirectory, $"{SanitizeShortcutBaseName(profile)}.lnk");

    public static void SyncProfileStartMenuShortcut(AppLayout layout, ProfileRecord profile, string exePath, string iconPath)
    {
        Directory.CreateDirectory(layout.StartMenuProgramsDirectory);
        var targetPath = GetProfileStartMenuShortcutPath(layout, profile);
        RemoveShortcutsForProfileInDir(layout.StartMenuProgramsDirectory, profile.Id, keepExactPath: targetPath);
        CreateShortcut(
            targetPath,
            exePath,
            $"--launch {profile.Id}",
            profile.DisplayName,
            iconPath,
            AppConstants.AppUserModelPrefix + profile.Id);
    }

    public static void MigrateDesktopShortcutsIfPresent(AppLayout layout, ProfileRecord profile, string exePath, string iconPath)
    {
        if (!Directory.Exists(layout.DesktopDirectory)) return;
        var targetAumid = AppConstants.AppUserModelPrefix + profile.Id;
        var exists = Directory.GetFiles(layout.DesktopDirectory, "*.lnk").Any(file =>
            file.EndsWith($"({profile.Id}).lnk", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(GetShortcutAppUserModelId(file), targetAumid, StringComparison.OrdinalIgnoreCase));
        if (!exists) return;

        var targetPath = GetProfileShortcutPath(layout, profile);
        RemoveShortcutsForProfileInDir(layout.DesktopDirectory, profile.Id, keepExactPath: targetPath);
        CreateShortcut(targetPath, exePath, $"--launch {profile.Id}", profile.DisplayName, iconPath, targetAumid);
    }

    public static void RemoveProfileStartMenuShortcuts(AppLayout layout, string profileId) =>
        RemoveShortcutsForProfileInDir(layout.StartMenuProgramsDirectory, profileId);

    public static void RemoveAllStartMenuShortcuts(AppLayout layout)
    {
        if (!Directory.Exists(layout.StartMenuProgramsDirectory)) return;
        try { Directory.Delete(layout.StartMenuProgramsDirectory, recursive: true); } catch { }
    }

    public static string GetStartupShortcutPath(AppLayout layout) =>
        Path.Combine(layout.StartupDirectory, "ChatGPT Switcher Q.lnk");

    public static void RemoveProfileShortcuts(AppLayout layout, string profileId) =>
        RemoveShortcutsForProfileInDir(layout.DesktopDirectory, profileId);

    public static void SetAutoStart(AppLayout layout, bool enabled, string exePath)
    {
        var lnk = GetStartupShortcutPath(layout);
        if (enabled)
        {
            CreateShortcut(lnk, exePath, "--tray", "ChatGPT Switcher Q", exePath, AppConstants.LauncherAppUserModelId);
        }
        else if (File.Exists(lnk))
        {
            File.Delete(lnk);
        }
    }

    public static bool IsAutoStartEnabled(AppLayout layout) =>
        File.Exists(GetStartupShortcutPath(layout));

    private static void SetStringProp(IPropertyStore store, uint propId, string text)
    {
        var key = new PropertyKey(AppUserModelFmt, propId);
        var pv = new PropVariant { Type = VT_LPWSTR, Value = Marshal.StringToCoTaskMemUni(text) };
        try
        {
            var hr = store.SetValue(ref key, ref pv);
            Marshal.ThrowExceptionForHR(hr);
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }
}
