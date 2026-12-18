using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;

namespace ThixRescue.Controls;

/// <summary>
/// The toolbar above every list (UI rule: always above it): the search, a filter and the sort order – and room for a page's own switches
/// (<see cref="AddExtra"/>). <see cref="Changed"/> tells the page to show the list again. Several on one page work: nothing is static.
/// </summary>
public sealed class ListToolbar : WrapPanel
{
    private readonly TextBox _search;
    private readonly ComboBox? _filter;
    private readonly ComboBox? _sort;

    public ListToolbar(string searchWatermark, IReadOnlyList<string>? filters = null, IReadOnlyList<string>? sorts = null)
    {
        Orientation = Orientation.Horizontal;
        Margin = new Thickness(0, 0, 0, 12);
        _search = new TextBox { Width = 260, Watermark = searchWatermark, Theme = Ui.Theme("MatSearchBox") };
        AutomationProperties.SetName(_search, searchWatermark);
        _search.TextChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        Add(_search);
        if (filters is { Count: > 0 })
        {
            _filter = new ComboBox { MinWidth = 170, ItemsSource = filters, SelectedIndex = 0 };
            AutomationProperties.SetName(_filter, "Filter");
            ToolTip.SetTip(_filter, "Filter");
            _filter.SelectionChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            Add(_filter);
        }

        if (sorts is { Count: > 0 })
        {
            _sort = new ComboBox { MinWidth = 180, ItemsSource = sorts, SelectedIndex = 0 };
            AutomationProperties.SetName(_sort, T("Sortierung", "Sort"));
            ToolTip.SetTip(_sort, T("Sortierung", "Sort"));
            _sort.SelectionChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            Add(_sort);
        }
    }

    /// <summary>Search, filter or sort changed.</summary>
    public event EventHandler? Changed;

    public TextBox Search => _search;

    public ComboBox? Filter => _filter;

    public ComboBox? Sort => _sort;

    public string SearchText => (_search.Text ?? "").Trim();

    public int FilterIndex
    {
        get => Math.Max(0, _filter?.SelectedIndex ?? 0);
        set
        {
            if (_filter is not null)
            {
                _filter.SelectedIndex = value;
            }
        }
    }

    public int SortIndex
    {
        get => Math.Max(0, _sort?.SelectedIndex ?? 0);
        set
        {
            if (_sort is not null)
            {
                _sort.SelectedIndex = value;
            }
        }
    }

    /// <summary>True when the text contains the search (any of <paramref name="values"/>, ignoring case).</summary>
    public bool Matches(params string?[] values)
    {
        var search = SearchText;
        return search.Length == 0 || values.Any(value => value?.Contains(search, StringComparison.CurrentCultureIgnoreCase) == true);
    }

    /// <summary>A switch or button of the page's own (a toggle "Nach Stack gruppieren", a refresh button).</summary>
    public void AddExtra(Control control)
    {
        Add(control);
        control.VerticalAlignment = VerticalAlignment.Center;
    }

    /// <summary>Raises <see cref="Changed"/> (a page's extra switch changed).</summary>
    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private void Add(Control control)
    {
        control.Margin = new Thickness(0, 0, 10, 6);
        Children.Add(control);
    }
}
