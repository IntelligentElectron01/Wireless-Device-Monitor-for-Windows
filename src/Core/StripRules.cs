namespace WirelessDeviceMonitor.Core;

/// <summary>Decisions about the taskbar strip that do not depend on Windows itself, so they can be checked automatically.</summary>
public static class StripRules
{
    /// <summary>
    /// Asked only while an app fills the taskbar's screen and is in front. The strip belongs to the taskbar and
    /// goes wherever it goes, so it shows only when the taskbar itself is up and stacked above that app.
    /// Otherwise: with the taskbar up but under the app, the strip (always on top) would float over the app,
    /// so it steps aside. With the taskbar slid away the strip is off screen with it; it still steps aside
    /// when Windows itself says a full-screen app is up (a game), because a game can change the screen's size
    /// or keep the taskbar where the strip's position no longer follows it, and the strip must never be left
    /// showing over a game.
    /// </summary>
    /// <param name="barOnScreen">The taskbar is at its shown position, not slid off the edge.</param>
    /// <param name="barAboveApp">The taskbar is stacked above the full-screen app, so the user can see it.</param>
    /// <param name="windowsSaysFullScreen">Windows reports a full-screen app on the taskbar's screen (the same
    /// signal the taskbar uses to get out of the way), or an exclusive full-screen game.</param>
    public static bool ShouldStepAside(bool barOnScreen, bool barAboveApp, bool windowsSaysFullScreen) =>
        barOnScreen ? !barAboveApp : windowsSaysFullScreen;

    /// <summary>
    /// Whether a window covers its whole screen the way a game or full-screen video does. A window exactly the
    /// screen's size does. A larger one does only without a title bar: an ordinary maximised window is a few
    /// pixels larger on every side (its hidden border) and has a title bar; a borderless game window may also
    /// overhang the screen a little.
    /// </summary>
    /// <param name="maximised">The window is maximised. Apps that draw their own title bar maximise to a few pixels
    /// beyond the screen without a standard title bar; they are ordinary windows, not full screen.</param>
    public static bool CoversScreen(int left, int top, int right, int bottom, int screenLeft, int screenTop, int screenRight, int screenBottom, bool hasTitleBar, bool maximised = false)
    {
        if (left == screenLeft && top == screenTop && right == screenRight && bottom == screenBottom) return true;
        bool covers = left <= screenLeft && top <= screenTop && right >= screenRight && bottom >= screenBottom;
        return covers && !hasTitleBar && !maximised;
    }

    /// <summary>Whether a window stacked above the taskbar hides all of it (the part of it that is on its screen).</summary>
    public static bool CoversTaskbar(int left, int top, int right, int bottom, int barLeft, int barTop, int barRight, int barBottom) =>
        barRight > barLeft && barBottom > barTop && left <= barLeft && top <= barTop && right >= barRight && bottom >= barBottom;
}

/// <summary>How much the strip shows for each device.</summary>
public enum StripDetail
{
    /// <summary>Icon, battery gauge and percentage.</summary>
    Full,
    /// <summary>Icon with a thin level bar under it, and the percentage.</summary>
    Compact,
    /// <summary>Icon with a thin level bar under it; the percentage only for a device that is running low.</summary>
    Icons,
}

/// <summary>What the strip shows, and how much of it, for the room there is.</summary>
public static class StripFit
{
    /// <summary>Once something has been left out, this much spare room is needed before it comes back, so a tray that
    /// changes width by a few pixels (the clock, a passing icon) does not make the strip flip back and forth.</summary>
    public const double SpareToGrow = 24;

    /// <summary>
    /// The width the strip may take. Windows does not say where the taskbar's app buttons end, so this is a fair
    /// share of the taskbar: buttons that start at the left have the whole stretch up to the tray, centred ones
    /// spread from the middle and only the right half is shared with them.
    /// </summary>
    /// <param name="barWidth">The taskbar's width, in units that already allow for the screen's scaling.</param>
    /// <param name="trayLeft">Where the tray icons begin, from the taskbar's left end.</param>
    public static double Budget(double barWidth, double trayLeft, bool centred) =>
        Math.Max(0, centred ? (trayLeft - barWidth / 2) * 0.45 : trayLeft * 0.28);

    /// <summary>The most detail that fits. <paramref name="widths"/> holds the strip's width at each detail, fullest first.</summary>
    public static StripDetail Pick(IReadOnlyList<double> widths, double budget, StripDetail current)
    {
        for (int i = 0; i < widths.Count; i++)
            if (widths[i] + (i < (int)current ? SpareToGrow : 0) <= budget) return (StripDetail)i;
        return (StripDetail)(widths.Count - 1);
    }

    /// <summary>
    /// Whether a pinned device has a place on the taskbar right now. Bluetooth devices stay while not connected,
    /// because a click connects them, unless the user chose to hide them then. Devices on a Logitech receiver connect only by themselves, so an empty item
    /// is of no use and they show only while connected.
    /// </summary>
    public static bool ShowsPinned(string id, bool connected, bool hideWhenAway = false) =>
        connected || (!hideWhenAway && !id.StartsWith("LOGI", StringComparison.Ordinal));
}

/// <summary>When the device panel, or the strip's menu, closes without having been told that it lost focus.</summary>
public static class PanelRules
{
    /// <summary>
    /// They normally close when Windows says they lost focus. That news never comes to a window that did not
    /// really have focus, so what is on screen is checked as well.
    /// </summary>
    /// <param name="ownInFront">The window in front belongs to this app.</param>
    /// <param name="hadFront">This app has been in front since the panel opened.</param>
    /// <param name="frontChanged">Another app's window has come to the front since the panel opened.</param>
    /// <param name="clickedOutside">A mouse button was just pressed outside this app's windows.</param>
    /// <param name="newFullScreenApp">An app has gone full screen since the panel opened.</param>
    public static bool ShouldClose(bool ownInFront, bool hadFront, bool frontChanged, bool clickedOutside, bool newFullScreenApp) =>
        newFullScreenApp || (!ownInFront && (hadFront || frontChanged || clickedOutside));
}

/// <summary>Where a drop-down popup goes.</summary>
public enum PopupScreen { None, Main, Second }

public static class PopupRules
{
    /// <summary>
    /// Popups belong on the main screen. While an app fills the main screen they go to another screen if there
    /// is one, where they cover nothing; with a single screen the "hide in full-screen apps" setting decides.
    /// </summary>
    public static PopupScreen Choose(bool fullScreenOnMain, bool hasSecondScreen, bool hideInFullScreen) =>
        !fullScreenOnMain ? PopupScreen.Main
        : hasSecondScreen ? PopupScreen.Second
        : hideInFullScreen ? PopupScreen.None : PopupScreen.Main;
}
