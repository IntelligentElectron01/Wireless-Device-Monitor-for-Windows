namespace WirelessDeviceMonitor.Core;

/// <summary>How often the app does its background work and how lavishly it moves, depending on the power source.</summary>
/// <param name="Scan">Between readings of the device list.</param>
/// <param name="Logitech">Between battery questions to devices on a Logitech receiver.</param>
/// <param name="OneBud">Between listening bursts while exactly one earbud is worn.</param>
/// <param name="StripPlace">The strip's safety-net placement.</param>
/// <param name="CoverCheck">The strip's look for an app that covered the taskbar without Windows saying so.</param>
/// <param name="StripHealth">The check that the strip's window still exists.</param>
/// <param name="MaxFrameRate">Most frames per second any movement is drawn at.</param>
/// <param name="Flourishes">Whether movements that only please the eye are shown.</param>
public sealed record Pace(TimeSpan Scan, TimeSpan Logitech, TimeSpan OneBud, TimeSpan StripPlace, TimeSpan CoverCheck,
    TimeSpan StripHealth, int MaxFrameRate, bool Flourishes)
{
    public static readonly Pace Normal = new(TimeSpan.FromSeconds(30), LogitechSource.PollEvery, TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(10), 360, true);

    /// <summary>On battery. What Windows reports by itself (connections, sound changes, a receiver plugged in) is still acted on at once.</summary>
    public static readonly Pace Saving = new(TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(750), TimeSpan.FromSeconds(30), 60, false);

    public static Pace For(bool onBattery, bool energySaver) => onBattery || energySaver ? Saving : Normal;
}
