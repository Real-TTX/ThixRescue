using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;

namespace ThixRescue.Controls;

/// <summary>Small pieces several pages share: a state with its icon and word, cards, a legend, the place of a disk in an array.</summary>
internal static class Look
{
    public static (string Icon, string Colour) Of(Health health) => health switch
    {
        Health.Good => ("check-circle", "Mat.SuccessText"),
        Health.Watch => ("alert", "Mat.WarningText"),
        _ => ("x-circle", "Mat.DangerText"),
    };

    /// <summary>A state: never the colour alone, always the icon and the word.</summary>
    public static Control State(Health health, string text)
    {
        var (icon, colour) = Of(health);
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

    public static TextBlock Muted(string text, double size = MatTokens.Type.FsSm)
    {
        var block = new TextBlock { Text = text }.Themed("MatText.Muted");
        block.TextWrapping = TextWrapping.Wrap;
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

    public static Control LegendItem(Control swatch, string text) => Line(7, swatch, Muted(text, MatTokens.Type.FsXs));

    /// <summary>A disk with its serial number; the icon is faint for a disk the app only remembers.</summary>
    public static Control DiskName(Disk disk)
    {
        var icon = new MatIcon { Icon = "hard-drive", Size = 15, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, disk.IsConnected ? "Mat.AccentText" : "Mat.TextFaint");
        return new StackPanel { Spacing = 2, Children = { Line(8, icon, Strong(disk.Model)), Muted(disk.Serial, MatTokens.Type.FsXs) } };
    }

    /// <summary>One place of an array: the disk in it, an outdated one, or nothing (dashed).</summary>
    public static Control Place(FoundArray array, int place, double width)
    {
        var disk = array.At(place);
        var icon = disk is null ? "x-circle" : disk.IsStale ? "clock" : "hard-drive";
        var colour = disk is { IsStale: true } ? "Mat.WarningText" : disk is { IsConnected: true } ? "Mat.AccentText" : "Mat.TextFaint";
        var mark = new MatIcon { Icon = icon, Size = 14 }.Use(MatIcon.ForegroundProperty, colour);
        Grid.SetColumn(mark, 1);
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { Muted($"Platz {place}", MatTokens.Type.FsXs), mark } };
        var second = Muted(disk?.Serial ?? "Nicht gefunden", disk is null ? MatTokens.Type.FsXs : 11);
        second.TextWrapping = TextWrapping.NoWrap;
        if (disk is not null)
        {
            second.FontFamily = MatTheme.MonoFont();
        }

        var third = Muted(disk is null ? "Wird berechnet" : disk.IsStale ? "Veraltet" : disk.IsConnected ? "Angeschlossen" : "Gemerkt", MatTokens.Type.FsXs);
        if (disk is { IsStale: true })
        {
            third.FontWeight = FontWeight.SemiBold;
            third.Use(TextBlock.ForegroundProperty, "Mat.WarningText");
        }

        var frame = new Rectangle { RadiusX = 6, RadiusY = 6, StrokeThickness = 1 };
        frame.Use(Shape.StrokeProperty, disk is null ? "Mat.BorderStrong" : "Mat.Border");
        frame.Use(Shape.FillProperty, disk is null ? "Mat.Surface" : disk.IsStale ? "Mat.WarningBg" : "Mat.Surface2");
        if (disk is null)
        {
            frame.StrokeDashArray = [4, 3];
        }

        var words = new StackPanel { Spacing = 2, Margin = new Thickness(10, 8), Children = { head, Strong(disk?.Model ?? "Fehlt", MatTokens.Type.FsSm), second, third } };
        // the tint of a state lies on the surface, not on the tint of a chosen card
        var ground = new Rectangle { RadiusX = 6, RadiusY = 6 }.Use(Shape.FillProperty, "Mat.Surface");
        return new Panel { Width = width, Children = { ground, frame, words } };
    }
}
