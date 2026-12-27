using System.IO;
using System.Media;
using System.Text.Json.Nodes;
using System.Windows;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Security;

namespace ChatGPT.SwitcherQ.App;

public sealed class CustomNotificationService : IDisposable
{
    private const int MaxVisiblePopups = 4;
    private const double EdgeMargin = 14;
    private const double StackGap = 8;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> ChimeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CustomNotificationWindow> _active = new();
    private bool _disposed;

    public void Show(ProfileNotificationPayload payload, int durationSeconds, Action? onActivate = null)
    {
        if (_disposed) return;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => ShowOnUiThread(payload, durationSeconds, onActivate));
            return;
        }
        ShowOnUiThread(payload, durationSeconds, onActivate);
    }

    public CustomNotificationWindow ShowStandaloneAndWait(
        ProfileNotificationPayload payload,
        int durationSeconds,
        Action? onActivate = null)
    {
        var win = CreateAndPosition(payload, durationSeconds, onActivate);
        if (payload.PlaySound) PlayChimeAsync(payload.SoundKey);
        win.Show();
        RepositionStack();
        return win;
    }

    private void ShowOnUiThread(ProfileNotificationPayload payload, int durationSeconds, Action? onActivate)
    {
        if (_disposed) return;
        while (_active.Count >= MaxVisiblePopups)
        {
            var oldest = _active[0];
            _active.RemoveAt(0);
            oldest.Dismiss();
        }

        var win = CreateAndPosition(payload, durationSeconds, onActivate);
        if (payload.PlaySound) PlayChimeAsync(payload.SoundKey);
        win.Show();
        RepositionStack();
    }

    private CustomNotificationWindow CreateAndPosition(
        ProfileNotificationPayload payload,
        int durationSeconds,
        Action? onActivate)
    {
        CustomNotificationWindow? win = null;
        win = new CustomNotificationWindow(
            payload,
            durationSeconds,
            onActivate,
            onDismissed: closed =>
            {
                _active.Remove(closed);
                RepositionStack();
            });
        _active.Add(win);
        win.SizeChanged += (_, _) => RepositionStack();
        return win;
    }

    private void RepositionStack()
    {
        var area = SystemParameters.WorkArea;
        var bottomY = area.Bottom - EdgeMargin;
        for (var i = _active.Count - 1; i >= 0; i--)
        {
            var w = _active[i];
            var h = w.ActualHeight > 10 ? w.ActualHeight : 112;
            var left = area.Right - w.Width - EdgeMargin;
            var top = bottomY - h;
            w.Left = left;
            w.Top = top;
            bottomY = top - StackGap;
        }
    }

    public static (string Title, string Message, string? EventType) ParseCodexNotifyEvent(string? rawJsonPayload)
    {
        var fallbackTitle = Loc.T("Задача завершена", "Task completed");
        var fallbackMsg = Loc.T("Нажмите, чтобы перейти к окну профиля.", "Click to focus this profile window.");
        if (string.IsNullOrWhiteSpace(rawJsonPayload))
            return (fallbackTitle, fallbackMsg, null);

        try
        {
            var node = JsonNode.Parse(rawJsonPayload) as JsonObject;
            if (node is null)
                return (fallbackTitle, Truncate(SecretRedactor.Redact(rawJsonPayload, true), 180), null);

            var eventType = node["type"]?.GetValue<string>()?.Trim();
            var title = eventType?.ToLowerInvariant() switch
            {
                "agent-turn-complete" or "turn-complete" or "turn-ended" => Loc.T("Ответ готов", "Response ready"),
                "approval-requested" or "needs-approval" => Loc.T("Требуется подтверждение", "Approval required"),
                "task-failed" or "error" => Loc.T("Ошибка выполнения", "Task failed"),
                _ => node["title"]?.GetValue<string>() ?? fallbackTitle
            };

            var assistantMsg = node["last-assistant-message"]?.GetValue<string>()
                ?? node["last_assistant_message"]?.GetValue<string>()
                ?? node["message"]?.GetValue<string>();
            var cwd = node["cwd"]?.GetValue<string>();
            var folder = string.IsNullOrWhiteSpace(cwd) ? null : Path.GetFileName(cwd.TrimEnd('\\', '/'));

            string preview;
            if (!string.IsNullOrWhiteSpace(assistantMsg))
            {
                var cleaned = CollapseWhitespace(SecretRedactor.Redact(assistantMsg, true));
                preview = string.IsNullOrWhiteSpace(folder) ? cleaned : $"[{folder}] {cleaned}";
            }
            else if (!string.IsNullOrWhiteSpace(folder))
            {
                preview = Loc.T($"Проект: {folder}", $"Project: {folder}");
            }
            else
            {
                preview = fallbackMsg;
            }

            return (title, Truncate(preview, 180), eventType);
        }
        catch
        {
            return (fallbackTitle, Truncate(CollapseWhitespace(SecretRedactor.Redact(rawJsonPayload, true)), 180), null);
        }
    }

    public static void PlayChimeAsync(string? soundKey = "sunset")
    {
        if (string.Equals(soundKey, "mute", StringComparison.OrdinalIgnoreCase))
            return;
        var key = string.IsNullOrWhiteSpace(soundKey) ? "sunset" : soundKey;
        _ = Task.Run(() =>
        {
            try
            {
                var bytes = ChimeCache.GetOrAdd(key, GenerateHarmonicChimeWav);
                using var ms = new MemoryStream(bytes, writable: false);
                using var player = new SoundPlayer(ms);
                player.PlaySync();
            }
            catch
            {
                // Audio device unavailable must never break notifications.
            }
        });
    }

    /// <summary>
    /// Synthesizes distinct warm harmonic bell chimes per profile so users can tell which account finished by ear.
    /// </summary>
    private static byte[] GenerateHarmonicChimeWav(string soundKey)
    {
        (double Freq, double Start, double Dur, double Amp)[] notes = soundKey.ToLowerInvariant() switch
        {
            "aurora" => new[]
            {
                (523.25, 0.000, 0.24, 0.20), // C5
                (783.99, 0.085, 0.27, 0.22)  // G5
            },
            "pulse" => new[]
            {
                (440.00, 0.000, 0.16, 0.18), // A4
                (659.25, 0.070, 0.18, 0.18), // E5
                (880.00, 0.140, 0.24, 0.20)  // A5
            },
            "crystal" => new[]
            {
                (587.33, 0.000, 0.22, 0.18), // D5
                (880.00, 0.075, 0.28, 0.22)  // A5
            },
            "ember" => new[]
            {
                (392.00, 0.000, 0.24, 0.20), // G4
                (587.33, 0.095, 0.27, 0.22)  // D5
            },
            _ => new[] // sunset
            {
                (659.25, 0.000, 0.24, 0.20), // E5
                (987.77, 0.085, 0.27, 0.22)  // B5
            }
        };

        const int sampleRate = 44100;
        const double durationSec = 0.40;
        var sampleCount = (int)(sampleRate * durationSec);
        using var ms = new MemoryStream(44 + sampleCount * 2);
        using var bw = new BinaryWriter(ms);

        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + sampleCount * 2);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(sampleCount * 2);

        for (var i = 0; i < sampleCount; i++)
        {
            var t = (double)i / sampleRate;
            double sample = 0;
            foreach (var n in notes)
            {
                if (t < n.Start || t > n.Start + n.Dur) continue;
                var lt = t - n.Start;
                var env = Math.Min(1.0, lt / 0.008) * Math.Exp(-lt * 12.0);
                sample += n.Amp * env * (Math.Sin(2 * Math.PI * n.Freq * lt) + 0.16 * Math.Sin(4 * Math.PI * n.Freq * lt));
            }
            var pcm = (short)Math.Clamp(sample * short.MaxValue, short.MinValue, short.MaxValue);
            bw.Write(pcm);
        }
        return ms.ToArray();
    }

    private static string CollapseWhitespace(string s) =>
        string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var w in _active.ToList())
            w.Dismiss();
        _active.Clear();
    }
}
