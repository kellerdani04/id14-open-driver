using System.Buffers.Binary;

namespace ID14.Core;

public readonly record struct RegKey(byte Entity, byte Selector, byte Channel);

/// <summary>
/// Turns the mixer model into the device's register values. The controller writes only
/// registers whose value changed since the last successful write, and everything after a
/// (re)connect, because the firmware does not reliably keep or report its state.
/// Controls that the connected firmware may not have are only emitted when their capability
/// was discovered (see <see cref="Cap"/>).
/// </summary>
public static class StateCompiler
{
    public static readonly RegKey SampleRateKey = new(Protocol.EntClockInternal, 0x01, 0);
    public static readonly RegKey ClockSelectorKey = new(Protocol.EntClockSelector, 0x01, 0);

    /// <summary>
    /// Router source code for a physical output (0..3 = speaker L/R, phones L/R).
    /// The router's inputs are its descriptor's source pins concatenated:
    /// USB playback (4) | physical inputs (10) | mixer bus masters (4) | monitor section (6) | unit 55 (2).
    /// </summary>
    public static byte RouteCode(OutputSource src, int output) => src switch
    {
        OutputSource.DawThru => (byte)output,                      // playback channel n, unprocessed
        OutputSource.CueMix => (byte)(RouterCodes.Cue + (output & 1)),
        _ => (byte)(RouterCodes.Main + (output & 1)),
    };

    public static Dictionary<RegKey, byte[]> Compile(MixerState s, ISet<string> caps, DeviceLimits? limits = null)
    {
        limits ??= new DeviceLimits();
        var r = new Dictionary<RegKey, byte[]>();
        void Level(byte e, byte sel, int ch, double? db) => r[new RegKey(e, sel, (byte)ch)] = Protocol.Le16(Protocol.DbToRaw(db));
        void Byte(byte e, byte sel, int ch, byte v) => r[new RegKey(e, sel, (byte)ch)] = new[] { v };
        static byte B(bool b) => (byte)(b ? 1 : 0);

        // ---- mixer matrix: 14 inputs x (Main L, Main R, Cue L, Cue R)
        bool anySolo = Enumerable.Range(0, Protocol.MixerInputs).Any(i => s.Owner(i).Main.Solo);
        for (int i = 0; i < Protocol.MixerInputs; i++)
        {
            var own = s.Inputs[i];
            var ctl = s.Owner(i);                  // level / cut / solo of the strip
            bool talkback = s.IsTalkback(i);
            int cell = Protocol.HwMixerInput(i) * Protocol.MixerOutputs;

            // main mix: level, cut and solo from the strip, pan per side
            bool mainSilent = talkback || ctl.Main.Mute || (anySolo && !ctl.Main.Solo) || ctl.Main.FaderDb <= MixerState.MinDb;
            var (ml, mr) = mainSilent ? ((double?)null, (double?)null) : Pan(ctl.Main.FaderDb, own.Main.Pan);
            Level(Protocol.EntMixer, 0x01, cell + 0, ml);
            Level(Protocol.EntMixer, 0x01, cell + 1, mr);

            // cue mix: send level and pan; a talkback channel only speaks while talkback is pressed
            bool cueSilent = ctl.Cue.FaderDb <= MixerState.MinDb || (talkback && !s.Monitor.Talkback);
            var (cl, cr) = cueSilent ? ((double?)null, (double?)null) : Pan(ctl.Cue.FaderDb, own.Cue.Pan);
            Level(Protocol.EntMixer, 0x01, cell + 2, cl);
            Level(Protocol.EntMixer, 0x01, cell + 3, cr);
        }

        // ---- input feature unit: phase invert (all physical inputs) and +10 dB boost (analogue)
        for (int i = 4; i < Protocol.MixerInputs; i++)
        {
            if (MixerState.IsOptical(i) && !caps.Contains(Cap.OpticalPhase)) continue;
            Byte(Protocol.EntInputs, Protocol.FuPhase, MixerState.PhysicalChannel(i), B(s.Owner(i).Phase));
        }
        if (caps.Contains(Cap.Boost))
            for (int i = 4; i <= 5; i++)
                r[new RegKey(Protocol.EntInputs, Protocol.FuInputGain, (byte)MixerState.PhysicalChannel(i))] =
                    Protocol.Le16(s.Owner(i).Boost ? limits.BoostRaw : limits.NoBoostRaw);

        // ---- bus masters: channels 1/2 main, 3/4 cue
        Level(Protocol.EntBusMaster, 0x02, 1, s.MainMasterDb);
        Level(Protocol.EntBusMaster, 0x02, 2, s.MainMasterDb);
        Level(Protocol.EntBusMaster, 0x02, 3, s.CueMasterDb);
        Level(Protocol.EntBusMaster, 0x02, 4, s.CueMasterDb);

        // ---- monitor section
        var m = s.Monitor;
        Level(Protocol.EntMonitor, Protocol.MonVolume, 0, m.SpeakerDb);
        Byte(Protocol.EntMonitor, Protocol.MonCut, 0, B(m.SpeakerMute));
        Byte(Protocol.EntMonitor, Protocol.MonDim, 0, B(m.Dim));
        if (caps.Contains(Cap.DimLevel)) Level(Protocol.EntMonitor, Protocol.MonDimLevel, 0, m.DimLevelDb);
        Byte(Protocol.EntMonitor, Protocol.MonMono, 0, B(m.Mono || m.Polarity));
        Byte(Protocol.EntMonitor, Protocol.MonPolarity, 0, B(m.Polarity));
        if (caps.Contains(Cap.MonoMode)) Byte(Protocol.EntMonitor, Protocol.MonMonoMode, 0, (byte)m.MonoMode);
        bool tbAvailable = m.TalkbackInput is int;
        Byte(Protocol.EntMonitor, Protocol.MonTalkback, 0, B(m.Talkback && tbAvailable));
        if (caps.Contains(Cap.TalkbackSource) && m.TalkbackInput is int tbIn)
            Byte(Protocol.EntMonitor, Protocol.MonTalkbackSource, 0, (byte)tbIn);   // router input code == mixer input index

        // ---- clock and sample rate
        if (caps.Contains(Cap.Clock))
            Byte(Protocol.EntClockSelector, 0x01, 0, (byte)(s.System.Clock == ClockSource.Internal ? 1 : 2));
        if (caps.Contains(Cap.SampleRate))
        {
            var b = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(b, s.System.SampleRate);
            r[SampleRateKey] = b;
        }

        // ---- output routing (speakers 1/2, phones 3/4); cue solo auditions the cue on the speakers
        if (caps.Contains(Cap.Routing))
        {
            var spk = s.CueSolo ? OutputSource.CueMix : s.Speakers;
            for (int o = 0; o < 2; o++) Byte(Protocol.EntRouter, 0x06, o, RouteCode(spk, o));
            for (int o = 2; o < 4; o++) Byte(Protocol.EntRouter, 0x06, o, RouteCode(s.Headphones, o));
        }
        return r;
    }

