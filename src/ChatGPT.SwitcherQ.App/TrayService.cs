using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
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
    private readonly Bitmap? _appBitmap;
    private readonly Font _menuFont;
    private readonly Font _boldFont;
    private readonly Font _hintFont;
    private readonly List<Image> _menuImages = new();
    private bool _disposed;

    public TrayService(MainViewModel vm, Action onShowWindow, Action onExitApp)
    {
        _vm = vm;
        _onShowWindow = onShowWindow;
        _onExitApp = onExitApp;

        _appIcon = LoadAppIcon();
        _appBitmap = _appIcon is not null ? SafeIconToBitmap(_appIcon, 24) : null;

        _menuFont = CreatePreferredFont(9.5f, FontStyle.Regular);
        _boldFont = CreatePreferredFont(9.5f, FontStyle.Bold);
        _hintFont = CreatePreferredFont(8.25f, FontStyle.Regular);

        var menu = CreateStyledMenu(_menuFont, _hintFont);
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

    public static ContextMenuStrip CreateStyledMenu(Font baseFont, Font? hintFont = null)
    {
        var resolvedHint = hintFont ?? baseFont;
        var menu = new SunsetContextMenuStrip
        {
            Font = baseFont,
            Renderer = new SunsetTrayRenderer(resolvedHint),
            ShowImageMargin = true,
            ShowCheckMargin = false,
            ImageScalingSize = new Size(20, 20),
            BackColor = SunsetTrayColors.Surface,
            ForeColor = SunsetTrayColors.TextPrimary,
            Padding = new Padding(0, 6, 0, 6),
            DropShadowEnabled = true,
            AutoClose = true
        };
        return menu;
    }

    public void RebuildMenu()
    {
        if (_disposed) return;
        var menu = _notifyIcon.ContextMenuStrip;
        if (menu is null) return;

        // Keep NotifyIcon tooltip strictly <= 63 chars (WinForms hard limit).
        UpdateTooltipUnreadCount(_vm.UnreadNotificationCount);

        ClearMenuItems(menu);
        DisposeTransientImages();

        var openLauncher = CreateItem(
            Loc.T("Открыть ChatGPT Switcher Q", "Open ChatGPT Switcher Q"),
            new TrayItemMeta(TrayItemKind.Launcher, SunsetTrayColors.SunsetOrange, RightHint: null),
            _boldFont,
            image: _appBitmap);
        openLauncher.Click += (_, _) => _onShowWindow();
        menu.Items.Add(openLauncher);

        var hotkey = _vm.Preferences.QuickSwitcherHotkey;
        var quickSwitch = CreateItem(
            Loc.T("Быстрый переключатель…", "Quick Switcher…"),
            new TrayItemMeta(TrayItemKind.QuickSwitch, SunsetTrayColors.SoftLavender, RightHint: string.IsNullOrWhiteSpace(hotkey) ? null : hotkey),
            _menuFont);
        quickSwitch.Click += (_, _) => _vm.OpenQuickSwitcherCommand.Execute(null);
        menu.Items.Add(quickSwitch);

        menu.Items.Add(CreateSeparator());

        var mainStatus = _vm.MainIsRunning ? ProfileRuntimeStatus.Running : ProfileRuntimeStatus.NotRunning;
        var mainHint = _vm.MainIsRunning ? Loc.T("работает", "running") : null;
        var mainItem = CreateItem(
            Loc.T("Основной ChatGPT", "Main ChatGPT"),
            new TrayItemMeta(TrayItemKind.MainProfile, SunsetTrayColors.SoftLavender, mainStatus, mainHint),
            _menuFont);
        mainItem.Click += (_, _) => _vm.OpenMainCommand.Execute(null);
        menu.Items.Add(mainItem);

        if (_vm.ProfileCards.Count > 0)
        {
            menu.Items.Add(CreateSeparator());
            foreach (var card in _vm.ProfileCards.ToList())
            {
                var badgeBmp = LoadBadgeBitmapSafe(_vm.Layout.GetActiveBadgePngPath(card.Id));
                if (badgeBmp is not null)
                    _menuImages.Add(badgeBmp);

                var accent = ParseColorOrFallback(card.AccentColorHex, SunsetTrayColors.SunsetOrange);
                var hint = GetStatusHint(card.Status);
                var item = CreateItem(
                    EscapeMnemonic(card.DisplayName),
                    new TrayItemMeta(TrayItemKind.Profile, accent, card.Status, hint),
                    _menuFont,
                    image: badgeBmp);
                var captured = card;
                item.Click += (_, _) => _vm.LaunchOrFocusProfileCommand.Execute(captured);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(CreateSeparator());

        var openAll = CreateItem(
            Loc.T("Открыть все аккаунты", "Open All Accounts"),
            new TrayItemMeta(TrayItemKind.OpenAll, SunsetTrayColors.SunsetOrange),
            _menuFont);
        openAll.Click += (_, _) => _vm.OpenAllCommand.Execute(null);
        menu.Items.Add(openAll);

        var closeAll = CreateItem(
            Loc.T("Закрыть управляемые аккаунты", "Close All Managed Accounts"),
            new TrayItemMeta(TrayItemKind.CloseAll, SunsetTrayColors.TextSecondary),
            _menuFont);
        closeAll.Click += (_, _) => _vm.CloseAllCommand.Execute(null);
        menu.Items.Add(closeAll);

        menu.Items.Add(CreateSeparator());

        var exitItem = CreateItem(
            Loc.T("Выход", "Exit"),
            new TrayItemMeta(TrayItemKind.Exit, SunsetTrayColors.Error),
            _menuFont);
        exitItem.Click += (_, _) => _onExitApp();
        menu.Items.Add(exitItem);
    }

    public static ToolStripMenuItem CreateItem(
        string text,
        TrayItemMeta meta,
        Font font,
        Image? image = null)
    {
        var item = new ToolStripMenuItem(text)
        {
            Font = font,
            ForeColor = SunsetTrayColors.TextPrimary,
            Tag = meta,
            Image = image,
            ImageScaling = ToolStripItemImageScaling.SizeToFit,
            Padding = new Padding(6, 6, 18, 6),
            Margin = new Padding(0, 1, 0, 1),
            AutoSize = true
        };
        if (!string.IsNullOrWhiteSpace(meta.RightHint))
            item.ShortcutKeyDisplayString = meta.RightHint;
        return item;
    }

    public static ToolStripSeparator CreateSeparator() => new()
    {
        Margin = new Padding(0, 4, 0, 4),
        AutoSize = false,
        Height = 9
    };

    public static string? GetStatusHint(ProfileRuntimeStatus status) => status switch
    {
        ProfileRuntimeStatus.Running => Loc.T("работает", "running"),
        ProfileRuntimeStatus.Starting => Loc.T("запуск…", "starting…"),
        ProfileRuntimeStatus.AuthRequired => Loc.T("вход", "sign in"),
        ProfileRuntimeStatus.LaunchError => Loc.T("ошибка", "error"),
        _ => null
    };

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

    private static string EscapeMnemonic(string text) => text.Replace("&", "&&");

    private static Color ParseColorOrFallback(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try { return ColorTranslator.FromHtml(hex); }
        catch { return fallback; }
    }

    private static Bitmap? LoadBadgeBitmapSafe(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            using var tmp = Image.FromStream(ms);
            return new Bitmap(tmp);
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap? SafeIconToBitmap(Icon icon, int size)
    {
        try
        {
            using var sized = new Icon(icon, new Size(size, size));
            return sized.ToBitmap();
        }
        catch
        {
            try { return icon.ToBitmap(); }
            catch { return null; }
        }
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

    public static Font CreatePreferredFont(float sizePt, FontStyle style)
    {
        try
        {
            using var probe = new Font("Segoe UI Variable Text", sizePt, style, GraphicsUnit.Point);
            if (string.Equals(probe.Name, "Segoe UI Variable Text", StringComparison.OrdinalIgnoreCase))
                return new Font("Segoe UI Variable Text", sizePt, style, GraphicsUnit.Point);
        }
        catch { }
        return new Font("Segoe UI", sizePt, style, GraphicsUnit.Point);
    }

    private static void ClearMenuItems(ToolStrip menu)
    {
        // Dispose every old ToolStripItem to prevent GDI/USER handle leaks.
        while (menu.Items.Count > 0)
        {
            var old = menu.Items[0];
            menu.Items.RemoveAt(0);
            old.Dispose();
        }
    }

    private void DisposeTransientImages()
    {
        foreach (var img in _menuImages)
            img.Dispose();
        _menuImages.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        var menu = _notifyIcon.ContextMenuStrip;
        if (menu is not null)
        {
            ClearMenuItems(menu);
            menu.Dispose();
        }
        DisposeTransientImages();
        _notifyIcon.Dispose();
        _boldFont.Dispose();
        _menuFont.Dispose();
        _hintFont.Dispose();
        _appBitmap?.Dispose();
        _appIcon?.Dispose();
    }
}

public enum TrayItemKind
{
    Action,
    Launcher,
    QuickSwitch,
    MainProfile,
    Profile,
    OpenAll,
    CloseAll,
    Exit
}

public sealed record TrayItemMeta(
    TrayItemKind Kind,
    Color Accent,
    ProfileRuntimeStatus Status = ProfileRuntimeStatus.NotRunning,
    string? RightHint = null);

internal static class SunsetTrayColors
{
    public static readonly Color Surface = Color.FromArgb(24, 22, 34);           // #181622
    public static readonly Color SurfaceTop = Color.FromArgb(30, 26, 42);        // #1E1A2A
    public static readonly Color Border = Color.FromArgb(52, 245, 242, 248);     // translucent glass rim
    public static readonly Color Separator = Color.FromArgb(34, 245, 242, 248);  // subtle divider
    public static readonly Color HoverFill = Color.FromArgb(44, 255, 138, 91);   // warm sunset hover tint
    public static readonly Color HoverFillAlt = Color.FromArgb(36, 148, 103, 232);
    public static readonly Color HoverBorder = Color.FromArgb(110, 255, 138, 91);
    public static readonly Color DangerHoverFill = Color.FromArgb(48, 255, 100, 120);
    public static readonly Color DangerHoverBorder = Color.FromArgb(128, 255, 100, 120);

    public static readonly Color TextPrimary = Color.FromArgb(245, 242, 248);    // #F5F2F8
    public static readonly Color TextSecondary = Color.FromArgb(167, 161, 179);  // #A7A1B3
    public static readonly Color TextMuted = Color.FromArgb(127, 120, 142);      // #7F788E

    public static readonly Color SunsetOrange = Color.FromArgb(255, 138, 91);    // #FF8A5B
    public static readonly Color SoftLavender = Color.FromArgb(181, 155, 255);   // #B59BFF
    public static readonly Color Running = Color.FromArgb(94, 234, 212);         // #5EEAD4
    public static readonly Color Starting = Color.FromArgb(255, 194, 107);       // #FFC26B
    public static readonly Color Auth = Color.FromArgb(181, 155, 255);           // #B59BFF
    public static readonly Color Error = Color.FromArgb(255, 100, 120);          // #FF6478
}

internal sealed class SunsetContextMenuStrip : ContextMenuStrip
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            var dark = 1;
            _ = DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            var corner = DWMWCP_ROUND;
            _ = DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

            // Subtle dark glass perimeter ring (COLORREF: 0x00BBGGRR for #2D263C).
            var borderColor = 0x003C262D;
            _ = DwmSetWindowAttribute(Handle, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }
        catch
        {
            // Non-fatal fallback on older Windows builds.
        }
    }
}

internal sealed class SunsetTrayRenderer : ToolStripProfessionalRenderer
{
    private readonly Font _hintFont;

    public SunsetTrayRenderer(Font hintFont) : base(new SunsetTrayColorTable())
    {
        _hintFont = hintFont;
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        var g = e.Graphics;
        var rect = e.AffectedBounds;
        if (rect.Width <= 0 || rect.Height <= 0) return;

        using var bg = new LinearGradientBrush(
            rect,
            SunsetTrayColors.SurfaceTop,
            SunsetTrayColors.Surface,
            LinearGradientMode.Vertical);
        g.FillRectangle(bg, rect);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        // Suppress the default light/gray WinForms image gutter so the menu is one unified dark glass panel.
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var g = e.Graphics;
        var rect = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        using var pen = new Pen(SunsetTrayColors.Border, 1f);
        g.DrawRectangle(pen, rect);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var g = e.Graphics;
        var prevSmooth = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var rightEdge = e.ToolStrip is not null
            ? Math.Min(e.Item.Width, Math.Max(0, e.ToolStrip.Width - e.Item.Bounds.X - 2))
            : e.Item.Width;
        var bounds = new Rectangle(6, 1, Math.Max(0, rightEdge - 12), Math.Max(0, e.Item.Height - 2));

        if ((e.Item.Selected || e.Item.Pressed) && bounds.Width > 4 && bounds.Height > 4)
        {
            var isExit = e.Item.Tag is TrayItemMeta { Kind: TrayItemKind.Exit };
            using var path = CreateRoundedRect(bounds, 7);
            if (isExit)
            {
                using var fill = new SolidBrush(SunsetTrayColors.DangerHoverFill);
                using var border = new Pen(SunsetTrayColors.DangerHoverBorder, 1f);
                g.FillPath(fill, path);
                g.DrawPath(border, path);
            }
            else
            {
                using var fill = new LinearGradientBrush(
                    bounds,
                    SunsetTrayColors.HoverFill,
                    SunsetTrayColors.HoverFillAlt,
                    LinearGradientMode.Horizontal);
                using var border = new Pen(SunsetTrayColors.HoverBorder, 1f);
                g.FillPath(fill, path);
                g.DrawPath(border, path);
            }
        }

        // WinForms only calls OnRenderItemImage when item.Image != null, so draw vector glyphs here for image-less rows.
        if (e.Item is ToolStripMenuItem { Image: null, Tag: TrayItemMeta meta })
        {
            var size = 18;
            var box = new Rectangle(13, (e.Item.Height - size) / 2, size, size);
            DrawGlyph(g, box, meta);
        }

        g.SmoothingMode = prevSmooth;
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var g = e.Graphics;
        var y = e.Item.Height / 2;
        using var pen = new Pen(SunsetTrayColors.Separator, 1f);
        g.DrawLine(pen, 12, y, Math.Max(12, e.Item.Width - 12), y);
    }

    protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e)
    {
        if (e.Image is null) return;

        var g = e.Graphics;
        var prevSmooth = g.SmoothingMode;
        var prevInterp = g.InterpolationMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        var meta = e.Item.Tag as TrayItemMeta;
        var size = 18;
        var box = new Rectangle(13, (e.Item.Height - size) / 2, size, size);
        g.DrawImage(e.Image, box);
        if (meta is { Kind: TrayItemKind.Profile })
            DrawStatusDotOverlay(g, box, meta.Status);

        g.SmoothingMode = prevSmooth;
        g.InterpolationMode = prevInterp;
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        var meta = e.Item.Tag as TrayItemMeta;
        var isHint = e.Item is ToolStripMenuItem mi
            && !string.IsNullOrEmpty(mi.ShortcutKeyDisplayString)
            && string.Equals(e.Text, mi.ShortcutKeyDisplayString, StringComparison.Ordinal);

        var rightEdge = e.ToolStrip is not null
            ? Math.Min(e.Item.Width, Math.Max(0, e.ToolStrip.Width - e.Item.Bounds.X - 2))
            : e.Item.Width;

        if (isHint)
        {
            var hintColor = meta?.Kind switch
            {
                TrayItemKind.MainProfile or TrayItemKind.Profile => GetStatusColor(meta.Status),
                _ => SunsetTrayColors.TextMuted
            };
            var measured = TextRenderer.MeasureText(
                e.Graphics,
                e.Text,
                _hintFont,
                Size.Empty,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            var hintWidth = measured.Width + 2;
            var hintRect = new Rectangle(
                Math.Max(40, rightEdge - hintWidth - 16),
                0,
                hintWidth,
                e.Item.Height);
            TextRenderer.DrawText(
                e.Graphics,
                e.Text,
                _hintFont,
                hintRect,
                hintColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            return;
        }

        var textColor = meta?.Kind == TrayItemKind.Exit && (e.Item.Selected || e.Item.Pressed)
            ? SunsetTrayColors.Error
            : SunsetTrayColors.TextPrimary;

        var leftX = Math.Max(e.TextRectangle.X, 40);
        var textRect = new Rectangle(leftX, 0, Math.Max(0, rightEdge - leftX - 16), e.Item.Height);
        TextRenderer.DrawText(
            e.Graphics,
            e.Text,
            e.TextFont,
            textRect,
            textColor,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine);
    }

    private static void DrawGlyph(Graphics g, Rectangle box, TrayItemMeta meta)
    {
        switch (meta.Kind)
        {
            case TrayItemKind.MainProfile:
                DrawRoundedBadge(g, box, meta.Accent, "C");
                DrawStatusDotOverlay(g, box, meta.Status);
                break;

            case TrayItemKind.Profile:
                DrawStatusCircle(g, box, meta.Accent, meta.Status);
                break;

            case TrayItemKind.QuickSwitch:
                using (var pen = new Pen(meta.Accent, 1.6f))
                {
                    var d = (int)(box.Width * 0.56f);
                    g.DrawEllipse(pen, box.X + 2, box.Y + 2, d, d);
                    g.DrawLine(pen, box.X + 2 + d - 1, box.Y + 2 + d - 1, box.Right - 2, box.Bottom - 2);
                }
                break;

            case TrayItemKind.OpenAll:
                using (var brush = new SolidBrush(meta.Accent))
                {
                    var pts = new[]
                    {
                        new PointF(box.X + 4.5f, box.Y + 3f),
                        new PointF(box.Right - 3f, box.Y + box.Height / 2f),
                        new PointF(box.X + 4.5f, box.Bottom - 3f)
                    };
                    g.FillPolygon(brush, pts);
                }
                break;

            case TrayItemKind.CloseAll:
                using (var pen = new Pen(meta.Accent, 1.6f))
                {
                    var sq = Rectangle.Inflate(box, -4, -4);
                    using var p = CreateRoundedRect(sq, 2);
                    g.DrawPath(pen, p);
                }
                break;

            case TrayItemKind.Exit:
                using (var pen = new Pen(meta.Accent, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawLine(pen, box.X + 5, box.Y + 5, box.Right - 5, box.Bottom - 5);
                    g.DrawLine(pen, box.Right - 5, box.Y + 5, box.X + 5, box.Bottom - 5);
                }
                break;

            case TrayItemKind.Launcher:
                DrawRoundedBadge(g, box, meta.Accent, "Q");
                break;
        }
    }

    private static void DrawRoundedBadge(Graphics g, Rectangle box, Color accent, string letter)
    {
        using var path = CreateRoundedRect(box, 5);
        using var fill = new SolidBrush(Color.FromArgb(62, accent));
        using var border = new Pen(Color.FromArgb(165, accent), 1.1f);
        g.FillPath(fill, path);
        g.DrawPath(border, path);

        using var f = TrayService.CreatePreferredFont(Math.Max(7.0f, box.Height * 0.44f), FontStyle.Bold);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        var prevHint = g.TextRenderingHint;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var brush = new SolidBrush(SunsetTrayColors.TextPrimary);
        g.DrawString(letter, f, brush, new RectangleF(box.X, box.Y + 0.5f, box.Width, box.Height), sf);
        g.TextRenderingHint = prevHint;
    }

    private static void DrawStatusCircle(Graphics g, Rectangle box, Color accent, ProfileRuntimeStatus status)
    {
        using var path = CreateRoundedRect(box, 5);
        using var fill = new SolidBrush(Color.FromArgb(52, accent));
        using var border = new Pen(Color.FromArgb(150, accent), 1f);
        g.FillPath(fill, path);
        g.DrawPath(border, path);

        var dotSize = 6;
        var dotRect = new Rectangle(box.X + (box.Width - dotSize) / 2, box.Y + (box.Height - dotSize) / 2, dotSize, dotSize);
        if (status == ProfileRuntimeStatus.NotRunning)
        {
            using var ring = new Pen(SunsetTrayColors.TextMuted, 1.3f);
            g.DrawEllipse(ring, dotRect);
        }
        else
        {
            using var dot = new SolidBrush(GetStatusColor(status));
            g.FillEllipse(dot, dotRect);
        }
    }

    private static void DrawStatusDotOverlay(Graphics g, Rectangle box, ProfileRuntimeStatus status)
    {
        if (status == ProfileRuntimeStatus.NotRunning) return;

        var dotSize = 7;
        var cx = box.Right - dotSize + 2;
        var cy = box.Bottom - dotSize + 2;
        var cutout = new Rectangle(cx - 1, cy - 1, dotSize + 2, dotSize + 2);
        using (var bg = new SolidBrush(SunsetTrayColors.Surface))
            g.FillEllipse(bg, cutout);

        var dot = new Rectangle(cx, cy, dotSize, dotSize);
        using var brush = new SolidBrush(GetStatusColor(status));
        g.FillEllipse(brush, dot);
    }

    private static Color GetStatusColor(ProfileRuntimeStatus status) => status switch
    {
        ProfileRuntimeStatus.Running => SunsetTrayColors.Running,
        ProfileRuntimeStatus.Starting => SunsetTrayColors.Starting,
        ProfileRuntimeStatus.AuthRequired => SunsetTrayColors.Auth,
        ProfileRuntimeStatus.LaunchError => SunsetTrayColors.Error,
        _ => SunsetTrayColors.TextMuted
    };

    private static GraphicsPath CreateRoundedRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed class SunsetTrayColorTable : ProfessionalColorTable
{
    public override Color MenuBorder => SunsetTrayColors.Border;
    public override Color ToolStripDropDownBackground => SunsetTrayColors.Surface;
    public override Color ImageMarginGradientBegin => SunsetTrayColors.Surface;
    public override Color ImageMarginGradientMiddle => SunsetTrayColors.Surface;
    public override Color ImageMarginGradientEnd => SunsetTrayColors.Surface;
    public override Color SeparatorDark => SunsetTrayColors.Separator;
    public override Color SeparatorLight => Color.Transparent;
    public override Color MenuItemBorder => Color.Transparent;
    public override Color MenuItemSelected => Color.Transparent;
    public override Color MenuItemSelectedGradientBegin => Color.Transparent;
    public override Color MenuItemSelectedGradientEnd => Color.Transparent;
    public override Color MenuItemPressedGradientBegin => Color.Transparent;
    public override Color MenuItemPressedGradientEnd => Color.Transparent;
}
