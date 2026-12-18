using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ThixRescue.Core.Platform;

/// <summary>
/// Keeps the computer from going to sleep while an image is made – that takes hours. The screen may still turn off. Windows: a state of this process that ends
/// with it; macOS: "caffeinate", which watches this process and ends with it, too.
/// </summary>
internal static class KeepAwake
{
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 0x00000001;

    private static readonly object Gate = new();
    private static int _holders;
    private static Process? _caffeinate;
    private static ManualResetEventSlim? _release;

    /// <summary>Until the result is disposed.</summary>
    public static IDisposable Hold()
    {
        lock (Gate)
        {
            if (_holders++ == 0)
            {
                Begin();
            }
        }

        return new Holder();
    }

    private static void Begin()
    {
        if (OperatingSystem.IsWindows())
        {
            // the state belongs to the thread that set it: it needs one that stays
            var release = _release = new ManualResetEventSlim();
            new Thread(() => HoldWindows(release)) { IsBackground = true, Name = "ThixRescue keep awake" }.Start();
        }
        else if (OperatingSystem.IsMacOS())
        {
            try
            {
                _caffeinate = Process.Start(new ProcessStartInfo("/usr/bin/caffeinate", $"-i -s -w {Environment.ProcessId}") { UseShellExecute = false });
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                Infrastructure.Log.Warning($"caffeinate did not start: {exception.Message}");
            }
        }
    }

    private static void End()
    {
        _release?.Set();
        _release = null;
        try
        {
            _caffeinate?.Kill();
        }
        catch (InvalidOperationException)
        {
            // it has ended already
        }

        _caffeinate?.Dispose();
        _caffeinate = null;
    }

    [SupportedOSPlatform("windows")]
    private static void HoldWindows(ManualResetEventSlim release)
    {
        SetThreadExecutionState(Continuous | SystemRequired);
        release.Wait();
        SetThreadExecutionState(Continuous);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint state);

    private sealed class Holder : IDisposable
    {
        private bool _isDisposed;

        public void Dispose()
        {
            lock (Gate)
            {
                if (!_isDisposed && --_holders == 0)
                {
                    End();
                }

                _isDisposed = true;
            }
        }
    }
}