    /// <summary>-3 dB equal-power pan law; a hard-panned channel stays at unity on its side.</summary>
    static (double?, double?) Pan(double faderDb, double pan)
    {
        double a = (Math.Clamp(pan, -1, 1) + 1) * Math.PI / 4;
        return (Gain(faderDb, Math.Cos(a)), Gain(faderDb, Math.Sin(a)));
    }

    static double Lin2Db(double g) => g <= 1e-6 ? double.NegativeInfinity : 20 * Math.Log10(g);
    static double? Gain(double faderDb, double lin)
    {
        double d = Lin2Db(lin);
        return double.IsNegativeInfinity(d) || faderDb + d <= MixerState.MinDb ? null : faderDb + d;
    }
}

/// <summary>Per-device values read at connect time (e.g. the input gain range for the boost).</summary>
public sealed class DeviceLimits
{
    public short NoBoostRaw { get; set; } = 0;
    public short BoostRaw { get; set; } = 10 * 256;
}

/// <summary>
/// Router codes for the iD14 MkI. Derived from the router's descriptor (see <see cref="StateCompiler.RouteCode"/>):
/// 0x0e/0x0f = main bus raw, 0x10/0x11 = cue bus (after the cue master), 0x12..0x17 = monitor section
/// outputs. Which monitor channel pair is the monitored main mix is not verified on hardware, so
/// routing stays disabled (<see cref="Cap.Routing"/> is never reported) until it is.
/// </summary>
public static class RouterCodes
{
    public static byte Main = 0x14;
    public static byte Cue = 0x10;
    public static bool Verified = false;
}
