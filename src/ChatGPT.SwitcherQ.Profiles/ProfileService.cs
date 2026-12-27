using System.Text;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Security;
using ChatGPT.SwitcherQ.Storage;

namespace ChatGPT.SwitcherQ.Profiles;

public sealed class ProfileService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly AppLayout _layout;
    private readonly AtomicStateStore _store;
    private readonly SwitcherLogger _logger;

    public ProfileService(AppLayout layout, AtomicStateStore store, SwitcherLogger logger)
    {
        _layout = layout;
        _store = store;
        _logger = logger;
    }

    public LoadStateResult LoadState() => _store.Load();

    public IReadOnlyList<ProfileRecord> GetOrderedProfiles(AppPreferences prefs, Func<string, bool>? isRunning = null) =>
        GetOrderedProfiles(_store.Load().Document.Profiles, prefs, isRunning);

    public IReadOnlyList<ProfileRecord> GetOrderedProfiles(IReadOnlyList<ProfileRecord> profiles, AppPreferences prefs, Func<string, bool>? isRunning = null)
    {
        IEnumerable<ProfileRecord> ordered = prefs.SortMode switch
        {
            ProfileSortMode.NameAsc => profiles
                .OrderByDescending(p => p.IsPinned)
                .ThenBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            ProfileSortMode.RunningFirst when isRunning is not null => profiles
                .OrderByDescending(p => p.IsPinned)
                .ThenByDescending(p => isRunning(p.Id))
                .ThenBy(p => p.SortOrder)
                .ThenBy(p => p.CreatedAt),
            _ => profiles
                .OrderByDescending(p => p.IsPinned)
                .ThenBy(p => p.SortOrder)
                .ThenBy(p => p.CreatedAt)
        };
        return ordered.ToList();
    }

    private static readonly HashSet<string> AllowedCustomIconExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".ico", ".jpg", ".jpeg", ".bmp"
    };

    public ProfileRecord CreateProfile(
        string displayName,
        string accentColorHex,
        string iconKey,
        bool autoLaunch,
        string? notes = null,
        ProfileIconStyle taskbarIconStyle = ProfileIconStyle.ProfileSymbol,
        string? customIconSourcePath = null)
    {
        var cleanName = NormalizeDisplayName(displayName);
        var cleanColor = PathGuard.IsValidHexColor(accentColorHex) ? accentColorHex : ProfilePalette.DefaultAccents[0];
        var cleanIcon = ProfilePalette.IconKeys.Contains(iconKey) ? iconKey : ProfilePalette.IconKeys[0];

        return _store.Mutate(doc =>
        {
            EnsureUniqueDisplayName(doc.Profiles, cleanName, ignoreId: null);
            var id = GenerateNextProfileId(doc.Profiles);
            PathGuard.AssertSafeProfileDirectory(_layout, id);

            EnsureProfileDirectories(id);

            string? savedCustomFile = null;
            if (!string.IsNullOrWhiteSpace(customIconSourcePath) && File.Exists(customIconSourcePath))
                savedCustomFile = ImportCustomIcon(id, customIconSourcePath);

            var nextSort = doc.Profiles.Count == 0 ? 0 : doc.Profiles.Max(p => p.SortOrder) + 1;
            var defaultSound = ProfilePalette.SoundKeys[doc.Profiles.Count % (ProfilePalette.SoundKeys.Count - 1)];
            var record = new ProfileRecord
            {
                Id = id,
                DisplayName = cleanName,
                AccentColorHex = cleanColor,
                IconKey = cleanIcon,
                TaskbarIconStyle = savedCustomFile is not null && taskbarIconStyle == ProfileIconStyle.CustomImage
                    ? ProfileIconStyle.CustomImage
                    : taskbarIconStyle == ProfileIconStyle.CustomImage ? ProfileIconStyle.ProfileSymbol : taskbarIconStyle,
                CustomIconPath = savedCustomFile,
                SoundKey = defaultSound,
                IsPinned = false,
                AutoLaunchOnStart = autoLaunch,
                SortOrder = nextSort,
                CreatedAt = DateTimeOffset.UtcNow,
                Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim()
            };

            doc.Profiles.Add(record);
            _logger.Info($"Created profile {record.Id} ({record.DisplayName})");
            return record;
        });
    }

    public string ImportCustomIcon(string profileId, string sourceFilePath)
    {
        PathGuard.AssertSafeProfileDirectory(_layout, profileId);
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
            throw new SwitcherException(Loc.T("Файл иконки не найден.", "Icon file not found."));

        var ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
        if (!AllowedCustomIconExtensions.Contains(ext))
            throw new SwitcherException(Loc.T(
                "Поддерживаются только файлы .png, .ico, .jpg, .jpeg и .bmp.",
                "Only .png, .ico, .jpg, .jpeg, and .bmp files are supported."));

        var fi = new FileInfo(sourceFilePath);
        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new SwitcherException(Loc.T("Файл иконки не может быть ссылкой.", "Icon file cannot be a link."));
        if (fi.Length == 0 || fi.Length > 10 * 1024 * 1024)
            throw new SwitcherException(Loc.T("Размер файла иконки должен быть от 1 байта до 10 МБ.", "Icon file must be between 1 byte and 10 MB."));

        var configDir = _layout.GetProfileConfigDir(profileId);
        Directory.CreateDirectory(configDir);

        // Remove older custom-source.* files if extension changed.
        foreach (var old in Directory.GetFiles(configDir, "custom-source.*"))
        {
            try { File.Delete(old); } catch { }
        }

        var dest = _layout.GetCustomIconSourcePath(profileId, ext);
        var tmp = dest + $".{Guid.NewGuid():N}.tmp";
        File.Copy(sourceFilePath, tmp, overwrite: true);
        File.Move(tmp, dest, overwrite: true);
        return Path.GetFileName(dest);
    }

    public void EnsureProfileDirectories(string profileId)
    {
        PathGuard.AssertSafeProfileDirectory(_layout, profileId);
        var codexHome = _layout.GetCodexHome(profileId);
        var electronDir = _layout.GetElectronData(profileId);
        var configDir = _layout.GetProfileConfigDir(profileId);

        Directory.CreateDirectory(codexHome);
        Directory.CreateDirectory(electronDir);
        Directory.CreateDirectory(configDir);

        SeedConfigTomlIfMissing(codexHome);
    }

    public ProfileRecord UpdateProfile(
        string profileId,
        string displayName,
        string accentColorHex,
        string iconKey,
        bool autoLaunch,
        string? notes = null,
        bool? notificationsEnabled = null,
        string? soundKey = null,
        ProfileIconStyle? taskbarIconStyle = null,
        string? customIconSourcePath = null,
        bool clearCustomIcon = false)
    {
        PathGuard.ThrowIfInvalidProfileId(profileId);
        var cleanName = NormalizeDisplayName(displayName);
        var cleanColor = PathGuard.IsValidHexColor(accentColorHex) ? accentColorHex : ProfilePalette.DefaultAccents[0];
        var cleanIcon = ProfilePalette.IconKeys.Contains(iconKey) ? iconKey : ProfilePalette.IconKeys[0];

        string? importedCustomFile = null;
        if (!clearCustomIcon && !string.IsNullOrWhiteSpace(customIconSourcePath) && File.Exists(customIconSourcePath))
        {
            var configDir = PathGuard.NormalizePath(_layout.GetProfileConfigDir(profileId));
            var fullSource = PathGuard.NormalizePath(customIconSourcePath);
            if (!PathGuard.IsStrictlyInside(fullSource, configDir))
                importedCustomFile = ImportCustomIcon(profileId, customIconSourcePath);
            else
                importedCustomFile = Path.GetFileName(fullSource);
        }

        return _store.Mutate(doc =>
        {
            var existing = FindOrThrow(doc, profileId);
            EnsureUniqueDisplayName(doc.Profiles, cleanName, ignoreId: profileId);
            existing.DisplayName = cleanName;
            existing.AccentColorHex = cleanColor;
            existing.IconKey = cleanIcon;
            existing.AutoLaunchOnStart = autoLaunch;
            existing.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
            if (notificationsEnabled.HasValue)
                existing.NotificationsEnabled = notificationsEnabled.Value;
            if (!string.IsNullOrWhiteSpace(soundKey) && ProfilePalette.SoundKeys.Contains(soundKey))
                existing.SoundKey = soundKey;
            if (clearCustomIcon)
            {
                existing.CustomIconPath = null;
                try
                {
                    foreach (var old in Directory.GetFiles(_layout.GetProfileConfigDir(profileId), "custom-source.*"))
                        File.Delete(old);
                }
                catch { }
            }
            else if (importedCustomFile is not null)
            {
                existing.CustomIconPath = importedCustomFile;
            }
            if (taskbarIconStyle.HasValue)
            {
                existing.TaskbarIconStyle = taskbarIconStyle.Value == ProfileIconStyle.CustomImage && string.IsNullOrWhiteSpace(existing.CustomIconPath)
                    ? ProfileIconStyle.ProfileSymbol
                    : taskbarIconStyle.Value;
            }
            _logger.Info($"Updated profile {profileId}");
            return existing;
        });
    }

    public ProfileRecord RenameProfile(string profileId, string newName)
    {
        PathGuard.ThrowIfInvalidProfileId(profileId);
        var cleanName = NormalizeDisplayName(newName);
        return _store.Mutate(doc =>
        {
            var existing = FindOrThrow(doc, profileId);
            EnsureUniqueDisplayName(doc.Profiles, cleanName, ignoreId: profileId);
            existing.DisplayName = cleanName;
            _logger.Info($"Renamed profile {profileId}");
            return existing;
        });
    }

    public ProfileRecord TogglePinned(string profileId)
    {
        PathGuard.ThrowIfInvalidProfileId(profileId);
        return _store.Mutate(doc =>
        {
            var existing = FindOrThrow(doc, profileId);
            existing.IsPinned = !existing.IsPinned;
            return existing;
        });
    }

    public void MoveProfile(string profileId, int delta)
    {
        PathGuard.ThrowIfInvalidProfileId(profileId);
        _store.Mutate(doc =>
        {
            var targetItem = doc.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
            if (targetItem is null) return false;

            var group = doc.Profiles
                .Where(p => p.IsPinned == targetItem.IsPinned)
                .OrderBy(p => p.SortOrder)
                .ThenBy(p => p.CreatedAt)
                .ToList();
            var idx = group.FindIndex(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;
            var target = Math.Clamp(idx + delta, 0, group.Count - 1);
            if (target == idx) return false;
            var item = group[idx];
            group.RemoveAt(idx);
            group.Insert(target, item);

            var other = doc.Profiles
                .Where(p => p.IsPinned != targetItem.IsPinned)
                .OrderBy(p => p.SortOrder)
                .ThenBy(p => p.CreatedAt)
                .ToList();
            var combined = targetItem.IsPinned ? group.Concat(other).ToList() : other.Concat(group).ToList();
            for (var i = 0; i < combined.Count; i++) combined[i].SortOrder = i;
            return true;
        });
    }

    public void ReorderProfileTo(string profileId, string targetProfileId)
    {
        PathGuard.ThrowIfInvalidProfileId(profileId);
        PathGuard.ThrowIfInvalidProfileId(targetProfileId);
        if (string.Equals(profileId, targetProfileId, StringComparison.OrdinalIgnoreCase)) return;

        _store.Mutate(doc =>
        {
            var ordered = doc.Profiles
                .OrderByDescending(p => p.IsPinned)
                .ThenBy(p => p.SortOrder)
                .ThenBy(p => p.CreatedAt)
                .ToList();
            var srcIdx = ordered.FindIndex(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
            var dstIdx = ordered.FindIndex(p => string.Equals(p.Id, targetProfileId, StringComparison.OrdinalIgnoreCase));
            if (srcIdx < 0 || dstIdx < 0) return false;
            var item = ordered[srcIdx];
            var targetItem = ordered[dstIdx];
            item.IsPinned = targetItem.IsPinned;
            ordered.RemoveAt(srcIdx);
            ordered.Insert(dstIdx, item);
            for (var i = 0; i < ordered.Count; i++) ordered[i].SortOrder = i;
            return true;
        });
    }

    public void MarkLaunched(string profileId)
    {
        PathGuard.ThrowIfInvalidProfileId(profileId);
        _store.Mutate(doc =>
        {
            var existing = doc.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
                existing.LastLaunchedAt = DateTimeOffset.UtcNow;
            return existing is not null;
        });
    }

    public void UpdatePreferences(Action<AppPreferences> updater)
    {
        _store.Mutate(doc =>
        {
            updater(doc.Preferences);
            Loc.Current = doc.Preferences.Language;
            return true;
        });
    }

    public void SetPendingAuthProfile(string? profileId, TimeSpan? ttl = null)
    {
        if (profileId is not null) PathGuard.ThrowIfInvalidProfileId(profileId);
        _store.Mutate(doc =>
        {
            doc.PendingAuthProfileId = profileId;
            doc.PendingAuthExpiresAt = profileId is null
                ? null
                : DateTimeOffset.UtcNow + (ttl ?? TimeSpan.FromMinutes(5));
            return true;
        });
    }

    public void RemoveProfile(string profileId, bool deleteUserData, bool isCurrentlyRunning)
    {
        PathGuard.ThrowIfInvalidProfileId(profileId);
        if (deleteUserData && isCurrentlyRunning)
        {
            throw new SwitcherException(Loc.T(
                "Нельзя удалить данные работающего профиля. Сначала закройте окно ChatGPT этого профиля.",
                "Cannot delete data of a running profile. Close its ChatGPT window first."));
        }

        // Verify the profile exists BEFORE touching disk.
        var current = _store.Load().Document;
        if (!current.Profiles.Any(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase)))
            throw new SwitcherException(Loc.T("Профиль не найден.", "Profile not found."));

        // Transactional order: delete disk directory FIRST so a locked file never leaves an orphan folder without a card.
        if (deleteUserData)
            PathGuard.SafeDeleteProfileDirectory(_layout, profileId);

        _store.Mutate(doc =>
        {
            var idx = doc.Profiles.FindIndex(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
                throw new SwitcherException(Loc.T("Профиль не найден.", "Profile not found."));
            doc.Profiles.RemoveAt(idx);
            if (string.Equals(doc.PendingAuthProfileId, profileId, StringComparison.OrdinalIgnoreCase))
            {
                doc.PendingAuthProfileId = null;
                doc.PendingAuthExpiresAt = null;
            }
            return true;
        });

        _logger.Info(deleteUserData
            ? $"Removed profile {profileId} WITH local data"
            : $"Unregistered profile {profileId} (data preserved)");
    }

    /// <summary>
    /// Writes isolated config.toml in UTF-8 WITHOUT BOM (required by OpenAI.Codex TOML parser).
    /// Keeps auth strictly per-profile (file-backed) and avoids elevated UAC sandbox setup prompts.
    /// </summary>
    public static void SeedConfigTomlIfMissing(string codexHome)
    {
        var configPath = Path.Combine(codexHome, "config.toml");
        if (File.Exists(configPath)) return;

        const string toml = """
            # Isolated profile configuration created by ChatGPT Switcher Q
            # File-backed credentials prevent cross-profile collisions in Windows Credential Manager.
            cli_auth_credentials_store = "file"
            mcp_oauth_credentials_store = "file"

            [windows]
            sandbox = "unelevated"

            [analytics]
            enabled = false

            [feedback]
            enabled = false

            [otel]
            log_user_prompt = false
            exporter = "none"
            trace_exporter = "none"
            metrics_exporter = "none"
            """;
        File.WriteAllText(configPath, toml.Replace("\r\n", "\n") + "\n", Utf8NoBom);
    }

    public static bool HasUtf8Bom(string path)
    {
        if (!File.Exists(path)) return false;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Span<byte> bom = stackalloc byte[3];
        var read = fs.Read(bom);
        return read == 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF;
    }

    public IReadOnlyList<OrphanProfileInfo> DiscoverOrphanProfiles()
    {
        var results = new List<OrphanProfileInfo>();
        if (!Directory.Exists(_layout.ProfilesDirectory)) return results;

        var registeredIds = _store.Load().Document.Profiles
            .Select(p => p.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in Directory.EnumerateDirectories(_layout.ProfilesDirectory))
        {
            var id = Path.GetFileName(dir);
            if (!PathGuard.IsValidProfileId(id)) continue;
            if (registeredIds.Contains(id)) continue;
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
            }
            catch { continue; }

            var info = AuthClaimsReader.ReadDisplayInfo(_layout.GetCodexHome(id));
            var size = GetDirectorySizeSafe(dir);
            results.Add(new OrphanProfileInfo(id, dir, size, info?.Email, info?.FormattedPlan));
        }
        return results.OrderBy(o => o.ProfileId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public ProfileRecord RestoreOrphanProfile(string profileId, string? preferredName = null)
    {
        PathGuard.AssertSafeProfileDirectory(_layout, profileId);
        var dir = _layout.GetProfileRoot(profileId);
        if (!Directory.Exists(dir))
            throw new SwitcherException(Loc.T("Каталог профиля не найден на диске.", "Profile directory not found on disk."));

        var info = AuthClaimsReader.ReadDisplayInfo(_layout.GetCodexHome(profileId));
        var baseName = !string.IsNullOrWhiteSpace(preferredName)
            ? preferredName.Trim()
            : !string.IsNullOrWhiteSpace(info?.Email)
                ? info!.Email!.Split('@')[0]
                : profileId;

        return _store.Mutate(doc =>
        {
            if (doc.Profiles.Any(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase)))
                throw new SwitcherException(Loc.T("Профиль уже подключён.", "Profile is already registered."));

            var name = NormalizeDisplayName(baseName);
            var suffix = 2;
            var candidate = name;
            while (doc.Profiles.Any(p => string.Equals(p.DisplayName, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                candidate = NormalizeDisplayName($"{name} {suffix++}");
            }

            var nextSort = doc.Profiles.Count == 0 ? 0 : doc.Profiles.Max(p => p.SortOrder) + 1;
            var accent = ProfilePalette.DefaultAccents[doc.Profiles.Count % ProfilePalette.DefaultAccents.Count];
            var icon = ProfilePalette.IconKeys[doc.Profiles.Count % ProfilePalette.IconKeys.Count];
            var sound = ProfilePalette.SoundKeys[doc.Profiles.Count % (ProfilePalette.SoundKeys.Count - 1)];
            var record = new ProfileRecord
            {
                Id = profileId,
                DisplayName = candidate,
                AccentColorHex = accent,
                IconKey = icon,
                SoundKey = sound,
                SortOrder = nextSort,
                CreatedAt = DateTimeOffset.UtcNow
            };
            EnsureProfileDirectories(profileId);
            doc.Profiles.Add(record);
            _logger.Info($"Restored orphan profile {profileId} as '{candidate}'");
            return record;
        });
    }

    public void DeleteOrphanProfileData(string profileId)
    {
        PathGuard.ThrowIfInvalidProfileId(profileId);
        var registered = _store.Load().Document.Profiles
            .Any(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (registered)
            throw new SwitcherException(Loc.T("Сначала удалите карточку профиля из списка.", "Remove the profile card first."));
        PathGuard.SafeDeleteProfileDirectory(_layout, profileId);
        _logger.Info($"Deleted orphan profile directory {profileId}");
    }

    /// <summary>
    /// Removes ONLY disposable Chromium/Electron cache directories. Never touches auth.json, cookies, localStorage, or chats.
    /// </summary>
    public long ClearElectronCache(string profileId, bool isCurrentlyRunning)
    {
        PathGuard.AssertSafeProfileDirectory(_layout, profileId);
        if (isCurrentlyRunning)
        {
            throw new SwitcherException(Loc.T(
                "Сначала закройте окно этого профиля, чтобы очистить кэш.",
                "Close this profile window first to clear its cache."));
        }

        var electronDir = _layout.GetElectronData(profileId);
        if (!Directory.Exists(electronDir)) return 0;

        string[] relativeCacheDirs =
        {
            "Cache",
            "Code Cache",
            "GPUCache",
            "DawnGraphiteCache",
            "DawnWebGPUCache",
            "GrShaderCache",
            "ShaderCache",
            "Crashpad",
            Path.Combine("Default", "Cache"),
            Path.Combine("Default", "Code Cache"),
            Path.Combine("Default", "GPUCache"),
            Path.Combine("Default", "DawnGraphiteCache"),
            Path.Combine("Default", "DawnWebGPUCache")
        };

        long freedBytes = 0;
        foreach (var rel in relativeCacheDirs)
        {
            var target = Path.Combine(electronDir, rel);
            if (!Directory.Exists(target)) continue;
            if (!PathGuard.IsStrictlyInside(target, electronDir)) continue;
            try
            {
                if (PathGuard.ContainsReparsePoint(target)) continue;
                freedBytes += DeleteDirectoryContentsSafe(target);
            }
            catch { }
        }

        _logger.Info($"Cleared Electron cache for {profileId}: freed {freedBytes / (1024.0 * 1024.0):F1} MB");
        return freedBytes;
    }

    /// <summary>
    /// Passively counts recent .jsonl session files inside &lt;CODEX_HOME&gt;\sessions without reading file contents or touching tokens.
    /// </summary>
    public static int CountRecentSessionFiles(string codexHome, TimeSpan window)
    {
        var sessionsDir = Path.Combine(codexHome, "sessions");
        if (!Directory.Exists(sessionsDir)) return 0;

        var cutoff = DateTime.UtcNow - window;
        var count = 0;
        try
        {
            var stack = new Stack<(string Path, int Depth)>();
            stack.Push((sessionsDir, 0));
            while (stack.Count > 0)
            {
                var (cur, depth) = stack.Pop();
                if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0) continue;

                foreach (var file in Directory.EnumerateFiles(cur, "*.jsonl"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) >= cutoff)
                            count++;
                    }
                    catch { }
                }

                if (depth >= 3) continue;
                foreach (var sub in Directory.EnumerateDirectories(cur))
                {
                    try
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0)
                            stack.Push((sub, depth + 1));
                    }
                    catch { }
                }
            }
        }
        catch { }
        return count;
    }

    private static long DeleteDirectoryContentsSafe(string dir)
    {
        long freed = 0;
        var stack = new Stack<string>();
        stack.Push(dir);
        var dirsToDelete = new List<string>();

        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            dirsToDelete.Add(cur);
            foreach (var sub in Directory.EnumerateDirectories(cur))
            {
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0)
                        stack.Push(sub);
                }
                catch { }
            }
            foreach (var file in Directory.EnumerateFiles(cur))
            {
                try
                {
                    var fi = new FileInfo(file);
                    var len = fi.Length;
                    if ((fi.Attributes & FileAttributes.ReadOnly) != 0)
                        fi.Attributes &= ~FileAttributes.ReadOnly;
                    fi.Delete();
                    freed += len;
                }
                catch { }
            }
        }

        for (var i = dirsToDelete.Count - 1; i >= 0; i--)
        {
            try { Directory.Delete(dirsToDelete[i], recursive: false); } catch { }
        }
        return freed;
    }

    public static long GetDirectorySizeSafe(string path)
    {
        if (!Directory.Exists(path)) return 0;
        long total = 0;
        try
        {
            var stack = new Stack<string>();
            stack.Push(path);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    try
                    {
                        var attrs = File.GetAttributes(entry);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                        if ((attrs & FileAttributes.Directory) != 0) stack.Push(entry);
                        else total += new FileInfo(entry).Length;
                    }
                    catch { }
                }
            }
        }
        catch { }
        return total;
    }

    private string GenerateNextProfileId(List<ProfileRecord> existing)
    {
        var usedIds = existing.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var n = 1; n <= 9999; n++)
        {
            var candidate = $"profile-{n:000}";
            if (usedIds.Contains(candidate)) continue;
            // Never reuse an unregistered orphan folder on disk to avoid mixing old logins.
            var dir = _layout.GetProfileRoot(candidate);
            if (Directory.Exists(dir) || File.Exists(dir)) continue;
            return candidate;
        }
        throw new SwitcherException("Не удалось подобрать свободный идентификатор профиля.");
    }

    private static string NormalizeDisplayName(string name)
    {
        var clean = (name ?? string.Empty).Trim();
        if (clean.Length == 0)
            throw new SwitcherException(Loc.T("Введите название профиля.", "Enter a profile name."));
        if (clean.Length > 48)
            clean = clean[..48].Trim();
        return clean;
    }

    private static void EnsureUniqueDisplayName(List<ProfileRecord> profiles, string name, string? ignoreId)
    {
        if (profiles.Any(p =>
                !string.Equals(p.Id, ignoreId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new SwitcherException(Loc.T(
                $"Профиль с названием «{name}» уже существует.",
                $"A profile named \"{name}\" already exists."));
        }
    }

    private static ProfileRecord FindOrThrow(AppStateDocument doc, string profileId) =>
        doc.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase))
        ?? throw new SwitcherException(Loc.T("Профиль не найден.", "Profile not found."));
}
