namespace ID14.Core;

/// <summary>
/// Audient iD14 (MkI, USB 2708:0002) control protocol.
/// Entity ids come from the device's own AudioControl descriptors:
///   0x01  input terminal: optical format, selector 0x00 (4 bytes: 0 = ADAT, 1 = S/PDIF)
///   0x0a  feature unit 10: outputs; channels 3/4 = headphones, selector 0x01 = mute, 0x02 = level
///   0x0b  feature unit 11: physical inputs (10 ch), selector 0x0d = phase invert, 0x0b = +10 dB boost
///   0x0c  feature unit 12: mixer bus masters (4 ch: Main L/R, Cue L/R), selector 0x02 = volume
///   0x33  extension unit 51: output router (4 outputs), selector 0x06, 1 byte source code
///   0x36  extension unit 54: monitor section (volume, dim, mono, polarity, cut, talkback, cue solo, iD button)
///   0x3c  mixer unit 60: 14 inputs x 4 outputs crosspoint matrix, selector 0x01
///   0x28  clock selector (pin 1 = internal 0x29, pins 2/3 = optical 0x2a / 0x2b)
///   0x29  internal clock source, selector 0x01 = sample rate (4 bytes, Hz)
/// Requests are standard UAC2 class requests (SET_CUR 0x01 / GET_CUR / GET_RANGE 0x02 /
/// GET_MEM 0x03) addressed to the entity on the AudioControl interface (0), which our WinUSB
/// binding of the audio function owns.
/// </summary>
public static class Protocol
{
    public const byte EntInputTerminal = 0x01, EntOutputs = 0x0a, EntInputs = 0x0b, EntBusMaster = 0x0c, EntRouter = 0x33, EntMonitor = 0x36, EntMixer = 0x3c,
        EntClockSelector = 0x28, EntClockInternal = 0x29;
    // feature unit selectors (UAC2)
    public const byte FuMute = 0x01, FuVolume = 0x02, FuInputGain = 0x0b, FuPhase = 0x0d;
    public const byte SET_CUR = 0x01, GET_RANGE = 0x02, GET_MEM = 0x03;
    public const byte RT_SET = 0x21, RT_GET = 0xA1;

    // monitor section selectors (entity 0x36)
    public const byte MonMono = 0x00, MonMonoMode = 0x01, MonPolarity = 0x03, MonCut = 0x04, MonDim = 0x05,
        MonDimLevel = 0x06, MonTalkback = 0x07, MonTalkbackSource = 0x08, MonIdButton = 0x10, MonVolume = 0x12, MonCueSolo = 0x15;

    /// <summary>Talkback source value for "none"; otherwise it is the router code of the input.</summary>
    public const byte TalkbackNone = 0xff;
    /// <summary>Mixer input (DAW 4) into which an external talkback microphone is played.</summary>
    public const int ExternalTalkback = 3;
    /// <summary>Output unit channels of the headphones.</summary>
    public const byte PhonesL = 3, PhonesR = 4;

    /// <summary>The iD button is told which monitor switch to toggle, by selector number; 0xffff = scroll control.</summary>
    public static byte[] IdButtonValue(IdButtonMode m) => m switch
    {
        IdButtonMode.Mono => new byte[] { MonMono, 0 },
        IdButtonMode.MonoPolarity => new byte[] { MonPolarity, 0 },
        IdButtonMode.Dim => new byte[] { MonDim, 0 },
        IdButtonMode.Talkback => new byte[] { MonTalkback, 0 },
        _ => new byte[] { 0xff, 0xff },
    };

    public const int MixerInputs = 14, MixerOutputs = 4, PhysicalInputs = 10, RouterOutputs = 4;

    /// <summary>
    /// The mixer unit's (and the meters') own input order: the 10 physical inputs first, then
    /// DAW 1-4. The model lists DAW 1-4 first (as the panel shows them), so it is mapped here.
    /// Confirmed on the hardware: system audio on DAW 1/2 shows up in meters 10/11.
    /// </summary>
    public static int HwMixerInput(int modelInput) => modelInput < 4 ? PhysicalInputs + modelInput : modelInput - 4;

