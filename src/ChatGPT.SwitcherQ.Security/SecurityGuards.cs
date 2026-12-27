using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChatGPT.SwitcherQ.Core;

namespace ChatGPT.SwitcherQ.Security;

public static partial class PathGuard
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> ReservedControlNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "settings.json", "settings.json.bak", "accounts.json", "accounts.lock", ".lock", "switcher.log", "profiles", "logs", "cache", "backups"
    };

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,31}$")]
    private static partial Regex ValidProfileIdRegex();

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColorRegex();

    public static bool IsValidProfileId(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return false;
        if (!ValidProfileIdRegex().IsMatch(profileId)) return false;
        if (ReservedDeviceNames.Contains(profileId)) return false;
        if (ReservedControlNames.Contains(profileId)) return false;
        return true;
    }

    public static void ThrowIfInvalidProfileId(string? profileId)
    {
        if (!IsValidProfileId(profileId))
            throw new SwitcherException($"Недопустимый идентификатор профиля: '{profileId}'.");
    }

    public static bool IsValidHexColor(string? hex) =>
        !string.IsNullOrWhiteSpace(hex) && HexColorRegex().IsMatch(hex);

    public static string SanitizeFileLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "manual";
        var cleaned = label.Replace("..", "_");
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        invalid.Add('/');
        invalid.Add('\\');
        invalid.Add(':');
        var sb = new StringBuilder(cleaned.Length);
        foreach (var ch in cleaned)
        {
            if (!invalid.Contains(ch) && !char.IsControl(ch))
                sb.Append(ch);
            else
                sb.Append('_');
        }
        var result = sb.ToString().Trim(' ', '.', '_');
        if (result.Length > 32) result = result[..32].Trim(' ', '.', '_');
        return result.Length == 0 ? "manual" : result;
    }

    public static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static bool IsStrictlyInside(string candidatePath, string parentDirectory)
    {
        var fullCandidate = NormalizePath(candidatePath);
        var fullParent = NormalizePath(parentDirectory);
        if (string.Equals(fullCandidate, fullParent, StringComparison.OrdinalIgnoreCase))
            return false;
        return fullCandidate.StartsWith(fullParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static void AssertSafeProfileDirectory(AppLayout layout, string profileId)
    {
        ThrowIfInvalidProfileId(profileId);
        var dir = layout.GetProfileRoot(profileId);
        if (!IsStrictlyInside(dir, layout.ProfilesDirectory))
            throw new SwitcherException("Путь профиля выходит за пределы разрешённого каталога.");
        if (Directory.Exists(dir) || File.Exists(dir))
        {
            var attrs = File.GetAttributes(dir);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new SwitcherException("Каталог профиля является символической ссылкой или junction — операция заблокирована.");
        }
    }

    public static bool ContainsReparsePoint(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory)) return false;
        var rootAttrs = File.GetAttributes(rootDirectory);
        if ((rootAttrs & FileAttributes.ReparsePoint) != 0) return true;

        var stack = new Stack<string>();
        stack.Push(rootDirectory);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
                if ((attrs & FileAttributes.Directory) != 0) stack.Push(entry);
            }
        }
        return false;
    }

    public static void SafeDeleteProfileDirectory(AppLayout layout, string profileId)
    {
        AssertSafeProfileDirectory(layout, profileId);
        var dir = layout.GetProfileRoot(profileId);
        if (!Directory.Exists(dir)) return;
        if (ContainsReparsePoint(dir))
            throw new SwitcherException("Внутри каталога профиля обнаружена ссылка (reparse point) — удаление отменено.");

        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            var dirAttrs = File.GetAttributes(current);
            if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                throw new SwitcherException("Внутри каталога профиля обнаружена ссылка (reparse point) — удаление отменено.");
            if ((dirAttrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(current, dirAttrs & ~FileAttributes.ReadOnly);

            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new SwitcherException("Внутри каталога профиля обнаружена ссылка (reparse point) — удаление отменено.");
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    stack.Push(entry);
                }
                else if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                }
            }
        }

        Directory.Delete(dir, recursive: true);
    }
}

