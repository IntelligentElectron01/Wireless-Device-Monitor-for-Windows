using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WirelessDeviceMonitor.Core;
using Microsoft.Win32;

namespace WirelessDeviceMonitor;

/// <summary>
/// A small pill that sits on the taskbar, just left of the clock area, showing each pinned device
/// with a battery gauge and percentage. Windows 11 has no official way to add things to the taskbar
/// (and draws over any window placed inside it), so this is an always-on-top window that follows the
/// taskbar's position. It only reads where the taskbar is; it never changes the taskbar or any Windows setting.
/// </summary>
public sealed class TaskbarStrip : Window
{
    readonly AppController _c;
    readonly Border _pill = new() { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1.5), Padding = new Thickness(4, 0, 4, 0) };
    readonly StackPanel _items = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    // Slow safety-net timer (z-order, tray width changes). Movement itself is followed frame by frame, see the glide below.
    readonly DispatcherTimer _timer = new() { Interval = Power.Pace.StripPlace };
    readonly WinEventProc _onExplorerMoved;
    // Shortly after the taskbar is re-ordered or finishes sliding, put the strip back in front of it.
    readonly DispatcherTimer _raise = new() { Interval = TimeSpan.FromMilliseconds(40) };
    readonly DispatcherTimer _coverCheck = new() { Interval = Power.Pace.CoverCheck };
    IntPtr _hwnd, _hook, _orderHook, _frontHook, _hookedBar;
    int _lastX = int.MinValue, _lastY = int.MinValue;
    string _builtKey = "";
    bool _wanted;
    bool _lightTaskbar;

    /// <summary>Stay visible wherever it is, ignoring the taskbar (used for automated screenshots).</summary>
    public bool Sticky
    {
        get => _sticky;
        set { _sticky = value; if (value) { Width = double.NaN; SizeToContent = SizeToContent.WidthAndHeight; } }
    }
    bool _sticky;

    // The window is wider than the pill and never changes size while items come and go: the pill is drawn
    // against its right-hand edge and the rest is see-through (clicks pass through it). Resizing and then
    // moving the window were two steps, so a new item (an earbud case, say) first pushed the pill to the right
    // and only then was it pulled back. With a fixed window there is nothing to correct.
    const double RoomStep = 160;
    double _room = 640;

    /// <summary>Raised with the device ID of the item that was clicked, or null for the strip's edge.</summary>
    public event Action<string?>? Clicked;

    public TaskbarStrip(AppController c)
    {
        _c = c;
        Title = "Wireless Device Monitor taskbar strip";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = _room;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -10000; Top = -10000;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        UseLayoutRounding = true;
        _pill.Cursor = Cursors.Hand;
        _pill.HorizontalAlignment = HorizontalAlignment.Right;
        _pill.Child = _items;
        _pill.Height = 32;
        Content = _pill;

        // The item shrinks a little while the button is down, so a click is seen to land at once,
        // without waiting for the popup at the top of the screen.
        MouseLeftButtonDown += (_, e) =>
        {
            if (_drag is not null) return;
            _pressX = e.GetPosition(_items).X;
            Press(ItemAt(e.OriginalSource as DependencyObject) ?? (FrameworkElement)_items);
        };
        MouseMove += (_, e) => PointerMoved(e.GetPosition(_items).X);
        MouseLeftButtonUp += (_, e) =>
        {
            if (_drag is not null) { Drop(); return; }   // the end of a drag is not a click
            Release();
            Clicked?.Invoke(ItemIdAt(e.OriginalSource as DependencyObject));
        };
        MouseLeave += (_, _) => { if (_drag is null) Release(); };
        LostMouseCapture += (_, _) => Drop();            // something else took the mouse: put the item down where it is
        MouseRightButtonUp += (_, e) => { if (_drag is null) ShowMenu(ItemAt(e.OriginalSource as DependencyObject)); e.Handled = true; };
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            // Never take keyboard focus and stay out of Alt+Tab.
            long ex = GetWindowLongPtrW(_hwnd, -20).ToInt64();
            SetWindowLongPtrW(_hwnd, -20, new IntPtr(ex | 0x08000000L /* NOACTIVATE */ | 0x00000080L /* TOOLWINDOW */));
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
            RegisterForFullScreenNews();
        };
        _onExplorerMoved = (_, evt, hwnd, idObject, _, _, time) =>
        {
            if (Trace is not null && (evt == 0x0003 || (hwnd == _hookedBar && idObject == 0)))
                Trace($"event {evt:X} bar={(hwnd == _hookedBar)} arrived {unchecked((uint)Environment.TickCount - time)} ms after it happened; gliding={_gliding} lastX={_lastX}");
            if (evt == 0x0003)   // another window came to the front (Start, Search, a full-screen app, ...)
            {
                if (_hookedBar != IntPtr.Zero && GetWindowRect(_hookedBar, out RECT tb))
                {
                    FollowApps(tb);
                }
                Nudge(10);
                return;
            }
            // The tray growing or shrinking (an icon appears, the clock changes width) moves the strip's place.
            if (hwnd == _tray && hwnd != IntPtr.Zero && idObject == 0 && evt == 0x800B) { if (!_gliding) Place(false); return; }
            if (hwnd != _hookedBar || idObject != 0) return;
            if (evt == 0x800B) StartGlide(); else Nudge(3);
        };
        // Windows sometimes lifts the taskbar above the strip (when it is revealed, clicked, or Start opens).
        // The strip is put back in front at once, then again a few times shortly after in case Windows was
        // still rearranging, and finally placed properly once any slide has finished.
        _raise.Tick += (_, _) =>
        {
            if (BarLifted()) BringToFront();
            // Windows may take a moment to put a full-screen app above the taskbar, so keep checking for a bit.
            if (_hookedBar != IntPtr.Zero && GetWindowRect(_hookedBar, out RECT tb)) FollowApps(tb);
            if (--_raisesLeft > 0 || _gliding) return;
            _raise.Stop(); Place();
        };
        _timer.Tick += (_, _) => Place();
        // An app can fill the screen without any window coming to the front (F11, a video, a game changing mode),
        // and Windows' notice of it can come before the taskbar has actually gone under. A look every quarter
        // second (a handful of window look-ups) bounds how long the strip can be out of step.
        _coverCheck.Tick += (_, _) => { if (_wanted && !Sticky && _hookedBar != IntPtr.Zero && GetWindowRect(_hookedBar, out RECT tb)) FollowApps(tb); };
        // A new screen size or scaling moves the taskbar without sliding it.
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        _c.Updated += Rebuild;
        Theme.Changed += Rebuild;
        Power.Changed += KeepPace;
        Closed += (_, _) =>
        {
            IsClosed = true;
            UnregisterForFullScreenNews();
            _timer.Stop(); _raise.Stop(); _coverCheck.Stop(); Unhook();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            _c.Updated -= Rebuild; Theme.Changed -= Rebuild; Power.Changed -= KeepPace;
        };
        Rebuild();
    }

    void KeepPace() { _timer.Interval = Power.Pace.StripPlace; _coverCheck.Interval = Power.Pace.CoverCheck; }

    void OnDisplayChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() => Nudge(10));

    // Moving between screens with different scaling (a wide monitor and the laptop screen) resizes the window
    // after it has been placed; place it again for its new size.
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Dispatcher.BeginInvoke(() => { if (!_gliding) Place(); }, DispatcherPriority.Background);
    }

    public void Rebuild()
    {
        if (_drag is not null) return;   // redrawn once the item is put down
        var s = _c.Settings;
        // A device being connected on request shows too, so its "connecting…" is seen.
        var pinned = s.PinnedInOrder().Select(id => (Id: id, Prefs: s.For(id), Dev: _c.Devices.FirstOrDefault(d => d.Id == id)))
            .Where(p => _c.IsConnecting(p.Id) || StripFit.ShowsPinned(p.Id, p.Dev is { Connected: true }, p.Prefs.HideWhenAway))
            .Select(p => (p.Id, Name: s.DisplayName(p.Id, p.Prefs.LastKnownName ?? "Bluetooth device"), p.Dev, Kind: p.Prefs.LastKnownKind))
            .ToList();
        _wanted = s.PinnedDisplay == "Taskbar" && pinned.Count > 0;

        _lightTaskbar = Theme.ForceDark is bool forced ? !forced : ReadSystemLight();

        // Most 30-second scans change nothing; skip rebuilding the visuals when that is the case.
        string key = $"{_wanted}|{_lightTaskbar}|{Theme.Accent}|{Theme.Dark}|" + string.Join(";",
            pinned.Select(p => $"{p.Id},{p.Name},{p.Kind},{p.Dev?.Kind},{p.Dev?.Connected},{p.Dev?.Battery},{p.Dev?.Pods},{p.Dev?.Charging},{_c.IsConnecting(p.Id)}"));
        if (key == _builtKey) { Place(); return; }
        _builtKey = key;
        _timer.IsEnabled = _coverCheck.IsEnabled = _wanted;
        if (!_wanted) { _items.Children.Clear(); _shape = null; Place(); return; }

        // Where everything is now, so that it can move from there instead of jumping.
        double oldWidth = _pill.ActualWidth;
        var oldRights = _items.Children.OfType<StackPanel>().ToDictionary(r => (string)r.Tag, r => RightOf(r) - ShiftOf(r).X);
        _pill.BeginAnimation(WidthProperty, null);

        var fg = Theme.Brush(_lightTaskbar ? Color.FromRgb(0x1B, 0x1B, 0x1B) : Colors.White);
        var accent = Theme.Accent;
        _pill.Background = Theme.Brush(_lightTaskbar ? Color.FromArgb(0xE6, 0xF6, 0xF6, 0xF6) : Color.FromArgb(0xE6, 0x1C, 0x1C, 0x1C));
        _pill.BorderBrush = Theme.Brush(Color.FromArgb(0xB0, accent.R, accent.G, accent.B));

        double Fill(StripDetail detail)
        {
            _items.Children.Clear();
            for (int i = 0; i < pinned.Count; i++)
            {
                if (i > 0 && detail != StripDetail.Icons)
                    _items.Children.Add(new Border { Width = 1, Height = 18, Background = fg, Opacity = 0.22, VerticalAlignment = VerticalAlignment.Center });
                _items.Children.Add(MakeItem(pinned[i].Id, pinned[i].Name, pinned[i].Dev, pinned[i].Kind, fg, detail));
            }
            _pill.InvalidateMeasure();   // otherwise WPF answers with the width it worked out for the previous items
            _pill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return _pill.DesiredSize.Width;
        }
        // On a small screen the strip leaves things out instead of shrinking them: first the gauge, then the numbers.
        _widths = [Fill(StripDetail.Full), Fill(StripDetail.Compact), Fill(StripDetail.Icons)];
        _detail = ForceDetail ?? StripFit.Pick(_widths, _budget, _detail);
        if (_detail != StripDetail.Icons) Fill(_detail);
        _pill.InvalidateMeasure();
        // Only if the pill has outgrown the window is the window widened, a whole step at a time, so this is rare.
        _pill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        if (!Sticky && _pill.DesiredSize.Width > _room)
        {
            Width = _room = Math.Ceiling(_pill.DesiredSize.Width / RoomStep) * RoomStep;
            UpdateLayout();   // so the window is its new size on screen before it is placed
        }
        CarryPress();
        Place();

        string shape = $"{_detail}|" + string.Join("|", pinned.Select(p => p.Id));
        if (_dropped) foreach (var line in _items.Children.OfType<Border>()) Motion.Play(line, OpacityProperty, 0, line.Opacity, 160);
        else if (_shape is not null && _shape != shape && Motion.Flourishes && IsVisible && !Sticky && _lastX != -32000) MoveFrom(oldWidth, oldRights);
        _shape = shape;
        _dropped = false;
    }

    string? _shape;
    bool _dropped;

    double RightOf(StackPanel row) => _items.ActualWidth - VisualTreeHelper.GetOffset(row).X;

    /// <summary>
    /// A device came or went, or the strip changed size: the strip's edge slides to its new place, the items
    /// slide with it, and a new one grows in. Distances are taken from the right, the end that stays put.
    /// </summary>
    void MoveFrom(double oldWidth, Dictionary<string, double> oldRights)
    {
        UpdateLayout();
        const int ms = 260;
        double width = _pill.ActualWidth;
        foreach (var row in _items.Children.OfType<StackPanel>())
        {
            if (oldRights.TryGetValue((string)row.Tag, out double was))
            {
                double shift = RightOf(row) - was;
                if (Math.Abs(shift) > 0.5) Motion.Play(ShiftOf(row), TranslateTransform.XProperty, shift, 0, ms);
                continue;
            }
            Motion.Play(row, OpacityProperty, 0, 1, ms);
            Motion.Play(ScaleOf(row), ScaleTransform.ScaleXProperty, 0.7, 1, ms, Motion.Spring);
            Motion.Play(ScaleOf(row), ScaleTransform.ScaleYProperty, 0.7, 1, ms, Motion.Spring);
        }
        if (oldWidth > 0 && Math.Abs(width - oldWidth) > 0.5) Motion.Play(_pill, WidthProperty, oldWidth, width, ms);
    }

    double[] _widths = [];
    double _budget = double.PositiveInfinity;   // until the taskbar has been measured
    StripDetail _detail;

    /// <summary>Always show this much, whatever the room (used for automated screenshots).</summary>
    internal StripDetail? ForceDetail;

    /// <summary>Works out how much room there is; if that calls for more or less detail, the strip is redrawn.</summary>
    void FitTo(IntPtr bar, RECT tb, int trayLeft)
    {
        double scale = Math.Max(96u, GetDpiForWindow(bar)) / 96.0;
        _budget = StripFit.Budget((tb.Right - tb.Left) / scale, (trayLeft - tb.Left) / scale, TaskbarCentred());
        if (TestRoom is { } room) _budget = room;
        if (_refitting || _widths.Length == 0 || StripFit.Pick(_widths, _budget, _detail) == _detail) return;
        _refitting = true;
        Dispatcher.BeginInvoke(() => { _refitting = false; Redraw(); });
    }

    bool _refitting;

    /// <summary>Developer aid: pretend the taskbar has this much room.</summary>
    internal static double? TestRoom;

    internal void Redraw() { _builtKey = ""; Rebuild(); }

    /// <summary>Windows 11 centres the app buttons unless told otherwise; Windows 10 always starts them at the left.</summary>
    static bool TaskbarCentred()
    {
        if (Environment.OSVersion.Version.Build < 22000) return false;
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return k?.GetValue("TaskbarAl") is not 0;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { return true; }
    }

    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);

    public event Action<string>? HistoryRequested;
    public event Action<string>? RenameRequested;
    public event Action? OpenRequested;
    public event Action? SettingsRequested;

    /// <summary>
    /// Right-click: what can be done with the device under the pointer, then the app's own entries.
    /// The strip never takes focus, and a menu opened from a window without focus cannot be closed by clicking
    /// elsewhere; giving the menu itself focus makes it close at once. So an invisible one-pixel window of the
    /// app's own is brought to the front first and the menu opens from that, like any ordinary menu. The window
    /// has no taskbar button, is not in Alt+Tab, and goes away with the menu.
    /// </summary>
    async void ShowMenu(StackPanel? item)
    {
        string? id = item?.Tag as string;
        var pointer = System.Windows.Forms.Cursor.Position;   // where the click was, before any waiting below
        // Bluetooth audio devices can be connected and disconnected on request; other kinds cannot.
        var dev = id is null || _c.IsConnecting(id) ? null : _c.Devices.FirstOrDefault(d => d.Id == id);
        bool audio = dev is not null && await _c.CanSwitchAsync(id!);
        if (SteppedAside) return;   // a full-screen app opened during the wait: do not open a menu over it

        _menuHost?.Close();
        var host = _menuHost = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false,
            Topmost = true, Width = 1, Height = 1, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.Manual,
        };
        host.SourceInitialized += (_, _) =>
        {
            IntPtr h = new WindowInteropHelper(host).Handle;
            SetWindowLongPtrW(h, -20, new IntPtr(GetWindowLongPtrW(h, -20).ToInt64() | 0x00000080L /* TOOLWINDOW: not in Alt+Tab */));
            // At the pointer, but just above the taskbar: the menu opens upwards from here, so none of it lies
            // on the taskbar, where the taskbar and the strip would be drawn over it.
            var p = pointer;
            int y = p.Y;
            if (_hookedBar != IntPtr.Zero && GetWindowRect(_hookedBar, out RECT tb) && p.Y >= tb.Top && p.Y < tb.Bottom)
                y = tb.Top - (int)Math.Round(8 * VisualTreeHelper.GetDpi(this).DpiScaleY);
            SetWindowPos(h, IntPtr.Zero, p.X, y, 0, 0, 0x0001 | 0x0004 /* NOZORDER */ | 0x0010);
        };

        var menu = new ContextMenu { PlacementTarget = host, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        if (id is not null)
        {
            if (audio)
            {
                menu.Items.Add(dev!.Connected
                    ? MenuEntry("Disconnect", () => _ = _c.TryDisconnectAsync(id))
                    : MenuEntry("Connect", () => _ = _c.TryConnectAsync(id)));
                menu.Items.Add(new Separator());
            }
            menu.Items.Add(MenuEntry("Battery history", () => HistoryRequested?.Invoke(id)));
            menu.Items.Add(MenuEntry("Rename", () => RenameRequested?.Invoke(id)));
            if (!id.StartsWith("LOGI", StringComparison.Ordinal))
                menu.Items.Add(_c.Settings.For(id).HideWhenAway
                    ? MenuEntry("Keep when not connected", () => _c.Change(s => s.For(id).HideWhenAway = false))
                    : MenuEntry("Hide when not connected", () => _c.Change(s => s.For(id).HideWhenAway = true)));
            menu.Items.Add(MenuEntry("Unpin from taskbar", () => _c.Change(s => s.For(id).Pinned = false)));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(MenuEntry("Open Wireless Device Monitor", () => OpenRequested?.Invoke()));
        menu.Items.Add(MenuEntry("Refresh now", () => _ = _c.RefreshAsync()));
        menu.Items.Add(MenuEntry("Settings", () => SettingsRequested?.Invoke()));

        menu.Closed += (_, _) => Dispatcher.BeginInvoke(() => { if (_menuHost == host) _menuHost = null; host.Close(); });
        host.Deactivated += (_, _) => menu.IsOpen = false;
        var outside = new OutsideWatch(() => menu.IsOpen, () => menu.IsOpen = false);
        host.Show();
        host.Activate();
        SetForegroundWindow(new WindowInteropHelper(host).Handle);
        menu.IsOpen = true;
        outside.Start();
    }

    Window? _menuHost;

    static MenuItem MenuEntry(string header, Action action)
    {
        var entry = new MenuItem { Header = header };
        entry.Click += (_, _) => action();
        return entry;
    }

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);

    const double PressedScale = 0.95;
    const int ReleaseMs = 240;
    FrameworkElement? _pressed;
    bool _held;
    long _releasedAt;

    static TransformGroup TransformOf(FrameworkElement e)
    {
        if (e.RenderTransform is TransformGroup g) return g;
        e.RenderTransformOrigin = new Point(0.5, 0.5);
        var made = new TransformGroup { Children = { new ScaleTransform(1, 1), new TranslateTransform() } };
        e.RenderTransform = made;
        return made;
    }

    static ScaleTransform ScaleOf(FrameworkElement e) => (ScaleTransform)TransformOf(e).Children[0];
    static TranslateTransform ShiftOf(FrameworkElement e) => (TranslateTransform)TransformOf(e).Children[1];

    static void Run(FrameworkElement e, AnimationTimeline a)
    {
        Timeline.SetDesiredFrameRate(a, 60);
        var s = ScaleOf(e);
        s.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        s.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    void Press(FrameworkElement item)
    {
        _pressed = item; _held = true;
        Run(item, new DoubleAnimation(PressedScale, TimeSpan.FromMilliseconds(70)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    void Release()
    {
        if (_pressed is null || !_held) return;
        _held = false; _releasedAt = Environment.TickCount64;
        // Even the quickest click first reaches the pressed size, so it is always seen.
        var a = new DoubleAnimationUsingKeyFrames();
        a.KeyFrames.Add(new LinearDoubleKeyFrame(PressedScale, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60))));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ReleaseMs)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        Run(_pressed, a);
    }

    // ---- dragging an item to another place ------------------------------------------------------------

    /// <summary>An item being dragged: it follows the pointer while the others make room for it.</summary>
    sealed class Drag
    {
        public required StackPanel Item;
        public required List<StackPanel> Rows;
        public required double[] Widths;      // of each item with the space around it
        public required double[] Lefts;       // where each one is before anything moves
        public required double Gap;           // the dividing line, if there is one
        public required int From;
        public int To;
        public bool Settling;
    }

    const double DragStart = 5;               // how far the pointer moves before a press becomes a drag
    Drag? _drag;
    double _pressX;

    void PointerMoved(double x)
    {
        if (!_held || _pressed is not StackPanel { Tag: string } item) return;
        double moved = x - _pressX;
        if (_drag is null)
        {
            if (Math.Abs(moved) < DragStart || !PickUp(item)) return;
        }
        if (_drag is not { Settling: false } d) return;

        // It follows the pointer along the row; past either end it gives only a little.
        double low = -d.Lefts[d.From], high = d.Lefts[^1] + d.Widths[^1] - d.Widths[d.From] - d.Lefts[d.From];
        double shift = Math.Clamp(moved, low, high);
        shift += Math.Clamp((moved - shift) * 0.15, -5, 5);
        var t = ShiftOf(item);
        t.BeginAnimation(TranslateTransform.XProperty, null);
        t.X = shift;

        int to = StripOrder.Slot(d.Widths, d.From, d.Lefts[d.From] + shift + d.Widths[d.From] / 2, d.Gap);
        if (to == d.To) return;
        d.To = to;
        var lefts = StripOrder.Lefts(d.Widths, d.From, to, d.Gap);
        for (int i = 0; i < d.Rows.Count; i++)
            if (i != d.From) Motion.To(ShiftOf(d.Rows[i]), TranslateTransform.XProperty, lefts[i] - d.Lefts[i], 220, Motion.Spring);
    }

    /// <summary>Developer aid: drags the first item to the right by itself, through the same steps as the mouse.</summary>
    internal async Task DemoDragAsync(double distance)
    {
        if (_items.Children.OfType<StackPanel>().FirstOrDefault() is not { } item) return;
        _pressX = 20;
        Press(item);
        for (int i = 1; i <= 30; i++) { await Task.Delay(16); PointerMoved(_pressX + distance * i / 30); }
        await Task.Delay(700);
        Drop();
    }

    bool PickUp(StackPanel item)
    {
        var rows = _items.Children.OfType<StackPanel>().ToList();
        int from = rows.IndexOf(item);
        if (rows.Count < 2 || from < 0) return false;
        var widths = rows.Select(r => r.ActualWidth + r.Margin.Left + r.Margin.Right).ToArray();
        double gap = _items.Children.OfType<Border>().FirstOrDefault()?.ActualWidth ?? 0;
        _drag = new Drag { Item = item, Rows = rows, Widths = widths, Gap = gap, From = from, To = from, Lefts = StripOrder.Lefts(widths, from, from, gap) };
        if (!CaptureMouse()) { _drag = null; return false; }
        if (_openTip is { } tip) tip.IsOpen = false;
        // The item lifts off, the others step back a little, and the dividers go until it is put down.
        System.Windows.Controls.Panel.SetZIndex(item, 1);
        PutInPill(item);
        Motion.To(ScaleOf(item), ScaleTransform.ScaleXProperty, 1.08, 140, Motion.Spring);
        Motion.To(ScaleOf(item), ScaleTransform.ScaleYProperty, 1.08, 140, Motion.Spring);
        foreach (var r in rows) if (r != item) Motion.To(r, OpacityProperty, 0.55, 140);
        foreach (var line in _items.Children.OfType<Border>()) Motion.To(line, OpacityProperty, 0, 100);
        return true;
    }

    /// <summary>
    /// The item being dragged sits in a small solid pill, like the knob of a slider, which hides what it passes
    /// over. The space beside the item is moved inside it, so the pill has room at its ends and nothing shifts.
    /// </summary>
    void PutInPill(StackPanel item)
    {
        double height = item.ActualHeight, width = item.ActualWidth, room = item.Margin.Left - 1;
        if (item.Children[0] is FrameworkElement first) first.Margin = first.Margin with { Left = first.Margin.Left + room };
        if (item.Children[^1] is FrameworkElement last) last.Margin = last.Margin with { Right = last.Margin.Right + room };
        item.Margin = new Thickness(1, 0, 1, 0);
        width += 2 * room;

        // The narrow forms have a level bar near the bottom edge: a slightly taller pill, and for icons alone
        // less round ends, keep the bar inside it.
        double inset = _detail == StripDetail.Full ? 2 : 1, round = _detail == StripDetail.Icons ? 10 : (height - 2 * inset) / 2;
        var shape = new RectangleGeometry(new Rect(0.5, inset, width - 1, height - 2 * inset), round, round);
        var accent = Theme.Accent;
        var picture = new DrawingGroup();
        picture.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, width, height))));
        picture.Children.Add(new GeometryDrawing(Theme.Brush(_lightTaskbar ? Colors.White : Color.FromRgb(0x3A, 0x3A, 0x3C)), new Pen(Theme.Brush(accent), 1), shape));
        var pill = new DrawingBrush(picture) { Opacity = 0 };
        item.Background = pill;
        Motion.To(pill, System.Windows.Media.Brush.OpacityProperty, 1, 100);
    }

    /// <summary>Puts the item down: it glides into its place, then the new order is remembered.</summary>
    async void Drop()
    {
        if (_drag is not { Settling: false } d) return;
        d.Settling = true;
        _held = false;
        _pressed = null;
        ReleaseMouseCapture();
        const int ms = 200;
        Motion.To(ShiftOf(d.Item), TranslateTransform.XProperty, StripOrder.Lefts(d.Widths, d.From, d.To, d.Gap)[d.From] - d.Lefts[d.From], ms, Motion.Spring);
        Motion.To(ScaleOf(d.Item), ScaleTransform.ScaleXProperty, 1, ms);
        Motion.To(ScaleOf(d.Item), ScaleTransform.ScaleYProperty, 1, ms);
        if (d.Item.Background is DrawingBrush pill) Motion.To(pill, System.Windows.Media.Brush.OpacityProperty, 0, ms, new CubicEase { EasingMode = EasingMode.EaseIn });
        foreach (var r in d.Rows) if (r != d.Item) Motion.To(r, OpacityProperty, 1, ms);
        await Task.Delay(ms + 30);
        _drag = null;
        if (IsClosed) return;
        _dropped = true;
        _builtKey = "";   // drawn afresh, now in the new order
        if (d.To == d.From) { Rebuild(); return; }
        var order = StripOrder.Sequence(d.Rows.Count, d.From, d.To).Select(i => (string)d.Rows[i].Tag).ToList();
        _c.Change(s => s.Reorder(order));
    }

    /// <summary>A click usually changes the item (to "connecting…"), which rebuilds it; the press carries on in the new one.</summary>
    void CarryPress()
    {
        if (_pressed is not StackPanel { Tag: string id }) return;
        long since = Environment.TickCount64 - _releasedAt;
        if (!_held && since >= ReleaseMs) { _pressed = null; return; }
        var now = _items.Children.OfType<StackPanel>().FirstOrDefault(r => r.Tag as string == id);
        if (now is null || ReferenceEquals(now, _pressed)) return;
        _pressed = now;
        var s = ScaleOf(now);
        s.ScaleX = s.ScaleY = PressedScale;
        if (!_held)
            Run(now, new DoubleAnimation(PressedScale, 1, TimeSpan.FromMilliseconds(Math.Max(60, ReleaseMs - since))) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    FrameworkElement MakeItem(string id, string name, DeviceReading? d, DeviceKind lastKind, Brush fg, StripDetail detail)
    {
        void Gauge(StackPanel to, FrameworkElement icon, int? level, Brush colour, double gapBefore = 0, string placeholder = "–", bool charging = false)
        {
            if (detail == StripDetail.Full) TaskbarStrip.Gauge(to, icon, level, colour, gapBefore, placeholder, charging);
            else SmallGauge(to, icon, level, colour, gapBefore * 0.75, placeholder, charging, number: detail == StripDetail.Compact || Levels.Band(level) == LevelBand.Red);
        }

        double side = detail switch { StripDetail.Full => 9, StripDetail.Compact => 8, _ => 6 };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(side, 0, side, 0), Background = Brushes.Transparent, Tag = id };

        if (d is { Connected: true, Pods: { } pods } && pods.View != PodView.None)
        {
            // Earbuds, shown the way Apple devices show them: one icon for the pair when the buds are level,
            // one bud when only one is being worn, left and right separately when they differ.
            switch (pods.View)
            {
                case PodView.Pair: Gauge(row, PodIcons.Element(PodIcons.Pair, fg), pods.Primary, fg, charging: pods.LeftCharging || pods.RightCharging); break;
                case PodView.Left: Gauge(row, PodIcons.Element(PodIcons.Left, fg), pods.Left, fg, charging: pods.LeftCharging); break;
                case PodView.Right: Gauge(row, PodIcons.Element(PodIcons.Right, fg), pods.Right, fg, charging: pods.RightCharging); break;
                case PodView.Separate:
                    Gauge(row, PodIcons.Element(PodIcons.Left, fg), pods.Left, fg, charging: pods.LeftCharging);
                    Gauge(row, PodIcons.Element(PodIcons.Right, fg), pods.Right, fg, gapBefore: 12, charging: pods.RightCharging);
                    break;
            }
            if (pods.ShowCase) Gauge(row, PodIcons.Element(PodIcons.Case, fg, 13), pods.Case, fg, gapBefore: 12, charging: pods.CaseCharging);
            row.ToolTip = Tip($"{name}: {pods.Describe()}");
            return row;
        }

        var kind = d?.Kind ?? (lastKind == DeviceKind.Generic && id.StartsWith("LOGI", StringComparison.Ordinal) ? DeviceKind.Mouse : lastKind);
        var glyph = PodIcons.ForKind(kind, fg, glyphSize: 15, shapeHeight: 17);
        bool connecting = _c.IsConnecting(id);
        Gauge(row, glyph, d is { Connected: true } ? d.Battery : null, fg, placeholder: connecting ? "…" : "–", charging: d is { Connected: true, Charging: true });
        row.ToolTip = Tip(connecting ? $"{name}: connecting…"
            : d is not { Connected: true } && (d is { SleepsWhenIdle: true } || id.StartsWith("LOGI", StringComparison.Ordinal)) ? $"{name}: asleep or switched off. {(kind == DeviceKind.Keyboard ? "Press a key" : "Move it")} to wake it."
            : d is null || !d.Connected ? $"{name}: not connected.{(kind is DeviceKind.Headphones or DeviceKind.Earbuds or DeviceKind.Speaker ? " Click to try to connect." : "")}"
            : $"{name}: {Levels.Text(d.Battery)}{(d.Charging ? " (charging)" : "")}");
        return row;
    }

    /// <summary>A hover label centred just above the item it describes (the default lands off to one side, over the tray icons).</summary>
    ToolTip Tip(string text)
    {
        var tip = MakeTip(text);
        // If the strip steps aside under the pointer, its label must not be left behind (or open late, elsewhere).
        tip.Opened += (_, _) => { if (_lastX == -32000) tip.IsOpen = false; else _openTip = tip; };
        tip.Closed += (_, _) => { if (_openTip == tip) _openTip = null; };
        return tip;
    }

    ToolTip? _openTip;

    static ToolTip MakeTip(string text) => new()
    {
        Content = text,
        Placement = System.Windows.Controls.Primitives.PlacementMode.Custom,
        CustomPopupPlacementCallback = (label, item, _) =>
            [new System.Windows.Controls.Primitives.CustomPopupPlacement(
                new Point((item.Width - label.Width) / 2, -label.Height - 12), System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal)],
    };

    /// <summary>Adds "icon, battery gauge, percentage" to a row. A null level draws an empty, dimmed gauge.</summary>
    internal static void Gauge(StackPanel row, FrameworkElement icon, int? level, Brush fg, double gapBefore = 0, string placeholder = "–", bool charging = false, Color? backdrop = null)
    {
        bool live = level is not null;
        var levelBrush = Theme.Brush(Theme.BandColor(Levels.Band(level)));
        icon.Opacity = live ? 0.9 : 0.55;
        icon.Margin = new Thickness(gapBefore, 0, 0, 0);

        // Battery gauge: outline, proportional fill, and the little terminal on the right.
        const double innerW = 19, innerH = 8;
        var fill = new Border
        {
            Width = live ? Math.Max(2, innerW * level!.Value / 100.0) : 0, Height = innerH, CornerRadius = new CornerRadius(1.5),
            Background = levelBrush, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        };
        var body = new Border
        {
            Width = innerW + 6, Height = innerH + 6, CornerRadius = new CornerRadius(3.5), BorderThickness = new Thickness(1.5),
            BorderBrush = fg, Padding = new Thickness(1.5), Child = fill, Opacity = live ? 1 : 0.5,
        };
        var nub = new Border { Width = 2, Height = 5, CornerRadius = new CornerRadius(0, 1, 1, 0), Background = fg, VerticalAlignment = VerticalAlignment.Center, Opacity = live ? 1 : 0.5 };
        var battery = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        if (charging && live)
        {
            // The way phones show it: the fill turns green, and a lightning bolt a little taller than the battery
            // sits across it. The bolt is in the text colour with a gap in the backdrop's colour cut around it, so
            // it reads cleanly against the fill, the outline and the empty part alike.
            bool lightText = fg is SolidColorBrush { Color: var c } && c.R + c.G + c.B > 380;
            fill.Background = Theme.Brush(lightText ? Color.FromRgb(0x30, 0xD1, 0x58) : Color.FromRgb(0x1F, 0xA8, 0x45));
            var bolt = new System.Windows.Shapes.Path
            {
                Data = BoltShape, Fill = fg, Stretch = Stretch.Uniform, Height = 19, Margin = new Thickness(0, -3, 0, -3),
                Stroke = Theme.Brush(backdrop ?? (lightText ? Color.FromRgb(0x1C, 0x1C, 0x1C) : Color.FromRgb(0xF6, 0xF6, 0xF6))),
                StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            var both = new Grid();
            both.Children.Add(body);
            both.Children.Add(bolt);
            battery.Children.Add(both);
        }
        else battery.Children.Add(body);
        battery.Children.Add(nub);

        var text = new TextBlock
        {
            Text = live ? $"{level}%" : placeholder, Foreground = fg, Opacity = live ? 1 : 0.6,
            Margin = new Thickness(7, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(icon);
        row.Children.Add(battery);
        row.Children.Add(text);
    }

    /// <summary>The narrow form of <see cref="Gauge"/>: a thin level bar under the icon, with or without the percentage beside it.</summary>
    static void SmallGauge(StackPanel row, FrameworkElement icon, int? level, Brush fg, double gapBefore, string placeholder, bool charging, bool number)
    {
        bool live = level is not null;
        const double barW = 20;
        bool lightText = fg is SolidColorBrush { Color: var c } && c.R + c.G + c.B > 380;
        icon.Opacity = live ? 0.9 : 0.55;
        icon.Margin = new Thickness(0);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;

        var top = new Grid { Height = 18, Width = barW };
        top.Children.Add(icon);
        if (charging && live)
            top.Children.Add(new System.Windows.Shapes.Path
            {
                Data = BoltShape, Fill = fg, Stretch = Stretch.Uniform, Height = 15, Margin = new Thickness(0, -3, -4, 0),
                Stroke = Theme.Brush(lightText ? Color.FromRgb(0x1C, 0x1C, 0x1C) : Color.FromRgb(0xF6, 0xF6, 0xF6)), StrokeThickness = 1.2, StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            });

        var track = new Grid { Width = barW, Height = 3, Margin = new Thickness(0, 2, 0, 0) };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(1.5), Background = fg, Opacity = live ? 0.28 : 0.18 });
        if (live)
            track.Children.Add(new Border
            {
                Width = Math.Max(3, barW * level!.Value / 100.0), CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left,
                Background = charging ? Theme.Brush(lightText ? Color.FromRgb(0x30, 0xD1, 0x58) : Color.FromRgb(0x1F, 0xA8, 0x45)) : Theme.Brush(Theme.BandColor(Levels.Band(level))),
            });

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(gapBefore, 0, 0, 0) };
        stack.Children.Add(top);
        stack.Children.Add(track);
        row.Children.Add(stack);
        // "…" (connecting) is always shown: it is the answer to a click.
        if (number || placeholder == "…")
            row.Children.Add(new TextBlock
            {
                Text = live ? $"{level}%" : placeholder, Foreground = fg, Opacity = live ? 1 : 0.6,
                Margin = new Thickness(5, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center,
            });
    }

    static readonly Geometry BoltShape = MakeBolt();

    static Geometry MakeBolt()
    {
        // A broad, slanted bolt: upper blade, a step in the middle, lower blade.
        var g = Geometry.Parse("M 7.4,0 L 0.6,9.4 L 4.9,9.4 L 3.1,17 L 10.4,7.0 L 6.0,7.0 Z");
        g.Freeze();
        return g;
    }

    /// <summary>Which pinned device's item a click landed on.</summary>
    static string? ItemIdAt(DependencyObject? o) => ItemAt(o)?.Tag as string;

    static StackPanel? ItemAt(DependencyObject? o)
    {
        while (o is not null)
        {
            if (o is StackPanel { Tag: string } item) return item;
            o = o is Visual ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o);
        }
        return null;
    }

    // ---- staying on the taskbar ----------------------------------------------------------------------

    /// <summary>Puts the strip where it belongs for the taskbar's current position.</summary>
    void Place(bool raise = true) => MoveTo(null, raise);

    /// <param name="barTopOverride">Use this taskbar top instead of the measured one (the glide passes its smoothed estimate).</param>
    /// <param name="raise">Also bring the strip to the front.</param>
    void MoveTo(double? barTopOverride, bool raise)
    {
        if (Sticky) return;
        long traceStart = Trace is null ? 0 : Stopwatch.GetTimestamp();
        try { MoveToCore(barTopOverride, raise); }
        finally { if (Trace is not null && Stopwatch.GetElapsedTime(traceStart).TotalMilliseconds > 15) Trace($"SLOW placement: {Stopwatch.GetElapsedTime(traceStart).TotalMilliseconds:0} ms"); }
    }

    void MoveToCore(double? barTopOverride, bool raise)
    {
        if (!_wanted) { SetAvailable(true); Unhook(); HideStrip(); return; }

        IntPtr bar = FindWindowW("Shell_TrayWnd", null);
        if (bar == IntPtr.Zero || !GetWindowRect(bar, out RECT tb)) { NotShown("no taskbar found"); SetAvailable(false); Unhook(); HideStrip(); return; }
        int barW = tb.Right - tb.Left, barH = tb.Bottom - tb.Top;
        if (barH > barW) { NotShown("the taskbar is vertical (tray icons are used instead)"); SetAvailable(false); Unhook(); HideStrip(); return; } // vertical taskbar: fall back to tray icons
        SetAvailable(true);
        Hook(bar);

        // The strip belongs to the taskbar: wherever the taskbar is, on screen or slid away, the strip is on it.
        // The exception is an app covering the taskbar (see StepAside): the strip is always on top, so it would be
        // left floating over a game or video; then it steps aside. (While the taskbar is slid away and Windows
        // reports no full-screen app, the strip is off screen with it, ready to slide back in with it.)
        if (StepAside(bar, tb)) { NotShown("a full-screen app is in front"); Park(); return; }

        // The strip is never hidden while wanted (hiding and re-showing a window blinks); it rides along with the
        // taskbar, off the edge of the screen and back.
        if (!IsVisible) Show();
        if (_hwnd == IntPtr.Zero) return;
        // Make the taskbar the strip's owner: Windows then keeps the strip in front of it, including while
        // Start or Search is open, when the taskbar is lifted above every ordinary always-on-top window.
        if (!_gliding && GetWindow(_hwnd, 4 /* owner */) != bar) SetWindowLongPtrW(_hwnd, -8 /* owner */, bar);

        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        // Use the window's real size on screen. Working it out from the scale went wrong whenever the scale WPF
        // reported was stale (after sleep, a screen change, or starting off screen): the window came out narrower
        // than calculated, so its right edge, and the pill with it, landed well short of the tray.
        int w, h;
        if (GetWindowRect(_hwnd, out RECT me) && me.Right > me.Left && me.Bottom > me.Top) { w = me.Right - me.Left; h = me.Bottom - me.Top; }
        else { w = (int)Math.Ceiling(_room * scale); h = (int)Math.Ceiling(ActualHeight * scale); }
        IntPtr tray = _tray = FindWindowExW(bar, IntPtr.Zero, "TrayNotifyWnd", null);
        int rightEdge = tray != IntPtr.Zero && GetWindowRect(tray, out RECT tr) && tr.Left > tb.Left ? tr.Left : tb.Right - (int)(280 * scale);
        // The window's right edge sits just left of the tray; the pill is drawn against that edge.
        int x = rightEdge - w - (int)(8 * scale);
        int y = (int)Math.Round(barTopOverride ?? tb.Top) + (barH - h) / 2;
        if (_gliding) return;   // the glide thread owns the position while the taskbar is moving
        _notShownSince = 0; _notShownWhy = null;
        FitTo(bar, tb, rightEdge);
        if (!raise && x == _lastX && y == _lastY) return;
        _lastX = x; _lastY = y;
        // While gliding, only move: re-ordering windows involves Explorer, which is busy animating the taskbar and
        // would hold this call up for a noticeable fraction of the slide.
        // Moving never waits on Windows; putting the strip in front can, so that part goes to the helper thread.
        SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 /* NOZORDER */ | 0x0010 | 0x0200 /* NOOWNERZORDER */ | 0x0400 /* NOSENDCHANGING */);
        if (raise) BringToFront();
        if (!s_rehearsed) { s_rehearsed = true; Dispatcher.BeginInvoke(Rehearse, DispatcherPriority.ApplicationIdle); }
    }

    static bool s_rehearsed;

    /// <summary>
    /// The first time any code runs, .NET has to prepare it, which takes a moment. For the code that follows the
    /// taskbar that moment used to fall on the first slide after the app started: the taskbar came up and the
    /// strip set off about a fifth of a second late. So everything is prepared ahead of time, and the follow
    /// routine is run once while the taskbar is standing still (it finds nothing to follow and ends by itself).
    /// </summary>
    void Rehearse()
    {
        new Thread(() =>
        {
            const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            var types = new List<Type> { typeof(TaskbarStrip), typeof(ConnectPopup), typeof(StripRules) };
            types.AddRange(typeof(TaskbarStrip).GetNestedTypes(all));
            foreach (var type in types)
                foreach (var method in type.GetMethods(all))
                {
                    if (method.IsAbstract || method.ContainsGenericParameters || type.ContainsGenericParameters) continue;
                    try { System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(method.MethodHandle); }
                    catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException or TypeLoadException) { }
                }
            Dispatcher.BeginInvoke(() =>
            {
                StartGlide();
                if (_hookedBar != IntPtr.Zero && GetWindowRect(_hookedBar, out RECT tb)) StepAside(_hookedBar, tb);
                BarLifted();
            });
        }) { IsBackground = true, Name = "strip-rehearsal", Priority = ThreadPriority.BelowNormal }.Start();
    }

    int _raisesLeft;
    IntPtr _tray;

    /// <summary>Steps aside, or comes back, to match what is covering the taskbar right now.</summary>
    void FollowApps(RECT tb)
    {
        if (StepAside(_hookedBar, tb)) Park();
        else if (_lastX == -32000) Place(false);
    }

    /// <summary>Whether an app covers the taskbar at this moment, so nothing of the strip's should show.</summary>
    public bool SteppedAside => _hookedBar != IntPtr.Zero && GetWindowRect(_hookedBar, out RECT tb) && StepAside(_hookedBar, tb);

    /// <summary>
    /// True while an app covering the taskbar means the strip must not show. What counts is what lies on the
    /// taskbar, not which window has the keyboard: a game stays on screen when the user clicks something on
    /// another screen or a small window opens over it.
    /// </summary>
    bool StepAside(IntPtr bar, RECT tb)
    {
        var screen = System.Windows.Forms.Screen.FromHandle(bar).Bounds;
        int shown = Math.Min(tb.Bottom, screen.Bottom) - Math.Max(tb.Top, screen.Top);
        bool barOnScreen = shown * 2 >= tb.Bottom - tb.Top;
        if (barOnScreen && ConnectPopup.WindowOverTaskbar(bar) != IntPtr.Zero) return true;
        IntPtr app = ConnectPopup.FullScreenWindowInFront(bar);
        if (app == IntPtr.Zero) return false;
        bool windowsSays = _fullScreenReported || (SHQueryUserNotificationState(out int state) == 0 && state == 3 /* exclusive full-screen game */);
        return StripRules.ShouldStepAside(barOnScreen, barAboveApp: IsAbove(bar, app), windowsSays);
    }

    // ---- Windows' own news of full-screen apps ---------------------------------------------------------
    //
    // The taskbar gets out of the way of a full-screen app because Windows tells it one has opened on its
    // screen. Any program can ask for the same news by registering as a (zero-size) "app bar"; nothing is
    // reserved on screen and no setting changes. The strip follows that news, so it hides for exactly the apps
    // the taskbar hides for, whatever size or kind of window the game uses.

    static readonly uint AppBarMessage = RegisterWindowMessageW("WirelessDeviceMonitor.FullScreenNews");
    static readonly uint TaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    bool _appBarRegistered;
    volatile bool _fullScreenReported;

    void RegisterForFullScreenNews()
    {
        if (_hwnd == IntPtr.Zero || _appBarRegistered) return;
        var d = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = _hwnd, uCallbackMessage = AppBarMessage };
        _appBarRegistered = SHAppBarMessage(0 /* new */, ref d) != UIntPtr.Zero;
        Trace?.Invoke($"full-screen news registered: {_appBarRegistered}");
    }

    void UnregisterForFullScreenNews()
    {
        if (!_appBarRegistered || _hwnd == IntPtr.Zero) return;
        var d = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = _hwnd };
        SHAppBarMessage(1 /* remove */, ref d);
        _appBarRegistered = false;
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == AppBarMessage && AppBarMessage != 0)
        {
            switch (wParam.ToInt64())
            {
                case 2: // a full-screen app opened (lParam non-zero) or closed on the strip's screen
                    _fullScreenReported = lParam != IntPtr.Zero;
                    Trace?.Invoke($"Windows reports full-screen app: {_fullScreenReported}");
                    // The taskbar goes under (or comes back) a moment after this notice, so keep looking for a bit.
                    Dispatcher.BeginInvoke(() => { if (!_gliding) Place(false); Nudge(10); });
                    break;
                case 0: // the taskbar's auto-hide or always-on-top setting changed
                    Dispatcher.BeginInvoke(() => Nudge(3));
                    break;
            }
            handled = true;
        }
        else if (msg == TaskbarCreated && TaskbarCreated != 0)
        {
            // Explorer restarted: the old taskbar and every app bar registration are gone.
            Trace?.Invoke("taskbar created");
            _appBarRegistered = false;
            _fullScreenReported = false;
            RegisterForFullScreenNews();
            Dispatcher.BeginInvoke(() => { Unhook(); _lastX = int.MinValue; Nudge(10); });
        }
        return IntPtr.Zero;
    }

    // ---- staying alive ------------------------------------------------------------------------------

    /// <summary>Set once the window has closed; the app then builds a new strip.</summary>
    public bool IsClosed { get; private set; }

    long _notShownSince;
    string? _notShownWhy;

    void NotShown(string why) { if (_notShownSince == 0) _notShownSince = Environment.TickCount64; _notShownWhy = why; }

    /// <summary>
    /// What is wrong with the strip, or null if nothing is: it should be on the taskbar but its window is gone,
    /// or it has been held off the taskbar for a long time. Checked by the app every few seconds, which then
    /// rebuilds the strip and writes the reason to the log.
    /// </summary>
    public string? Problem()
    {
        if (IsClosed || Sticky || !_wanted) return null;
        if (_hwnd != IntPtr.Zero && !IsWindow(_hwnd)) return "the strip's window was destroyed";
        if (_hwnd == IntPtr.Zero && _notShownSince == 0 && Environment.TickCount64 - _created > 60_000) return "the strip was never shown";
        return null;
    }

    /// <summary>For the log: why the strip is off the taskbar right now, if it has been for over a minute.</summary>
    public string? LongAbsence() =>
        _notShownSince != 0 && Environment.TickCount64 - _notShownSince > 60_000 ? _notShownWhy : null;

    readonly long _created = Environment.TickCount64;

    /// <summary>Whether one window is stacked above another.</summary>
    static bool IsAbove(IntPtr upper, IntPtr lower)
    {
        IntPtr h = lower;
        for (int i = 0; i < 4000; i++)
        {
            h = GetWindow(h, 3 /* the window above */);
            if (h == IntPtr.Zero) return false;
            if (h == upper) return true;
        }
        return false;
    }

    /// <summary>
    /// While Start or Search is open Windows lifts the taskbar above every ordinary always-on-top window. Only
    /// then is the strip pushed to the front straight away; at other times re-ordering waits until the taskbar
    /// has stopped moving, because Windows makes such requests wait for the slide, which would freeze the strip.
    /// </summary>
    void Nudge(int checks)
    {
        if (BarLifted()) BringToFront();
        _raisesLeft = Math.Max(_raisesLeft, checks);
        _raise.Start();
    }

    bool BarLifted()
    {
        // Only while a shell surface (Start, Search, the taskbar itself) is in front. Once the user has clicked
        // away the taskbar is about to slide out, and a re-order request then would freeze the strip mid-slide.
        var cls = new System.Text.StringBuilder(64);
        GetClassNameW(GetForegroundWindow(), cls, 64);
        string front = cls.ToString();
        if (front != "Windows.UI.Core.CoreWindow" && front != "Shell_TrayWnd" && !front.StartsWith("Xaml", StringComparison.Ordinal)) return false;
        try { return _hookedBar != IntPtr.Zero && GetWindowBand(_hookedBar, out uint band) && band > 1; }
        catch (EntryPointNotFoundException) { return false; }
    }

    /// <summary>
    /// Front of the always-on-top windows, without moving. Windows makes such a request wait while it is
    /// animating the taskbar (measured: about 200 ms, the whole slide). Made from the app's main thread, that
    /// wait also held up the news that the taskbar had started moving, so the strip set off only when the slide
    /// was over. The request is therefore handed to a small helper thread that can wait without holding anything up.
    /// </summary>
    void BringToFront()
    {
        if (!_wanted || Sticky || _hwnd == IntPtr.Zero || !IsVisible || _lastX == -32000) return;
        _orderTarget = _hwnd;
        if (_orderThread is null)
        {
            _orderThread = new Thread(() =>
            {
                while (true)
                {
                    _orderWanted.WaitOne();
                    IntPtr hwnd = _orderTarget;
                    if (hwnd == IntPtr.Zero) continue;
                    long t0 = Stopwatch.GetTimestamp();
                    SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0,
                        0x0001 /* NOSIZE */ | 0x0002 /* NOMOVE */ | 0x0010 /* NOACTIVATE */ | 0x0200 /* NOOWNERZORDER */ | 0x0400 /* NOSENDCHANGING */);
                    Trace?.Invoke($"brought to front in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:0} ms");
                }
            }) { IsBackground = true, Name = "strip-order" };
            _orderThread.Start();
        }
        _orderWanted.Set();
    }

    static Thread? _orderThread;
    static readonly AutoResetEvent _orderWanted = new(false);
    static volatile IntPtr _orderTarget;

    /// <summary>Moves the strip off screen without hiding it.</summary>
    void Park()
    {
        // Not mid-slide: the slide would move the strip straight back. The next placement parks it instead.
        if (_hwnd == IntPtr.Zero || !IsVisible || _gliding) return;
        // Look where the window really is instead of trusting where it was last put: a change of resolution or
        // scaling (games do this) makes Windows bring off-screen windows back into view.
        if (_lastX == -32000 && GetWindowRect(_hwnd, out RECT me) && me.Left < -30000) return;
        _lastX = -32000; _lastY = -32000;
        if (_openTip is { } tip) tip.IsOpen = false;
        SetWindowPos(_hwnd, IntPtr.Zero, -32000, -32000, 0, 0, 0x0001 | 0x0004 /* NOZORDER */ | 0x0010);
    }

    void HideStrip() { if (IsVisible) { Hide(); _lastX = int.MinValue; } }

    // ---- gliding with the taskbar while it slides ---------------------------------------------------
    //
    // Windows moves an auto-hiding taskbar in small jumps about 30 times a second. Copying those jumps a moment
    // late makes the strip visibly trail and judder. Instead, while the taskbar is moving, the strip is moved
    // once per screen refresh to where the taskbar is heading: its last measured position plus its measured
    // speed. The result is a smooth slide that stays locked to the taskbar at whatever speed Windows animates it.
    //
    // This runs on its own short-lived thread, timed by the screen's refresh, because the app's normal drawing
    // loop goes to sleep while the strip is off screen (which is exactly when a reveal starts).

    volatile bool _gliding;

    /// <summary>Developer aid: receives one line per taskbar event and per follow run, with timings.</summary>
    internal static Action<string>? Trace;

    void StartGlide()
    {
        if (!_wanted || Sticky || _gliding || _hwnd == IntPtr.Zero || !IsVisible) return;
        IntPtr bar = _hookedBar, hwnd = _hwnd;
        if (bar == IntPtr.Zero || !GetWindowRect(bar, out RECT tb) || _lastX is int.MinValue or -32000) return;
        var screen = System.Windows.Forms.Screen.FromHandle(bar).Bounds;
        int barH = tb.Bottom - tb.Top, x = _lastX;
        int stripH = GetWindowRect(hwnd, out RECT me) && me.Bottom > me.Top ? me.Bottom - me.Top : (int)Math.Ceiling(ActualHeight * VisualTreeHelper.GetDpi(this).DpiScaleX);
        int offset = (barH - stripH) / 2;
        int shownTop = screen.Bottom - barH, hiddenTop = screen.Bottom - 2;
        int startTop = _lastY - offset;   // where the taskbar was when the strip was last placed
        _gliding = true;

        Trace?.Invoke($"follow starts: taskbar top {tb.Top}, strip was placed for {startTop}");
        var thread = new Thread(() =>
        {
            try { Glide(hwnd, bar, x, offset, shownTop, hiddenTop, startTop); }
            finally { _gliding = false; Dispatcher.BeginInvoke(() => Nudge(3)); }
        }) { IsBackground = true, Name = "strip-glide", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    void Glide(IntPtr hwnd, IntPtr bar, int x, int offset, int shownTop, int hiddenTop, int startTop)
    {
        var clock = Stopwatch.StartNew();
        int seenTop = startTop, prevTop = startTop, lastY = int.MinValue;
        double seenAt = -31, speed = 0;          // ms; pixels per ms, positive = moving down (hiding)

        while (true)
        {
            if (!GetWindowRect(bar, out RECT tb)) return;
            double now = clock.Elapsed.TotalMilliseconds;
            if (tb.Top != seenTop)
            {
                double measured = (tb.Top - seenTop) / Math.Max(1, now - seenAt);
                // Blend with the earlier estimate so one late or early jump does not jerk the strip.
                speed = speed == 0 || Math.Sign(measured) != Math.Sign(speed) ? measured : speed * 0.5 + measured * 0.5;
                prevTop = seenTop; seenTop = tb.Top; seenAt = now;
            }

            double sinceJump = now - seenAt;
            bool settled = sinceJump > 110;
            double top = seenTop;
            if (!settled)
            {
                // Fill in the motion between the taskbar's jumps: move at its measured speed from the last jump,
                // never more than one jump ahead of what was measured, and never past where the taskbar can
                // actually be (fully shown, or tucked away at the screen edge).
                double limit = Math.Abs(seenTop - prevTop);
                top = Math.Clamp(seenTop + Math.Clamp(speed * sinceJump * 0.8, -limit, limit), shownTop, hiddenTop);
            }
            int y = (int)Math.Round(top) + offset;
            if (y != lastY)
            {
                // Move only: re-ordering windows involves Explorer, which is busy animating and would stall this call.
                SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 /* NOZORDER */ | 0x0010 | 0x0200 /* NOOWNERZORDER */ | 0x0400 /* NOSENDCHANGING */);
                lastY = y; _lastY = y;
            }
            if (settled && sinceJump > 400) return;   // quiet for a moment: done
            if (DwmFlush() != 0) Thread.Sleep(8);      // wait for the next screen refresh
        }
    }

    void StopGlide() { }
    /// <summary>Asks Windows to say when Explorer moves a window, which is how a slide is noticed the moment it starts.</summary>
    void Hook(IntPtr bar)
    {
        if (bar == _hookedBar && _hook != IntPtr.Zero) return;
        Unhook();
        // Any Explorer thread may be the one that moves the taskbar, so listen to the whole Explorer process
        // and ignore everything that is not the taskbar window itself.
        GetWindowThreadProcessId(bar, out uint pid);
        _hook = SetWinEventHook(0x800B, 0x800B /* object location change */, IntPtr.Zero, _onExplorerMoved, pid, 0, 0);
        _orderHook = SetWinEventHook(0x8004, 0x8004 /* object re-ordered */, IntPtr.Zero, _onExplorerMoved, pid, 0, 0);
        _frontHook = SetWinEventHook(0x0003, 0x0003 /* a window came to the front */, IntPtr.Zero, _onExplorerMoved, 0, 0, 0);
        _hookedBar = bar;
    }

    void Unhook()
    {
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
        if (_orderHook != IntPtr.Zero) UnhookWinEvent(_orderHook);
        _hook = IntPtr.Zero;
        if (_frontHook != IntPtr.Zero) UnhookWinEvent(_frontHook);
        _orderHook = IntPtr.Zero;
        _frontHook = IntPtr.Zero;
        _hookedBar = IntPtr.Zero;
        StopGlide();
    }

    void SetAvailable(bool available)
    {
        if (_c.StripAvailable == available) return;
        _c.StripAvailable = available;
    }

    /// <summary>The taskbar's rectangle in screen pixels if it is currently showing on screen, otherwise null.</summary>
    public static System.Drawing.Rectangle? VisibleTaskbar()
    {
        IntPtr bar = FindWindowW("Shell_TrayWnd", null);
        if (bar == IntPtr.Zero || !GetWindowRect(bar, out RECT tb)) return null;
        var screen = System.Windows.Forms.Screen.FromHandle(bar).Bounds;
        var rect = System.Drawing.Rectangle.FromLTRB(tb.Left, tb.Top, tb.Right, tb.Bottom);
        var on = System.Drawing.Rectangle.Intersect(rect, screen);
        return on.Width * (long)on.Height >= rect.Width * (long)rect.Height * 0.8 ? rect : null;
    }

    static bool ReadSystemLight()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("SystemUsesLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct APPBARDATA { public uint cbSize; public IntPtr hWnd; public uint uCallbackMessage, uEdge; public RECT rc; public IntPtr lParam; }

    delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string? name);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] static extern bool GetWindowBand(IntPtr hwnd, out uint band);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr hwnd, System.Text.StringBuilder text, int max);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("shell32.dll")] static extern UIntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
}
