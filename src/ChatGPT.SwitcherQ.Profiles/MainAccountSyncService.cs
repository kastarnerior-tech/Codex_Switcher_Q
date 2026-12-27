using System.Text;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Security;
using ChatGPT.SwitcherQ.Storage;

namespace ChatGPT.SwitcherQ.Profiles;

public sealed record MainSyncPreview(
    bool MainConfigExists,
    bool MainPluginsCacheExists,
    int MarketplaceCount,
    int PluginCount,
    int UserMcpServerCount,
    int SkippedRuntimeMcpCount,
    int PluginFileCount,
    int SkillFileCount = 0,
    bool HasAgentsMd = false);

public sealed record ProfileSyncResult(
    string ProfileId,
    string DisplayName,
    bool Success,
    int CopiedPluginFiles,
    int MergedConfigSections,
    int SkippedFiles,
    string? BackupPath,
    string? Error);

public sealed record SyncAllReport(
    int TotalProfiles,
    int SucceededProfiles,
    int TotalCopiedFiles,
    int TotalMergedSections,
    int SkippedRuntimeMcpCount,
    IReadOnlyList<ProfileSyncResult> Results);

/// <summary>
/// Safely copies plugins cache (including remote/custom marketplaces) and merges
/// [marketplaces.*], [plugins.*], and user [mcp_servers.*] sections from Main .codex
/// into managed profiles WITHOUT copying auth.json, secrets, or Main's instance-bound node_repl pipe.
/// </summary>
public sealed class MainAccountSyncService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> ExcludedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "auth.json", "auth.json.lock", "auth.lock",
        ".env", ".env.local", ".npmrc", "id_rsa", "id_ed25519",
        "credentials.json", "secrets.json", "tokens.json"
    };

    private static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".key", ".pem", ".pfx", ".p12", ".jks"
    };

    private static bool IsExcludedFile(string fileName)
    {
        if (ExcludedFileNames.Contains(fileName)) return true;
        if (fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) return true;
        if (ExcludedExtensions.Contains(Path.GetExtension(fileName))) return true;
        return false;
    }

    private static readonly HashSet<string> ExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".remote-plugin-install-staging"
    };

    private readonly AppLayout _layout;
    private readonly SwitcherLogger _logger;

    public MainAccountSyncService(AppLayout layout, SwitcherLogger logger)
    {
        _layout = layout;
        _logger = logger;
    }

    public MainSyncPreview InspectMain()
    {
        var mainConfig = Path.Combine(_layout.MainCodexHome, "config.toml");
        var mainCache = Path.Combine(_layout.MainCodexHome, "plugins", "cache");

        var markets = 0;
        var plugins = 0;
        var userMcpNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skippedRuntimeMcp = 0;

        if (File.Exists(mainConfig))
        {
            var doc = ParseTomlDocument(File.ReadAllText(mainConfig, Encoding.UTF8));
            foreach (var section in doc.Sections)
            {
                var cat = ClassifySection(section.Header, out var mcpServerName);
                switch (cat)
                {
                    case SectionKind.Marketplace:
                        markets++;
                        break;
                    case SectionKind.Plugin:
                        plugins++;
                        break;
                    case SectionKind.UserMcpServer when mcpServerName is not null:
                        userMcpNames.Add(mcpServerName);
                        break;
                    case SectionKind.RuntimeManagedMcp:
                        skippedRuntimeMcp++;
                        break;
                }
            }
        }

        var mainSkills = Path.Combine(_layout.MainCodexHome, "skills");
        var mainAgents = Path.Combine(_layout.MainCodexHome, "AGENTS.md");
        var fileCount = Directory.Exists(mainCache) ? CountCopyableFiles(mainCache) : 0;
        var skillFileCount = Directory.Exists(mainSkills) ? CountCopyableFiles(mainSkills) : 0;
        return new MainSyncPreview(
            File.Exists(mainConfig),
            Directory.Exists(mainCache),
            markets,
            plugins,
            userMcpNames.Count,
            skippedRuntimeMcp,
            fileCount,
            skillFileCount,
            File.Exists(mainAgents));
    }

    public SyncAllReport SyncToProfiles(IReadOnlyList<ProfileRecord> targetProfiles) =>
        SyncToProfiles(targetProfiles, new SyncOptions());

    public SyncAllReport SyncToProfiles(IReadOnlyList<ProfileRecord> targetProfiles, SyncOptions options)
    {
        var mainConfigPath = Path.Combine(_layout.MainCodexHome, "config.toml");
        var mainCacheDir = Path.Combine(_layout.MainCodexHome, "plugins", "cache");
        var mainSkillsDir = Path.Combine(_layout.MainCodexHome, "skills");
        var mainAgentsFile = Path.Combine(_layout.MainCodexHome, "AGENTS.md");

        if (!File.Exists(mainConfigPath) && !Directory.Exists(mainCacheDir) &&
            !Directory.Exists(mainSkillsDir) && !File.Exists(mainAgentsFile))
        {
            throw new SwitcherException(Loc.T(
                "В основном профиле .codex не найдены данные для синхронизации.",
                "Nothing found in Main .codex to sync."));
        }

        var mainTomlText = File.Exists(mainConfigPath) ? File.ReadAllText(mainConfigPath, Encoding.UTF8) : string.Empty;
        var mainDoc = ParseTomlDocument(mainTomlText);
        var skippedRuntimeCount = mainDoc.Sections.Count(s => ClassifySection(s.Header, out _) == SectionKind.RuntimeManagedMcp);

        var results = new List<ProfileSyncResult>(targetProfiles.Count);
        foreach (var profile in targetProfiles)
        {
            results.Add(SyncSingleProfile(profile, mainDoc, mainCacheDir, mainSkillsDir, mainAgentsFile, options));
        }

        var report = new SyncAllReport(
            TotalProfiles: targetProfiles.Count,
            SucceededProfiles: results.Count(r => r.Success),
            TotalCopiedFiles: results.Where(r => r.Success).Sum(r => r.CopiedPluginFiles),
            TotalMergedSections: results.Where(r => r.Success).Sum(r => r.MergedConfigSections),
            SkippedRuntimeMcpCount: skippedRuntimeCount,
            Results: results);

        _logger.Info(
            $"Synced Main to {report.SucceededProfiles}/{report.TotalProfiles} profile(s): " +
            $"files={report.TotalCopiedFiles}, sections={report.TotalMergedSections}, plugins={options.CopyPlugins}, mcp={options.MergeMcpServers}, skills={options.CopySkills}, agents={options.CopyAgentsMd}");
        return report;
    }

    private ProfileSyncResult SyncSingleProfile(
        ProfileRecord profile,
        TomlDocument mainDoc,
        string mainCacheDir,
        string mainSkillsDir,
        string mainAgentsFile,
        SyncOptions options)
    {
        try
        {
            PathGuard.AssertSafeProfileDirectory(_layout, profile.Id);
            var targetCodexHome = _layout.GetCodexHome(profile.Id);
            var targetConfigDir = _layout.GetProfileConfigDir(profile.Id);
            Directory.CreateDirectory(targetCodexHome);
            Directory.CreateDirectory(targetConfigDir);
            ProfileService.SeedConfigTomlIfMissing(targetCodexHome);

            var copiedFiles = 0;
            var skippedFiles = 0;
            if (options.CopyPlugins && Directory.Exists(mainCacheDir))
            {
                var targetCacheDir = Path.Combine(targetCodexHome, "plugins", "cache");
                var (c, s) = CopyPluginsCacheSafe(mainCacheDir, targetCacheDir);
                copiedFiles += c;
                skippedFiles += s;
            }

            if (options.CopySkills && Directory.Exists(mainSkillsDir))
            {
                var targetSkillsDir = Path.Combine(targetCodexHome, "skills");
                var (c, s) = CopyPluginsCacheSafe(mainSkillsDir, targetSkillsDir);
                copiedFiles += c;
                skippedFiles += s;
            }

            if (options.CopyAgentsMd && File.Exists(mainAgentsFile))
            {
                if ((File.GetAttributes(mainAgentsFile) & FileAttributes.ReparsePoint) == 0)
                {
                    var targetAgents = Path.Combine(targetCodexHome, "AGENTS.md");
                    if (File.Exists(targetAgents))
                        File.Copy(targetAgents, Path.Combine(targetConfigDir, "AGENTS.md.bak"), overwrite: true);
                    File.Copy(mainAgentsFile, targetAgents, overwrite: true);
                    copiedFiles++;
                }
                else
                {
                    skippedFiles++;
                }
            }

            var targetConfigPath = Path.Combine(targetCodexHome, "config.toml");
            string? backupPath = null;
            var mergedSections = 0;
            if ((options.CopyPlugins || options.MergeMcpServers) && mainDoc.Sections.Count > 0)
            {
                var existingText = File.Exists(targetConfigPath) ? File.ReadAllText(targetConfigPath, Encoding.UTF8) : string.Empty;
                var targetDoc = ParseTomlDocument(existingText);
                (var mergedText, mergedSections) = MergeConfigToml(targetDoc, mainDoc, _layout.MainCodexHome, targetCodexHome, options);

                if (mergedSections > 0)
                {
                    if (File.Exists(targetConfigPath))
                    {
                        backupPath = Path.Combine(targetConfigDir, $"config.toml.bak-{DateTimeOffset.Now:yyyyMMdd-HHmmss}");
                        File.Copy(targetConfigPath, backupPath, overwrite: true);
                        PruneConfigBackups(targetConfigDir, maxKeep: 5);
                    }
                    var tempPath = targetConfigPath + $".{Guid.NewGuid():N}.tmp";
                    File.WriteAllText(tempPath, mergedText, Utf8NoBom);
                    File.Move(tempPath, targetConfigPath, overwrite: true);
                }
            }

            return new ProfileSyncResult(profile.Id, profile.DisplayName, true, copiedFiles, mergedSections, skippedFiles, backupPath, null);
        }
        catch (Exception ex)
        {
            _logger.Error($"Failed syncing from Main to {profile.Id}", ex);
            return new ProfileSyncResult(profile.Id, profile.DisplayName, false, 0, 0, 0, null, ex.Message);
        }
    }

    public static (string MergedText, int MergedSections) MergeConfigToml(
        TomlDocument targetDoc,
        TomlDocument mainDoc,
        string mainCodexHome,
        string targetCodexHome,
        SyncOptions? options = null)
    {
        options ??= new SyncOptions();
        var merged = targetDoc.Sections.ToList();
        var indexByHeader = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < merged.Count; i++)
            indexByHeader[NormalizeHeader(merged[i].Header)] = i;

        var mergedCount = 0;
        foreach (var section in mainDoc.Sections)
        {
            var kind = ClassifySection(section.Header, out _);
            if (kind is SectionKind.Other or SectionKind.RuntimeManagedMcp)
                continue;
            if (kind is SectionKind.Marketplace or SectionKind.Plugin && !options.CopyPlugins)
                continue;
            if (kind == SectionKind.UserMcpServer && !options.MergeMcpServers)
                continue;

            var lines = kind == SectionKind.Marketplace
                ? RewriteMarketplacePaths(section.Lines, mainCodexHome, targetCodexHome)
                : section.Lines.ToList();

            var updated = new TomlSection(section.Header, lines);
            var key = NormalizeHeader(section.Header);
            if (indexByHeader.TryGetValue(key, out var existingIdx))
            {
                merged[existingIdx] = updated;
            }
            else
            {
                indexByHeader[key] = merged.Count;
                merged.Add(updated);
            }
            mergedCount++;
        }

        var sb = new StringBuilder();
        var preamble = string.Join("\n", targetDoc.PreambleLines).TrimEnd();
        if (preamble.Length > 0)
        {
            sb.Append(preamble);
            sb.Append("\n\n");
        }
        for (var i = 0; i < merged.Count; i++)
        {
            var sec = merged[i];
            sb.Append(sec.Header);
            sb.Append('\n');
            foreach (var line in sec.Lines)
            {
                sb.Append(line);
                sb.Append('\n');
            }
            if (i < merged.Count - 1 && (sec.Lines.Count == 0 || !string.IsNullOrWhiteSpace(sec.Lines[^1])))
                sb.Append('\n');
        }
        return (sb.ToString(), mergedCount);
    }

    private static List<string> RewriteMarketplacePaths(List<string> lines, string mainCodexHome, string targetCodexHome)
    {
        var mainNorm = PathGuard.NormalizePath(mainCodexHome);
        var targetNorm = PathGuard.NormalizePath(targetCodexHome);
        var mainEscaped = mainNorm.Replace("\\", "\\\\");
        var targetEscaped = targetNorm.Replace("\\", "\\\\");

        var output = new List<string>(lines.Count);
        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("source", StringComparison.OrdinalIgnoreCase) && line.Contains('='))
            {
                var replaced = line
                    .Replace(mainEscaped, targetEscaped, StringComparison.OrdinalIgnoreCase)
                    .Replace(mainNorm, targetNorm, StringComparison.OrdinalIgnoreCase);
                output.Add(replaced);
            }
            else
            {
                output.Add(line);
            }
        }
        return output;
    }

    private static (int Copied, int Skipped) CopyPluginsCacheSafe(string sourceRoot, string destRoot)
    {
        var copied = 0;
        var skipped = 0;
        if (!Directory.Exists(sourceRoot))
            return (0, 0);
        var rootAttrs = File.GetAttributes(sourceRoot);
        if ((rootAttrs & FileAttributes.ReparsePoint) != 0)
            return (0, 1);

        Directory.CreateDirectory(destRoot);
        var stack = new Stack<(string Src, string Dst)>();
        stack.Push((sourceRoot, destRoot));

        while (stack.Count > 0)
        {
            var (srcDir, dstDir) = stack.Pop();
            Directory.CreateDirectory(dstDir);
            ClearHiddenOrReadOnly(dstDir);

            foreach (var subDir in Directory.EnumerateDirectories(srcDir))
            {
                var name = Path.GetFileName(subDir);
                if (ExcludedDirNames.Contains(name))
                {
                    skipped++;
                    continue;
                }
                var attrs = File.GetAttributes(subDir);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    skipped++;
                    continue;
                }
                stack.Push((subDir, Path.Combine(dstDir, name)));
            }

            foreach (var file in Directory.EnumerateFiles(srcDir))
            {
                var name = Path.GetFileName(file);
                if (IsExcludedFile(name))
                {
                    skipped++;
                    continue;
                }
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    skipped++;
                    continue;
                }

                var dstFile = Path.Combine(dstDir, name);
                if (File.Exists(dstFile))
                    ClearHiddenOrReadOnly(dstFile);
                File.Copy(file, dstFile, overwrite: true);
                ClearHiddenOrReadOnly(dstFile);
                copied++;
            }
        }
        return (copied, skipped);
    }

    private static int CountCopyableFiles(string root)
    {
        var count = 0;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            try
            {
                if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var sub in Directory.EnumerateDirectories(cur))
                {
                    if (ExcludedDirNames.Contains(Path.GetFileName(sub))) continue;
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                    stack.Push(sub);
                }
                foreach (var f in Directory.EnumerateFiles(cur))
                {
                    var name = Path.GetFileName(f);
                    if (IsExcludedFile(name)) continue;
                    if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0) continue;
                    count++;
                }
            }
            catch { }
        }
        return count;
    }

    private static void ClearHiddenOrReadOnly(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            var cleaned = attrs & ~(FileAttributes.ReadOnly | FileAttributes.Hidden);
            if (cleaned != attrs) File.SetAttributes(path, cleaned);
        }
        catch { }
    }

    private static void PruneConfigBackups(string configDir, int maxKeep)
    {
        try
        {
            var files = new DirectoryInfo(configDir)
                .GetFiles("config.toml.bak-*")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();
            for (var i = maxKeep; i < files.Count; i++)
                files[i].Delete();
        }
        catch { }
    }

    public static TomlDocument ParseTomlDocument(string text)
    {
        var normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n");
        var lines = normalized.Length == 0 ? Array.Empty<string>() : normalized.Split('\n');

        var preamble = new List<string>();
        var sections = new List<TomlSection>();
        TomlSection? current = null;
        var arrayDepth = 0;
        string? multilineDelim = null;

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (arrayDepth == 0 && multilineDelim is null && IsSectionHeader(trimmed))
            {
                current = new TomlSection(StripInlineComment(trimmed).Trim(), new List<string>());
                sections.Add(current);
            }
            else if (current is not null)
            {
                current.Lines.Add(rawLine);
                UpdateLineState(rawLine, ref arrayDepth, ref multilineDelim);
            }
            else
            {
                preamble.Add(rawLine);
                UpdateLineState(rawLine, ref arrayDepth, ref multilineDelim);
            }
        }

        // Trim trailing empty line added by final newline split.
        if (current is not null && current.Lines.Count > 0 && current.Lines[^1].Length == 0)
            current.Lines.RemoveAt(current.Lines.Count - 1);
        else if (current is null && preamble.Count > 0 && preamble[^1].Length == 0)
            preamble.RemoveAt(preamble.Count - 1);

        return new TomlDocument(preamble, sections);
    }

    private static void UpdateLineState(string line, ref int arrayDepth, ref string? multilineDelim)
    {
        var inQuotes = false;
        var quoteChar = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            if (multilineDelim is not null)
            {
                if (multilineDelim == "\"\"\"" && line[i] == '\\') { i++; continue; }
                if (string.Compare(line, i, multilineDelim, 0, 3, StringComparison.Ordinal) == 0)
                {
                    multilineDelim = null;
                    i += 2;
                }
                continue;
            }
            var ch = line[i];
            if (inQuotes)
            {
                if (ch == '\\' && quoteChar == '"') { i++; continue; }
                if (ch == quoteChar) inQuotes = false;
                continue;
            }
            if (ch == '#') break;
            if (i + 2 < line.Length)
            {
                if (line[i] == '"' && line[i + 1] == '"' && line[i + 2] == '"') { multilineDelim = "\"\"\""; i += 2; continue; }
                if (line[i] == '\'' && line[i + 1] == '\'' && line[i + 2] == '\'') { multilineDelim = "'''"; i += 2; continue; }
            }
            if (ch == '"' || ch == '\'') { inQuotes = true; quoteChar = ch; continue; }
            if (ch == '[') arrayDepth++;
            else if (ch == ']' && arrayDepth > 0) arrayDepth--;
        }
    }

    private static string StripInlineComment(string trimmed)
    {
        var inQuotes = false;
        var quoteChar = '\0';
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (inQuotes)
            {
                if (ch == '\\' && quoteChar == '"') { i++; continue; }
                if (ch == quoteChar) inQuotes = false;
                continue;
            }
            if (ch == '"' || ch == '\'') { inQuotes = true; quoteChar = ch; continue; }
            if (ch == '#') return trimmed[..i];
        }
        return trimmed;
    }

    private static bool IsSectionHeader(string trimmed)
    {
        if (trimmed.StartsWith('#')) return false;
        var header = StripInlineComment(trimmed).Trim();
        return header.StartsWith('[') && header.EndsWith(']') && header.Length >= 3 && !header.Contains('=');
    }

    private static string NormalizeHeader(string header) => header.Trim();

    private enum SectionKind
    {
        Other,
        Marketplace,
        Plugin,
        UserMcpServer,
        RuntimeManagedMcp
    }

    private static SectionKind ClassifySection(string header, out string? mcpServerName)
    {
        mcpServerName = null;
        var trimmed = header.Trim();
        if (trimmed.StartsWith("[[", StringComparison.Ordinal) || !trimmed.StartsWith('[') || !trimmed.EndsWith(']'))
            return SectionKind.Other;

        var inner = trimmed[1..^1].Trim();
        if (inner.StartsWith("marketplaces.", StringComparison.OrdinalIgnoreCase))
            return SectionKind.Marketplace;
        if (inner.StartsWith("plugins.", StringComparison.OrdinalIgnoreCase))
            return SectionKind.Plugin;
        if (inner.StartsWith("mcp_servers.", StringComparison.OrdinalIgnoreCase))
        {
            var rest = inner["mcp_servers.".Length..].Trim();
            mcpServerName = ExtractFirstTomlKeySegment(rest);
            if (string.Equals(mcpServerName, "node_repl", StringComparison.OrdinalIgnoreCase))
                return SectionKind.RuntimeManagedMcp;
            return SectionKind.UserMcpServer;
        }
        return SectionKind.Other;
    }

    private static string ExtractFirstTomlKeySegment(string rest)
    {
        if (rest.StartsWith('"'))
        {
            var end = rest.IndexOf('"', 1);
            return end > 1 ? rest[1..end] : rest.Trim('"');
        }
        if (rest.StartsWith('\''))
        {
            var end = rest.IndexOf('\'', 1);
            return end > 1 ? rest[1..end] : rest.Trim('\'');
        }
        var dot = rest.IndexOf('.');
        return (dot >= 0 ? rest[..dot] : rest).Trim();
    }
}

public sealed record TomlSection(string Header, List<string> Lines);
public sealed record TomlDocument(List<string> PreambleLines, List<TomlSection> Sections);
