using System.Drawing;
using System.IO;
using System.Windows.Forms;
using ChatGPT.SwitcherQ.Core;

namespace ChatGPT.SwitcherQ.App;

public sealed class TrayService : IDisposable
{
    private readonly MainViewModel _vm;
    private readonly Action _onShowWindow;
    private readonly Action _onExitApp;
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon? _appIcon;
    private readonly Font _boldFont;
    private bool _disposed;

    public TrayService(MainViewModel vm, Action onShowWindow, Action onExitApp)
    {
        _vm = vm;
        _onShowWindow = onShowWindow;
        _onExitApp = onExitApp;

        _appIcon = LoadAppIcon();
        var menu = new ContextMenuStrip();
        _boldFont = new Font(menu.Font, FontStyle.Bold);
        menu.Opening += (_, _) => RebuildMenu();

        _notifyIcon = new NotifyIcon
        {
            Text = AppConstants.ProductName,
            Icon = _appIcon ?? SystemIcons.Application,
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.DoubleClick += (_, _) => _onShowWindow();
        RebuildMenu();
    }

    public void RebuildMenu()
    {
        if (_disposed) return;
        var menu = _notifyIcon.ContextMenuStrip;
        if (menu is null) return;

        // Keep NotifyIcon tooltip strictly <= 63 chars (WinForms hard limit).
        var unread = _vm.UnreadNotificationCount;
        var tip = unread > 0
            ? Loc.T($"{AppConstants.ProductName} ({unread} новых)", $"{AppConstants.ProductName} ({unread} new)")
            : AppConstants.ProductName;
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;

        // Dispose every old ToolStripItem to prevent GDI/USER handle leaks.
        while (menu.Items.Count > 0)
        {
            var old = menu.Items[0];
            menu.Items.RemoveAt(0);
            old.Dispose();
        }

        var openLauncher = new ToolStripMenuItem(Loc.T("Открыть ChatGPT Switcher Q", "Open ChatGPT Switcher Q"))
        {
            Font = _boldFont
        };
        openLauncher.Click += (_, _) => _onShowWindow();
        menu.Items.Add(openLauncher);

        var quickSwitch = new ToolStripMenuItem(Loc.T("Быстрый переключатель…", "Quick Switcher…"));
        quickSwitch.Click += (_, _) => _vm.OpenQuickSwitcherCommand.Execute(null);
        menu.Items.Add(quickSwitch);

        menu.Items.Add(new ToolStripSeparator());

        var mainLabel = _vm.MainIsRunning
            ? Loc.T("● Основной ChatGPT (работает)", "● Main ChatGPT (running)")
            : Loc.T("○ Основной ChatGPT", "○ Main ChatGPT");
        var mainItem = new ToolStripMenuItem(mainLabel);
        mainItem.Click += (_, _) => _vm.OpenMainCommand.Execute(null);
        menu.Items.Add(mainItem);

        if (_vm.ProfileCards.Count > 0)
        {
            menu.Items.Add(new ToolStripSeparator());
            foreach (var card in _vm.ProfileCards.ToList())
            {
                var dot = card.Status == ProfileRuntimeStatus.Running ? "● " : "○ ";
                var item = new ToolStripMenuItem($"{dot}{card.DisplayName}");
                var captured = card;
                item.Click += (_, _) => _vm.LaunchOrFocusProfileCommand.Execute(captured);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new ToolStripSeparator());

        var openAll = new ToolStripMenuItem(Loc.T("Открыть все аккаунты", "Open All Accounts"));
        openAll.Click += (_, _) => _vm.OpenAllCommand.Execute(null);
        menu.Items.Add(openAll);

        var closeAll = new ToolStripMenuItem(Loc.T("Закрыть управляемые аккаунты", "Close All Managed Accounts"));
        closeAll.Click += (_, _) => _vm.CloseAllCommand.Execute(null);
        menu.Items.Add(closeAll);

        menu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem(Loc.T("Выход", "Exit"));
        exitItem.Click += (_, _) => _onExitApp();
        menu.Items.Add(exitItem);
    }

    public void UpdateTooltipUnreadCount(int unread)
    {
        if (_disposed) return;
        var tip = unread > 0
            ? Loc.T($"{AppConstants.ProductName} ({unread} новых)", $"{AppConstants.ProductName} ({unread} new)")
            : AppConstants.ProductName;
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public void ShowBalloon(string title, string text)
    {
        if (_disposed) return;
        _notifyIcon.ShowBalloonTip(2500, title, text, ToolTipIcon.Info);
    }

    private static Icon? LoadAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
                return Icon.ExtractAssociatedIcon(exe);
        }
        catch { }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        var menu = _notifyIcon.ContextMenuStrip;
        if (menu is not null)
        {
            while (menu.Items.Count > 0)
            {
                var old = menu.Items[0];
                menu.Items.RemoveAt(0);
                old.Dispose();
            }
            menu.Dispose();
        }
        _notifyIcon.Dispose();
        _boldFont.Dispose();
        _appIcon?.Dispose();
    }
}
