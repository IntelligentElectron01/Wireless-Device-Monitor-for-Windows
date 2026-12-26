using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using WirelessDeviceMonitor.Core;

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

    /// <summary>Whether a mouse button is down now, and whether one was pressed since this was last asked (a quick tap).</summary>
    public static (bool Down, bool Tapped) MouseButtons()
    {
        int all = (ushort)GetAsyncKeyState(0x01) | (ushort)GetAsyncKeyState(0x02) | (ushort)GetAsyncKeyState(0x04);
        return ((all & 0x8000) != 0, (all & 1) != 0);
    }

    /// <summary>The pointer is over a window that is not this app's.</summary>
    public static bool PointerOutsideApp() => GetCursorPos(out POINT p) && !OwnWindow(WindowFromPoint(p));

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

/// <summary>
/// Closes the device panel or the strip's menu once the user has moved on, by looking at what is in front
/// instead of relying only on being told about lost focus (see PanelRules). Runs only while one is open.
/// </summary>
sealed class OutsideWatch
{
    readonly Func<bool> _isOpen;
    readonly Action _close;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    IntPtr _frontAtStart, _coveringAtStart;
    bool _hadFront, _wasDown;

    public OutsideWatch(Func<bool> isOpen, Action close)
    {
        _isOpen = isOpen;
        _close = close;
        _timer.Tick += (_, _) => Look();
    }

    public void Start()
    {
        _frontAtStart = FrontWindow.Foreground();
        _hadFront = FrontWindow.OwnWindow(_frontAtStart);
        _coveringAtStart = ConnectPopup.CoveringApp();   // opened over a full-screen app on purpose: leave it open
        _wasDown = FrontWindow.MouseButtons().Down;      // the click that opened it does not count
        _timer.Start();
    }

    public void Stop() => _timer.Stop();

    void Look()
    {
        if (!_isOpen()) { Stop(); return; }
        IntPtr front = FrontWindow.Foreground();
        var (down, tapped) = FrontWindow.MouseButtons();
        bool pressed = (down || tapped) && !_wasDown;   // a drag that began inside and left is not a click outside
        _wasDown = down;
        if (front == IntPtr.Zero && !pressed) return;   // between windows: Windows has not decided yet
        bool own = FrontWindow.OwnWindow(front);
        _hadFront |= own;
        IntPtr covering = ConnectPopup.CoveringApp();
        if (covering == IntPtr.Zero) _coveringAtStart = IntPtr.Zero;
        if (!PanelRules.ShouldClose(own, _hadFront, front != _frontAtStart, pressed && FrontWindow.PointerOutsideApp(),
                covering != IntPtr.Zero && covering != _coveringAtStart)) return;
        Stop();
        _close();
    }
}
