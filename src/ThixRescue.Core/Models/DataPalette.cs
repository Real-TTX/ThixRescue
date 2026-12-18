namespace ThixRescue.Core.Models;

/// <summary>One colour of the data palette: its German name and its value in light and dark mode.</summary>
public sealed record PaletteColor(int Index, string Name, string Light, string Dark);

/// <summary>
/// The colours of the DATA (cards on the board, events on the timeline, elements of the world): the validated categorical palette of the
/// data-viz method in a fixed order, light and dark stepped apart – the same eight hues the Thix apps use for their data. The chrome of the
/// windows never uses them (it takes MatDesktop's theme), and a colour never carries meaning alone: there is always a name or a label too.
/// </summary>
public static class DataPalette
{
    public static IReadOnlyList<PaletteColor> Colors { get; } =
    [
        new(0, "Blau", "#2a78d6", "#3987e5"),
        new(1, "Orange", "#eb6834", "#d95926"),
        new(2, "Grün", "#1baf7a", "#199e70"),
        new(3, "Gelb", "#eda100", "#c98500"),
        new(4, "Rosa", "#e87ba4", "#d55181"),
        new(5, "Waldgrün", "#008300", "#0ca30c"),
        new(6, "Violett", "#6250d6", "#9085e9"),
        new(7, "Rot", "#e34948", "#e66767"),
    ];

    /// <summary>The text on a light fill (a soft card) and on a full fill in dark mode.</summary>
    public const string LabelOnLightFill = "#0b0b0b";

    public const string LabelOnDarkFill = "#ffffff";

    public static PaletteColor Get(int index) => Colors[Math.Clamp(index, 0, Colors.Count - 1)];
}
