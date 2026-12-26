using System.Runtime.InteropServices;

namespace WirelessDeviceMonitor.Core;

/// <summary>
/// Asks Windows to say when a Logitech USB receiver (or a Logitech device on a cable) is plugged in or taken
/// out. Nothing is polled and nothing is sent to the device: Windows calls back only when it happens.
/// </summary>
public static class ReceiverWatch
{
    static Callback? _callback;   // kept so it is not cleaned up while Windows holds it
    static IntPtr _handle;

    /// <summary>The callback arrives on a Windows thread and must return quickly. False if Windows refused.</summary>
    public static bool Start(Action changed)
    {
        if (_handle != IntPtr.Zero) return true;
        var filter = new Filter { Size = Marshal.SizeOf<Filter>(), Type = 0 /* a kind of device */, Class = new Guid("4D1E55B2-F16F-11CF-88CB-001111000030") /* input devices */ };
        _callback = (_, _, action, data, size) =>
        {
            try
            {
                // 0 = arrived, 1 = gone. The device's path starts 24 bytes into the data.
                if (action is 0 or 1 && size > 24 && IsLogitech(Marshal.PtrToStringUni(data + 24))) changed();
            }
            catch { /* never throw into Windows */ }
            return 0;
        };
        return CM_Register_Notification(ref filter, IntPtr.Zero, _callback, out _handle) == 0;
    }

    public static bool IsLogitech(string? path) => path?.Contains("vid_046d", StringComparison.OrdinalIgnoreCase) == true;

    delegate uint Callback(IntPtr handle, IntPtr context, int action, IntPtr data, int size);

    // Windows' structure ends in a 400-byte area of which only the device kind's identifier is used here.
    [StructLayout(LayoutKind.Sequential, Size = 416)]
    struct Filter { public int Size, Flags, Type, Reserved; public Guid Class; }

    [DllImport("cfgmgr32.dll")] static extern int CM_Register_Notification(ref Filter filter, IntPtr context, Callback callback, out IntPtr handle);
}
