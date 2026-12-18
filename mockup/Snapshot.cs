using Avalonia;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;

namespace ThixRescue;

/// <summary>Draws every page headless in light and dark (the real window, theme and fonts), like the snapshots of the other Thix apps.</summary>
internal static class Snapshot
{
    public static int Run(string folder)
    {
        Directory.CreateDirectory(folder);
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        foreach (var theme in new[] { "light", "dark" })
        {
            Application.Current!.RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
            var window = new MainWindow { Width = 1180, Height = 820 };
            window.Show();
            foreach (var (name, show) in new (string, Action)[]
                     {
                         ("platten", window.ShowDisks),
                         ("verbuende", window.ShowArrays),
                         ("aufbau", () => window.ShowArray("B")),
                         ("plattenkarte", window.ShowLabels),
                         ("retten", window.ShowRescue),
                         ("sichern", window.ShowImages),
                     })
            {
                show();
                for (var round = 0; round < 15; round++)
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Thread.Sleep(20);
                }

                using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException($"{name}: no frame was rendered");
                frame.Save(Path.Combine(folder, $"{name}-{theme}.png"));
            }

            window.Close();
        }

        return 0;
    }
}