public static class SecretRedactor
{
    private static readonly Regex JwtRegex = new(@"eyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{4,}", RegexOptions.Compiled);
    private static readonly Regex ApiKeyRegex = new(@"\bsk-[A-Za-z0-9_-]{16,}\b", RegexOptions.Compiled);
    private static readonly Regex BearerRegex = new(@"(?i)(Bearer\s+)[A-Za-z0-9._~+/=-]+", RegexOptions.Compiled);

    public static string Redact(string? input, bool redactUserProfilePath = false)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var text = JwtRegex.Replace(input, "[REDACTED_JWT]");
        text = ApiKeyRegex.Replace(text, "[REDACTED_KEY]");
        text = BearerRegex.Replace(text, "$1[REDACTED]");
        if (redactUserProfilePath)
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile))
                text = text.Replace(userProfile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
            var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localApp))
                text = text.Replace(localApp, "%LOCALAPPDATA%", StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }
}

/// <summary>
/// Reads ONLY non-secret public display claims (email, name, plan) from a profile's own auth.json.
/// Never caches, copies, logs, or returns access_token, refresh_token, id_token, or API keys.
/// Identity comparison uses a one-way SHA-256 hash.
/// </summary>
public static class AuthClaimsReader
{
    private const string AuthClaimNamespace = "https://api.openai.com/auth";

    public static AccountDisplayInfo? ReadDisplayInfo(string codexHome)
    {
        var authPath = Path.Combine(codexHome, "auth.json");
        if (!File.Exists(authPath)) return null;

        try
        {
            var info = new FileInfo(authPath);
            if (info.Length == 0 || info.Length > 2 * 1024 * 1024) return null;

            using var stream = new FileStream(authPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var root = JsonNode.Parse(stream) as JsonObject;
            if (root is null) return null;

            var tokens = root["tokens"] as JsonObject;
            var mode = GetString(root["auth_mode"]) ?? (tokens is not null ? "chatgpt" : "apikey");

            if (string.Equals(mode, "apikey", StringComparison.OrdinalIgnoreCase) || tokens is null)
            {
                return !string.IsNullOrWhiteSpace(GetString(root["OPENAI_API_KEY"]))
                    ? new AccountDisplayInfo("apikey", null, null, null, null)
                    : null;
            }

            var idToken = GetString(tokens["id_token"]);
            if (string.IsNullOrWhiteSpace(idToken)) return null;

            var claims = DecodeJwtPayload(idToken);
            if (claims is null) return null;

            var authObj = claims[AuthClaimNamespace] as JsonObject;
            var email = GetString(claims["email"]);
            var name = GetString(claims["name"]);
            var plan = GetString(authObj?["chatgpt_plan_type"]);
            var userId = GetString(authObj?["chatgpt_user_id"]) ?? GetString(authObj?["user_id"]) ?? GetString(claims["sub"]);
            var workspaceId = GetString(authObj?["chatgpt_account_id"]) ?? GetString(tokens["account_id"]);

            string? hash = null;
            var identityKey = userId ?? email?.ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(identityKey))
            {
                var raw = Encoding.UTF8.GetBytes($"{identityKey}|{workspaceId ?? ""}");
                hash = Convert.ToHexStringLower(SHA256.HashData(raw));
            }

            return new AccountDisplayInfo("chatgpt", email, name, plan, hash);
        }
        catch
        {
            return null;
        }
    }

    public static JsonObject? DecodeJwtPayload(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;
        var b64 = parts[1].Replace('-', '+').Replace('_', '/');
        var pad = (4 - b64.Length % 4) % 4;
        if (pad > 0) b64 += new string('=', pad);
        try
        {
            var bytes = Convert.FromBase64String(b64);
            return JsonNode.Parse(bytes) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static string? GetString(JsonNode? node)
    {
        try { return node?.GetValue<string>(); }
        catch { return null; }
    }
}
