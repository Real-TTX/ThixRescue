using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using MatDesktop;
using ThixRescue.Core.Business;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Controls;

/// <summary>A line of the tree: an array or disk, a volume of the opened one, or a folder of a volume.</summary>
public sealed class FolderNode
{
    public RescueSource? Source { get; init; }

    public Volume? Volume { get; init; }

    /// <summary>The folders from the root of <see cref="Volume"/> to this one; empty: the volume itself.</summary>
    public IReadOnlyList<FileEntry> Path { get; init; } = [];

    public int Depth { get; init; }

    public bool IsExpanded { get; set; }

    /// <summary>The folders below; null: not read yet.</summary>
    public List<FolderNode>? Children { get; set; }

    /// <summary>It may have something below (a folder whose folders are not read yet has).</summary>
    public bool CanExpand => Children is null || Children.Count > 0;

    public string Name => Source is { } source ? Texts.SourceName(source) : Path.Count > 0 ? Path[^1].Name : Texts.VolumeName(Volume!);

    /// <summary>The same place on another day: the source by its key, a folder by its path.</summary>
    public string Key => Source?.Key ?? $"{Volume!.GetHashCode()}/{(Path.Count > 0 ? Path[^1].Path : "")}";
}

/// <summary>
/// The left side of the page "Retten", as in a file manager: every array and disk that can be opened, below the opened one its volumes, below those their folders. Only one source is open at a time:
/// a click on another opens that one (<see cref="Activated"/>). Folders are read when they are opened (<see cref="LoadFolders"/>). The page tells the tree where it is (<see cref="Show"/>).
/// </summary>
public sealed class FolderTree : UserControl
{
    private const double Indent = 16;

    private readonly ListBox _list = new() { SelectionMode = SelectionMode.Single };
    private List<FolderNode> _roots = [];
    private bool _isFilling;

