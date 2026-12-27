using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ChatGPT.SwitcherQ.App;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Diagnostics;
using ChatGPT.SwitcherQ.Launcher;
using ChatGPT.SwitcherQ.ProcessManager;
using ChatGPT.SwitcherQ.Profiles;
using ChatGPT.SwitcherQ.Storage;
using ChatGPT.SwitcherQ.Updater;
using Xunit;

namespace ChatGPT.SwitcherQ.Tests;

public sealed class RenderVerification
{
    [Fact]
    public void MainWindow_RendersEmptyAndMultiProfileViewsCleanly()
    {
        Exception? failure = null;
        var outDir = Path.Combine(Path.GetTempPath(), "csq-render-verify");
        Directory.CreateDirectory(outDir);

        var t = new Thread(() =>
        {
            try
            {
                var app = System.Windows.Application.Current ?? new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Clear();
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/ChatGPT.SwitcherQ.UI;component/Themes/Tokens.SunsetDarkGlass.xaml") });
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/ChatGPT.SwitcherQ.UI;component/Themes/LiquidGlass.xaml") });
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/ChatGPT.SwitcherQ.UI;component/Themes/Strings.ru.xaml") });
                app.Resources["HexToBrush"] = new ChatGPT.SwitcherQ.UI.HexToBrushConverter();
                app.Resources["BoolToVis"] = new ChatGPT.SwitcherQ.UI.BoolToVisibilityConverter();
                app.Resources["NullToVis"] = new ChatGPT.SwitcherQ.UI.NullToVisibilityConverter();
                app.Resources["StatusToBrush"] = new ChatGPT.SwitcherQ.UI.StatusToBrushConverter();
                app.Resources["IconToGeo"] = new ChatGPT.SwitcherQ.UI.IconKeyToGeometryConverter();

                var temp = Path.Combine(Path.GetTempPath(), "csq-render-" + Guid.NewGuid().ToString("N"));
                var layout = new AppLayout(temp, Path.Combine(temp, "mc"), Path.Combine(temp, "me"), Path.Combine(temp, "la"));
                var logger = new SwitcherLogger(layout);
                var store = new AtomicStateStore(layout, logger);
                var profiles = new ProfileService(layout, store, logger);
                var detector = new PackageDetector(layout);
                var launcher = new ChatGptLauncher(detector, logger);
                var inspector = new NativeProcessInspector(layout.RuntimeLaunchersDirectory);
                var pm = new ProfileProcessManager(layout, profiles, launcher, inspector, new Win32WindowController(), logger);
                var diag = new DiagnosticsService(layout, launcher, pm, logger);
                var upd = new UpdateMetadataService();
                var notifs = new CustomNotificationService();
                var hooks = new CodexNotifyHookService(layout, logger);
                var vm = new MainViewModel(layout, store, profiles, launcher, pm, diag, upd, notifs, hooks, logger);
                vm.RefreshSnapshot();

                var win = new MainWindow(vm) { Width = 1220, Height = 820 };
                var content = (FrameworkElement)win.Content;
                win.Content = null;
                content.DataContext = vm;
                content.Resources = win.Resources;
                content.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, app.Resources["BrushTextPrimary"]);
                content.Measure(new System.Windows.Size(1220, 820));
                content.Arrange(new Rect(0, 0, 1220, 820));
                content.UpdateLayout();
                SavePng(content, Path.Combine(outDir, "render-empty-2cards.png"), 1220, 820);

                // Render with 3 profiles (1 pinned/running, 1 idle, 1 auth-required) + trailing add card (4 in one row!)
                var p1 = profiles.CreateProfile("Рабочий", "#FF8A5B", "briefcase", false);
                var p2 = profiles.CreateProfile("Личный", "#9467E8", "user", false);
                var p3 = profiles.CreateProfile("Клиент API", "#34D399", "code", false);
                profiles.TogglePinned(p1.Id);
                vm.ReloadStateAndRefresh();
                vm.ProfileCards[0].Status = ProfileRuntimeStatus.Running;
                vm.ProfileCards[0].Pid = 41204;
                vm.ProfileCards[0].Email = "work@example.com";
                vm.ProfileCards[0].PlanBadge = "Team";
                vm.RunningManagedCount = 1;
                vm.ProfileCards[1].Status = ProfileRuntimeStatus.NotRunning;
                vm.ProfileCards[1].Email = "personal@example.com";
                vm.ProfileCards[1].PlanBadge = "Plus";
                vm.ProfileCards[2].Status = ProfileRuntimeStatus.AuthRequired;
                content.Measure(new System.Windows.Size(1220, 820));
                content.Arrange(new Rect(0, 0, 1220, 820));
                content.UpdateLayout();
                SavePng(content, Path.Combine(outDir, "render-3profiles.png"), 1220, 820);

                // Render Add Account Wizard modal
                vm.OpenAddWizardCommand.Execute(null);
                content.Measure(new System.Windows.Size(1220, 820));
                content.Arrange(new Rect(0, 0, 1220, 820));
                content.UpdateLayout();
                SavePng(content, Path.Combine(outDir, "render-wizard.png"), 1220, 820);

                // Render 10-profile grid stress check
                vm.CloseAllModals();
                for (int i = 4; i <= 10; i++)
                    profiles.CreateProfile($"Аккаунт {i}", ProfilePalette.DefaultAccents[i % ProfilePalette.DefaultAccents.Count], ProfilePalette.IconKeys[i % ProfilePalette.IconKeys.Count], false);
                vm.ReloadStateAndRefresh();
                content.Measure(new System.Windows.Size(1220, 820));
                content.Arrange(new Rect(0, 0, 1220, 820));
                content.UpdateLayout();
                SavePng(content, Path.Combine(outDir, "render-10profiles.png"), 1220, 820);

                // Render Settings modal (showing Sync Plugins & MCP + Protocol Router controls)
                vm.OpenSettingsCommand.Execute(null);
                content.Measure(new System.Windows.Size(1220, 820));
                content.Arrange(new Rect(0, 0, 1220, 820));
                content.UpdateLayout();
                SavePng(content, Path.Combine(outDir, "render-settings.png"), 1220, 820);

                // Render ProtocolRouterWindow
                var routerWin = new ProtocolRouterWindow(
                    "codex://auth/callback?code=SECRET_SHOULD_NOT_SHOW&state=XYZ",
                    new List<RouterTargetItem>
                    {
                        new("1", false, p1, "Рабочий", "work@example.com", "#FF8A5B", true, true),
                        new("2", false, p2, "Личный", "personal@example.com", "#9467E8", false, false),
                        new("3", true, null, "Основной ChatGPT", "Стандартный профиль Microsoft Store", "#B59BFF", true, false)
                    });
                var routerContent = (FrameworkElement)routerWin.Content;
                routerWin.Content = null;
                routerContent.Resources = routerWin.Resources;
                routerContent.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, app.Resources["BrushTextPrimary"]);
                routerContent.Measure(new System.Windows.Size(470, 420));
                routerContent.Arrange(new Rect(0, 0, 470, 420));
                routerContent.UpdateLayout();
                SavePng(routerContent, Path.Combine(outDir, "render-protocol-router.png"), 470, 420);

                // Render CustomNotificationWindow
                var badgePng = Path.Combine(temp, "notif-badge.png");
                ProfileIconRenderer.SaveBadgeIcon(Path.Combine(temp, "notif-badge.ico"), badgePng, "#FF8A5B", "Рабочий", launcher.Installation.InstallLocation);
                var notifWin = new CustomNotificationWindow(
                    new ProfileNotificationPayload(
                        p1.Id,
                        "Ответ готов",
                        "[Switcher Q] Все изменения успешно собраны и проверены.",
                        "#FF8A5B",
                        badgePng,
                        "Рабочий",
                        PlaySound: false),
                    durationSeconds: 6,
                    onActivate: null,
                    onDismissed: _ => { });
                var notifContent = (FrameworkElement)notifWin.Content;
                notifWin.Content = null;
                notifContent.Resources = notifWin.Resources;
                notifContent.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, app.Resources["BrushTextPrimary"]);
                notifContent.Measure(new System.Windows.Size(372, 160));
                notifContent.Arrange(new Rect(0, 0, 372, 130));
                notifContent.UpdateLayout();
                SavePng(notifContent, Path.Combine(outDir, "render-custom-notification.png"), 372, 130);

                // Render Compact List View
                vm.CloseAllModals();
                vm.CompactViewMode = true;
                content.Measure(new System.Windows.Size(1220, 820));
                content.Arrange(new Rect(0, 0, 1220, 820));
                content.UpdateLayout();
                SavePng(content, Path.Combine(outDir, "render-compact-list.png"), 1220, 820);

                // Render QuickSwitcherWindow
                var qs = new QuickSwitcherWindow(new List<QuickSwitcherItem>
                {
                    new("1", false, p1, "Рабочий", "work@example.com", "#FF8A5B", true, "840 МБ"),
                    new("2", false, p2, "Личный", "personal@example.com", "#9467E8", false, null),
                    new("3", true, null, "Основной ChatGPT", "Default Microsoft Store", "#B59BFF", true, null)
                });
                var qsContent = (FrameworkElement)qs.Content;
                qs.Content = null;
                qsContent.Resources = qs.Resources;
                qsContent.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, app.Resources["BrushTextPrimary"]);
                qsContent.Measure(new System.Windows.Size(490, 360));
                qsContent.Arrange(new Rect(0, 0, 490, 360));
                qsContent.UpdateLayout();
                SavePng(qsContent, Path.Combine(outDir, "render-quick-switcher.png"), 490, 360);

