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
