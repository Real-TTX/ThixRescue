using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

namespace ThixRescue.Controls;

/// <summary>
/// The row of buttons below a list or form: left-aligned, in one line, from positive to negative.
/// A button with <c>controls:ActionBar.Separated="True"</c> (delete) gets a clear gap before it.
/// When the words do not fit in one line, the buttons that are not primary show only their icon, from the right, just as many as needed (their
/// words become the tooltip and the name for screen readers) – the row stays one line (UI rule). Only when even that does not fit, the buttons continue on the next line (order unchanged).
/// </summary>
public sealed class ActionBar : Panel
{
    public static readonly AttachedProperty<bool> SeparatedProperty =
        AvaloniaProperty.RegisterAttached<ActionBar, Control, bool>("Separated");

    public static readonly StyledProperty<double> SpacingProperty = AvaloniaProperty.Register<ActionBar, double>(nameof(Spacing), 8);

    public static readonly StyledProperty<double> SeparationProperty = AvaloniaProperty.Register<ActionBar, double>(nameof(Separation), 32);

    static ActionBar()
    {
        AffectsParentMeasure<ActionBar>(SeparatedProperty);
        AffectsMeasure<ActionBar>(SpacingProperty, SeparationProperty);
    }

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    public double Separation
    {
        get => GetValue(SeparationProperty);
        set => SetValue(SeparationProperty, value);
    }

    public static bool GetSeparated(Control element) => element.GetValue(SeparatedProperty);

    public static void SetSeparated(Control element, bool value) => element.SetValue(SeparatedProperty, value);

    private readonly Dictionary<Button, (double Full, double Icon)> _widths = [];
    private readonly HashSet<Button> _ownTips = [];
    private readonly HashSet<Button> _ownNames = [];

    /// <summary>How many buttons show only their icon right now (tests).</summary>
    public int CompactCount { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        MeasureChildren();
        if (!double.IsInfinity(availableSize.Width))
        {
            FitInOneLine(availableSize.Width);
        }

        var lines = Layout(availableSize.Width);
        var width = lines.Count == 0 ? 0 : lines.Max(line => line.Width);
        return new Size(width, lines.Sum(line => line.Height) + Math.Max(0, lines.Count - 1) * Spacing);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;
        foreach (var line in Layout(finalSize.Width))
        {
            foreach (var (child, x) in line.Items)
            {
                child.Arrange(new Rect(x, y, child.DesiredSize.Width, line.Height));
            }

            y += line.Height + Spacing;
        }

        return finalSize;
    }

    private void MeasureChildren()
    {
        foreach (var child in VisibleChildren())
        {
            child.Measure(Size.Infinity);
        }
    }

    /// <summary>
    /// The buttons that are not primary lose their words from the right, one by one, until the row fits – with the widths each button had with and
    /// without words (remembered, so the choice is the same at every pass and nothing flips back and forth).
    /// </summary>
    private void FitInOneLine(double available)
    {
        var primary = Application.Current?.TryGetResource("MatButton.Primary", null, out var theme) == true ? theme : null;
        var children = VisibleChildren().ToList();
        var candidates = new List<(Button Button, IconLabel Label)>();
        foreach (var child in children)
        {
            if (child is Button { Content: IconLabel label } button && !(primary is not null && ReferenceEquals(button.Theme, primary)))
            {
                var known = _widths.GetValueOrDefault(button, (0, 44));
                _widths[button] = label.IsTextVisible ? (button.DesiredSize.Width, known.Item2) : (known.Item1, button.DesiredSize.Width);
                candidates.Add((button, label));
            }
        }

        double WidthOf(Control child, bool compact) => child is Button button && _widths.TryGetValue(button, out var widths) && widths.Full > 0
            ? compact ? widths.Icon : widths.Full
            : child.DesiredSize.Width;

        var compactSet = new HashSet<Button>();
        double Total()
        {
            double total = 0;
            for (var index = 0; index < children.Count; index++)
            {
                var child = children[index];
                total += (index == 0 ? 0 : GetSeparated(child) ? Separation : Spacing) + WidthOf(child, child is Button button && compactSet.Contains(button));
            }

            return total;
        }

        for (var index = candidates.Count - 1; index >= 0 && Total() > available; index--)
        {
            compactSet.Add(candidates[index].Button);
        }

        var changed = false;
        foreach (var (button, label) in candidates)
        {
            var showText = !compactSet.Contains(button);
            if (label.IsTextVisible != showText)
            {
                label.IsTextVisible = showText;
                changed = true;
            }

            NameCompact(button, label, showText);
        }

        CompactCount = compactSet.Count;
        if (changed)
        {
            MeasureChildren();
            foreach (var (button, label) in candidates)
            {
                var known = _widths[button];
                _widths[button] = label.IsTextVisible ? (button.DesiredSize.Width, known.Icon) : (known.Full, button.DesiredSize.Width);
            }
        }
    }

    /// <summary>
    /// A button with only its icon is named by its current words (they change: Starten ↔ Stoppen) as tooltip and for screen readers; with its
    /// words again, what the bar gave is taken back. A tooltip or name the page gave the button itself stays untouched.
    /// </summary>
    private void NameCompact(Button button, IconLabel label, bool showText)
    {
        if (!showText && (_ownTips.Contains(button) || ToolTip.GetTip(button) is null))
        {
            ToolTip.SetTip(button, label.Text);
            _ownTips.Add(button);
        }
        else if (showText && _ownTips.Remove(button))
        {
            ToolTip.SetTip(button, null);
        }

        if (!showText && (_ownNames.Contains(button) || AutomationProperties.GetName(button) is null))
        {
            AutomationProperties.SetName(button, label.Text);
            _ownNames.Add(button);
        }
        else if (showText && _ownNames.Remove(button))
        {
            button.ClearValue(AutomationProperties.NameProperty);
        }
    }

    private List<Line> Layout(double availableWidth)
    {
        var lines = new List<Line>();
        var current = new Line();
        foreach (var child in VisibleChildren())
        {
            var gap = current.Items.Count == 0 ? 0 : GetSeparated(child) ? Separation : Spacing;
            if (current.Items.Count > 0 && current.Width + gap + child.DesiredSize.Width > availableWidth)
            {
                lines.Add(current);
                current = new Line();
                gap = 0;
            }

            current.Items.Add((child, current.Width + gap));
            current.Width += gap + child.DesiredSize.Width;
            current.Height = Math.Max(current.Height, child.DesiredSize.Height);
        }

        if (current.Items.Count > 0)
        {
            lines.Add(current);
        }

        return lines;
    }

    private IEnumerable<Control> VisibleChildren() => Children.Where(child => child.IsVisible);

    private sealed class Line
    {
        public List<(Control Child, double X)> Items { get; } = [];

        public double Width { get; set; }

        public double Height { get; set; }
    }
}
