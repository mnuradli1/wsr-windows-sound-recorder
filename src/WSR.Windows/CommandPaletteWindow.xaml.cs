using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace WSR.Windows;

public sealed record CommandPaletteItem(
    string Title,
    string Subtitle,
    string Category,
    string Glyph,
    Action ExecuteAction,
    string SearchKeywords = "");

public partial class CommandPaletteWindow : Window
{
    private readonly IReadOnlyList<CommandPaletteItem> allItems;

    public CommandPaletteWindow(IReadOnlyList<CommandPaletteItem> items)
    {
        InitializeComponent();
        allItems = items ?? [];
        Loaded += (_, _) =>
        {
            ApplyFilter("");
            QueryBox.Focus();
        };
    }

    public static IReadOnlyList<CommandPaletteItem> FilterItems(
        IReadOnlyList<CommandPaletteItem> items,
        string? query)
    {
        var trimmed = query?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return items.Take(20).ToList();
        }

        var tokens = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return items
            .Where(item =>
            {
                var haystack = $"{item.Title} {item.Subtitle} {item.Category} {item.SearchKeywords}";
                return tokens.All(token => haystack.Contains(token, StringComparison.OrdinalIgnoreCase));
            })
            .OrderByDescending(item => item.Title.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(item => item.Title.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            .Take(20)
            .ToList();
    }

    private void QueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyFilter(QueryBox.Text);
    }

    private void ApplyFilter(string query)
    {
        var filtered = FilterItems(allItems, query);
        ResultsList.ItemsSource = filtered;
        if (filtered.Count > 0)
        {
            ResultsList.SelectedIndex = 0;
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            case Key.Down:
                if (ResultsList.Items.Count > 0)
                {
                    ResultsList.SelectedIndex = Math.Min(ResultsList.Items.Count - 1, ResultsList.SelectedIndex + 1);
                    ResultsList.ScrollIntoView(ResultsList.SelectedItem);
                }
                e.Handled = true;
                break;
            case Key.Up:
                if (ResultsList.Items.Count > 0)
                {
                    ResultsList.SelectedIndex = Math.Max(0, ResultsList.SelectedIndex - 1);
                    ResultsList.ScrollIntoView(ResultsList.SelectedItem);
                }
                e.Handled = true;
                break;
            case Key.Enter:
                RunSelectedItem();
                e.Handled = true;
                break;
        }
    }

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        RunSelectedItem();
    }

    private void RunSelectedItem()
    {
        if (ResultsList.SelectedItem is not CommandPaletteItem item)
        {
            return;
        }

        Close();
        item.ExecuteAction();
    }
}
