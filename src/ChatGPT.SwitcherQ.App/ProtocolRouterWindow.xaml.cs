using System.Windows;
using System.Windows.Input;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Launcher;

namespace ChatGPT.SwitcherQ.App;

public sealed record RouterTargetItem(
    string Hotkey,
    bool IsMain,
    ProfileRecord? Profile,
    string Title,
    string Subtitle,
    string AccentHex,
    bool IsRunning,
    bool IsPendingAuth);

public partial class ProtocolRouterWindow : Window
{
    private readonly List<RouterTargetItem> _targets;
    public RouterTargetItem? SelectedTarget { get; private set; }

    public ProtocolRouterWindow(string rawUrl, List<RouterTargetItem> targets)
    {
        InitializeComponent();
        _targets = targets;
        UrlPreview.Text = ProtocolRegistryService.RedactUrlForLog(rawUrl);
        TargetsList.ItemsSource = _targets;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        DwmBackdrop.ApplySunsetGlassBackdrop(this);
        Activate();
    }

    private void OnTargetClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is RouterTargetItem item)
        {
            SelectedTarget = item;
            DialogResult = true;
            Close();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            return;
        }
        if (e.Key == Key.Enter)
        {
            var pick = _targets.FirstOrDefault(t => t.IsPendingAuth) ?? _targets.FirstOrDefault();
            if (pick is not null)
            {
                SelectedTarget = pick;
                DialogResult = true;
                Close();
            }
            return;
        }
        var digit = e.Key switch
        {
            >= Key.D1 and <= Key.D9 => (e.Key - Key.D1) + 1,
            >= Key.NumPad1 and <= Key.NumPad9 => (e.Key - Key.NumPad1) + 1,
            _ => 0
        };
        if (digit >= 1 && digit <= _targets.Count)
        {
            SelectedTarget = _targets[digit - 1];
            DialogResult = true;
            Close();
        }
    }
}
