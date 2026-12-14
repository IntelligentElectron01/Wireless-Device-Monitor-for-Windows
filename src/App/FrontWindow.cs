using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WirelessDeviceMonitor;

/// <summary>Bringing the app's own windows to the front, and noticing clicks outside the app.</summary>
static class FrontWindow
{
    /// <summary>
    /// Brings a window to the front with keyboard focus. Windows only lets the app that received the user's last
    /// input do this; when the request comes a moment later (after a short wait, or from a second copy of the app)
    /// it is refused. Joining the input of the window currently in front for the moment of the request is the
    /// standard way round that, used only for the app's own panel on the user's own click or shortcut.
    /// </summary>
    public static void Bring(Window w)
    {
        w.Activate();
        IntPtr me = new WindowInteropHelper(w).Handle;
        IntPtr front = GetForegroundWindow();
        if (me == IntPtr.Zero || front == me) return;
        uint frontThread = GetWindowThreadProcessId(front, out _), myThread = GetCurrentThreadId();
        bool joined = frontThread != 0 && frontThread != myThread && AttachThreadInput(myThread, frontThread, true);
        try { SetForegroundWindow(me); BringWindowToTop(me); }
        finally { if (joined) AttachThreadInput(myThread, frontThread, false); }
        if (GetForegroundWindow() == me) w.Activate();
    }

    public static IntPtr Foreground() => GetForegroundWindow();

    /// <summary>Whether a window belongs to this app.</summary>
    public static bool OwnWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    /// <summary>A mouse button is down over a window that is not this app's.</summary>
    public static bool ClickedOutsideApp()
    {
        bool down = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0 || (GetAsyncKeyState(0x04) & 0x8000) != 0;
        if (!down || !GetCursorPos(out POINT p)) return false;
        return !OwnWindow(WindowFromPoint(p));
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint attach, uint to, bool join);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
}
