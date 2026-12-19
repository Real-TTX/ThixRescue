using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using MatDesktop;
using ThixRescue.Core.Business;
using ThixRescue.Core.Encryption;
using ThixRescue.Core.Models;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Controls;

/// <summary>An encrypted volume: what opens it, the field for the key, and a key file instead. What is typed is used once and kept nowhere.</summary>
internal sealed class UnlockCard : Border
{
    private readonly TextBox _key = new() { PasswordChar = '•', MinWidth = 340, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _show = FormFields.Check(T("Anzeigen", "Show"));
    private readonly Button _open = PageLayout.Primary("lock", T("Aufschließen", "Unlock"));
    private readonly Button _file = PageLayout.Button("file", T("Schlüsseldatei …", "Key file …"));
    private readonly TextBlock _problem = Look.Muted("", MatTokens.Type.FsSm);

    public UnlockCard(Volume volume)
    {
        Volume = volume;
        this.Themed("MatCard");
        Padding = new Thickness(18, 14);
        MaxWidth = 720;
        HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(_key, T("Schlüssel", "Key"));
        _key.Watermark = volume.Kind == ContentKind.BitLocker ? T("Wiederherstellungsschlüssel oder Passwort", "Recovery key or password") : T("Passphrase", "Passphrase");
        _problem.Use(TextBlock.ForegroundProperty, "Mat.Danger");
        _problem.IsVisible = false;
        _key.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await UnlockAsync(_key.Text ?? "", null);
            }
        };
        _show.IsCheckedChanged += (_, _) => _key.RevealPassword = _show.IsChecked == true;
        _open.Click += async (_, _) => await UnlockAsync(_key.Text ?? "", null);
        _file.Click += async (_, _) => await ChooseFileAsync();
        _file.IsVisible = volume.Kind == ContentKind.Luks || volume.Keys.Any(key => key.Kind == LockKeyKind.KeyFile);
        Grid.SetColumn(_show, 1);
        _show.Margin = new Thickness(12, 0, 0, 0);
        _show.VerticalAlignment = VerticalAlignment.Center;
        Child = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Look.Strong(F("Verschlüsselt mit {0} ({1})", "Encrypted with {0} ({1})", Texts.Content(volume.Kind), volume.Cipher)), Look.Muted(Texts.KeyHint(volume)),
                new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { _key, _show } }, _problem, new ActionBar { Children = { _open, _file } },
            },
        };
    }

    public Volume Volume { get; }

    public TextBox KeyBox => _key;

    public Button OpenButton => _open;

    public Button FileButton => _file;

    public string? Problem => _problem.IsVisible ? _problem.Text : null;

    /// <summary>The volumes that were in it.</summary>
    public event EventHandler<IReadOnlyList<Volume>>? Unlocked;

    private async Task ChooseFileAsync()
    {
        const int Largest = 8 * 1024 * 1024; // the most cryptsetup reads
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = T("Schlüsseldatei wählen", "Choose the key file") });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path)
        {
            return;
        }

        try
        {
            if (new FileInfo(path).Length > Largest)
            {
                Show(T("Diese Datei ist zu groß für einen Schlüssel.", "This file is too large for a key."));
                return;
            }

            await UnlockAsync("", await File.ReadAllBytesAsync(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Show(exception.Message);
        }
    }

    public async Task UnlockAsync(string key, byte[]? file)
    {
        _problem.IsVisible = false;
        _open.IsEnabled = _file.IsEnabled = _key.IsEnabled = false;
        var label = (IconLabel)_open.Content!;
        label.Text = T("Wird geprüft …", "Checking …");
        try
        {
            var inside = await RescueService.UnlockAsync(Volume, key, file);
            _key.Text = "";
            Unlocked?.Invoke(this, inside);
        }
        catch (BusinessException exception)
        {
            Show(exception.Message);
        }
        finally
        {
            label.Text = T("Aufschließen", "Unlock");
            _open.IsEnabled = _file.IsEnabled = _key.IsEnabled = true;
        }
    }

    private void Show(string problem)
    {
        _problem.Text = problem;
        _problem.IsVisible = true;
    }
}
