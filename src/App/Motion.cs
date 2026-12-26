using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Animation;
using WirelessDeviceMonitor.Core;

namespace WirelessDeviceMonitor;

/// <summary>Whether the PC is running on battery, and the pace the app keeps because of it.</summary>
static class Power
{
    public static Pace Pace { get; private set; } = Pace.Normal;
    public static event Action? Changed;

    /// <summary>Developer aid: behave as if on battery (true) or plugged in (false).</summary>
    internal static bool? Force;

    /// <summary>Looks at the power source. Called at the start and whenever Windows reports a change, never on a timer.</summary>
    public static void Check()
    {
        bool battery = false, saver = false;
        if (Force is bool f) battery = f;
        else if (GetSystemPowerStatus(out var s)) { battery = s.PluggedIn == 0; saver = s.EnergySaver == 1; }
        var pace = Pace.For(battery, saver);
        if (pace == Pace) return;
        Pace = pace;
        Changed?.Invoke();
    }

    [StructLayout(LayoutKind.Sequential)] struct Status { public byte PluggedIn, Flags, Percent, EnergySaver; public int Left, Full; }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out Status status);
}

/// <summary>The app's movements in one place: one feel, and one limit on what they may cost.</summary>
static class Motion
{
    public static readonly IEasingFunction Smooth = Frozen(new CubicEase { EasingMode = EasingMode.EaseOut });
    /// <summary>Goes a touch too far and settles back.</summary>
    public static readonly IEasingFunction Spring = Frozen(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 });

    static T Frozen<T>(T ease) where T : EasingFunctionBase { ease.Freeze(); return ease; }

    /// <summary>Movements that only please the eye: not on battery, and not when Windows' animation effects are switched off.</summary>
    public static bool Flourishes => Power.Pace.Flourishes && SystemParameters.ClientAreaAnimation;

    /// <summary>Frames per second to draw at: the screen's own rate, so every refresh gets a new frame, but less on battery.</summary>
    public static int Rate => Math.Min(_rate ??= ScreenRate(), Power.Pace.MaxFrameRate);
    static int? _rate;

    /// <summary>For small movements 60 frames a second looks the same as more, at a fraction of the work on a fast screen.</summary>
    const int SmallRate = 60;

    /// <summary>Moves a value to a new one and leaves it there.</summary>
    public static void To(IAnimatable target, DependencyProperty property, double to, int ms, IEasingFunction? ease = null, int rate = SmallRate)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease ?? Smooth };
        Timeline.SetDesiredFrameRate(a, rate);
        target.BeginAnimation(property, a);
    }

    /// <summary>Plays a value from one to another, then lets go of it, so the value set in code applies again.</summary>
    public static void Play(IAnimatable target, DependencyProperty property, double from, double to, int ms, IEasingFunction? ease = null, Action? done = null)
    {
        var a = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease ?? Smooth, FillBehavior = FillBehavior.Stop };
        Timeline.SetDesiredFrameRate(a, SmallRate);
        if (done is not null) a.Completed += (_, _) => done();
        target.BeginAnimation(property, a);
    }

    static int ScreenRate()
    {
        IntPtr dc = GetDC(IntPtr.Zero);
        try { int hz = GetDeviceCaps(dc, 116 /* vertical refresh */); return hz is >= 50 and <= 360 ? hz : 60; }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr dc, int index);
}
