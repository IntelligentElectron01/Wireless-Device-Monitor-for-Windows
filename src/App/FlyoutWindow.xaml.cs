using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WirelessDeviceMonitor.Core;
using WF = System.Windows.Forms;

namespace WirelessDeviceMonitor;

public sealed class DeviceRow
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Glyph { get; init; }
    /// <summary>Drawn icon used instead of the font glyph (earbuds).</summary>
    public Geometry? Icon { get; init; }
    public required string LevelText { get; init; }
    public double Level { get; init; }
    public Visibility BarVisibility { get; init; }
    public required Brush BarBrush { get; init; }
    public required Brush GlyphBrush { get; init; }
    public required Brush PinBrush { get; init; }
    public required string PinGlyph { get; init; }
    public required string PinTip { get; init; }
    public required string RowTip { get; init; }
    public double Fade { get; init; } = 1;
}

public sealed record HiddenRow(string Id, string Name);

public partial class FlyoutWindow : Window
{
    readonly AppController _c;
    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(15) };
    DateTime _hiddenAt = DateTime.MinValue;
    bool _loading;

    /// <summary>Keeps the flyout open when it loses focus (used for automated screenshots).</summary>
    public bool Sticky { get; set; }

    /// <summary>Raised when the flyout hides, so the app can hand unused memory back to Windows.</summary>
    public event Action? Closed_;
    public event Action? ExitRequested;
    public event Action<string>? HistoryRequested;
    public event Action<string>? RenameRequested;

    public FlyoutWindow(AppController c)
    {
        InitializeComponent();
        _c = c;
        // While hidden there is nothing to draw, so skip the work; ShowFlyout rebuilds on open.
        _c.Updated += () => { if (IsVisible) Rebuild(); };
        Theme.Changed += () => { if (IsVisible) Rebuild(); };
        _clock.Tick += (_, _) => UpdateSyncText();
        _outside = new OutsideWatch(() => IsVisible, HideFlyout);
        _captureLimit.Tick += (_, _) => { if (_capturingHotkey) EndHotkeyCapture(null); };
        Deactivated += (_, _) => { if (!Sticky) HideFlyout(); };
        SizeChanged += (_, _) => Place();
        PreviewKeyDown += OnKeyDown;
        Rebuild();
    }

    /// <summary>Tray click: open, or close if it was open a moment ago (the click itself deactivates it first).</summary>
    public void Toggle()
    {
        if (IsVisible) { HideFlyout(); return; }
        if ((DateTime.UtcNow - _hiddenAt).TotalMilliseconds < 300) return;
        ShowFlyout();
    }

    public void ShowFlyout()
    {
        Rebuild();
        _screenName = null;   // opens on the screen where the pointer is
        if (!IsVisible && !Sticky && Motion.Flourishes) RiseIn();
        Show();
        UpdateLayout();
        Place();
        FrontWindow.Bring(this);
        // The panel closes when it loses focus. Windows sometimes refuses to give it focus, sometimes while
        // telling it that it is active, and a panel that never really had focus can never lose it, so it stayed
        // up until clicked on and off. So for as long as it is open, what is really in front is watched too.
        if (IsVisible && !Sticky) _outside.Start();
        _clock.Start();
        _ = _c.RefreshAsync();
    }

    /// <summary>
    /// The panel fades in while rising a little. It is drawn once into a picture and only the picture moves:
    /// drawing the panel and its soft shadow again for every frame would be the expensive way.
    /// </summary>
    void RiseIn()
    {
        Panel.CacheMode = new BitmapCache { RenderAtScale = VisualTreeHelper.GetDpi(this).DpiScaleX, SnapsToDevicePixels = true };
        Motion.Play(Panel, OpacityProperty, 0, 1, 170);
        Motion.Play(Panel.RenderTransform, TranslateTransform.YProperty, 12, 0, 200, done: () => Panel.CacheMode = null);
    }

    readonly OutsideWatch _outside;
    ContextMenu? _more;

    void HideFlyout()
    {
        if (!IsVisible) return;
        _outside.Stop();
        _hiddenAt = DateTime.UtcNow;
        _clock.Stop();
        if (_more is not null) _more.IsOpen = false;   // a device's menu goes with the panel
        if (_capturingHotkey) EndHotkeyCapture(null);
        Hide();
        Go(Page.Devices, animate: false);   // always reopen on the device list
        DeviceList.ItemsSource = null; // let the row visuals be freed while hidden
        Closed_?.Invoke();
    }

    /// <summary>Sits the flyout in the corner of the screen next to the taskbar, wherever the taskbar is.</summary>
    void Place()
    {
        if (!IsVisible) return;
        // The screen is chosen when the panel opens; growing or shrinking while open never moves it to another one.
        // Looked up afresh each time so a change of resolution or taskbar while open uses the current numbers.
        _screenName ??= WF.Screen.FromPoint(WF.Cursor.Position).DeviceName;
        var screen = WF.Screen.AllScreens.FirstOrDefault(x => x.DeviceName == _screenName) ?? WF.Screen.PrimaryScreen!;
        var wa = screen.WorkingArea;
        // With an auto-hide taskbar Windows reports the whole screen as free, so also step clear of the
        // taskbar itself while it is showing.
        int freeTop = wa.Top, freeBottom = wa.Bottom;
        if (TaskbarStrip.VisibleTaskbar() is { } bar && bar.Width > bar.Height && screen.Bounds.IntersectsWith(bar))
        {
            if (bar.Top > screen.Bounds.Top + screen.Bounds.Height / 2) freeBottom = Math.Min(freeBottom, bar.Top);
            else freeTop = Math.Max(freeTop, bar.Bottom);
        }
        // Worked out in the screen's own pixels from the window's real size: with screens at different scaling,
        // positions given in WPF's units land off the edge.
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        int left = wa.Right - w, top = freeBottom - h;
        if (wa.Left > screen.Bounds.Left) left = wa.Left;      // taskbar on the left
        if (freeTop > screen.Bounds.Top) top = freeTop;        // taskbar on the top
        top = Math.Max(top, wa.Top);                           // never above the screen, however tall the list
        SetWindowPos(hwnd, IntPtr.Zero, left, top, 0, 0, 0x0001 /* NOSIZE */ | 0x0004 /* NOZORDER */ | 0x0010 /* NOACTIVATE */);
    }

    string? _screenName;

    // Arriving on a screen with other scaling resizes the window after it was placed; place it again.
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Dispatcher.BeginInvoke(Place, DispatcherPriority.Background);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    public void Rebuild()
    {
        _loading = true;
        var s = _c.Settings;
        var rows = _c.Visible.Select(MakeRow).ToList();
        DeviceList.ItemsSource = rows;

        if (rows.Count == 0)
        {
            EmptyText.Text = _c.Error ?? (_c.LastSync is null
                ? "Looking for Bluetooth devices…"
                : "No paired Bluetooth devices found. Check that Bluetooth is turned on and a device is paired in Windows Settings.");
            EmptyText.Visibility = Visibility.Visible;
        }
        else if (_c.Error is not null)
        {
            EmptyText.Text = _c.Error;
            EmptyText.Visibility = Visibility.Visible;
        }
        else EmptyText.Visibility = Visibility.Collapsed;

        var hidden = s.Devices.Where(kv => kv.Value.Hidden)
            .Select(kv => new HiddenRow(kv.Key, s.DisplayName(kv.Key, kv.Value.LastKnownName ?? "Bluetooth device")))
            .OrderBy(h => h.Name).ToList();
        HiddenList.ItemsSource = hidden;
        HiddenPanel.Visibility = hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        StartToggle.IsChecked = _c.StartWithWindows;
        DisconnectToggle.IsChecked = s.NotifyOnDisconnect;
        ConnectPopupToggle.IsChecked = s.ConnectPopup;
        QuietToggle.IsChecked = s.QuietInFullScreen;
        OutputToggle.IsChecked = s.OutputPopup;
        InputToggle.IsChecked = s.InputPopup;
        int on = new[] { s.LowBatteryNotify, s.ConnectPopup, s.OutputPopup, s.InputPopup, s.NotifyOnDisconnect }.Count(x => x);
        NotificationsSummary.Text = on == 0 ? "All off" : on == 5 ? "All on" : $"{on} of 5 on";
        LowToggle.IsChecked = s.LowBatteryNotify;
        ThresholdSlider.Value = s.LowBatteryThreshold;
        ThresholdSlider.IsEnabled = s.LowBatteryNotify;
        ThresholdSlider.Opacity = s.LowBatteryNotify ? 1 : 0.4;
        ThresholdText.Text = $"Notify at {s.LowBatteryThreshold}%";
        AccentBlue.IsChecked = s.Accent != "System";
        AccentSystem.IsChecked = s.Accent == "System";
        LogitechToggle.IsChecked = s.LogitechEnabled;
        if (!_capturingHotkey)
        {
            var hk = Hotkey.Parse(s.Hotkey);
            HotkeyButton.Content = hk?.Display() ?? "Not set";
            HotkeyClear.Visibility = hk is null ? Visibility.Collapsed : Visibility.Visible;
        }
        PinTaskbar.IsChecked = s.PinnedDisplay != "Tray";
        PinTray.IsChecked = s.PinnedDisplay == "Tray";
        UpdateSyncText();
        _loading = false;
    }

    DeviceRow MakeRow(DeviceReading d)
    {
        bool pinned = _c.Settings.For(d.Id).Pinned;
        bool live = d.Connected && d.Battery is not null;
        var band = live ? Levels.Band(d.Battery) : LevelBand.Unknown;
        var levelBrush = Theme.Brush(Theme.BandColor(band));
        string name = _c.NameOf(d);
        return new DeviceRow
        {
            Id = d.Id,
            Name = name,
            Glyph = d is { Connected: true, Pods: not null } or { Kind: DeviceKind.Earbuds } ? "" : GlyphFor(d.Kind),
            Icon = d is { Connected: true, Pods: { } shown } ? PodIcons.For(shown.View) : d.Kind == DeviceKind.Earbuds ? PodIcons.Pair : null,
            LevelText = !d.Connected ? "Not connected" : d.Pods is { } pods ? (pods.LeftCharging || pods.RightCharging ? "⚡ " : "") + pods.Short()
                      : d.Charging && d.Battery is not null ? $"⚡ {d.Battery}%" : Levels.Text(d.Battery),
            Level = live ? d.Battery!.Value : 0,
            BarVisibility = live ? Visibility.Visible : Visibility.Collapsed,
            BarBrush = levelBrush,
            GlyphBrush = pinned && live ? levelBrush : Theme.Res("Fg2"),
            PinBrush = pinned ? Theme.Res("Accent") : Theme.Res("Fg2"),
            PinGlyph = pinned ? "" : "",
            PinTip = pinned ? "Unpin" : _c.Settings.PinnedDisplay == "Tray" ? "Pin to the tray as its own icon" : "Pin to the taskbar",
            RowTip = d is { Connected: true, Pods: { } p } ? $"{name}: {p.Describe()}\nClick for battery history"
                   : $"{name}{(d is { Connected: true, Charging: true } ? " (charging)" : "")} — click for battery history",
            Fade = d.Connected ? 1 : 0.55,
        };
    }

    public static string GlyphFor(DeviceKind k) => k switch
    {
        DeviceKind.Mouse => "",
        DeviceKind.Keyboard => "",
        DeviceKind.Headphones => "",
        DeviceKind.Speaker => "",
        DeviceKind.Gamepad => "",
        DeviceKind.Phone => "",
        _ => "",
    };

    void UpdateSyncText() => SyncText.Text = "Last synced: " + Ago(_c.LastSync);

    public static string Ago(DateTime? utc)
    {
        if (utc is not DateTime t) return "not yet";
        double sec = (DateTime.UtcNow - t).TotalSeconds;
        if (sec < 60) return "a few seconds ago";
        if (sec < 120) return "a minute ago";
        if (sec < 3600) return $"{(int)(sec / 60)} minutes ago";
        return t.ToLocalTime().ToString("t");
    }

    // ---- handlers ----------------------------------------------------------------------------

    async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshButton.IsEnabled = false;
        try { await _c.RefreshAsync(); }
        finally { RefreshButton.IsEnabled = true; }
    }

    // ---- pages: devices, settings, and notifications inside settings --------------------------------

    enum Page { Devices, Settings, Notifications }
    Page _page = Page.Devices;

    void Settings_Click(object sender, RoutedEventArgs e) => Go(Page.Settings);
    void Notifications_Click(object sender, RoutedEventArgs e) => Go(Page.Notifications);
    void Back_Click(object sender, RoutedEventArgs e) => GoBack();

    void GoBack() => Go(_page == Page.Notifications ? Page.Settings : Page.Devices, back: true);

    public void ShowSettings(bool show) => Go(show ? Page.Settings : Page.Devices, animate: false);
    public void ShowNotifications() => Go(Page.Notifications, animate: false);

    void Go(Page page, bool back = false, bool animate = true)
    {
        if (_capturingHotkey) EndHotkeyCapture(null);
        _page = page;
        MainPage.Visibility = page == Page.Devices ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == Page.Settings ? Visibility.Visible : Visibility.Collapsed;
        NotificationsPage.Visibility = page == Page.Notifications ? Visibility.Visible : Visibility.Collapsed;

        bool home = page == Page.Devices;
        TitleText.Text = home ? "Wireless Device Monitor" : page == Page.Settings ? "Settings" : "Notifications";
        BackButton.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
        SyncText.Visibility = RefreshButton.Visibility = SettingsButton.Visibility = home ? Visibility.Visible : Visibility.Collapsed;

        // The new page eases in from the side it came from: forwards from the right, back from the left.
        FrameworkElement shown = home ? MainPage : page == Page.Settings ? SettingsPage : NotificationsPage;
        if (!animate || !IsVisible) { shown.Opacity = 1; ((TranslateTransform)shown.RenderTransform).X = 0; return; }
        Motion.Play(shown, OpacityProperty, 0, 1, 170);
        Motion.Play(shown.RenderTransform, TranslateTransform.XProperty, back ? -18 : 18, 0, 200);
    }

    void Pin_Click(object sender, RoutedEventArgs e)
    {
        string id = (string)((FrameworkElement)sender).Tag;
        _c.Change(s => s.For(id).Pinned = !s.For(id).Pinned);
    }

    async void More_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        string id = (string)button.Tag;
        // The menu opens at once, on the button that was clicked. Whether Windows can connect or disconnect the
        // device takes a moment to find out (it asks the sound system); that entry is added when the answer comes,
        // if the menu is still open. Waiting for it first let the list redraw under the menu, which then opened in
        // the wrong place or over a hidden panel.
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(Item("Battery history", () => HistoryRequested?.Invoke(id)));
        menu.Items.Add(Item("Rename", () => RenameRequested?.Invoke(id)));
        // Devices on a Logitech receiver always leave the taskbar while away, so there is nothing to choose.
        if (_c.Settings.For(id) is { Pinned: true } prefs && !id.StartsWith("LOGI", StringComparison.Ordinal))
            menu.Items.Add(prefs.HideWhenAway
                ? Item("Keep on taskbar when not connected", () => _c.Change(s => s.For(id).HideWhenAway = false))
                : Item("Hide from taskbar when not connected", () => _c.Change(s => s.For(id).HideWhenAway = true)));
        menu.Items.Add(Item("Hide", () => _c.Change(s => s.For(id).Hidden = true)));
        _more = menu;
        menu.Closed += (_, _) => { if (_more == menu) _more = null; };
        menu.IsOpen = true;
        if (_c.IsConnecting(id) || _c.Devices.FirstOrDefault(d => d.Id == id) is not { } dev) return;
        if (!await _c.CanSwitchAsync(id) || !menu.IsOpen || !IsVisible || _c.IsConnecting(id)) return;
        // Bluetooth audio devices can be connected and disconnected on request; other kinds cannot.
        bool connected = _c.Devices.FirstOrDefault(d => d.Id == id)?.Connected ?? dev.Connected;
        menu.Items.Insert(0, new Separator());
        menu.Items.Insert(0, connected
            ? Item("Disconnect", () => _ = _c.TryDisconnectAsync(id))
            : Item("Connect", () => _ = _c.TryConnectAsync(id)));
    }

    static MenuItem Item(string header, Action action)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += (_, _) => action();
        return mi;
    }

    void Row_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject o && FindParent<Button>(o) is not null) return;
        HistoryRequested?.Invoke((string)((FrameworkElement)sender).Tag);
    }

    static T? FindParent<T>(DependencyObject? o) where T : DependencyObject
    {
        while (o is not null and not T) o = o is Visual ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o);
        return o as T;
    }

    void Unhide_Click(object sender, RoutedEventArgs e)
    {
        string id = (string)((FrameworkElement)sender).Tag;
        _c.Change(s => s.For(id).Hidden = false);
    }

    void StartToggle_Click(object sender, RoutedEventArgs e) => _c.StartWithWindows = StartToggle.IsChecked == true;

    void ConnectPopupToggle_Click(object sender, RoutedEventArgs e) =>
        _c.Change(s => s.ConnectPopup = ConnectPopupToggle.IsChecked == true);

    void QuietToggle_Click(object sender, RoutedEventArgs e) =>
        _c.Change(s => s.QuietInFullScreen = QuietToggle.IsChecked == true);

    void OutputToggle_Click(object sender, RoutedEventArgs e) =>
        _c.Change(s => s.OutputPopup = OutputToggle.IsChecked == true);

    void InputToggle_Click(object sender, RoutedEventArgs e) =>
        _c.Change(s => s.InputPopup = InputToggle.IsChecked == true);

    void DisconnectToggle_Click(object sender, RoutedEventArgs e) =>
        _c.Change(s => s.NotifyOnDisconnect = DisconnectToggle.IsChecked == true);

    void LowToggle_Click(object sender, RoutedEventArgs e) =>
        _c.Change(s => s.LowBatteryNotify = LowToggle.IsChecked == true);

    void Threshold_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || !IsInitialized) return;
        int v = (int)Math.Round(e.NewValue);
        if (v != _c.Settings.LowBatteryThreshold) _c.Change(s => s.LowBatteryThreshold = v);
    }

    void Accent_Click(object sender, RoutedEventArgs e)
    {
        string mode = AccentSystem.IsChecked == true ? "System" : "Blue";
        _c.Change(s => s.Accent = mode);
        Theme.Apply(mode);
    }

    // ---- choosing the shortcut that opens this panel -----------------------------------------------

    bool _capturingHotkey;
    KeyCapture? _keys;

    /// <summary>Set by the app: tries to register a shortcut with Windows and says whether it worked. Empty text clears it.</summary>
    public Func<string, bool>? ApplyHotkey { get; set; }

    void HotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = true;
        ApplyHotkey?.Invoke("");   // release the current one so pressing it again can be captured
        // While recording, take the keys before Windows or other apps act on them (Win+E, Alt+Tab, ...).
        if (_keys is null) { _keys = new KeyCapture(); _keys.Pressed += OnCapturedKey; }
        _keys.Start();
        // While recording, every key press on the PC is taken. Never leave it like that by accident.
        _captureLimit.Stop(); _captureLimit.Start();
        HotkeyButton.Content = "Press keys\u2026";
        ShowHotkeyHint("Press the combination now. Esc cancels.");
    }

    void HotkeyClear_Click(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = false;
        _keys?.Stop();
        ApplyHotkey?.Invoke("");
        HotkeyHint.Visibility = Visibility.Collapsed;
        _c.Change(s => s.Hotkey = "");
    }

    void ShowHotkeyHint(string text)
    {
        HotkeyHint.Text = text;
        HotkeyHint.Visibility = Visibility.Visible;
    }

    readonly DispatcherTimer _captureLimit = new() { Interval = TimeSpan.FromSeconds(15) };

    void EndHotkeyCapture(string? chosen)
    {
        _captureLimit.Stop();
        _capturingHotkey = false;
        _keys?.Stop();
        if (chosen is null)
        {
            ApplyHotkey?.Invoke(_c.Settings.Hotkey);   // cancelled: put the previous one back
            HotkeyHint.Visibility = Visibility.Collapsed;
        }
        else if (ApplyHotkey?.Invoke(chosen) != false)
        {
            HotkeyHint.Visibility = Visibility.Collapsed;
            _c.Change(s => s.Hotkey = chosen);
            return;
        }
        else
        {
            ApplyHotkey?.Invoke(_c.Settings.Hotkey);
            ShowHotkeyHint($"{Hotkey.Parse(chosen)?.Display()} is already used by Windows or another app. Try a different combination.");
        }
        Rebuild();
    }

    void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (!_capturingHotkey)
        {
            // Esc steps back out of the settings pages first, then closes the panel.
            if (e.Key == Key.Escape) { if (_page == Page.Devices) HideFlyout(); else GoBack(); }
            return;
        }
        // Only reached if the key capture could not be installed; normally the keys never get this far.
        e.Handled = true;
        OnCapturedKey(e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers);
    }

    void OnCapturedKey(Key key, ModifierKeys mods)
    {
        if (!_capturingHotkey) return;
        if (key == Key.Escape && mods == ModifierKeys.None) { EndHotkeyCapture(null); return; }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.System or Key.None or Key.ImeProcessed or Key.DeadCharProcessed) return; // still holding modifiers
        var hotkey = new Hotkey(mods.HasFlag(ModifierKeys.Control), mods.HasFlag(ModifierKeys.Alt), mods.HasFlag(ModifierKeys.Shift),
            mods.HasFlag(ModifierKeys.Windows), key.ToString());
        if (!hotkey.IsValid) { ShowHotkeyHint("Include Ctrl, Alt or the Windows key, for example Ctrl+Alt+B."); return; }
        EndHotkeyCapture(hotkey.ToString());
    }

    async void LogitechToggle_Click(object sender, RoutedEventArgs e)
    {
        _c.Change(s => s.LogitechEnabled = LogitechToggle.IsChecked == true);
        await _c.RefreshAsync();
    }

    void PinMode_Click(object sender, RoutedEventArgs e)
    {
        string mode = PinTray.IsChecked == true ? "Tray" : "Taskbar";
        _c.Change(s => s.PinnedDisplay = mode);
    }

    void Exit_Click(object sender, RoutedEventArgs e) => ExitRequested?.Invoke();
}
