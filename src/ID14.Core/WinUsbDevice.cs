using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ID14.Core;

/// <summary>
/// Thin wrapper over Microsoft's WinUSB API for the iD14 control interface
/// (MI_03, bound to winusb.sys by driver/id14ctl.inf).
/// </summary>
public sealed class WinUsbDevice : IDisposable
{
    public static readonly Guid InterfaceGuid = new("3419406C-A009-4894-8046-91DA7FB5E373");

    readonly SafeFileHandle _file;
    IntPtr _winusb;
    readonly object _lock = new();

    public string DevicePath { get; }
    public IntPtr Handle => _winusb;

    /// <summary>WinUSB handle of the n-th further interface of the function (0 = the next interface).
    /// The handle is cached and freed with the device.</summary>
    public IntPtr Associated(byte index)
    {
        lock (_lock)
        {
            if (_assoc.TryGetValue(index, out var cached)) return cached;
            if (!Native.WinUsb_GetAssociatedInterface(_winusb, index, out IntPtr h))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"WinUsb_GetAssociatedInterface({index})");
            _assoc[index] = h;
            return h;
        }
    }
    readonly Dictionary<byte, IntPtr> _assoc = new();
    public byte InterfaceNumber { get; }
    /// <summary>bcdDevice of the device descriptor (firmware version), if it could be read.</summary>
    public ushort? BcdDevice { get; private set; }

    /// <summary>A string descriptor (US English), or null.</summary>
    public string? StringDescriptor(byte index)
    {
        if (index == 0) return null;
        var b = new byte[255];
        uint n;
        lock (_lock)
            if (!Native.WinUsb_GetDescriptor(_winusb, 3, index, 0x0409, b, (uint)b.Length, out n) || n < 2) return null;
        return System.Text.Encoding.Unicode.GetString(b, 2, Math.Min((int)b[0], (int)n) - 2);
    }

    WinUsbDevice(string path, SafeFileHandle file, IntPtr winusb, byte ifNum)
    {
        DevicePath = path; _file = file; _winusb = winusb; InterfaceNumber = ifNum;
    }

    /// <summary>Device paths of every connected iD14 control interface.</summary>
    public static List<string> Enumerate()
    {
        var result = new List<string>();
        var g = InterfaceGuid;
        IntPtr set = Native.SetupDiGetClassDevsW(ref g, null, IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_DEVICEINTERFACE);
        if (set == Native.INVALID_HANDLE_VALUE) return result;
        try
        {
            for (uint i = 0; ; i++)
            {
                var data = new Native.SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<Native.SP_DEVICE_INTERFACE_DATA>() };
                if (!Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref data)) break;
                Native.SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out int needed, IntPtr.Zero);
                IntPtr buf = Marshal.AllocHGlobal(needed);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6); // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W
                    if (Native.SetupDiGetDeviceInterfaceDetailW(set, ref data, buf, needed, out _, IntPtr.Zero))
                        result.Add(Marshal.PtrToStringUni(buf + 4)!);
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }
        return result;
    }

    public static WinUsbDevice Open(string path)
    {
        var file = Native.CreateFileW(path, Native.GENERIC_READ | Native.GENERIC_WRITE,
            Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero, Native.OPEN_EXISTING,
            Native.FILE_ATTRIBUTE_NORMAL | Native.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (file.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateFile failed for " + path);
        if (!Native.WinUsb_Initialize(file, out IntPtr h))
        {
            int e = Marshal.GetLastWin32Error();
            file.Dispose();
            throw new Win32Exception(e, "WinUsb_Initialize failed");
        }
        var desc = new Native.USB_INTERFACE_DESCRIPTOR();
        Native.WinUsb_QueryInterfaceSettings(h, 0, ref desc);
        var dev = new WinUsbDevice(path, file, h, desc.bInterfaceNumber);
        var dd = new byte[18];
        if (Native.WinUsb_GetDescriptor(h, 1, 0, 0, dd, 18, out uint got) && got >= 14)
            dev.BcdDevice = (ushort)(dd[12] | (dd[13] << 8));
        // keep the function (and therefore the whole composite device) awake
        byte off = 0;
        Native.WinUsb_SetPowerPolicy(h, Native.AUTO_SUSPEND, 1, ref off);
        uint timeout = 500;
        Native.WinUsb_SetPipePolicy(h, 0, Native.PIPE_TRANSFER_TIMEOUT, 4, ref timeout);
        return dev;
    }

    /// <summary>Raw control transfer. Returns bytes transferred, or throws on failure.</summary>
    public int Control(byte requestType, byte request, ushort value, ushort index, byte[] data, int length)
    {
        lock (_lock)
        {
            if (_winusb == IntPtr.Zero) throw new ObjectDisposedException(nameof(WinUsbDevice));
            var setup = new Native.WINUSB_SETUP_PACKET
            {
                RequestType = requestType, Request = request, Value = value, Index = index, Length = (ushort)length
            };
            if (!Native.WinUsb_ControlTransfer(_winusb, setup, data, (uint)length, out uint done, IntPtr.Zero))
                throw new UsbTransferException(Marshal.GetLastWin32Error(), requestType, request, value, index);
            return (int)done;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var a in _assoc.Values) Native.WinUsb_Free(a);
            _assoc.Clear();
            if (_winusb != IntPtr.Zero) { Native.WinUsb_Free(_winusb); _winusb = IntPtr.Zero; }
            _file.Dispose();
        }
    }
}

