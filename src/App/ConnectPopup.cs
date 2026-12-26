using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WirelessDeviceMonitor.Core;

namespace WirelessDeviceMonitor;

/// <summary>What the pill is announcing.</summary>
public enum PopupKind { Connected, LowBattery, Output, Input }

/// <summary>
/// A small dark pill that drops down from the top centre of the screen when a device connects, runs low, or
/// becomes the sound output or the microphone. It shows the name and battery for a few seconds, then slides back up. It never
/// takes keyboard focus; a click dismisses it. The window exists only while it is on screen.
/// </summary>
public sealed class ConnectPopup : Window
{
    static readonly Queue<(DeviceReading Device, PopupKind Kind, string? Glyph, DateTime At)> Waiting = new();

    /// <summary>How long a pill may wait behind others before it is out of date and left out.</summary>
    static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    /// <summary>A waiting low-battery pill could not be shown (a full-screen app came up, or it waited too long); the app sends it to Windows' notifications instead.</summary>
    public static event Action<DeviceReading>? LowBatteryHeldBack;
    static ConnectPopup? _open;
    static (string Id, DateTime At) _lastConnected;

    /// <summary>Icons for sound outputs that are not Bluetooth devices.</summary>
    public const string LaptopGlyph = "", ScreenGlyph = "", MicGlyph = "";

    /// <summary>Developer aid: receives one line of frame timing after each drop-down.</summary>
    internal static Action<string>? FrameReport;

    /// <summary>Raised when the last popup has gone, so the app can hand the memory it used back to Windows.</summary>
    public static event Action? AllClosed;

    /// <summary>
    /// Shows the popup for this device, or queues it behind the one already showing.
    /// Returns false when it was held back because a full-screen app is in front.
    /// </summary>
    /// <param name="glyph">An icon to use instead of the one for the device's kind (the laptop, for its own speakers).</param>
    public static bool Announce(AppController c, DeviceReading d, PopupKind kind = PopupKind.Connected, string? glyph = null)
    {
        IntPtr screen = TargetScreen(c.Settings);
        if (screen == IntPtr.Zero) return false;
        // A device that has just connected usually becomes the sound output in the same moment. Its "Connected"
        // pill already says what happened, so a second pill for the same device straight after is left out.
        if (kind is PopupKind.Output or PopupKind.Input && ((_lastConnected.Id == d.Id && (DateTime.UtcNow - _lastConnected.At).TotalSeconds < 8)
                                         || Waiting.Any(w => w.Device.Id == d.Id && w.Kind == PopupKind.Connected))) return true;
        if (kind == PopupKind.Connected) _lastConnected = (d.Id, DateTime.UtcNow);
        if (_open is not null)
        {
            if ((_open._id != d.Id || _open._kind != kind) && !Waiting.Any(w => w.Device.Id == d.Id && w.Kind == kind))
            {
                // Only the newest sound output (or microphone) is worth showing; older ones still waiting are dropped.
                if (kind is PopupKind.Output or PopupKind.Input && Waiting.Any(w => w.Kind == kind))
                {
                    var keep = Waiting.Where(w => w.Kind != kind).ToList();
                    Waiting.Clear();
                    foreach (var w in keep) Waiting.Enqueue(w);
                }
                Waiting.Enqueue((d, kind, glyph, DateTime.UtcNow));
            }
            return true;
        }
        _open = new ConnectPopup(c, d, kind, glyph, screen: screen);
        _open.Show();
        return true;
    }

    /// <summary>
    /// The screen the next popup goes on, or nothing when it should be held back. Exclusive full-screen games and
    /// presentations are never interrupted. Otherwise popups go on the main screen; while an app fills that
    /// screen (a borderless game, full-screen video) they go on another screen if there is one, and with a
    /// single screen the setting decides.
    /// </summary>
    static IntPtr TargetScreen(Settings s)
    {
        if (SHQueryUserNotificationState(out int state) == 0 && state is 3 or 4) return IntPtr.Zero;
        IntPtr main = MonitorFromPoint(default, 1 /* the main screen */);
        IntPtr full = FullScreenWindowInFront();
        bool onMain = full != IntPtr.Zero && MonitorFromWindow(full, 2) == main;
        IntPtr second = onMain ? OtherScreen(main) : IntPtr.Zero;
        return PopupRules.Choose(onMain, second != IntPtr.Zero, s.QuietInFullScreen) switch
        {
            PopupScreen.Main => main,
            PopupScreen.Second => second,
            _ => IntPtr.Zero,
        };
    }

