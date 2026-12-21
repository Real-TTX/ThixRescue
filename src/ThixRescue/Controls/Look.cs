using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;

namespace ThixRescue.Controls;

/// <summary>Small pieces several pages share: a state with its icon and word, a disk with its serial number, the places of an array.</summary>
internal static class Look
{
    private const double PlaceWidth = 134;

    public static TextBlock Muted(string text, double size = MatTokens.Type.FsSm, bool wrap = true)
    {
        var block = new TextBlock { Text = text }.Themed("MatText.Muted");
        block.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        block.TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        block.FontSize = size;
        block.FontWeight = FontWeight.Normal; // also in a chosen row
        return block;
    }

    public static TextBlock Strong(string text, double size = MatTokens.Type.FsMd) =>
        new() { Text = text, FontWeight = FontWeight.SemiBold, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };

    public static Border Card(Control content, double padding = 16)
    {
        var card = new Border { Child = content }.Themed("MatCard");
        card.Padding = new Thickness(padding);
        return card;
    }

    public static StackPanel Line(double spacing, params Control[] children)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        line.Children.AddRange(children);
        return line;
    }

    /// <summary>The icon and the colour of a state.</summary>
    public static (string Icon, string Colour) StateOf(DiskHealth severity) => severity switch
    {
        DiskHealth.Good => ("check-circle", "Mat.SuccessText"),
        DiskHealth.Watch => ("alert", "Mat.WarningText"),
        DiskHealth.Bad => ("x-circle", "Mat.DangerText"),
        _ => ("help-circle", "Mat.TextMuted"),
    };

    /// <summary>A state: never the colour alone, always the icon and the word.</summary>
    public static Control State(DiskHealth severity, string text)
    {
        var (icon, colour) = StateOf(severity);
        var words = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }.Use(TextBlock.ForegroundProperty, colour);
        ToolTip.SetTip(words, text);
        Grid.SetColumn(words, 1);
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { new MatIcon { Icon = icon, Size = 15, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, colour), words },
        };
    }

    /// <summary>A line and a smaller one below it (the number and the slot of a disk, its size and kind); the tooltip explains them.</summary>
    public static Control DiskNumber(string number, string slot, string hint)
    {
        var cell = new StackPanel { Spacing = 1, Children = { new TextBlock { Text = number, TextTrimming = TextTrimming.CharacterEllipsis } } };
        if (slot.Length > 0)
        {
            cell.Children.Add(Muted(slot, MatTokens.Type.FsXs, wrap: false));
        }

        ToolTip.SetTip(cell, hint.Length > 0 ? hint : null);
        return cell;
    }

    /// <summary>A disk with its serial number; the icon is faint for a disk that is only remembered, a lock for one that Windows holds back.</summary>
    public static Control DiskName(string model, string serial, bool isConnected, bool isHeldBack = false)
    {
        var icon = new MatIcon { Icon = isHeldBack ? "lock" : "hard-drive", Size = 15, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, isConnected ? "Mat.AccentText" : "Mat.TextFaint");
        ToolTip.SetTip(icon, isHeldBack ? T("Windows hält die Platte offline und schreibgeschützt („Sicher anschließen“).", "Windows keeps the disk offline and read-only (“Connect safely”).") : null);
        var name = Strong(model.Length > 0 ? model : T("Platte ohne Namen", "Disk without a name"));
        ToolTip.SetTip(name, model);
        Grid.SetColumn(name, 1);
        var first = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8, Children = { icon, name } };
        return new StackPanel { Spacing = 2, Children = { first, Muted(serial.Length > 0 ? serial : T("Ohne Seriennummer", "No serial number"), MatTokens.Type.FsXs, wrap: false) } };
    }

    /// <summary>The places of an array side by side: the disks in it, the missing ones dashed.</summary>
    public static WrapPanel Places(FoundArray array)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        var entries = DiskService.Entries();
        var placed = array.Members.Where(member => member is { Place: >= 0, Role: MemberRole.Active or MemberRole.Failed }).ToLookup(member => member.Place);
        var others = array.Members.Where(member => member.Place < 0 || member.Role is not (MemberRole.Active or MemberRole.Failed)).ToList();
        if (placed.Count > 0)
        {
            for (var place = 0; place < Math.Max(array.Places, placed.Max(group => group.Key) + 1); place++)
            {
                if (!placed.Contains(place))
                {
                    if (others.Count(member => member.Role == MemberRole.Active) == 0)
                    {
                        panel.Children.Add(Missing(place));
                    }

                    continue;
                }

                foreach (var member in placed[place])
                {
                    panel.Children.Add(Place(member, entries));
                }
            }
        }

        foreach (var member in others)
        {
            panel.Children.Add(Place(member, entries));
        }

        for (var index = 0; placed.Count == 0 && index < array.Missing; index++)
        {
            panel.Children.Add(Missing(-1));
        }

        return panel;
    }

    private static Control Place(ArrayMember member, IReadOnlyList<DiskEntry> entries)
    {
        var entry = entries.FirstOrDefault(candidate => candidate.Known?.Id == member.DiskId);
        var isBad = member.IsOutdated || member.Role == MemberRole.Failed;
        var note = Texts.Role(member) is { Length: > 0 } role ? role : entry?.IsConnected == true ? T("Angeschlossen", "Connected") : T("Gemerkt", "Remembered");
        return Tile(member.Place, isBad ? "clock" : "hard-drive", isBad ? "Mat.WarningText" : entry?.IsConnected == true ? "Mat.AccentText" : "Mat.TextFaint",
            entry?.Model ?? "", entry?.Serial ?? "", note, isBad, isMissing: false);
    }

    private static Control Missing(int place) =>
        Tile(place, "x-circle", "Mat.TextFaint", T("Fehlt", "Missing"), "", T("Nicht gefunden", "Not found"), isWarning: false, isMissing: true);

    private static Control Tile(int place, string icon, string colour, string name, string serial, string note, bool isWarning, bool isMissing)
    {
        var mark = new MatIcon { Icon = icon, Size = 14 }.Use(MatIcon.ForegroundProperty, colour);
        Grid.SetColumn(mark, 1);
        var head = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { Muted(place >= 0 ? F("Platz {0}", "Slot {0}", place + 1) : T("Platz offen", "Slot open"), MatTokens.Type.FsXs), mark },
        };
        var number = Muted(serial, 11, wrap: false);
        number.FontFamily = MatTheme.MonoFont();
        number.IsVisible = serial.Length > 0;
        ToolTip.SetTip(number, serial);
        var last = Muted(note, MatTokens.Type.FsXs);
        if (isWarning)
        {
            last.FontWeight = FontWeight.SemiBold;
            last.Use(TextBlock.ForegroundProperty, "Mat.WarningText");
        }

        var title = Strong(name, MatTokens.Type.FsSm);
        ToolTip.SetTip(title, name);
        // the tint of a state lies on the surface, not on the tint of a chosen card
        var ground = new Rectangle { RadiusX = 6, RadiusY = 6 }.Use(Shape.FillProperty, "Mat.Surface");
        var frame = new Rectangle { RadiusX = 6, RadiusY = 6, StrokeThickness = 1 };
        frame.Use(Shape.StrokeProperty, isMissing ? "Mat.BorderStrong" : "Mat.Border");
        frame.Use(Shape.FillProperty, isMissing ? "Mat.Surface" : isWarning ? "Mat.WarningBg" : "Mat.Surface2");
        if (isMissing)
        {
            frame.StrokeDashArray = [4, 3];
        }

        return new Panel { Width = PlaceWidth, Children = { ground, frame, new StackPanel { Spacing = 2, Margin = new Thickness(10, 8), Children = { head, title, number, last } } } };
    }
}