public sealed class UsbTransferException : Exception
{
    public int Win32Error { get; }
    /// <summary>True when the device is gone (unplugged / reset), not just a stalled request.</summary>
    public bool DeviceGone => Win32Error is 22 /*ERROR_BAD_COMMAND*/ or 1167 /*ERROR_DEVICE_NOT_CONNECTED*/
        or 433 /*ERROR_NO_SUCH_DEVICE*/ or 6 /*ERROR_INVALID_HANDLE*/ or 995 /*ERROR_OPERATION_ABORTED*/;
    public UsbTransferException(int err, byte rt, byte rq, ushort v, ushort i)
        : base($"USB control transfer failed (rt={rt:X2} rq={rq:X2} wValue={v:X4} wIndex={i:X4}): {new Win32Exception(err).Message} ({err})")
    { Win32Error = err; }
}

public static unsafe class Native
{
    public const int DIGCF_PRESENT = 0x2, DIGCF_DEVICEINTERFACE = 0x10;
    public static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);
    public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
    public const uint FILE_ATTRIBUTE_NORMAL = 0x80, FILE_FLAG_OVERLAPPED = 0x40000000;
    public const uint AUTO_SUSPEND = 0x81, PIPE_TRANSFER_TIMEOUT = 0x03;

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WINUSB_SETUP_PACKET { public byte RequestType, Request; public ushort Value, Index, Length; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct USB_INTERFACE_DESCRIPTOR
    {
        public byte bLength, bDescriptorType, bInterfaceNumber, bAlternateSetting, bNumEndpoints,
            bInterfaceClass, bInterfaceSubClass, bInterfaceProtocol, iInterface;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr SetupDiGetClassDevsW(ref Guid g, string? enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, uint idx, ref SP_DEVICE_INTERFACE_DATA data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, int size, out int required, IntPtr devInfo);
    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_Initialize(SafeFileHandle dev, out IntPtr h);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_GetDescriptor(IntPtr h, byte type, byte index, ushort lang, byte[] buf, uint len, out uint transferred);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_Free(IntPtr h);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_QueryInterfaceSettings(IntPtr h, byte alt, ref USB_INTERFACE_DESCRIPTOR d);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_ControlTransfer(IntPtr h, WINUSB_SETUP_PACKET setup, byte[] buf, uint len, out uint done, IntPtr overlapped);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_SetPowerPolicy(IntPtr h, uint policy, uint len, ref byte value);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_SetPipePolicy(IntPtr h, byte pipe, uint policy, uint len, ref uint value);

    [StructLayout(LayoutKind.Sequential)]
    public struct USBD_ISO_PACKET_DESCRIPTOR { public uint Offset; public uint Length; public int Status; }

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_GetAssociatedInterface(IntPtr h, byte index, out IntPtr assoc);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_SetCurrentAlternateSetting(IntPtr h, byte alt);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_GetCurrentAlternateSetting(IntPtr h, out byte alt);
    [StructLayout(LayoutKind.Sequential)]
    public struct WINUSB_PIPE_INFORMATION { public int PipeType; public byte PipeId; public ushort MaximumPacketSize; public byte Interval; }
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_QueryPipe(IntPtr h, byte alt, byte index, out WINUSB_PIPE_INFORMATION info);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_RegisterIsochBuffer(IntPtr h, byte pipe, IntPtr buf, uint len, out IntPtr bufHandle);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_UnregisterIsochBuffer(IntPtr bufHandle);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_ReadIsochPipeAsap(IntPtr bufHandle, uint offset, uint len, bool cont, uint packets, USBD_ISO_PACKET_DESCRIPTOR* desc, NativeOverlapped* ov);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_WriteIsochPipeAsap(IntPtr bufHandle, uint offset, uint len, bool cont, NativeOverlapped* ov);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_WriteIsochPipe(IntPtr bufHandle, uint offset, uint len, ref uint frameNumber, NativeOverlapped* ov);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_GetCurrentFrameNumber(IntPtr h, out uint frame, out long timestamp);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_GetOverlappedResult(IntPtr h, NativeOverlapped* ov, out uint bytes, bool wait);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_AbortPipe(IntPtr h, byte pipe);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_ResetPipe(IntPtr h, byte pipe);
    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_ReadPipe(IntPtr h, byte pipe, byte[] buf, uint len, out uint done, IntPtr ov);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateEventW(IntPtr sa, bool manual, bool initial, string? name);
    [DllImport("kernel32.dll")] public static extern bool ResetEvent(IntPtr h);
    [DllImport("kernel32.dll")] public static extern bool SetEvent(IntPtr h);
    [StructLayout(LayoutKind.Sequential)]
    public struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateEventW")]
    public static extern IntPtr CreateEventW(ref SECURITY_ATTRIBUTES sa, bool manual, bool initial, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateFileMappingW(IntPtr file, ref SECURITY_ATTRIBUTES sa, uint protect, uint sizeHigh, uint sizeLow, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr MapViewOfFile(IntPtr map, uint access, uint offHigh, uint offLow, nuint bytes);
    [DllImport("kernel32.dll")] public static extern bool UnmapViewOfFile(IntPtr view);
    [DllImport("kernel32.dll")] public static extern IntPtr LocalFree(IntPtr h);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr sd, IntPtr size);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);
    [DllImport("avrt.dll", SetLastError = true)] public static extern bool AvSetMmThreadPriority(IntPtr h, int priority);
    [DllImport("avrt.dll")] public static extern bool AvRevertMmThreadCharacteristics(IntPtr h);
}
