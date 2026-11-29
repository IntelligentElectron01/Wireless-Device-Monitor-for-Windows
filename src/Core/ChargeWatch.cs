namespace WirelessDeviceMonitor.Core;

/// <summary>
/// Works out that a device is on charge from its level going up. Most Bluetooth headphones and speakers tell
/// Windows only a level, never "charging", and a level rises for no other reason.
///
/// It cannot be instant: charging shows once the level has climbed, and stops showing when the level falls or
/// has not climbed again for a while (longer for devices that report in big steps).
/// </summary>
public sealed class ChargeWatch
{
    /// <summary>A climb smaller than this is ignored: a resting battery can drift up a point by itself.</summary>
    public const int MinRise = 2;
    public static readonly TimeSpan FirstHold = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MinHold = TimeSpan.FromMinutes(4);
    public static readonly TimeSpan MaxHold = TimeSpan.FromMinutes(45);

    sealed class State
    {
        public int Low, Level;       // lowest level since it last fell; latest level
        public DateTime? RoseAt;     // when it last climbed
        public TimeSpan Hold;        // how long after a climb it still counts as charging
    }

    readonly Dictionary<string, State> _seen = new();

    /// <summary>Feeds in the latest reading for one device. Returns true while it appears to be charging.</summary>
    public bool Update(string id, bool connected, int? level, DateTime utcNow)
    {
        // Nothing carries over a disconnect: a device charged while switched off comes back higher, but is not charging.
        if (!connected || level is not int now) { _seen.Remove(id); return false; }
        if (!_seen.TryGetValue(id, out var s)) { _seen[id] = new State { Low = now, Level = now }; return false; }
        if (now < s.Level) { s.Low = now; s.RoseAt = null; }
        else if (now > s.Level && now >= s.Low + MinRise)
        {
            // Wait for the next climb about two and a half times as long as the last one took.
            s.Hold = s.RoseAt is DateTime before
                ? TimeSpan.FromTicks(Math.Clamp((long)((utcNow - before).Ticks * 2.5), MinHold.Ticks, MaxHold.Ticks))
                : FirstHold;
            s.RoseAt = utcNow;
        }
        s.Level = now;
        return s.RoseAt is DateTime at && utcNow - at <= s.Hold;
    }
}