    public FolderTree()
    {
        _list.Theme = Ui.Theme("MatList");
        _list.ItemContainerTheme = new ControlTheme(typeof(ListBoxItem))
        {
            BasedOn = Ui.Theme("MatChoiceRow"),
            Setters = { new Setter(ListBoxItem.PaddingProperty, new Thickness(4, 0, 8, 0)), new Setter(MinHeightProperty, 28d), new Setter(MarginProperty, new Thickness(0, 0, 0, 1)) },
        };
        _list.ItemTemplate = new FuncDataTemplate<FolderNode>((node, _) => node is null ? null : Row(node), supportsRecycling: false);
        AutomationProperties.SetName(_list, T("Ordner", "Folders"));
        _list.AddHandler(KeyDownEvent, OnKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _list.Tapped += (_, e) =>
        {
            if (!_isFilling && e.Source is Visual visual && visual.FindAncestorOfType<ListBoxItem>()?.DataContext is FolderNode node && visual.FindAncestorOfType<Button>() is null)
            {
                Activated?.Invoke(this, node);
            }
        };
        Content = _list;
    }

    /// <summary>A line was clicked or chosen with Enter: open that source, show that volume or folder.</summary>
    public event EventHandler<FolderNode>? Activated;

    /// <summary>Reads the folders of a folder (of the root when it is null).</summary>
    public Func<Volume, FileEntry?, Task<IReadOnlyList<FileEntry>>>? LoadFolders { get; set; }

    /// <summary>The lines that are shown (tests).</summary>
    public IReadOnlyList<FolderNode> Lines => _list.ItemsSource as IReadOnlyList<FolderNode> ?? [];

    public FolderNode? Selected => _list.SelectedItem as FolderNode;

    /// <summary>
    /// The sources; below the opened one its volumes, and the way down to <paramref name="path"/> in <paramref name="volume"/> opened and chosen. What was read before stays (the same volumes).
    /// </summary>
    public async Task Show(IReadOnlyList<RescueSource> sources, OpenedSource? opened, Volume? volume, IReadOnlyList<FileEntry> path)
    {
        var before = _roots.ToDictionary(root => root.Key);
        _roots = [.. sources.Select(source => before.TryGetValue(source.Key, out var known) && opened?.Source.Key == source.Key ? known : new FolderNode { Source = source })];
        FolderNode? chosen = null;
        if (opened is not null && _roots.FirstOrDefault(root => root.Key == opened.Source.Key) is { } open)
        {
            open.IsExpanded = true;
            if (open.Children is null || !open.Children.Select(child => child.Volume).SequenceEqual(opened.Volumes))
            {
                open.Children = [.. opened.Volumes.Select(item => new FolderNode { Volume = item, Depth = 1 })];
            }

            chosen = open;
            if (open.Children.FirstOrDefault(child => child.Volume == volume) is { } node)
            {
                chosen = node;
                for (var depth = 0; depth <= path.Count; depth++)
                {
                    if (depth == path.Count || !chosen.Volume!.HasFiles)
                    {
                        break;
                    }

                    await ExpandAsync(chosen);
                    chosen = chosen.Children?.FirstOrDefault(child => child.Path.Count > depth && child.Path[depth].Path == path[depth].Path) ?? chosen;
                }

                if (chosen.Volume!.HasFiles && chosen.Children is null)
                {
                    await ExpandAsync(chosen); // the folders of where the person is
                }
            }
        }

        Refill(chosen);
    }

    private async Task ExpandAsync(FolderNode node)
    {
        if (node.Children is null && node.Volume is { HasFiles: true } volume && LoadFolders is { } load)
        {
            try
            {
                var folders = await load(volume, node.Path.Count > 0 ? node.Path[^1] : null);
                node.Children = [.. folders.Where(entry => entry.IsFolder).OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(folder => new FolderNode { Volume = volume, Path = [.. node.Path, folder], Depth = node.Depth + 1 })];
            }
            catch (BusinessException)
            {
                node.Children = [];
            }
        }

        node.IsExpanded = node.Children is { Count: > 0 };
    }

    private async Task ToggleAsync(FolderNode node)
    {
        if (node.Source is not null && !node.IsExpanded)
        {
            Activated?.Invoke(this, node); // a source that is not open opens
            return;
        }

        if (node.IsExpanded)
        {
            node.IsExpanded = false;
        }
        else
        {
            await ExpandAsync(node);
        }

        Refill(Selected);
    }

    private void Refill(FolderNode? chosen)
    {
        var lines = new List<FolderNode>();
        void Add(FolderNode node)
        {
            lines.Add(node);
            if (node.IsExpanded)
            {
                node.Children?.ForEach(Add);
            }
        }

        _roots.ForEach(Add);
        _isFilling = true;
        _list.ItemsSource = lines;
        _list.SelectedItem = chosen is not null && lines.Contains(chosen) ? chosen : null;
        _isFilling = false;
        if (_list.SelectedItem is { } item)
        {
            _list.ScrollIntoView(item);
        }
    }

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (Selected is not { } node)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                Activated?.Invoke(this, node);
                break;
            case Key.Right when !node.IsExpanded && node.CanExpand:
                e.Handled = true;
                await ToggleAsync(node);
                break;
            case Key.Left when node.IsExpanded && node.Source is null:
                e.Handled = true;
                await ToggleAsync(node);
                break;
        }
    }

    private Control Row(FolderNode node)
    {
        var chevron = new Button
        {
            Width = 18, Height = 18, Padding = new Thickness(0), MinHeight = 0, IsVisible = node.CanExpand, Focusable = false,
            Content = new MatIcon { Icon = node.IsExpanded ? "chevron-down" : "chevron-right", Size = 12 }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"),
        }.Themed("MatButton.Ghost");
        AutomationProperties.SetName(chevron, node.IsExpanded ? T("Zuklappen", "Collapse") : T("Aufklappen", "Expand"));
        chevron.Click += async (_, _) => await ToggleAsync(node);
        var (icon, colour) = node.Source is { Array: not null } ? ("layers", "Mat.AccentText") : node.Source is not null ? ("hard-drive", "Mat.AccentText")
            : node.Path.Count == 0 ? (node.Volume!.HasFiles ? "hard-drive" : "alert", node.Volume.HasFiles ? "Mat.TextMuted" : "Mat.WarningText") : (node.IsExpanded ? "folder-open" : "folder", "Mat.AccentText");
        var name = new TextBlock { Text = node.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontWeight = node.Source is not null ? FontWeight.SemiBold : FontWeight.Normal };
        var line = node.Source is { } source ? Texts.SourceLine(source) : node.Path.Count == 0 ? Texts.VolumeLine(node.Volume!) : "";
        ToolTip.SetTip(name, line.Length > 0 ? $"{node.Name}\n{line}" : node.Name.Length > 28 ? node.Name : null);
        var size = new TextBlock { Text = node.Source is { } open ? Texts.DiskSize(Texts.SizeOf(open)) : node.Path.Count == 0 && node.Volume!.Size > 0 ? Texts.DiskSize(node.Volume.Size) : "", FontSize = MatTokens.Type.FsXs, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) }.Themed("MatText.Muted");
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto"), ColumnSpacing = 4, Margin = new Thickness(node.Depth * Indent, 0, 0, 0) };
        var mark = new MatIcon { Icon = icon, Size = 15, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, colour);
        Grid.SetColumn(mark, 1);
        Grid.SetColumn(name, 3);
        Grid.SetColumn(size, 4);
        row.Children.Add(chevron);
        row.Children.Add(mark);
        row.Children.Add(name);
        row.Children.Add(size);
        AutomationProperties.SetName(row, node.Name);
        return row;
    }
}