    /// <summary>A level of "off" in dB: encodes to 0x8000, as the card reports a knob turned all the way down.</summary>
    public const double OffDb = -128;

    /// <summary>Encodes dB as the device's signed 8.8 fixed point; null / -inf = 0x8000 (mute).</summary>
    public static short DbToRaw(double? db)
    {
        if (db is null || double.IsNegativeInfinity(db.Value) || db <= -127.9) return short.MinValue;
        return (short)Math.Round(Math.Clamp(db.Value, -127.9, 127.9) * 256.0);
    }

    public static double? RawToDb(short raw) => raw == short.MinValue ? null : raw / 256.0;

    public static byte[] Le16(short v) => new[] { (byte)(v & 0xff), (byte)((v >> 8) & 0xff) };
}

/// <summary>Typed requests on top of a WinUSB handle.</summary>
public sealed class ID14Device : IDisposable
{
    readonly WinUsbDevice _usb;
    public ID14Device(WinUsbDevice usb) { _usb = usb; }
    public string Path => _usb.DevicePath;
    /// <summary>The underlying WinUSB device (for the audio streaming interfaces).</summary>
    public WinUsbDevice Usb => _usb;

    ushort Index(byte entity) => (ushort)((entity << 8) | _usb.InterfaceNumber);

    public void Set(byte entity, byte selector, byte channel, byte[] data)
        => _usb.Control(Protocol.RT_SET, Protocol.SET_CUR, (ushort)((selector << 8) | channel), Index(entity), data, data.Length);

    public byte[]? Get(byte entity, byte selector, byte channel, int len, byte request = Protocol.SET_CUR)
    {
        var b = new byte[len];
        try
        {
            int n = _usb.Control(Protocol.RT_GET, request, (ushort)((selector << 8) | channel), Index(entity), b, len);
            return n == len ? b : b[..n];
        }
        catch (UsbTransferException e) when (!e.DeviceGone) { return null; }
    }

    public void SetLevel(byte entity, byte selector, byte channel, double? db)
        => Set(entity, selector, channel, Protocol.Le16(Protocol.DbToRaw(db)));

    public void SetByte(byte entity, byte selector, byte channel, byte v) => Set(entity, selector, channel, new[] { v });

    public double? GetLevel(byte entity, byte selector, byte channel, out bool ok)
    {
        var b = Get(entity, selector, channel, 2);
        ok = b is { Length: 2 };
        return ok ? Protocol.RawToDb((short)(b![0] | (b[1] << 8))) : null;
    }

    public int? GetByte(byte entity, byte selector, byte channel)
    {
        var b = Get(entity, selector, channel, 1);
        return b is { Length: 1 } ? b[0] : null;
    }

    /// <summary>UAC2 GET_RANGE for a 2-byte control: first sub-range (min, max, res), or null.</summary>
    public (short min, short max, short res)? GetRange16(byte entity, byte selector, byte channel)
    {
        var b = Get(entity, selector, channel, 8, Protocol.GET_RANGE);
        if (b is not { Length: 8 } || (b[0] | (b[1] << 8)) < 1) return null;
        return ((short)(b[2] | (b[3] << 8)), (short)(b[4] | (b[5] << 8)), (short)(b[6] | (b[7] << 8)));
    }

    public int? GetInt32(byte entity, byte selector, byte channel)
    {
        var b = Get(entity, selector, channel, 4);
        return b is { Length: 4 } ? BitConverter.ToInt32(b) : null;
    }

    /// <summary>Firmware version from the device descriptor's bcdDevice, e.g. "1.11".</summary>
    public string? Firmware => _usb.BcdDevice is ushort v ? $"{v >> 8:X}.{v & 0xff:X2}" : null;

    public void SetCell(int input, int output, double? db)
        => SetLevel(Protocol.EntMixer, 0x01, (byte)(input * Protocol.MixerOutputs + output), db);

    /// <summary>Raw meter block (GET_MEM on the mixer). Null if the firmware does not answer.</summary>
    public byte[]? ReadMeters(int len = 64) => Get(Protocol.EntMixer, 0, 0, len, Protocol.GET_MEM);

    public void Dispose() => _usb.Dispose();
}
