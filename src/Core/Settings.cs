using System.Text.Json;

namespace WirelessDeviceMonitor.Core;

public sealed class DevicePrefs
{
    public string? CustomName { get; set; }
    public bool Hidden { get; set; }
    public bool Pinned { get; set; }
    /// <summary>Last name Windows reported, so hidden/disconnected devices can still be listed.</summary>
    public string? LastKnownName { get; set; }
    /// <summary>Last device type seen, so a pinned device keeps its icon while it is away.</summary>
    public DeviceKind LastKnownKind { get; set; }
    /// <summary>Leave this pinned device off the taskbar while it is not connected.</summary>
    public bool HideWhenAway { get; set; }
    /// <summary>Place on the taskbar, once the user has dragged the items into an order. Without one a device comes last, by name.</summary>
    public int? Order { get; set; }
}

public sealed class Settings
{
    public const int MinThreshold = 10, MaxThreshold = 50;

    public bool LowBatteryNotify { get; set; } = true;
    public int LowBatteryThreshold { get; set; } = 20;
    public bool NotifyOnDisconnect { get; set; }
    /// <summary>Show a small popup at the top of the screen when a Bluetooth device connects.</summary>
    public bool ConnectPopup { get; set; } = true;
    /// <summary>Show a popup when Windows' sound output changes, however it was changed.</summary>
    public bool OutputPopup { get; set; } = true;
    /// <summary>Show a popup when the microphone Windows listens through changes.</summary>
    public bool InputPopup { get; set; } = true;
    /// <summary>Hold popups back while an app that fills the whole screen is in front (games, full-screen video).</summary>
    public bool QuietInFullScreen { get; set; } = true;
    /// <summary>"Blue" (default) or "System" (Windows accent colour).</summary>
    public string Accent { get; set; } = "Blue";
    /// <summary>Where pinned devices show: "Taskbar" (a strip on the taskbar, default) or "Tray" (one tray icon each).</summary>
    public string PinnedDisplay { get; set; } = "Taskbar";
    /// <summary>Ask Logitech wireless devices on a USB receiver for their battery level (the one reader that sends messages).</summary>
    public bool LogitechEnabled { get; set; } = true;
    /// <summary>System-wide keyboard shortcut that opens the flyout, e.g. "Ctrl+Alt+B". Empty means none.</summary>
    public string Hotkey { get; set; } = "";
    public Dictionary<string, DevicePrefs> Devices { get; set; } = new();

    public DevicePrefs For(string id)
    {
        if (!Devices.TryGetValue(id, out var p)) Devices[id] = p = new DevicePrefs();
        return p;
    }

    /// <summary>Pinned devices in the order they show on the taskbar, including any left off it at the moment.</summary>
    public List<string> PinnedInOrder() => Devices.Where(kv => kv.Value.Pinned && !kv.Value.Hidden)
        .OrderBy(kv => kv.Value.Order ?? int.MaxValue)
        .ThenBy(kv => DisplayName(kv.Key, kv.Value.LastKnownName ?? "Bluetooth device"), StringComparer.CurrentCultureIgnoreCase)
        .Select(kv => kv.Key).ToList();

    /// <summary>Remembers a new order of the items on show.</summary>
    public void Reorder(IReadOnlyList<string> shown)
    {
        var all = StripOrder.Merge(PinnedInOrder(), shown);
        for (int i = 0; i < all.Count; i++) For(all[i]).Order = i;
    }

    public string DisplayName(string id, string windowsName)
    {
        var custom = Devices.TryGetValue(id, out var p) ? p.CustomName : null;
        return string.IsNullOrWhiteSpace(custom) ? windowsName : custom!;
    }

    public void Normalize()
    {
        LowBatteryThreshold = Math.Clamp(LowBatteryThreshold, MinThreshold, MaxThreshold);
        if (Accent != "System") Accent = "Blue";
        if (PinnedDisplay != "Tray") PinnedDisplay = "Taskbar";
        Hotkey = Core.Hotkey.Parse(Hotkey)?.ToString() ?? "";
        Devices ??= new();
        foreach (var k in Devices.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList())
            Devices.Remove(k);
    }
}

/// <summary>Atomic JSON file storage that recovers from a missing or corrupt file (R12).</summary>
public static class JsonFile
{
    static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };

    public static T Load<T>(string path) where T : new()
    {
        // No file at all is a fresh start (or the user deleted it to reset): defaults, not an older copy.
        if (!File.Exists(path)) return new T();
        var outcome = TryRead<T>(path, out var v);
        if (outcome == ReadOutcome.Ok) return v!;
        if (outcome == ReadOutcome.Corrupt)
        {
            try { File.Copy(path, path + ".bad", overwrite: true); } catch { /* keeping a copy is best-effort */ }
        }
        // The copy kept from the save before: after a power cut the newest file can be empty or cut short.
        if (TryRead<T>(path + ".bak", out var previous) == ReadOutcome.Ok) return previous!;
        return new T();
    }

    enum ReadOutcome { Ok, Missing, Corrupt, Unreadable }

    static ReadOutcome TryRead<T>(string path, out T? value)
    {
        value = default;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return ReadOutcome.Missing;
                value = JsonSerializer.Deserialize<T>(File.ReadAllText(path), Opt);
                return value is null ? ReadOutcome.Corrupt : ReadOutcome.Ok;
            }
            catch (Exception e) when (e is JsonException or NotSupportedException) { return ReadOutcome.Corrupt; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Briefly held by another program (a backup or virus scan): try again before giving up.
                if (attempt >= 4) return ReadOutcome.Unreadable;
                Thread.Sleep(100);
            }
        }
    }

    public static bool Save<T>(string path, T value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            // Written in full and forced onto the disk before it replaces the old file, so a crash or power cut
            // leaves either the old file or the new one, never a half-written one. The old one is kept as .bak.
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(f, value, Opt);
                f.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
            else File.Move(tmp, path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

public sealed class SettingsStore(string dir)
{
    public string PathOnDisk { get; } = Path.Combine(dir, "settings.json");

    public Settings Load()
    {
        var s = JsonFile.Load<Settings>(PathOnDisk);
        s.Normalize();
        return s;
    }

    public bool Save(Settings s) => JsonFile.Save(PathOnDisk, s);
}
