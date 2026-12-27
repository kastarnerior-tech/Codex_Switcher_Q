using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ChatGPT.SwitcherQ.Core;

namespace ChatGPT.SwitcherQ.App;

public partial class CustomNotificationWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private readonly Action? _onActivate;
    private readonly Action<CustomNotificationWindow> _onDismissed;
    private readonly DispatcherTimer _tickTimer;
    private readonly double _totalSeconds;
    private double _elapsedSeconds;
    private bool _paused;
    private bool _closed;

    public CustomNotificationWindow(
        ProfileNotificationPayload payload,
        int durationSeconds,
        Action? onActivate,
        Action<CustomNotificationWindow> onDismissed)
    {
        InitializeComponent();
        _onActivate = onActivate;
        _onDismissed = onDismissed;
        _totalSeconds = Math.Clamp(durationSeconds, 2, 30);

        BadgeLabelText.Text = string.IsNullOrWhiteSpace(payload.BadgeLabel)
            ? AppConstants.ProductName
            : payload.BadgeLabel;
        TitleText.Text = payload.Title;
        MessageText.Text = payload.Message;
        MessageText.Visibility = string.IsNullOrWhiteSpace(payload.Message)
            ? Visibility.Collapsed
            : Visibility.Visible;

        var accent = ParseColor(payload.AccentHex);
        var accentBrush = new SolidColorBrush(accent);
        accentBrush.Freeze();
        var borderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x99, accent.R, accent.G, accent.B));
        borderBrush.Freeze();
        var washBrush = new RadialGradientBrush
        {
            Center = new System.Windows.Point(0.08, 0.25),
            GradientOrigin = new System.Windows.Point(0.08, 0.25),
            RadiusX = 0.65,
            RadiusY = 0.9,
            GradientStops =
            {
                new GradientStop(System.Windows.Media.Color.FromArgb(0xCC, accent.R, accent.G, accent.B), 0.0),
                new GradientStop(System.Windows.Media.Color.FromArgb(0x00, accent.R, accent.G, accent.B), 1.0)
            }
        };
        washBrush.Freeze();

        CardBorder.BorderBrush = borderBrush;
        LeftBar.Background = accentBrush;
        ProgressBarFill.Background = accentBrush;
        BadgeLabelText.Foreground = accentBrush;
        AccentWash.Background = washBrush;

        LoadProfileImage(payload.IconPngPath);

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _tickTimer.Tick += OnTick;
        Loaded += (_, _) => _tickTimer.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            exStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
        }
        catch { }
    }

    private void LoadProfileImage(string? pngPath)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(pngPath) && File.Exists(pngPath))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(pngPath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                ProfileIcon.Source = bmp;
                return;
            }
            var fallbackUri = new Uri("pack://application:,,,/ChatGPTSwitcherQ;component/Assets/ChatGPTSwitcherQ-256.png");
            ProfileIcon.Source = new BitmapImage(fallbackUri);
        }
        catch
        {
            IconFrame.Visibility = Visibility.Collapsed;
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_paused || _closed) return;
        _elapsedSeconds += 0.05;
        var ratio = Math.Clamp(1.0 - (_elapsedSeconds / _totalSeconds), 0.0, 1.0);
        var trackWidth = Math.Max(0, (CardBorder.ActualWidth > 0 ? CardBorder.ActualWidth : 344) - 28);
        ProgressBarFill.Width = trackWidth * ratio;
        if (_elapsedSeconds >= _totalSeconds)
            Dismiss();
    }

    private void OnMouseEnter(object sender, System.Windows.Input.MouseEventArgs e) => _paused = true;
    private void OnMouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => _paused = false;

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Dismiss();
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (_closed) return;
        Dismiss();
        try { _onActivate?.Invoke(); } catch { }
    }

    public void Dismiss()
    {
        if (_closed) return;
        _closed = true;
        _tickTimer.Stop();
        try { Close(); } catch { }
        _onDismissed(this);
    }

    private static System.Windows.Media.Color ParseColor(string? hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && System.Windows.Media.ColorConverter.ConvertFromString(hex) is System.Windows.Media.Color c)
                return c;
        }
        catch { }
        return System.Windows.Media.Color.FromRgb(0xFF, 0x8A, 0x5B);
    }

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
}
