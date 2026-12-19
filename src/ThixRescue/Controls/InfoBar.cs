using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;

namespace ThixRescue.Controls;

public enum InfoSeverity
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>
/// A message in a tinted box with an icon (results, hints, errors without a field), like MatUi's alert (mat-alert): the
/// tint of the state behind it, the icon in the text colour of the state, the message in the text colour. Hidden until shown.
/// </summary>
public sealed class InfoBar : Border
{
    private readonly MatIcon _icon = new() { Size = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 10, 0) };
    private readonly SelectableTextBlock _text = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _button = new Button { IsVisible = false, Margin = new Thickness(12, -4, -6, -4), VerticalAlignment = VerticalAlignment.Center }.Themed("MatButton.Ghost");
    private Action? _action;

    public InfoBar()
    {
        IsVisible = false;
        this.Use(CornerRadiusProperty, "Mat.Radius");
        Padding = new Thickness(MatTokens.Size.Space4, MatTokens.Size.Space3);
        Margin = new Thickness(0, 0, 0, 12);
        _text.Use(SelectableTextBlock.ForegroundProperty, "Mat.Text");
        var dock = new DockPanel();
        DockPanel.SetDock(_icon, Dock.Left);
        dock.Children.Add(_icon);
        DockPanel.SetDock(_button, Dock.Right);
        dock.Children.Add(_button);
        _button.Click += (_, _) => _action?.Invoke();
        dock.Children.Add(_text);
        Child = dock;
    }

    /// <summary>The message shown (tests).</summary>
    public string? Text => _text.Text;

    public void Show(string message, InfoSeverity severity)
    {
        var (state, icon) = severity switch
        {
            InfoSeverity.Success => ("Success", "check-circle"),
            InfoSeverity.Warning => ("Warning", "alert"),
            InfoSeverity.Error => ("Danger", "x-circle"),
            _ => ("Info", "info"),
        };
        this.Use(BackgroundProperty, $"Mat.{state}Bg");
        _icon.Use(MatIcon.ForegroundProperty, $"Mat.{state}Text");
        _icon.Icon = icon;
        _text.Text = message;
        _button.IsVisible = false;
        IsVisible = true;
    }

    /// <summary>A button beside the message that is shown ("Im Ordner zeigen"); the next message takes it away.</summary>
    public void ShowAction(string text, Action action)
    {
        _button.Content = text;
        _action = action;
        _button.IsVisible = true;
    }

    public void Hide() => IsVisible = false;
}
