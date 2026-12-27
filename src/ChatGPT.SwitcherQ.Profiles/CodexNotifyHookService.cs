using System.Text;
using System.Text.Json;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Security;
using ChatGPT.SwitcherQ.Storage;

namespace ChatGPT.SwitcherQ.Profiles;

/// <summary>
/// Manages per-profile top-level `notify = [...]` hooks inside `&lt;CODEX_HOME&gt;\config.toml`
/// (always UTF-8 without BOM). Chains any pre-existing notify command (such as OpenAI's
/// `codex-computer-use.exe turn-ended`) through `notify-chain.json` so existing features keep working.
/// </summary>
public sealed class CodexNotifyHookService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly AppLayout _layout;
    private readonly SwitcherLogger _logger;

    public CodexNotifyHookService(AppLayout layout, SwitcherLogger logger)
    {
        _layout = layout;
        _logger = logger;
    }

    public bool EnsureNotifyHook(string profileId, string launcherExePath, bool enabled)
    {
        PathGuard.AssertSafeProfileDirectory(_layout, profileId);
        if (string.IsNullOrWhiteSpace(launcherExePath)) return false;

        var codexHome = _layout.GetCodexHome(profileId);
        var configDir = _layout.GetProfileConfigDir(profileId);
        Directory.CreateDirectory(codexHome);
        Directory.CreateDirectory(configDir);
        ProfileService.SeedConfigTomlIfMissing(codexHome);

        var configPath = Path.Combine(codexHome, "config.toml");
        var chainPath = _layout.GetNotifyChainPath(profileId);
        var rawText = File.Exists(configPath) ? File.ReadAllText(configPath, Encoding.UTF8) : string.Empty;
        var normalized = rawText.Replace("\r\n", "\n").Replace("\r", "\n");
        var lines = normalized.Length == 0 ? new List<string>() : normalized.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);

        var (startIdx, endIdx, existingArgs) = FindTopLevelNotify(lines);
        var desiredArgs = new[] { launcherExePath, "--notify", profileId };

        if (enabled)
        {
            // Self-heal any previously poisoned notify-chain.json (e.g. containing --previous-notify pointing back to Switcher Q).
            var existingChain = ReadChainedCommand(profileId);
            if (existingArgs is not null &&
                existingArgs.Length == 3 &&
                string.Equals(existingArgs[0], desiredArgs[0], StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existingArgs[1], desiredArgs[1], StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existingArgs[2], desiredArgs[2], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Preserve any non-Switcher existing notify command (e.g. codex-computer-use.exe turn-ended),
            // stripping any recursive --previous-notify wrapper injected by OpenAI.Codex / codex-computer-use.exe.
            if (existingArgs is not null && existingArgs.Length > 0 && !IsSwitcherExecutable(existingArgs[0]))
            {
                var sanitized = SanitizeChainedCommand(existingArgs, out var modified);
                if (sanitized is not null && sanitized.Length > 0)
                {
                    SaveChainedCommand(chainPath, sanitized);
                    _logger.Info(modified
                        ? $"Chained sanitized notify command for {profileId} (stripped recursive --previous-notify): {Path.GetFileName(sanitized[0])}"
                        : $"Chained existing notify command for {profileId}: {Path.GetFileName(sanitized[0])}");
                }
                else if (existingChain is null && File.Exists(chainPath))
                {
                    try { File.Delete(chainPath); } catch { }
                }
            }

            var newLine = FormatNotifyLine(desiredArgs);
            if (startIdx >= 0 && endIdx >= startIdx)
            {
                lines.RemoveRange(startIdx, endIdx - startIdx + 1);
                lines.Insert(startIdx, newLine);
            }
            else
            {
                var insertAt = FindPreferredInsertIndex(lines);
                lines.Insert(insertAt, newLine);
            }

            WriteAtomicNoBom(configPath, string.Join("\n", lines) + "\n");
            _logger.Info($"Enabled custom notify hook for {profileId}");
            return true;
        }
        else
        {
            if (existingArgs is null || existingArgs.Length == 0 || !IsSwitcherExecutable(existingArgs[0]))
                return false;

            var chained = ReadChainedCommand(profileId);
            lines.RemoveRange(startIdx, endIdx - startIdx + 1);
            if (chained is not null && chained.Length > 0)
            {
                lines.Insert(startIdx, FormatNotifyLine(chained));
                try { if (File.Exists(chainPath)) File.Delete(chainPath); } catch { }
                _logger.Info($"Restored original notify command for {profileId}");
            }
            else
            {
                _logger.Info($"Removed custom notify hook for {profileId}");
            }

            WriteAtomicNoBom(configPath, string.Join("\n", lines) + "\n");
            return true;
        }
    }

    public string[]? ReadChainedCommand(string profileId)
    {
        try
        {
            PathGuard.ThrowIfInvalidProfileId(profileId);
            var chainPath = _layout.GetNotifyChainPath(profileId);
            if (!File.Exists(chainPath)) return null;
            var json = File.ReadAllText(chainPath, Encoding.UTF8);
            var arr = JsonSerializer.Deserialize<string[]>(json);
            if (arr is null || arr.Length == 0 || string.IsNullOrWhiteSpace(arr[0])) return null;

            var sanitized = SanitizeChainedCommand(arr, out var modified);
            if (sanitized is null || sanitized.Length == 0)
            {
                try { File.Delete(chainPath); } catch { }
                _logger.Warn($"Removed recursive/invalid notify-chain.json for {profileId}");
                return null;
            }
            if (modified)
            {
                SaveChainedCommand(chainPath, sanitized);
                _logger.Warn($"Self-healed recursive notify-chain.json for {profileId} (stripped --previous-notify)");
            }
            return sanitized;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Removes any `--previous-notify` wrapper arguments (injected by `codex-computer-use.exe` when it wraps
    /// Switcher Q's notify hook) and rejects commands referencing ChatGPTSwitcherQ.exe to prevent fork bombs.
    /// </summary>
    public static string[]? SanitizeChainedCommand(string[]? args, out bool modified)
    {
        modified = false;
        if (args is null || args.Length == 0 || string.IsNullOrWhiteSpace(args[0]))
            return null;
        if (IsSwitcherExecutable(args[0]) || ContainsSwitcherReference(args[0]))
        {
            modified = true;
            return null;
        }

        var clean = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (string.Equals(token, "--previous-notify", StringComparison.OrdinalIgnoreCase))
            {
                modified = true;
                if (i + 1 < args.Length) i++; // Skip its wrapped JSON/command payload too.
                continue;
            }
            if (token.StartsWith("--previous-notify=", StringComparison.OrdinalIgnoreCase))
            {
                modified = true;
                continue;
            }
            if (ContainsSwitcherReference(token))
            {
                modified = true;
                continue;
            }
            clean.Add(token);
        }

        if (clean.Count == 0 || string.IsNullOrWhiteSpace(clean[0]))
            return null;
        return clean.ToArray();
    }

    public (bool IsActive, bool HasChainedCommand) InspectHook(string profileId)
    {
        try
        {
            PathGuard.ThrowIfInvalidProfileId(profileId);
            var configPath = Path.Combine(_layout.GetCodexHome(profileId), "config.toml");
            if (!File.Exists(configPath)) return (false, false);
            var normalized = File.ReadAllText(configPath, Encoding.UTF8).Replace("\r\n", "\n").Replace("\r", "\n");
            var lines = normalized.Split('\n').ToList();
            var (_, _, existingArgs) = FindTopLevelNotify(lines);
            var active = existingArgs is not null && existingArgs.Length > 0 && IsSwitcherExecutable(existingArgs[0]);
            var chained = ReadChainedCommand(profileId) is not null;
            return (active, chained);
        }
        catch
        {
            return (false, false);
        }
    }

    /// <summary>
    /// Automatically updates a stale OpenAI.Codex_* executable path inside notify-chain.json
    /// after Microsoft Store updates OpenAI.Codex to a newer package version.
    /// </summary>
    public bool TryRefreshChainedCodexPath(string profileId, string? newInstallLocation)
    {
        if (string.IsNullOrWhiteSpace(newInstallLocation)) return false;
        var chained = ReadChainedCommand(profileId);
        if (chained is null || chained.Length == 0) return false;

        var oldExe = chained[0];
        if (File.Exists(oldExe)) return false;

        const string marker = @"\OpenAI.Codex_";
        var markerIdx = oldExe.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIdx < 0) return false;

        var slashAfterPkg = oldExe.IndexOf('\\', markerIdx + 1);
        if (slashAfterPkg < 0) return false;

        var relative = oldExe[(slashAfterPkg + 1)..];
        var candidate = Path.Combine(newInstallLocation, relative);
        if (!File.Exists(candidate)) return false;

        chained[0] = candidate;
        SaveChainedCommand(_layout.GetNotifyChainPath(profileId), chained);
        _logger.Info($"Updated chained notify path for {profileId} after OpenAI.Codex update");
        return true;
    }

    private static bool IsSwitcherExecutable(string path) =>
        Path.GetFileName(path).Equals("ChatGPTSwitcherQ.exe", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsSwitcherReference(string value) =>
        !string.IsNullOrEmpty(value) &&
        value.Contains("ChatGPTSwitcherQ.exe", StringComparison.OrdinalIgnoreCase);

    private static void SaveChainedCommand(string chainPath, string[] args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(chainPath)!);
        var json = JsonSerializer.Serialize(args, new JsonSerializerOptions { WriteIndented = true });
        var tmp = chainPath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, json, Utf8NoBom);
        File.Move(tmp, chainPath, overwrite: true);
    }

    private static void WriteAtomicNoBom(string path, string content)
    {
        var tmp = path + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, content, Utf8NoBom);
        File.Move(tmp, path, overwrite: true);
    }

    private static int FindPreferredInsertIndex(List<string> lines)
    {
        var lastStoreIdx = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith('[') && !trimmed.StartsWith('#'))
                break;
            if (trimmed.StartsWith("mcp_oauth_credentials_store", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("cli_auth_credentials_store", StringComparison.OrdinalIgnoreCase))
            {
                lastStoreIdx = i;
            }
        }
        return lastStoreIdx >= 0 ? lastStoreIdx + 1 : 0;
    }

    private static (int StartIdx, int EndIdx, string[]? Args) FindTopLevelNotify(List<string> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith('[') && !trimmed.StartsWith('#'))
                break;
            if (trimmed.StartsWith('#') || trimmed.Length == 0)
                continue;

            if (!trimmed.StartsWith("notify", StringComparison.Ordinal))
                continue;
            var afterKey = trimmed["notify".Length..].TrimStart();
            if (!afterKey.StartsWith('='))
                continue;

            var valueBuilder = new StringBuilder();
            var firstPart = afterKey[1..].TrimStart();
            valueBuilder.Append(firstPart);
            var endIdx = i;

            while (!IsBracketClosed(valueBuilder.ToString()) && endIdx + 1 < lines.Count)
            {
                endIdx++;
                valueBuilder.Append('\n').Append(lines[endIdx]);
            }

            if (TryParseTomlStringArray(valueBuilder.ToString(), out var parsed))
                return (i, endIdx, parsed);
            return (i, endIdx, null);
        }
        return (-1, -1, null);
    }

    private static bool IsBracketClosed(string text)
    {
        var depth = 0;
        var seenOpen = false;
        var inString = false;
        var quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (ch == '\\' && quote == '"') { i++; continue; }
                if (ch == quote) inString = false;
                continue;
            }
            if (ch == '#')
            {
                var nl = text.IndexOf('\n', i);
                if (nl < 0) break;
                i = nl;
                continue;
            }
            if (ch == '"' || ch == '\'') { inString = true; quote = ch; continue; }
            if (ch == '[') { seenOpen = true; depth++; }
            else if (ch == ']') { depth--; if (seenOpen && depth == 0) return true; }
        }
        return !seenOpen;
    }

    public static bool TryParseTomlStringArray(string rawValue, out string[] result)
    {
        result = Array.Empty<string>();
        var list = new List<string>();
        var i = 0;
        while (i < rawValue.Length && char.IsWhiteSpace(rawValue[i])) i++;
        if (i >= rawValue.Length || rawValue[i] != '[') return false;
        i++;

        while (i < rawValue.Length)
        {
            while (i < rawValue.Length && (char.IsWhiteSpace(rawValue[i]) || rawValue[i] == ',')) i++;
            if (i >= rawValue.Length) return false;
            if (rawValue[i] == '#')
            {
                var nl = rawValue.IndexOf('\n', i);
                if (nl < 0) return false;
                i = nl + 1;
                continue;
            }
            if (rawValue[i] == ']')
            {
                result = list.ToArray();
                return true;
            }

            var quote = rawValue[i];
            if (quote != '"' && quote != '\'') return false;
            i++;
            var sb = new StringBuilder();
            var closed = false;
            while (i < rawValue.Length)
            {
                var ch = rawValue[i++];
                if (quote == '"' && ch == '\\' && i < rawValue.Length)
                {
                    var esc = rawValue[i++];
                    sb.Append(esc switch
                    {
                        '\\' => '\\',
                        '"' => '"',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => esc
                    });
                    continue;
                }
                if (ch == quote) { closed = true; break; }
                sb.Append(ch);
            }
            if (!closed) return false;
            list.Add(sb.ToString());
        }
        return false;
    }

    private static string FormatNotifyLine(IReadOnlyList<string> args)
    {
        var escaped = args.Select(a => "\"" + a.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");
        return $"notify = [ {string.Join(", ", escaped)} ]";
    }
}