    /// <summary>A screen other than the given one, or nothing if it is the only screen.</summary>
    static IntPtr OtherScreen(IntPtr not)
    {
        IntPtr found = IntPtr.Zero;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (screen, _, _, _) =>
        {
            if (screen == not) return true;
            found = screen;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    delegate bool ScreenCallback(IntPtr screen, IntPtr dc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, ScreenCallback callback, IntPtr data);

    /// <summary>
    /// True while the window in front fills its whole screen (a game, full-screen video, a presentation).
    /// </summary>
    /// <param name="sameScreenAs">Only count it when it is on the same screen as this window.</param>
    internal static bool FullScreenInFront(IntPtr sameScreenAs = default) => FullScreenWindowInFront(sameScreenAs) != IntPtr.Zero;

    /// <summary>The window in front if it fills its whole screen, otherwise nothing.</summary>
    internal static IntPtr FullScreenWindowInFront(IntPtr sameScreenAs = default) => IsFullScreen(GetForegroundWindow(), sameScreenAs) is var f && f.Full ? f.Window : IntPtr.Zero;

    /// <summary>
    /// The app window lying over the whole taskbar, or nothing. Looks at the windows stacked above the taskbar,
    /// whichever of them has the keyboard. Tool windows, see-through windows and windows that never take focus
    /// are overlays, not apps, and are passed over.
    /// </summary>
    internal static IntPtr WindowOverTaskbar(IntPtr bar)
    {
        if (!GetWindowRect(bar, out var b)) return IntPtr.Zero;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(MonitorFromWindow(bar, 2), ref info)) return IntPtr.Zero;
        var m = info.Monitor;
        IntPtr h = bar;
        for (int i = 0; i < 1000 && (h = GetWindow(h, 3 /* the window above */)) != IntPtr.Zero; i++)
        {
            if (!IsWindowVisible(h) || IsIconic(h) || !GetWindowRect(h, out var w)) continue;
            if (!StripRules.CoversTaskbar(w.Left, w.Top, w.Right, w.Bottom, b.Left, Math.Max(b.Top, m.Top), b.Right, Math.Min(b.Bottom, m.Bottom))) continue;
            long ex = GetWindowLongPtrW(h, -20).ToInt64();
            if ((ex & (0x20 /* click-through */ | 0x80 /* tool window */ | 0x80000 /* layered */ | 0x08000000 /* never takes focus */)) != 0) continue;
            if (DwmGetWindowAttribute(h, 14 /* cloaked */, out int cloaked, 4) == 0 && cloaked != 0) continue;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == (uint)Environment.ProcessId || IsShellProcess(pid)) continue;
            return h;
        }
        return IntPtr.Zero;
    }

    /// <summary>The app covering the main taskbar or filling the screen in front, or nothing.</summary>
    internal static IntPtr CoveringApp()
    {
        IntPtr bar = FindWindowW("Shell_TrayWnd", null);
        IntPtr over = bar == IntPtr.Zero ? IntPtr.Zero : WindowOverTaskbar(bar);
        return over != IntPtr.Zero ? over : FullScreenWindowInFront();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string? name);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    static (bool Full, IntPtr Window) IsFullScreen(IntPtr front, IntPtr sameScreenAs) => (FillsScreen(front, sameScreenAs), front);

