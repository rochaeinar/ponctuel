using System.Runtime.InteropServices;

namespace Ponctuel.Core;

public static partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LASTINPUTINFO plii);

    /// <summary>Real keyboard/mouse idle time. keep-awake.js (SetThreadExecutionState) does not reset it (plan §1.5).</summary>
    public static TimeSpan IdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        var idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
        return TimeSpan.FromMilliseconds(idleMs);
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);

    /// <summary>Asks Windows not to sleep while the returned scope lives (ES_CONTINUOUS | ES_SYSTEM_REQUIRED, this thread).
    /// Modern Standby may still enter standby; it only helps.</summary>
    public static IDisposable StayAwake()
    {
        SetThreadExecutionState(0x80000000 | 0x00000001);
        return new Scope(() => SetThreadExecutionState(0x80000000));
    }

    sealed class Scope(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int state);

    /// <summary>QUNS_BUSY(2) full-screen app, QUNS_RUNNING_D3D_FULL_SCREEN(3), QUNS_PRESENTATION_MODE(4).</summary>
    public static int UserNotificationState() => SHQueryUserNotificationState(out var s) == 0 ? s : 0;

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShutdownBlockReasonCreate(IntPtr hWnd, string reason);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShutdownBlockReasonDestroy(IntPtr hWnd);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetProcessShutdownParameters(uint dwLevel, uint dwFlags);
}
