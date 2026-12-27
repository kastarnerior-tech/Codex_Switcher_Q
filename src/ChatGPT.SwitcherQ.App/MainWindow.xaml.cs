using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ChatGPT.SwitcherQ.App;

public sealed class EqualityConverter : System.Windows.Data.IMultiValueConverter
{
    public static readonly EqualityConverter Instance = new();
    public object Convert(object[] values, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        values.Length >= 2 && string.Equals(values[0]?.ToString(), values[1]?.ToString(), StringComparison.OrdinalIgnoreCase);
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class DeckTemplateSelector : DataTemplateSelector
{
    public DataTemplate? EmptyTemplate { get; set; }
    public DataTemplate? ProfileTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) =>
        item is DeckItemViewModel vm && vm.IsEmptySlot ? EmptyTemplate : ProfileTemplate;
}

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly GlobalHotkeyManager _hotkeyManager;
    private bool _allowRealClose;
    private System.Windows.Point _dragStartPoint;
    private DeckItemViewModel? _dragSource;
    private bool _didDrag;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        _hotkeyManager = new GlobalHotkeyManager(this);
        _hotkeyManager.HotkeyPressed += (_, _) => Dispatcher.Invoke(() => _vm.OpenQuickSwitcherCommand.Execute(null));
        _hotkeyManager.ApplyPreset(_vm.Preferences.QuickSwitcherHotkey);
        _vm.HotkeyChanged += (_, preset) => _hotkeyManager.ApplyPreset(preset);
    }

    public void AllowRealClose()
    {
        _allowRealClose = true;
        _hotkeyManager.Dispose();
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        DwmBackdrop.ApplySunsetGlassBackdrop(this);
        UpdateMaximizedMargin();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateMaximizedMargin();
    }

    private void UpdateMaximizedMargin()
    {
        if (RootContainer is not null)
            RootContainer.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
    }

    private void OnWindowClosing(object sender, CancelEventArgs e)
    {
        if (!_allowRealClose && _vm.Preferences.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _vm.SetWindowVisibility(false);
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (_vm.Preferences.MinimizeToTrayOnClose && !_allowRealClose)
        {
            Hide();
            _vm.SetWindowVisibility(false);
        }
        else
        {
            (System.Windows.Application.Current as App)?.ExitApplication();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _vm.CloseAllModals();
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            _vm.RefreshCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox?.Focus();
            SearchBox?.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control)
        {
            _vm.OpenAddWizardCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnCardMenuButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not System.Windows.Controls.Button btn) return;
        var wrapper = FindParentBorderWithContextMenu(btn);
        if (wrapper?.ContextMenu is not { } menu) return;
        menu.PlacementTarget = wrapper;
        menu.IsOpen = true;
    }

    private void OnProfileCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        _didDrag = false;
        _dragStartPoint = e.GetPosition(this);
        _dragSource = (sender as FrameworkElement)?.DataContext as DeckItemViewModel;
    }

    private void OnProfileCardMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragSource is null || _dragSource.IsEmptySlot) return;
        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _dragStartPoint.X) < 12 && Math.Abs(pos.Y - _dragStartPoint.Y) < 12) return;

        _didDrag = true;
        DragDrop.DoDragDrop((DependencyObject)sender, _dragSource.Id, System.Windows.DragDropEffects.Move);
    }

    private void OnProfileCardDragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(string)))
            e.Effects = System.Windows.DragDropEffects.Move;
        else
            e.Effects = System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void OnProfileCardDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(string))) return;
        var srcId = e.Data.GetData(typeof(string)) as string;
        var dstVm = (sender as FrameworkElement)?.DataContext as DeckItemViewModel;
        if (!string.IsNullOrEmpty(srcId) && dstVm is not null && !dstVm.IsEmptySlot)
            _vm.ReorderProfile(srcId, dstVm.Id);
    }

    private void OnProfileCardClick(object sender, MouseButtonEventArgs e)
    {
        if (_didDrag)
        {
            _didDrag = false;
            return;
        }
        // Ignore clicks that originated inside nested buttons (menu button / primary button already executes command).
        if (IsInsideButton(e.OriginalSource as DependencyObject))
            return;
        if ((sender as FrameworkElement)?.DataContext is DeckItemViewModel vm && !vm.IsEmptySlot && vm.Profile is not null)
            _vm.LaunchOrFocusProfileCommand.Execute(vm);
    }

    private void OnProfileCardKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)) return;
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
        if ((sender as FrameworkElement)?.DataContext is DeckItemViewModel vm && !vm.IsEmptySlot && vm.Profile is not null)
        {
            _vm.LaunchOrFocusProfileCommand.Execute(vm);
            e.Handled = true;
        }
    }

    private static bool IsInsideButton(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is System.Windows.Controls.Primitives.ButtonBase) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private static Border? FindParentBorderWithContextMenu(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is Border b && b.ContextMenu is not null) return b;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }
}
