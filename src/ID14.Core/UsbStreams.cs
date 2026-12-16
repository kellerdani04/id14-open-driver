namespace ID14.Core;

/// <summary>
/// Alternate settings of the two streaming interfaces. WinUSB refuses to change an alternate setting
/// (ERROR_BUSY) while any isochronous transfer of the function is in flight, also on the other
/// interface, so both are selected while nothing streams, and set back to zero bandwidth only after
/// both streams have stopped.
/// </summary>
public static class UsbStreams
{
    public const byte PlayIfIndex = 0, CapIfIndex = 1;   // associated-interface index: interfaces 1 and 2

    /// <summary>Selects <paramref name="alt"/> unless it is already current.</summary>
    public static void Ensure(WinUsbDevice dev, byte ifIndex, byte alt)
    {
        var h = dev.Associated(ifIndex);
        if (Native.WinUsb_GetCurrentAlternateSetting(h, out byte cur) && cur == alt) return;
        if (!Native.WinUsb_SetCurrentAlternateSetting(h, alt))
        {
            int code = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"selecting alt setting {alt} of streaming interface {ifIndex + 1} failed: error {code} ({new System.ComponentModel.Win32Exception(code).Message})");
        }
    }

    /// <summary>Both streaming interfaces to their active settings (call before starting either stream).</summary>
    public static void Activate(WinUsbDevice dev) { Ensure(dev, PlayIfIndex, 1); Ensure(dev, CapIfIndex, 1); }

    /// <summary>Both back to zero bandwidth (call after both streams stopped). Best effort.</summary>
    public static void Idle(WinUsbDevice dev)
    {
        foreach (var i in new[] { PlayIfIndex, CapIfIndex })
            try { Ensure(dev, i, 0); } catch { }
    }
}
