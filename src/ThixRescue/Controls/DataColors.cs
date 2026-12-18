using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using ThixRescue.Core.Models;

namespace ThixRescue.Controls;

/// <summary>
/// The colours of the DATA (board cards, timeline events, elements of the world), read from <see cref="DataPalette"/> in Core: the validated
/// palette, light and dark stepped apart. The chrome never uses them; it takes MatDesktop's theme. Brushes are made once per colour and mode.
/// </summary>
internal static class DataColors
{
    private static readonly Dictionary<(int, bool, byte), ImmutableSolidColorBrush> Cache = [];

    /// <summary>Whether the app shows dark right now (the theme variant that is in effect).</summary>
    public static bool IsDark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

    public static Color Of(int index, bool dark) => FromHex(dark ? DataPalette.Get(index).Dark : DataPalette.Get(index).Light);

    /// <summary>The full colour (lines, markers, a dot) of a palette index.</summary>
    public static IBrush Brush(int index, bool? dark = null) => Get(index, dark ?? IsDark, 255);

    /// <summary>A soft fill of the colour (the background of a card): the colour at low opacity over the surface.</summary>
    public static IBrush Soft(int index, bool? dark = null) => Get(index, dark ?? IsDark, (dark ?? IsDark) ? (byte)70 : (byte)46);

    /// <summary>The colour of text on a full fill of the palette.</summary>
    public static IBrush LabelOnFill(bool? dark = null) => new ImmutableSolidColorBrush(FromHex((dark ?? IsDark) ? DataPalette.LabelOnDarkFill : DataPalette.LabelOnLightFill));

    private static ImmutableSolidColorBrush Get(int index, bool dark, byte alpha)
    {
        if (!Cache.TryGetValue((index, dark, alpha), out var brush))
        {
            var color = Of(index, dark);
            brush = new ImmutableSolidColorBrush(new Color(alpha, color.R, color.G, color.B));
            Cache[(index, dark, alpha)] = brush;
        }

        return brush;
    }

    /// <summary>"#rrggbb" of the palette in Core.</summary>
    private static Color FromHex(string hex) =>
        new(255, Convert.ToByte(hex.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16));
}
