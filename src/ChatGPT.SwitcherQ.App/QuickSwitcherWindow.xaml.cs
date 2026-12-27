using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ChatGPT.SwitcherQ.Core;

namespace ChatGPT.SwitcherQ.App;

public sealed record QuickSwitcherItem(
    string Hotkey,
    bool IsMain,
    ProfileRecord? Profile,
    string Title,
    string Subtitle,
    string AccentHex,
    bool IsRunning,
    string? MemoryBadge);

public partial class QuickSwitcherWindow : Window
{
    private readonly List<QuickSwitcherItem> _allItems;
    private List<QuickSwitcherItem> _filtered = new();
    private bool _closing;

    public QuickSwitcherItem? SelectedTarget { get; private set; }

    public QuickSwitcherWindow(List<QuickSwitcherItem> items)
    {
        InitializeComponent();
        _allItems = items;
        ApplyFilter(string.Empty);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Activate();
        QueryBox.Focus();
    }

    private void ApplyFilter(string query)
    {
        var q = (query ?? string.Empty).Trim();
        _filtered = string.IsNullOrEmpty(q)
            ? _allItems.ToList()
            : _allItems.Where(i =>
                i.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (i.Profile?.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();

        ItemsList.ItemsSource = _filtered;
        if (_filtered.Count > 0)
            ItemsList.SelectedIndex = 0;
    }

    private void OnQueryChanged(object sender, TextChangedEventArgs e) =>
        ApplyFilter(QueryBox.Text);

    private void OnItemClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsList.SelectedItem is QuickSwitcherItem item)
            Confirm(item);
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Cancel();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter)
        {
            if (ItemsList.SelectedItem is QuickSwitcherItem sel)
                Confirm(sel);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Down && _filtered.Count > 0)
        {
            ItemsList.SelectedIndex = (ItemsList.SelectedIndex + 1) % _filtered.Count;
            ItemsList.ScrollIntoView(ItemsList.SelectedItem);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Up && _filtered.Count > 0)
        {
            ItemsList.SelectedIndex = (ItemsList.SelectedIndex - 1 + _filtered.Count) % _filtered.Count;
            ItemsList.ScrollIntoView(ItemsList.SelectedItem);
            e.Handled = true;
            return;
        }

        if (string.IsNullOrEmpty(QueryBox.Text))
        {
            var digit = e.Key switch
            {
                >= Key.D1 and <= Key.D9 => (e.Key - Key.D1) + 1,
                >= Key.NumPad1 and <= Key.NumPad9 => (e.Key - Key.NumPad1) + 1,
                _ => 0
            };
            if (digit >= 1 && digit <= _filtered.Count)
            {
                Confirm(_filtered[digit - 1]);
                e.Handled = true;
            }
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (!_closing) Cancel();
    }

    private void Confirm(QuickSwitcherItem item)
    {
        if (_closing) return;
        _closing = true;
        SelectedTarget = item;
        DialogResult = true;
        Close();
    }

    private void Cancel()
    {
        if (_closing) return;
        _closing = true;
        try { DialogResult = false; } catch { }
        Close();
    }
}
