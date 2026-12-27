using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Security;

namespace ChatGPT.SwitcherQ.Storage;

public sealed class SwitcherLogger
{
    private readonly string _logPath;
    private readonly object _gate = new();
    private const long MaxLogBytes = 2 * 1024 * 1024;

    public SwitcherLogger(AppLayout layout)
    {
        _logPath = layout.LogFilePath;
    }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    private void Write(string level, string message)
    {
        var safeMessage = SecretRedactor.Redact(message, redactUserProfilePath: true);
        var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {safeMessage}{Environment.NewLine}";
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_logPath)!);
                if (File.Exists(_logPath) && new FileInfo(_logPath).Length > MaxLogBytes)
                {
                    var rotated = _logPath + ".old";
                    File.Move(_logPath, rotated, overwrite: true);
                }
                using var fs = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                var bytes = Encoding.UTF8.GetBytes(line);
                fs.Write(bytes, 0, bytes.Length);
            }
            catch
            {
                // Logging must never crash core workflows.
            }
        }
    }

    public string ReadRecentRedacted(int maxLines = 120)
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_logPath)) return string.Empty;
                var lines = File.ReadAllLines(_logPath, Encoding.UTF8);
                var slice = lines.Length <= maxLines ? lines : lines[^maxLines..];
                return SecretRedactor.Redact(string.Join(Environment.NewLine, slice), redactUserProfilePath: true);
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}

public sealed record LoadStateResult(AppStateDocument Document, bool RecoveredFromBackup, string? Warning);

