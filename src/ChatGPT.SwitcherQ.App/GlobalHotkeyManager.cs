using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ChatGPT.SwitcherQ.App;

public sealed class GlobalHotkeyManager : IDisposable
{
    private const int HotkeyId = 0x51C1;
    private const int WM_HOTKEY = 0x0312;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;

    private const uint VK_SPACE = 0x20;
    private const uint VK_Q = 0x51;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly IntPtr _hwnd;
    private readonly HwndSource? _source;
    private bool _registered;
    private bool _disposed;

    public event EventHandler? HotkeyPressed;

    public GlobalHotkeyManager(Window ownerWindow)
    {
        // EnsureHandle guarantees hotkey works even when launching minimized directly to system tray.
        _hwnd = new WindowInteropHelper(ownerWindow).EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
    }

    public bool ApplyPreset(string? preset)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return false;
        UnregisterCurrent();

        if (string.IsNullOrWhiteSpace(preset) || string.Equals(preset, "None", StringComparison.OrdinalIgnoreCase))
            return true;

        var parsed = preset.Trim() switch
        {
            "Ctrl+Alt+Space" => (Mods: MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, Vk: VK_SPACE),
            "Ctrl+Shift+Q" => (Mods: MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, Vk: VK_Q),
            "Alt+Shift+Q" => (Mods: MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, Vk: VK_Q),
            _ => (Mods: 0u, Vk: 0u)
        };
        if (parsed.Vk == 0) return false;

        _registered = RegisterHotKey(_hwnd, HotkeyId, parsed.Mods, parsed.Vk);
        return _registered;
    }

    private void UnregisterCurrent()
    {
        if (_registered && _hwnd != IntPtr.Zero)
        {
            try { UnregisterHotKey(_hwnd, HotkeyId); } catch { }
            _registered = false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterCurrent();
        _source?.RemoveHook(WndProc);
    }
}