                // Render v1.5.0 Edit Profile modal (with live taskbar icon preview & style picker)
                vm.OpenEditCommand.Execute(vm.ProfileCards[0]);
                content.Measure(new System.Windows.Size(1220, 820));
                content.Arrange(new Rect(0, 0, 1220, 820));
                content.UpdateLayout();
                SavePng(content, Path.Combine(outDir, "render-edit-modal.png"), 1220, 820);
                vm.CloseAllModals();

                // Render v1.5.0 badge contact sheet: briefcase, rocket, code, flame, ChatGptBadge, CustomImage
                var customIconSrc = Path.Combine(temp, "sample-custom.png");
                using (var cbmp = new System.Drawing.Bitmap(96, 96))
                using (var cg = System.Drawing.Graphics.FromImage(cbmp))
                {
                    cg.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using var bgBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
                        new System.Drawing.Rectangle(0, 0, 96, 96),
                        System.Drawing.Color.FromArgb(20, 184, 166),
                        System.Drawing.Color.FromArgb(59, 130, 246),
                        45f);
                    cg.FillRectangle(bgBrush, 0, 0, 96, 96);
                    using var dot = new System.Drawing.SolidBrush(System.Drawing.Color.White);
                    cg.FillEllipse(dot, 22, 22, 52, 52);
                    using var inner = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(244, 63, 94));
                    cg.FillEllipse(inner, 36, 36, 24, 24);
                    cbmp.Save(customIconSrc, System.Drawing.Imaging.ImageFormat.Png);
                }

                var samples = new (string Label, string Hex, string Key, ProfileIconStyle Style, string? Custom)[]
                {
                    ("briefcase", "#FF8A5B", "briefcase", ProfileIconStyle.ProfileSymbol, null),
                    ("rocket", "#9467E8", "rocket", ProfileIconStyle.ProfileSymbol, null),
                    ("code", "#34D399", "code", ProfileIconStyle.ProfileSymbol, null),
                    ("flame", "#F43F5E", "flame", ProfileIconStyle.ProfileSymbol, null),
                    ("ChatGPT", "#62B6FF", "sparkles", ProfileIconStyle.ChatGptBadge, null),
                    ("custom", "#F59E0B", "star", ProfileIconStyle.CustomImage, customIconSrc)
                };
                const int cell = 128;
                const int pad = 16;
                using (var sheet = new System.Drawing.Bitmap(samples.Length * (cell + pad) + pad, cell + 52))
                using (var sg = System.Drawing.Graphics.FromImage(sheet))
                using (var font = new System.Drawing.Font("Segoe UI", 11f, System.Drawing.FontStyle.Bold))
                using (var textBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(240, 240, 248)))
                using (var sf = new System.Drawing.StringFormat { Alignment = System.Drawing.StringAlignment.Center })
                {
                    sg.Clear(System.Drawing.Color.FromArgb(24, 22, 34));
                    for (int i = 0; i < samples.Length; i++)
                    {
                        var s = samples[i];
                        var x = pad + i * (cell + pad);
                        using var iconBmp = ProfileIconRenderer.RenderPreviewBitmap(
                            cell, s.Hex, "Work", launcher.Installation.InstallLocation, s.Key, s.Style, s.Custom);
                        sg.DrawImage(iconBmp, x, 12, cell, cell);
                        sg.DrawString(s.Label, font, textBrush, x + cell / 2f, cell + 18, sf);
                    }
                    sheet.Save(Path.Combine(outDir, "render-v15-badges.png"), System.Drawing.Imaging.ImageFormat.Png);
                }

                // Render v1.6.1 Sunset Dark Liquid Glass system tray menu
                using (var baseFont = TrayService.CreatePreferredFont(9.5f, System.Drawing.FontStyle.Regular))
                using (var boldFont = TrayService.CreatePreferredFont(9.5f, System.Drawing.FontStyle.Bold))
                using (var hintFont = TrayService.CreatePreferredFont(8.25f, System.Drawing.FontStyle.Regular))
                using (var trayMenu = TrayService.CreateStyledMenu(baseFont, hintFont))
                using (var profileBadge1 = ProfileIconRenderer.RenderPreviewBitmap(
                    24, "#FF8A5B", "Work", launcher.Installation.InstallLocation, "briefcase", ProfileIconStyle.ProfileSymbol, null))
                using (var profileBadge2 = ProfileIconRenderer.RenderPreviewBitmap(
                    24, "#9467E8", "Dev", launcher.Installation.InstallLocation, "code", ProfileIconStyle.ProfileSymbol, null))
                {
                    trayMenu.Items.Add(TrayService.CreateItem(
                        "Открыть ChatGPT Switcher Q",
                        new TrayItemMeta(TrayItemKind.Launcher, System.Drawing.Color.FromArgb(255, 138, 91)),
                        boldFont));
                    trayMenu.Items.Add(TrayService.CreateItem(
                        "Быстрый переключатель…",
                        new TrayItemMeta(TrayItemKind.QuickSwitch, System.Drawing.Color.FromArgb(181, 155, 255), RightHint: "Ctrl+Alt+Space"),
                        baseFont));
                    trayMenu.Items.Add(TrayService.CreateSeparator());
                    var mainRow = TrayService.CreateItem(
                        "Основной ChatGPT",
                        new TrayItemMeta(TrayItemKind.MainProfile, System.Drawing.Color.FromArgb(181, 155, 255), ProfileRuntimeStatus.Running, "работает"),
                        baseFont);
                    trayMenu.Items.Add(mainRow);
                    trayMenu.Items.Add(TrayService.CreateSeparator());
                    trayMenu.Items.Add(TrayService.CreateItem(
                        "Рабочий",
                        new TrayItemMeta(TrayItemKind.Profile, System.Drawing.Color.FromArgb(255, 138, 91), ProfileRuntimeStatus.Running, "работает"),
                        baseFont,
                        image: profileBadge1));
                    trayMenu.Items.Add(TrayService.CreateItem(
                        "Личный",
                        new TrayItemMeta(TrayItemKind.Profile, System.Drawing.Color.FromArgb(148, 103, 232), ProfileRuntimeStatus.NotRunning),
                        baseFont,
                        image: profileBadge2));
                    trayMenu.Items.Add(TrayService.CreateSeparator());
                    trayMenu.Items.Add(TrayService.CreateItem(
                        "Открыть все аккаунты",
                        new TrayItemMeta(TrayItemKind.OpenAll, System.Drawing.Color.FromArgb(255, 138, 91)),
                        baseFont));
                    trayMenu.Items.Add(TrayService.CreateItem(
                        "Закрыть управляемые аккаунты",
                        new TrayItemMeta(TrayItemKind.CloseAll, System.Drawing.Color.FromArgb(167, 161, 179)),
                        baseFont));
                    trayMenu.Items.Add(TrayService.CreateSeparator());
                    trayMenu.Items.Add(TrayService.CreateItem(
                        "Выход",
                        new TrayItemMeta(TrayItemKind.Exit, System.Drawing.Color.FromArgb(255, 100, 120)),
                        baseFont));

                    mainRow.Select();
                    trayMenu.CreateControl();
                    trayMenu.PerformLayout();
                    var sz = trayMenu.PreferredSize;
                    trayMenu.Size = sz;
                    trayMenu.PerformLayout();
                    using var bmp = new System.Drawing.Bitmap(Math.Max(1, sz.Width), Math.Max(1, sz.Height));
                    trayMenu.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height));
                    bmp.Save(Path.Combine(outDir, "render-tray-menu.png"), System.Drawing.Imaging.ImageFormat.Png);
                }

                notifs.Dispose();
                Directory.Delete(temp, true);
            }
            catch (Exception ex) { failure = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        Assert.Null(failure);
    }

    private static void SavePng(FrameworkElement el, string path, int w, int h)
    {
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(el);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