public sealed class AtomicStateStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly AppLayout _layout;
    private readonly SwitcherLogger _logger;

    public AtomicStateStore(AppLayout layout, SwitcherLogger logger)
    {
        _layout = layout;
        _logger = logger;
    }

    public LoadStateResult Load()
    {
        _layout.EnsureBaseDirectories();
        if (!File.Exists(_layout.SettingsPath))
        {
            if (File.Exists(_layout.SettingsBackupPath))
            {
                var bak = TryReadAndValidate(_layout.SettingsBackupPath);
                if (bak is not null)
                {
                    _logger.Warn("settings.json missing; recovered from settings.json.bak");
                    return new LoadStateResult(bak, true, Loc.T(
                        "Файл настроек отсутствовал и был восстановлен из резервной копии.",
                        "settings.json was missing and was restored from backup."));
                }
            }
            return new LoadStateResult(new AppStateDocument(), false, null);
        }

        var primary = TryReadAndValidate(_layout.SettingsPath);
        if (primary is not null)
            return new LoadStateResult(primary, false, null);

        // Fail-safe: attempt recovery from .bak without destroying the corrupt file.
        if (File.Exists(_layout.SettingsBackupPath))
        {
            var bak = TryReadAndValidate(_layout.SettingsBackupPath);
            if (bak is not null)
            {
                PreserveCorruptFile(_layout.SettingsPath);
                _logger.Warn("settings.json was corrupted; recovered from settings.json.bak");
                return new LoadStateResult(bak, true, Loc.T(
                    "Обнаружено повреждение settings.json — данные восстановлены из резервной копии.",
                    "settings.json was corrupted — restored from backup."));
            }
        }

        throw new SwitcherException(Loc.T(
            "Файл конфигурации settings.json повреждён, а резервная копия недоступна. Повреждённый файл не перезаписан.",
            "settings.json is corrupted and no valid backup is available. Existing file was left untouched."));
    }

    public T Mutate<T>(Func<AppStateDocument, T> action)
    {
        _layout.EnsureBaseDirectories();
        using var lockStream = AcquireLock(TimeSpan.FromSeconds(5));
        var loaded = Load();
        var doc = loaded.Document;
        var result = action(doc);
        ValidateDocument(doc);
        SaveAtomic(doc);
        return result;
    }

    public void SaveBackupSnapshot(string? label = null)
    {
        _layout.EnsureBaseDirectories();
        if (!File.Exists(_layout.SettingsPath)) return;
        var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        var safeLabel = PathGuard.SanitizeFileLabel(label);
        var dest = Path.Combine(_layout.BackupsDirectory, $"settings-{stamp}-{safeLabel}.json");
        File.Copy(_layout.SettingsPath, dest, overwrite: true);
        PruneBackups(maxKeep: 20);
        _logger.Info($"Saved config backup: {Path.GetFileName(dest)}");
    }

    public IReadOnlyList<FileInfo> ListBackups()
    {
        if (!Directory.Exists(_layout.BackupsDirectory)) return Array.Empty<FileInfo>();
        return new DirectoryInfo(_layout.BackupsDirectory)
            .GetFiles("settings-*.json")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();
    }

    public AppStateDocument RestoreBackup(string backupFilePath)
    {
        var full = PathGuard.NormalizePath(backupFilePath);
        if (!PathGuard.IsStrictlyInside(full, _layout.BackupsDirectory))
            throw new SwitcherException("Резервная копия должна находиться в каталоге backups.");
        var doc = TryReadAndValidate(full)
            ?? throw new SwitcherException("Выбранная резервная копия повреждена.");
        using var lockStream = AcquireLock(TimeSpan.FromSeconds(5));
        SaveAtomic(doc);
        _logger.Info($"Restored config backup: {Path.GetFileName(full)}");
        return doc;
    }

    private FileStream AcquireLock(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                return new FileStream(_layout.LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
            catch (IOException ex)
            {
                throw new SwitcherException(Loc.T(
                    "Другая операция сейчас изменяет конфигурацию. Повторите через секунду.",
                    "Another operation is currently modifying settings. Please try again."), ex);
            }
        }
    }

    private void SaveAtomic(AppStateDocument doc)
    {
        var json = JsonSerializer.Serialize(doc, JsonOptions);
        var tempPath = _layout.SettingsPath + $".{Guid.NewGuid():N}.tmp";
        var bytes = Utf8NoBom.GetBytes(json);

        using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }

        try
        {
            if (File.Exists(_layout.SettingsPath))
            {
                // First swap atomically keeping the previous valid state in .bak during replacement.
                File.Replace(tempPath, _layout.SettingsPath, _layout.SettingsBackupPath, ignoreMetadataErrors: true);
                // Then mirror the freshly committed valid state to .bak so a later corruption never drops the newest profile.
                var bakTemp = _layout.SettingsBackupPath + $".{Guid.NewGuid():N}.tmp";
                File.Copy(_layout.SettingsPath, bakTemp, overwrite: true);
                File.Move(bakTemp, _layout.SettingsBackupPath, overwrite: true);
            }
            else
            {
                File.Move(tempPath, _layout.SettingsPath);
                File.Copy(_layout.SettingsPath, _layout.SettingsBackupPath, overwrite: true);
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private void PreserveCorruptFile(string path)
    {
        try
        {
            var copy = path + $".corrupt-{DateTimeOffset.Now:yyyyMMdd-HHmmss}";
            File.Copy(path, copy, overwrite: true);
        }
        catch { }
    }

    private void PruneBackups(int maxKeep)
    {
        try
        {
            var files = ListBackups();
            for (var i = maxKeep; i < files.Count; i++)
                files[i].Delete();
        }
        catch { }
    }

    private static AppStateDocument? TryReadAndValidate(string path)
    {
        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var doc = JsonSerializer.Deserialize<AppStateDocument>(json, JsonOptions);
            if (doc is null || doc.SchemaVersion < 1 || doc.Profiles is null || doc.Preferences is null)
                return null;
            ValidateDocument(doc);
            return doc;
        }
        catch
        {
            return null;
        }
    }

    private static void ValidateDocument(AppStateDocument doc)
    {
        doc.Preferences.NotificationDurationSeconds = Math.Clamp(doc.Preferences.NotificationDurationSeconds, 2, 30);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in doc.Profiles)
        {
            PathGuard.ThrowIfInvalidProfileId(p.Id);
            if (!seen.Add(p.Id))
                throw new SwitcherException($"Обнаружен дублирующийся ID профиля: {p.Id}");
            if (string.IsNullOrWhiteSpace(p.DisplayName))
                throw new SwitcherException($"У профиля {p.Id} пустое отображаемое имя.");
            if (!PathGuard.IsValidHexColor(p.AccentColorHex))
                p.AccentColorHex = ProfilePalette.DefaultAccents[0];
        }
    }
}