    static bool FillsScreen(IntPtr front, IntPtr sameScreenAs)
    {
        if (front == IntPtr.Zero) return false;
        var cls = new System.Text.StringBuilder(64);
        GetClassNameW(front, cls, 64);
        string name = cls.ToString();
        // The desktop, the taskbar, Start and Search are not apps covering the screen.
        if (name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Windows.UI.Core.CoreWindow" || name.StartsWith("Xaml", StringComparison.Ordinal)) return false;
        // Nor is a see-through overlay that lets clicks pass (screen markers, some game overlays): the app under it is in view.
        if ((GetWindowLongPtrW(front, -20).ToInt64() & 0x20 /* click-through */) != 0) return false;
        IntPtr screen = MonitorFromWindow(front, 2);
        if (sameScreenAs != IntPtr.Zero && MonitorFromWindow(sameScreenAs, 2) != screen) return false;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetWindowRect(front, out var w) || !GetMonitorInfoW(screen, ref info)) return false;
        // The whole screen (see StripRules.CoversScreen for how an ordinary maximised window is told apart,
        // including on a PC whose taskbar auto-hides).
        var m = info.Monitor;
        long style = GetWindowLongPtrW(front, -16 /* style */).ToInt64();
        bool titleBar = (style & 0x00C00000L /* caption */) == 0x00C00000L, maximised = (style & 0x01000000L /* maximised */) != 0;
        if (!StripRules.CoversScreen(w.Left, w.Top, w.Right, w.Bottom, m.Left, m.Top, m.Right, m.Bottom, titleBar, maximised)) return false;
        // Start, Search, the notification centre and the lock screen also use a window the size of the screen,
        // mostly see-through, and its class name differs between Windows versions. Whatever it is called, a
        // window that belongs to Windows' own shell is not an app covering the screen.
        GetWindowThreadProcessId(front, out uint pid);
        return !IsShellProcess(pid);
    }

    /// <summary>
    /// Whether a program is part of Windows' own shell. Looked up once per program and remembered: this is asked
    /// many times a second while a full-screen app is in front, and looking a program's name up is slow enough
    /// (it lists every running program) to hold up the strip when the taskbar starts to move.
    /// </summary>
    static bool IsShellProcess(uint pid)
    {
        lock (ShellAnswers)
        {
            if (ShellAnswers.TryGetValue(pid, out bool known)) return known;
            bool shell = false;
            IntPtr process = OpenProcess(0x1000 /* query limited information */, false, pid);
            if (process != IntPtr.Zero)
            {
                try
                {
                    var path = new System.Text.StringBuilder(520);
                    int length = path.Capacity;
                    if (QueryFullProcessImageNameW(process, 0, path, ref length))
                        shell = ShellProcesses.Contains(System.IO.Path.GetFileNameWithoutExtension(path.ToString()));
                }
                finally { CloseHandle(process); }
            }
            if (ShellAnswers.Count > 64) ShellAnswers.Clear();
            return ShellAnswers[pid] = shell;
        }
    }

