using System.Runtime.InteropServices;
using ThixRescue.Core.Infrastructure;

namespace ThixRescue.Core.Platform.Mac;

/// <summary>
/// Keeps macOS from mounting new volumes while ThixRescue runs: a mount approval callback at the disk arbitration that refuses every mount. The session has a
/// run loop on a thread of its own. Volumes mounted before are not touched; nothing is changed in the system.
/// </summary>
internal sealed partial class MacMountGuard : IDisposable
{
    private const string DiskArbitration = "/System/Library/Frameworks/DiskArbitration.framework/DiskArbitration";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int NotPermitted = unchecked((int)0xF8DA0008); // kDAReturnNotPermitted

    // the callback must outlive the registration: the delegate is kept here
    private readonly ApprovalCallback _refuse = (_, _) => DADissenterCreate(IntPtr.Zero, NotPermitted, IntPtr.Zero);
    private readonly ManualResetEventSlim _ready = new();
    private IntPtr _runLoop;
    private volatile bool _isStopped;

    private MacMountGuard()
    {
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ApprovalCallback(IntPtr disk, IntPtr context);

    public static MacMountGuard Start()
    {
        var guard = new MacMountGuard();
        new Thread(guard.Run) { IsBackground = true, Name = "ThixRescue mount guard" }.Start();
        guard._ready.Wait(TimeSpan.FromSeconds(5));
        return guard;
    }

    public void Dispose()
    {
        _isStopped = true;
        if (_runLoop != IntPtr.Zero)
        {
            CFRunLoopStop(_runLoop);
        }
    }

    private void Run()
    {
        var session = DASessionCreate(IntPtr.Zero);
        if (session == IntPtr.Zero)
        {
            Log.Warning("No session at the disk arbitration: macOS mounts new disks");
            _ready.Set();
            return;
        }

        var callback = Marshal.GetFunctionPointerForDelegate(_refuse);
        var mode = CFStringCreateWithCString(IntPtr.Zero, "kCFRunLoopDefaultMode", 0x08000100);
        _runLoop = CFRunLoopGetCurrent();
        DARegisterDiskMountApprovalCallback(session, IntPtr.Zero, callback, IntPtr.Zero);
        DASessionScheduleWithRunLoop(session, _runLoop, mode);
        _ready.Set();
        while (!_isStopped)
        {
            CFRunLoopRunInMode(mode, 1, 0);
        }

        DASessionUnscheduleFromRunLoop(session, _runLoop, mode);
        DAUnregisterCallback(session, callback, IntPtr.Zero);
        CFRelease(mode);
        CFRelease(session);
    }

    [LibraryImport(DiskArbitration)]
    private static partial IntPtr DASessionCreate(IntPtr allocator);

    [LibraryImport(DiskArbitration)]
    private static partial void DASessionScheduleWithRunLoop(IntPtr session, IntPtr runLoop, IntPtr mode);

    [LibraryImport(DiskArbitration)]
    private static partial void DASessionUnscheduleFromRunLoop(IntPtr session, IntPtr runLoop, IntPtr mode);

    [LibraryImport(DiskArbitration)]
    private static partial void DARegisterDiskMountApprovalCallback(IntPtr session, IntPtr match, IntPtr callback, IntPtr context);

    [LibraryImport(DiskArbitration)]
    private static partial void DAUnregisterCallback(IntPtr session, IntPtr callback, IntPtr context);

    [LibraryImport(DiskArbitration)]
    private static partial IntPtr DADissenterCreate(IntPtr allocator, int status, IntPtr text);

    [LibraryImport(CoreFoundation)]
    private static partial IntPtr CFRunLoopGetCurrent();

    [LibraryImport(CoreFoundation)]
    private static partial int CFRunLoopRunInMode(IntPtr mode, double seconds, byte returnAfterSourceHandled);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRunLoopStop(IntPtr runLoop);

    [LibraryImport(CoreFoundation, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr CFStringCreateWithCString(IntPtr allocator, string text, uint encoding);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(IntPtr reference);
}
