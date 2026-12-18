using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MatDesktop;
using ThixRescue.Core.Models;

namespace ThixRescue.Controls;

/// <summary>
/// The two layouts of every page (UI rule: one code base): the list page (title, intro, toolbar above, message, the table, actions below left
/// with the count at the right of the toolbar) and the form page (title, message, tabs, buttons in one row: positive to negative, delete with a gap).
/// </summary>
public static class PageLayout
{
    public static readonly Thickness PageMargin = new(28, 22, 28, 20);

    /// <summary>A list page.</summary>
    public static Grid List(string title, string intro, Control? toolbar, InfoBar message, Control table, ActionBar actions, TextBlock? count = null, Control? top = null)
    {
        var page = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,*,Auto"), Margin = PageMargin };
        page.Children.Add(new TextBlock { Text = title, Margin = new Thickness(0, 0, 0, 4) }.Themed("MatText.PageTitle"));
        var introText = new TextBlock
        {
            Text = intro,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14),
            MaxWidth = 860,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsVisible = intro.Length > 0,
        }.Themed("MatText.Muted");
        Grid.SetRow(introText, 1);
        page.Children.Add(introText);
        if (top is not null)
        {
            top.Margin = new Thickness(0, 0, 0, 14);
            Grid.SetRow(top, 2);
            page.Children.Add(top);
        }

        // the count stands at the right of the toolbar: the row of buttons below the table keeps the whole width (UI rule: buttons in one line)
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        if (toolbar is not null)
        {
            head.Children.Add(toolbar);
        }

        if (count is not null)
        {
            count.Themed("MatText.Muted");
            count.VerticalAlignment = VerticalAlignment.Top;
            count.HorizontalAlignment = HorizontalAlignment.Right;
            count.Margin = new Thickness(12, 9, 0, 0);
            Grid.SetColumn(count, 1);
            head.Children.Add(count);
        }

        Grid.SetRow(head, 3);
        page.Children.Add(head);
        message.Margin = new Thickness(0, 0, 0, 12);
        Grid.SetRow(message, 4);
        page.Children.Add(message);
        Grid.SetRow(table, 5);
        page.Children.Add(table);

        var bottom = actions;
        bottom.Margin = new Thickness(0, 12, 0, 0);
        Grid.SetRow(bottom, 6);
        page.Children.Add(bottom);
        return page;
    }

    /// <summary>A form or detail page: a header (title and what is under it), a message, the tabs, the buttons.</summary>
    public static Grid Form(Control header, InfoBar message, Control body, ActionBar actions)
    {
        var page = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), Margin = PageMargin };
        page.Children.Add(header);
        message.Margin = new Thickness(0, 12, 0, 0);
        Grid.SetRow(message, 1);
        page.Children.Add(message);
        body.Margin = new Thickness(0, 8, 0, 0);
        Grid.SetRow(body, 2);
        page.Children.Add(body);
        actions.Margin = new Thickness(0, 14, 0, 0);
        Grid.SetRow(actions, 3);
        page.Children.Add(actions);
        return page;
    }

    /// <summary>The header of a form or detail page: the title, and a muted line under it.</summary>
    public static StackPanel Header(TextBlock title, TextBlock? subtitle = null, Control? aside = null)
    {
        title.Themed("MatText.PageTitle");
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { title } };
        if (aside is not null)
        {
            aside.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(aside);
        }

        var header = new StackPanel { Spacing = 4, Children = { line } };
        if (subtitle is not null)
        {
            subtitle.Themed("MatText.Muted");
            subtitle.TextWrapping = TextWrapping.Wrap;
            header.Children.Add(subtitle);
        }

        return header;
    }

    /// <summary>A tab with a scrolling column of fields.</summary>
    public static TabItem Tab(string header, Control content, bool scroll = true) => new()
    {
        Header = header,
        Content = scroll ? new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled } : content,
    };

    /// <summary>The primary button (Speichern, Anlegen, Ausführen …).</summary>
    public static Button Primary(string icon, string text) => new Button { Content = new IconLabel { Icon = icon, Text = text } }.Themed("MatButton.Primary");

    public static Button Button(string icon, string text) => new() { Content = new IconLabel { Icon = icon, Text = text } };

    /// <summary>The delete button: red, with the gap before it.</summary>
    public static Button Delete(string? text = null)
    {
        var button = new Button { Content = new IconLabel { Icon = "trash", Text = text ?? T("Löschen", "Delete") } }.Themed("MatButton.Danger");
        ActionBar.SetSeparated(button, true);
        return button;
    }

    /// <summary>"Zurück" (Esc).</summary>
    public static Button Back() => new() { Content = new IconLabel { Icon = "back", Text = T("Zurück", "Back") }, IsCancel = true };

    /// <summary>
    /// Shows the error of the business layer at its field (switching to the tab that holds it), or in <paramref name="message"/> when no field matches.
    /// </summary>
    public static void ShowError(Control form, TabControl? tabs, InfoBar message, BusinessException exception)
    {
        if (tabs is not null && exception.Field is { } field)
        {
            foreach (var tab in tabs.Items.OfType<TabItem>())
            {
                if (tab.Content is Control content && Contains(content, field))
                {
                    tabs.SelectedItem = tab;
                    break;
                }
            }
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!FormErrors.ShowError(form, exception.Field, exception.Message))
            {
                message.Show(exception.Message, InfoSeverity.Error);
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Whether a field of that name is in the control (also on a tab that is not shown: its content is not in the visual tree).</summary>
    private static bool Contains(Control root, string field)
    {
        if (root is MatFormField formField && string.Equals(FormErrors.GetField(formField), field, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return root switch
        {
            Panel panel => panel.Children.Any(child => Contains(child, field)),
            ContentControl { Content: Control content } => Contains(content, field),
            Decorator { Child: { } child } => Contains(child, field),
            _ => false,
        };
    }
}

/// <summary>Fields of a form (UI rule: one code base for forms): a labelled field that shows the error of its name, and a column of them.</summary>
public static class FormFields
{
    public static MatFormField Field(string label, Control content, string field, string? hint = null)
    {
        var formField = new MatFormField { Label = label, Hint = hint, Content = content };
        FormErrors.SetField(formField, field);
        return formField;
    }

    public static StackPanel Column(params Control[] children)
    {
        var panel = new StackPanel { MaxWidth = 680, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.AddRange(children);
        return panel;
    }

    /// <summary>A text box that fills its field.</summary>
    public static TextBox TextBox(string? watermark = null, bool mono = false)
    {
        var box = new TextBox { Watermark = watermark };
        if (mono)
        {
            box.FontFamily = MatTheme.MonoFont();
        }

        return box;
    }

    /// <summary>A switch with its words beside it.</summary>
    public static CheckBox Check(string text) => new() { Content = text, Margin = new Thickness(0, 2, 0, 8) };
}
