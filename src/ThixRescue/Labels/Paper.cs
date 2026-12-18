using Avalonia.Media;

namespace ThixRescue.Labels;

/// <summary>The colours of the labels on the screen: paper stays white and ink black, also in the dark mode.</summary>
internal static class Paper
{
    public static IBrush White => Brushes.White;

    public static IBrush Ink => Brushes.Black;

    public static IBrush Line => Brushes.Gray;
}
