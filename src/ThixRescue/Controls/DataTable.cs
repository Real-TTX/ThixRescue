using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using MatDesktop;

namespace ThixRescue.Controls;

/// <summary>A column of a <see cref="DataTable"/>: its header, its width and how a row shows its cell; <see cref="CanSort"/>: a click on the header sorts (<see cref="DataTable.HeaderClicked"/>).</summary>
public sealed record TableColumn(string Header, GridLength Width, Func<object, Control> Cell, HorizontalAlignment Alignment = HorizontalAlignment.Left, bool CanSort = false);

/// <summary>A heading between the rows of a table (a group above its rows); it can be selected like a row.</summary>
public sealed record TableGroup(string Key, string Title, string Detail, string Icon = "layers");

/// <summary>
/// The table of every list page (UI rule: one code base for tables): a header row, the rows as cards in the theme's list, several selectable
/// (Ctrl/Shift, or with a box to tick in front of every row: <see cref="HasCheckBoxes"/>), Enter or a double click activates a row, an empty text, and the pagination below (<see cref="Pager"/>, only when there is
/// more than one page). The rows are any objects; <see cref="KeyOf"/> keeps the selection when the list is shown again. Several tables on one
/// page work.
/// </summary>
public sealed class DataTable : Grid
{
    private readonly IReadOnlyList<TableColumn> _columns;
    private readonly HashSet<TableColumn> _hidden = [];
    private readonly CheckBox _checkAll = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 0, Padding = new Thickness(0) };
    private bool _hasCheckBoxes;
    private bool _isPlain;
    private TableColumn? _sortColumn;
    private bool _isDescending;
    private Grid _header;
    private readonly ListBox _list = new();
    private readonly TextBlock _empty = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 18), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Pager _pager;
    private IReadOnlyList<object> _items = [];
    private IReadOnlyList<IReadOnlyList<object>> _pages = [];
    private bool _refilling;

    public DataTable(IReadOnlyList<TableColumn> columns, string name, int pageSize = 50)
    {
        _columns = columns;
        _pager = new Pager(pageSize);
        RowDefinitions = new RowDefinitions("Auto,*,Auto");
        Children.Add(_header = Header());

        _list.Theme = Ui.Theme("MatList");
        _list.ItemContainerTheme = Ui.Theme("MatCardRow");
        _list.SelectionMode = SelectionMode.Multiple;
        _list.ItemTemplate = new FuncDataTemplate<object>((item, _) => item is null ? new Panel() : Build(item), supportsRecycling: false);
        AutomationProperties.SetName(_list, name);
        _list.SelectionChanged += (_, _) =>
        {
            ShowCheckAll();
            if (!_refilling)
            {
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        };
        AutomationProperties.SetName(_checkAll, T("Alle auswählen", "Select all"));
        _checkAll.Click += (_, _) =>
        {
            var rows = PageItems.Where(item => item is not TableGroup).ToList();
            Select(SelectedItems.Count(item => item is not TableGroup) >= rows.Count ? [] : rows);
        };
        _list.DoubleTapped += (_, e) =>
        {
            if (e.Source is Visual visual && visual.FindAncestorOfType<ListBoxItem>() is { DataContext: { } item })
            {
                RowActivated?.Invoke(this, item);
            }
        };
        // ListBox handles Enter itself: listen to handled events too
        _list.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && _list.SelectedItem is { } item)
            {
                e.Handled = true;
                RowActivated?.Invoke(this, item);
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        SetRow(_list, 1);
        Children.Add(_list);

        _empty.Themed("MatText.Muted");
        _empty.IsVisible = false;
        SetRow(_empty, 1);
        Children.Add(_empty);

        _pager.PageChanged += (_, _) => ShowPage();
        _pager.Margin = new Thickness(0, 10, 0, 0);
        SetRow(_pager, 2);
        Children.Add(_pager);
    }

    /// <summary>The selection changed (not while the table refills itself).</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>A row was opened (Enter or a double click).</summary>
    public event EventHandler<object>? RowActivated;

    public ListBox List => _list;

    public Pager Pager => _pager;

    /// <summary>What identifies a row over a refresh (an id); without it the objects themselves.</summary>
    public Func<object, object>? KeyOf { get; set; }

    /// <summary>
    /// A box to tick in front of every row, and one in the header for every row of the page: many rows are chosen with the mouse alone. A click on the box adds or removes its row; a click on the row
    /// itself chooses only it, as always.
    /// </summary>
    public bool HasCheckBoxes
    {
        get => _hasCheckBoxes;
        init
        {
            _hasCheckBoxes = value;
            Children.Remove(_header);
            Children.Insert(0, _header = Header());
        }
    }

    /// <summary>The box in the header (tests).</summary>
    public CheckBox CheckAll => _checkAll;

    /// <summary>The rows stand closer together: for lists in which many have to be seen at once.</summary>
    public bool IsDense
    {
        init => _list.ItemContainerTheme = value ? DenseRow() : Ui.Theme("MatCardRow");
    }

    /// <summary>
    /// Flat rows, one close under the other, as a file manager shows its files: for long lists of the same things. The card rows of the other tables stay for lists in which every row is a thing of
    /// its own.
    /// </summary>
    public bool IsPlain
    {
        init
        {
            _isPlain = value;
            _list.ItemContainerTheme = value ? PlainRow() : Ui.Theme("MatCardRow");
            Children.Remove(_header);
            Children.Insert(0, _header = Header());
        }
    }

    /// <summary>A header of a column that can sort was clicked.</summary>
    public event EventHandler<TableColumn>? HeaderClicked;

    /// <summary>Shows by which column the rows are sorted (an arrow at its header); null: by none.</summary>
    public void ShowSort(TableColumn? column, bool isDescending)
    {
        (_sortColumn, _isDescending) = (column, isDescending);
        Children.Remove(_header);
        Children.Insert(0, _header = Header());
    }

    /// <summary>The text while there are no rows ("Noch keine Profile").</summary>
    public string EmptyText
    {
        get => _empty.Text ?? "";
        set => _empty.Text = value;
    }

    /// <summary>All rows (every page); the selection is kept by <see cref="KeyOf"/>.</summary>
    public IReadOnlyList<object> Items
    {
        get => _items;
        set
        {
            var selected = SelectedItems.Select(KeyFor).ToHashSet();
            _items = value;
            _pages = Paginate(value, _pager.PageSize);
            _pager.Total = value.Count(item => item is not TableGroup);
            ShowPage(selected);
        }
    }

    /// <summary>The rows shown on the current page.</summary>
    public IReadOnlyList<object> PageItems => _list.ItemsSource as IReadOnlyList<object> ?? [];

    public object? SelectedItem
    {
        get => _list.SelectedItem;
        set => Select(value is null ? [] : [value]);
    }

    public IReadOnlyList<object> SelectedItems => _list.SelectedItems?.Cast<object>().ToList() ?? [];

    /// <summary>Selects rows (by key), switching to the page of the first one.</summary>
    public void Select(IReadOnlyList<object> rows)
    {
        var keys = rows.Select(KeyFor).ToHashSet();
        var index = _pages.ToList().FindIndex(page => page.Any(item => keys.Contains(KeyFor(item))));
        if (index >= 0)
        {
            _pager.Page = index;
        }

        ShowPage(keys);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private static ControlTheme DenseRow() => new(typeof(ListBoxItem))
    {
        BasedOn = Ui.Theme("MatCardRow"),
        Setters = { new Setter(ListBoxItem.PaddingProperty, new Thickness(14, 6)), new Setter(MarginProperty, new Thickness(0, 0, 0, 4)) },
    };

    /// <summary>The rows of a short choice of the theme, closer together, and a chosen one not in bold: a file manager.</summary>
    private static ControlTheme PlainRow() => new(typeof(ListBoxItem))
    {
        BasedOn = Ui.Theme("MatChoiceRow"),
        Setters = { new Setter(ListBoxItem.PaddingProperty, new Thickness(10, 3)), new Setter(MarginProperty, new Thickness(0)), new Setter(MinHeightProperty, 28d) },
        Children = { new Style(style => style.Nesting().Class(":selected")) { Setters = { new Setter(ListBoxItem.FontWeightProperty, FontWeight.Normal) } } },
    };

    private object KeyFor(object item) => KeyOf?.Invoke(item) ?? item;

    /// <summary>
    /// The pages: <paramref name="pageSize"/> rows each – headings (<see cref="TableGroup"/>) do not count, so "1–50 von 139" means rows.
    /// A heading stands above its rows on every page they are on (a stack that goes on over the next page shows its heading again there);
    /// a heading without rows stays where it is.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyList<object>> Paginate(IReadOnlyList<object> items, int pageSize)
    {
        var pages = new List<IReadOnlyList<object>>();
        var page = new List<object>();
        var rows = 0;
        TableGroup? heading = null;
        var headingOnPage = false;
        foreach (var item in items)
        {
            if (item is TableGroup group)
            {
                if (heading is not null && !headingOnPage)
                {
                    page.Add(heading); // the heading before had no rows
                }

                heading = group;
                headingOnPage = false;
                continue;
            }

            if (rows == pageSize)
            {
                pages.Add(page);
                page = [];
                rows = 0;
                headingOnPage = false;
            }

            if (heading is not null && !headingOnPage)
            {
                page.Add(heading);
                headingOnPage = true;
            }

            page.Add(item);
            rows++;
        }

        if (heading is not null && !headingOnPage)
        {
            page.Add(heading);
        }

        if (page.Count > 0 || pages.Count == 0)
        {
            pages.Add(page);
        }

        return pages;
    }

    private void ShowPage() => ShowPage(SelectedItems.Select(KeyFor).ToHashSet());

    private void ShowPage(HashSet<object> selected)
    {
        _refilling = true;
        try
        {
            var page = _pages.Count > 0 ? _pages[Math.Min(_pager.Page, _pages.Count - 1)] : [];
            _list.ItemsSource = page;
            _list.SelectedItems?.Clear();
            foreach (var item in page.Where(item => selected.Contains(KeyFor(item))))
            {
                _list.SelectedItems?.Add(item);
            }

            _empty.IsVisible = page.Count == 0 && _empty.Text is { Length: > 0 };
        }
        finally
        {
            _refilling = false;
        }

        ShowCheckAll();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Shows or hides a column (a state that only some lists have); the rows follow with the next <see cref="Items"/>.</summary>
    public void ShowColumn(TableColumn column, bool isShown)
    {
        if (isShown ? _hidden.Remove(column) : _hidden.Add(column))
        {
            Children.Remove(_header);
            Children.Insert(0, _header = Header());
        }
    }

    /// <summary>The headers that are shown (tests).</summary>
    public IReadOnlyList<string> Headers => [.. Shown.Select(column => column.Header)];

    private IReadOnlyList<TableColumn> Shown => [.. _columns.Where(column => !_hidden.Contains(column))];

    private Grid Header()
    {
        if (_checkAll.Parent is Panel old)
        {
            old.Children.Remove(_checkAll);
        }

        var header = Row([.. Shown.Select(HeaderCell)], _hasCheckBoxes ? _checkAll : null);
        header.Margin = _isPlain ? new Thickness(11, 0, 11, 4) : new Thickness(MatTokens.Size.Space4 + 1, 0, MatTokens.Size.Space4 + 1, 6);
        return header;
    }

    private Control HeaderCell(TableColumn column)
    {
        var text = new TextBlock { Text = column.Header, FontSize = MatTokens.Type.FsXs, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }.Themed("MatText.Muted");
        if (!column.CanSort)
        {
            text.HorizontalAlignment = column.Alignment;
            return text;
        }

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Children = { text } };
        if (column == _sortColumn)
        {
            content.Children.Add(new MatIcon { Icon = _isDescending ? "chevron-down" : "chevron-up", Size = 12, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"));
        }

        var button = new Button { Content = content, Padding = new Thickness(3, 1), Margin = new Thickness(-3, -1), MinHeight = 0, HorizontalAlignment = column.Alignment }.Themed("MatButton.Ghost");
        AutomationProperties.SetName(button, F("Nach {0} sortieren", "Sort by {0}", column.Header));
        button.Click += (_, _) => HeaderClicked?.Invoke(this, column);
        return button;
    }

    /// <summary>The box in the header: ticked when every row of the page is chosen, half when some are.</summary>
    private void ShowCheckAll()
    {
        var rows = PageItems.Count(item => item is not TableGroup);
        var chosen = SelectedItems.Count(item => item is not TableGroup);
        _checkAll.IsChecked = chosen == 0 ? false : chosen >= rows ? true : null;
        _checkAll.IsEnabled = rows > 0;
    }

    private Control Build(object item)
    {
        if (item is TableGroup group)
        {
            var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            title.Children.Add(new MatIcon { Icon = group.Icon, Size = 16, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.AccentText"));
            title.Children.Add(new TextBlock { Text = group.Title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            title.Children.Add(new TextBlock { Text = group.Detail, VerticalAlignment = VerticalAlignment.Center }.Themed("MatText.Muted"));
            return title;
        }

        var cells = Shown.Select(column =>
        {
            var cell = column.Cell(item);
            cell.ClipToBounds = true;
            cell.HorizontalAlignment = column.Alignment;
            cell.VerticalAlignment = VerticalAlignment.Center;
            return cell;
        }).ToList();
        return Row(cells, _hasCheckBoxes ? RowBox() : null);
    }

    /// <summary>The box of a row: it is the selection of its row, so Ctrl, Shift and the box always agree.</summary>
    private static CheckBox RowBox()
    {
        var box = new CheckBox { VerticalAlignment = VerticalAlignment.Center, MinWidth = 0, Padding = new Thickness(0) };
        box.Bind(ToggleButton.IsCheckedProperty, new Binding(nameof(ListBoxItem.IsSelected))
        {
            Mode = BindingMode.TwoWay,
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor) { AncestorType = typeof(ListBoxItem) },
        });
        AutomationProperties.SetName(box, T("Auswählen", "Select"));
        return box;
    }

    private Grid Row(IReadOnlyList<Control> cells, CheckBox? box = null)
    {
        var grid = new Grid { ColumnSpacing = 14 };
        var first = 0;
        if (box is not null)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(CheckWidth)));
            grid.Children.Add(box);
            first = 1;
        }
        else if (_hasCheckBoxes)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(CheckWidth)));
            first = 1;
        }

        foreach (var column in Shown)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(column.Width));
        }

        for (var index = 0; index < cells.Count; index++)
        {
            SetColumn(cells[index], index + first);
            grid.Children.Add(cells[index]);
        }

        return grid;
    }

    private const double CheckWidth = 20;

    // ---- Cells (the same look in every table) ---------------------------------------------------------------------------

    /// <summary>A text cell; <paramref name="muted"/> in the muted colour, <paramref name="mono"/> in the monospace font (ids, digests).</summary>
    public static TextBlock Text(string text, bool muted = false, bool mono = false, bool strong = false)
    {
        var block = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = strong ? FontWeight.SemiBold : FontWeight.Normal };
        if (muted)
        {
            block.Themed("MatText.Muted");
        }

        if (mono)
        {
            block.FontFamily = MatTheme.MonoFont();
            block.FontSize = MatTokens.Type.FsSm;
        }

        ToolTip.SetTip(block, text.Length > 30 ? text : null);
        return block;
    }

    /// <summary>A name with a line under it (the description of a profile, the device of a drive).</summary>
    public static StackPanel TwoLines(string first, string second, string? icon = null)
    {
        // a grid, not a horizontal stack: the name gets the width that is left and is shortened with "…" (a stack would let it run over the next cell)
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = icon is null ? 0 : 8 };
        if (icon is not null)
        {
            top.Children.Add(new MatIcon { Icon = icon, Size = 15, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.AccentText"));
        }

        var name = new TextBlock { Text = first, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(name, first.Length > 30 ? first : null);
        Grid.SetColumn(name, 1);
        top.Children.Add(name);
        var panel = new StackPanel { Spacing = 2, Children = { top } };
        if (second.Length > 0)
        {
            panel.Children.Add(new TextBlock { Text = second, FontSize = MatTokens.Type.FsXs, TextTrimming = TextTrimming.CharacterEllipsis }.Themed("MatText.Muted"));
        }

        return panel;
    }

    /// <summary>A small badge ("USB-Stick", "Windows").</summary>
    public static Border Badge(string text, bool soft = true) => new Border { Child = new TextBlock { Text = text }, HorizontalAlignment = HorizontalAlignment.Left }.Themed(soft ? "MatBadge.Soft" : "MatBadge");
}

/// <summary>
/// The pagination below a table (UI rule: below it, only when there is more than one page): "Zurück", "51–100 von 230", "Weiter".
/// </summary>
public sealed class Pager : StackPanel
{
    private readonly Button _back = new() { Content = new IconLabel { Icon = "chevron-left", Text = T("Zurück", "Back") } };
    private readonly Button _next = new() { Content = new IconLabel { Icon = "chevron-right", Text = T("Weiter", "Next") } };
    private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) };
    private int _page;
    private int _total;

    public Pager(int pageSize)
    {
        PageSize = Math.Max(1, pageSize);
        Orientation = Orientation.Horizontal;
        Spacing = 8;
        HorizontalAlignment = HorizontalAlignment.Left;
        _text.Themed("MatText.Muted");
        AutomationProperties.SetName(_back, T("Vorherige Seite", "Previous page"));
        AutomationProperties.SetName(_next, T("Nächste Seite", "Next page"));
        _back.Click += (_, _) => Page--;
        _next.Click += (_, _) => Page++;
        Children.Add(_back);
        Children.Add(_text);
        Children.Add(_next);
        Update();
    }

    public event EventHandler? PageChanged;

    public int PageSize { get; }

    public int Pages => Math.Max(1, (_total + PageSize - 1) / PageSize);

    public string Text => _text.Text ?? "";

    public int Total
    {
        get => _total;
        set
        {
            _total = Math.Max(0, value);
            _page = Math.Min(_page, Pages - 1);
            Update();
        }
    }

    /// <summary>The page shown (from 0).</summary>
    public int Page
    {
        get => _page;
        set
        {
            var page = Math.Clamp(value, 0, Pages - 1);
            if (page == _page)
            {
                return;
            }

            _page = page;
            Update();
            PageChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Update()
    {
        IsVisible = _total > PageSize;
        var first = _page * PageSize + 1;
        var last = Math.Min(_total, first + PageSize - 1);
        _text.Text = F("{0}–{1} von {2}", "{0}–{1} of {2}", first, last, Ui.FormatCount(_total));
        _back.IsEnabled = _page > 0;
        _next.IsEnabled = _page < Pages - 1;
    }
}