    static readonly Dictionary<uint, bool> ShellAnswers = new();
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, System.Text.StringBuilder path, ref int length);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

    static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "StartMenuExperienceHost", "SearchHost", "SearchApp", "ShellExperienceHost", "ShellHost",
        "LockApp", "LogonUI", "TextInputHost", "ScreenClippingHost", "SystemSettingsBroker",
    };

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    static readonly Color PillColour = Color.FromRgb(0x0B, 0x0B, 0x0C);

    const double Headroom = 140; // how much of the window sits above the top of the screen
    const double Travel = 96;   // how far above its resting place the pill starts and ends

    readonly AppController _c;
    readonly string _id;
    readonly PopupKind _kind;
    readonly Border _pill;
    readonly StackPanel _row = new() { Orientation = Orientation.Horizontal };
    readonly TranslateTransform _move = new(0, -Travel);
    readonly ScaleTransform _scale = new(0.82, 0.82);
    readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromSeconds(3.2) };
    string _shown = "";
    bool _entering, _leaving;

    /// <summary>The pill at rest, with no motion or timer (used for automated screenshots).</summary>
    internal static ConnectPopup Still(AppController c, DeviceReading d, PopupKind kind = PopupKind.Connected, string? glyph = null) => new(c, d, kind, glyph, still: true);

    readonly string? _glyph;

    readonly IntPtr _screen;

    ConnectPopup(AppController c, DeviceReading d, PopupKind kind, string? glyph, bool still = false, IntPtr screen = default)
    {
        _c = c;
        _screen = screen;
        _id = d.Id;
        _kind = kind;
        _glyph = glyph;
        if (kind == PopupKind.LowBattery) _hold.Interval = TimeSpan.FromSeconds(4.5);
        Title = "Wireless Device Monitor popup";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = 0; Top = -Headroom;   // starts on the main screen, so it is sized for that screen from the outset
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        UseLayoutRounding = true;
        Cursor = Cursors.Hand;

        _pill = new Border
        {
            Background = Theme.Brush(PillColour),
            BorderBrush = Theme.Brush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(27),
            Padding = new Thickness(18, 0, 20, 0),
            Height = 54,
            MinWidth = 220,
            // Room above for the whole climb, so the pill is cut off by the edge of the screen and never by the
            // edge of its own window (which costs frames), and room below for the little overshoot of the drop.
            Margin = new Thickness(12, 10 + Headroom, 12, 18),
            Child = _row,
            RenderTransformOrigin = new Point(0.5, 0),
            RenderTransform = new TransformGroup { Children = { _scale, _move } },
        };
        Content = _pill;
        Fill(d);

        SourceInitialized += (_, _) =>
        {
            // Never take keyboard focus and stay out of Alt+Tab.
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            long ex = GetWindowLongPtrW(hwnd, -20).ToInt64();
            SetWindowLongPtrW(hwnd, -20, new IntPtr(ex | 0x08000000L /* NOACTIVATE */ | 0x00000080L /* TOOLWINDOW */));
        };
        if (still) { Left = -10000; Top = -10000; _pill.Margin = new Thickness(12, 10, 12, 18); _move.Y = 0; _scale.ScaleX = _scale.ScaleY = 1; return; }
        SizeChanged += (_, _) => Centre();
        Loaded += (_, _) =>
        {
            Centre();
            // The pill is drawn once into a picture, and the motion then only moves and scales that picture.
            // Re-drawing text and shapes on every frame is what makes a slide look uneven.
            _pill.CacheMode = new BitmapCache { RenderAtScale = VisualTreeHelper.GetDpi(this).DpiScaleX, SnapsToDevicePixels = true };
            // Centred once more when everything has settled: on a screen with other scaling the window's size
            // is corrected a moment after it arrives.
            Dispatcher.BeginInvoke(() => { Centre(); Enter(); }, DispatcherPriority.ContextIdle);
        };
        MouseLeftButtonUp += (_, _) => Leave();
        _hold.Tick += (_, _) => Leave();
        _c.Updated += Refresh;
        Closed += (_, _) =>
        {
            _hold.Stop();
            _c.Updated -= Refresh;
            _open = null;
            ShowNextWaiting(_c);
            if (_open is null) AllClosed?.Invoke();
        };
    }

    /// <summary>
    /// Shows the next waiting pill that is still worth showing. One that can no longer be shown is not lost
    /// silently: a low battery warning goes to Windows' notifications instead, as it would have straight away.
    /// </summary>
    static void ShowNextWaiting(AppController c)
    {
        while (_open is null && Waiting.TryDequeue(out var next))
        {
            bool shown = DateTime.UtcNow - next.At <= WaitLimit && Announce(c, next.Device, next.Kind, next.Glyph);
            if (!shown && next.Kind == PopupKind.LowBattery) LowBatteryHeldBack?.Invoke(next.Device);
        }
    }

    bool _centring;

    /// <summary>
    /// Puts the pill at the top centre of its screen. Worked out in the screen's own pixels from the
    /// window's real size: with screens set to different scaling, positions given in WPF's units land off-centre.
    /// </summary>
    void Centre()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || _centring) return;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        // The chosen screen, or the main one if that screen has since been unplugged.
        if ((_screen == IntPtr.Zero || !GetMonitorInfoW(_screen, ref info)) && !GetMonitorInfoW(MonitorFromPoint(default, 1), ref info)) return;
        _centring = true;
        try
        {
            // Arriving on a screen with different scaling makes Windows resize the window, so place it again
            // from the new size until it stays put.
            for (int pass = 0; pass < 3; pass++)
            {
                if (!GetWindowRect(hwnd, out var w)) return;
                var (x, y) = Place(info.Monitor.Left, info.Monitor.Right, info.Work.Top, w.Right - w.Left, GetDpiForWindow(hwnd) / 96.0);
                if (w.Left == x && w.Top == y) return;
                SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, 0x0001 /* keep size */ | 0x0004 /* keep order */ | 0x0010 /* no focus */);
            }
        }
        finally { _centring = false; }
    }

    /// <summary>Top-left corner, in screen pixels, that centres a window of the given width on a screen.</summary>
    internal static (int X, int Y) Place(int screenLeft, int screenRight, int top, int width, double scale) =>
        (screenLeft + (screenRight - screenLeft - width) / 2, top - (int)Math.Round(Headroom * scale));

    /// <summary>Battery levels often arrive a few seconds after the connection (earbuds especially), so keep the pill current.</summary>
    void Refresh()
    {
        // Not while the pill is moving: rebuilding its contents mid-slide would cost a frame.
        if (!_leaving && !_entering && _c.Devices.FirstOrDefault(x => x.Id == _id) is { Connected: true } d) Fill(d);
    }

    void Fill(DeviceReading d)
    {
        string name = _c.NameOf(d);
        string key = $"{name}|{d.Kind}|{d.Battery}|{d.Pods}|{d.Charging}";
        if (key == _shown) return;
        _shown = key;

        var fg = Brushes.White;
        var pods = d.Pods is { } p && p.View != PodView.None ? d.Pods : null;
        FrameworkElement icon = pods is not null
            ? PodIcons.Element(PodIcons.For(pods.View == PodView.Separate ? PodView.Pair : pods.View), fg, 25)
            : _glyph is null ? PodIcons.ForKind(d.Kind, fg, glyphSize: 23, shapeHeight: 25)
            : new TextBlock
            {
                Text = _glyph, FontFamily = (FontFamily)Application.Current.Resources["Icons"],
                FontSize = 23, Foreground = fg,
            };
        icon.VerticalAlignment = VerticalAlignment.Center;

        var (status, statusColour) = _kind switch
        {
            PopupKind.LowBattery => ("Battery low", Color.FromRgb(0xFF, 0x45, 0x3A)),
            PopupKind.Output => ("Output set", Color.FromRgb(0x64, 0xD2, 0xFF)),
            PopupKind.Input => ("Input set", Color.FromRgb(0x64, 0xD2, 0xFF)),
            _ => ("Connected", Color.FromRgb(0x30, 0xD1, 0x58)),
        };
        var text = new StackPanel { Margin = new Thickness(13, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = name, Foreground = fg, FontSize = 13.5, FontWeight = FontWeights.SemiBold,
            MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        text.Children.Add(new TextBlock
        {
            Text = status, FontSize = 11.5, Margin = new Thickness(0, 1, 0, 0),
            Foreground = Theme.Brush(statusColour),
        });

        var levels = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(26, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        if (pods is not null)
        {
            switch (pods.View)
            {
                case PodView.Pair: TaskbarStrip.Gauge(levels, new Border(), pods.Primary, fg, charging: pods.LeftCharging || pods.RightCharging, backdrop: PillColour); break;
                case PodView.Left: TaskbarStrip.Gauge(levels, new Border(), pods.Left, fg, charging: pods.LeftCharging, backdrop: PillColour); break;
                case PodView.Right: TaskbarStrip.Gauge(levels, new Border(), pods.Right, fg, charging: pods.RightCharging, backdrop: PillColour); break;
                case PodView.Separate:
                    TaskbarStrip.Gauge(levels, PodIcons.Element(PodIcons.Left, fg), pods.Left, fg, charging: pods.LeftCharging, backdrop: PillColour);
                    TaskbarStrip.Gauge(levels, PodIcons.Element(PodIcons.Right, fg), pods.Right, fg, gapBefore: 12, charging: pods.RightCharging, backdrop: PillColour);
                    break;
            }
            if (pods.ShowCase) TaskbarStrip.Gauge(levels, PodIcons.Element(PodIcons.Case, fg, 13), pods.Case, fg, gapBefore: 12, charging: pods.CaseCharging, backdrop: PillColour);
        }
        else if (d.Battery is int level)
            TaskbarStrip.Gauge(levels, new Border(), level, fg, charging: d.Charging, backdrop: PillColour);

        _row.Children.Clear();
        _row.Children.Add(icon);
        _row.Children.Add(text);
        if (levels.Children.Count > 0) _row.Children.Add(levels);
    }

    // ---- motion --------------------------------------------------------------------------------------

    void Enter()
    {
        _entering = true;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var frames = new List<double>();
        EventHandler tick = (_, _) => frames.Add(clock.Elapsed.TotalMilliseconds);
        if (FrameReport is not null) CompositionTarget.Rendering += tick;

        Drop(_scale, ScaleTransform.ScaleXProperty, 0.82, 0.82, 1, null);
        Drop(_scale, ScaleTransform.ScaleYProperty, 0.82, 0.82, 1, null);
        Drop(_move, TranslateTransform.YProperty, -Travel - 30, -Travel, 0, () =>
        {
            _entering = false;
            Refresh();
            if (FrameReport is null) return;
            CompositionTarget.Rendering -= tick;
            var gaps = frames.Zip(frames.Skip(1), (a, b) => (At: a, Gap: b - a)).Where(g => g.Gap > 0.5 && g.At >= LeadIn).ToList();
            string slow = string.Join(" ", gaps.Where(g => g.Gap > 11).Select(g => $"{g.Gap:0}@{g.At - LeadIn:0}"));
            FrameReport($"drop-down: {gaps.Count} frames in {clock.Elapsed.TotalMilliseconds - LeadIn:0} ms, target {Rate} per second, " +
                        $"slow frames (ms@when): {(slow.Length > 0 ? slow : "none")}");
        });
        _hold.Start();
    }

    const int LeadIn = 180;   // milliseconds of unseen movement before the visible drop

    /// <summary>
    /// The drop as one continuous movement with an unseen lead-in. The first frames of any new movement come
    /// slowly, while the drawing clock gets up to speed, and the start of the drop is its fastest part, where a
    /// slow frame shows most. So the pill first creeps for a moment above the top edge of its window, out of
    /// sight, and the visible drop begins with the clock already at full speed.
    /// </summary>
    static void Drop(Animatable target, DependencyProperty property, double leadFrom, double from, double to, Action? done)
    {
        var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(LeadIn + 560) };
        a.KeyFrames.Add(new DiscreteDoubleKeyFrame(leadFrom, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        a.KeyFrames.Add(new LinearDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(LeadIn))));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(LeadIn + 560)),
            new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.55 }));
        Timeline.SetDesiredFrameRate(a, Rate);
        if (done is not null) a.Completed += (_, _) => done();
        target.BeginAnimation(property, a);
    }

    void Leave()
    {
        if (_leaving) return;
        _leaving = true;
        _hold.Stop();
        var lift = new BackEase { EasingMode = EasingMode.EaseIn, Amplitude = 0.4 };
        Animate(_scale, ScaleTransform.ScaleXProperty, 0.86, 400, lift);
        Animate(_scale, ScaleTransform.ScaleYProperty, 0.86, 400, lift);
        Animate(_pill, OpacityProperty, 0, 180, null, beginMs: 240);
        Animate(_move, TranslateTransform.YProperty, -Travel, 420, lift, done: Close);
    }

    static void Animate(Animatable target, DependencyProperty property, double to, int ms, IEasingFunction? ease, int beginMs = 0, Action? done = null)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease, BeginTime = TimeSpan.FromMilliseconds(beginMs) };
        Timeline.SetDesiredFrameRate(a, Rate);
        if (done is not null) a.Completed += (_, _) => done();
        target.BeginAnimation(property, a);
    }

    static void Animate(UIElement target, DependencyProperty property, double to, int ms, IEasingFunction? ease, int beginMs = 0)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease, BeginTime = TimeSpan.FromMilliseconds(beginMs) };
        Timeline.SetDesiredFrameRate(a, Rate);
        target.BeginAnimation(property, a);
    }

    /// <summary>Frames per second to draw the motion at: the screen's own refresh rate, so every screen refresh gets a new frame.</summary>
    static int Rate => _rate ??= ScreenRate();
    static int? _rate;

    static int ScreenRate()
    {
        IntPtr dc = GetDC(IntPtr.Zero);
        try { int hz = GetDeviceCaps(dc, 116 /* vertical refresh */); return hz is >= 50 and <= 360 ? hz : 60; }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr dc, int index);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr hwnd, System.Text.StringBuilder text, int max);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [StructLayout(LayoutKind.Sequential)] struct ScreenPoint { public int X, Y; }
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(ScreenPoint point, uint flags);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);
}
