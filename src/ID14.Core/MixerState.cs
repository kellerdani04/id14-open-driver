using System.Text.Json;
using System.Text.Json.Serialization;

namespace ID14.Core;

/// <summary>What a physical output pair plays (iD mixer "Routing Matrix").</summary>
public enum OutputSource { MainMix = 0, CueMix = 1, DawThru = 2 }

/// <summary>Function of the front-panel iD button.</summary>
public enum IdButtonMode { ScrollControl = 0, Mono = 1, MonoPolarity = 2, Dim = 3, Talkback = 4 }

/// <summary>How MONO sums the monitor: one loudspeaker, or a phantom centre across both.</summary>
public enum MonoMode { PhantomCentre = 0, LeftSpeaker = 1, RightSpeaker = 2 }

public enum ClockSource { Internal = 0, Optical = 1 }
public enum OpticalFormat { Adat = 0, Spdif = 1 }

public sealed class MixSend
{
    /// <summary>Send level in dB; at or below <see cref="MixerState.MinDb"/> means off.</summary>
    public double FaderDb { get; set; } = 0;
    /// <summary>-1 (L) .. +1 (R). Each side of a linked pair keeps its own pan, as in the iD mixer.</summary>
    public double Pan { get; set; }
    /// <summary>CUT (main mix only).</summary>
    public bool Mute { get; set; }
    /// <summary>SOLO (main mix only).</summary>
    public bool Solo { get; set; }
    public MixSend Clone() => (MixSend)MemberwiseClone();
}

public sealed class InputChannel
{
    /// <summary>Console-tape label, up to 8 characters.</summary>
    public string Name { get; set; } = "";
    public bool Phase { get; set; }               // physical inputs only
    public bool Boost { get; set; }               // +10 dB gain boost, analogue inputs only
    public MixSend Main { get; set; } = new();
    public MixSend Cue { get; set; } = new();
}

public sealed class MonitorState
{
    public double SpeakerDb { get; set; } = -20;
    public bool SpeakerMute { get; set; }
    public double PhonesDb { get; set; } = -20;
    public bool PhonesMute { get; set; }
    public bool Dim { get; set; }
    public double DimLevelDb { get; set; } = -15;
    public bool Mono { get; set; }
    /// <summary>Mono + polarity (L-R): turning it on also turns mono on, as on the original.</summary>
    public bool Polarity { get; set; }
    public MonoMode MonoMode { get; set; } = MonoMode.PhantomCentre;
    public bool Talkback { get; set; }
    /// <summary>Mixer input used for talkback (4 = Mic 1 .. 13 = Optical 8, 3 = a Windows microphone played into DAW 4), null = none.</summary>
    public int? TalkbackInput { get; set; }
    public IdButtonMode IdButton { get; set; } = IdButtonMode.ScrollControl;
}

public sealed class SystemSettings
{
    public int SampleRate { get; set; } = 48000;
    public ClockSource Clock { get; set; } = ClockSource.Internal;
    public OpticalFormat Optical { get; set; } = OpticalFormat.Spdif;
    /// <summary>Mic 1 / Mic 2 in ordinary recording apps: left / right, or mixed onto both sides.</summary>
    public RecordMode Record { get; set; } = RecordMode.Stereo;
    /// <summary>Windows recording device for external talkback: endpoint ID, and its name for display.</summary>
    public string? TalkbackMicId { get; set; }
    public string? TalkbackMicName { get; set; }
    public static readonly int[] Rates = { 44100, 48000, 88200, 96000 };
}

/// <summary>Which channel groups the mixer window shows (Ctrl+1/2/3).</summary>
public sealed class ViewSettings
{
    public bool Analogue { get; set; } = true;
    public bool Optical { get; set; } = false;
    public bool Daw { get; set; } = true;
}

public sealed class MixerState
{
    public const double MinDb = -96, MaxDb = 6;
    public const int CurrentVersion = 3;

    public int Version { get; set; } = CurrentVersion;
    /// <summary>
    /// The 14 mixer inputs in the device's own order: 0..3 DAW 1-4, 4..5 Mic 1-2, 6..13 Optical 1-8.
    /// </summary>
    public List<InputChannel> Inputs { get; set; } = DefaultInputs();
    /// <summary>Stereo-linked pairs, by the index of the pair's left (even-offset) input.</summary>
    public HashSet<int> Linked { get; set; } = new() { 0, 2 };
    public ViewSettings View { get; set; } = new();
    /// <summary>Main mix bus master (not shown on the original; kept at unity).</summary>
    public double MainMasterDb { get; set; } = 0;
    public double CueMasterDb { get; set; } = 0;
    /// <summary>Audition the cue mix on the speakers.</summary>
    public bool CueSolo { get; set; }
    public MonitorState Monitor { get; set; } = new();
    public OutputSource Speakers { get; set; } = OutputSource.MainMix;
    public OutputSource Headphones { get; set; } = OutputSource.MainMix;
    public SystemSettings System { get; set; } = new();

    public static readonly int[] PairStarts = { 0, 2, 4, 6, 8, 10, 12 };

    static List<InputChannel> DefaultInputs()
    {
        var l = new List<InputChannel>();
        // DAW returns: 1+2 and 3+4 are stereo pairs, hard left / hard right
        for (int i = 0; i < 4; i++)
        {
            double pan = i % 2 == 0 ? -1 : 1;
            l.Add(new() { Name = $"DAW {i + 1}", Main = new() { Pan = pan }, Cue = new() { Pan = pan } });
        }
        for (int i = 0; i < 2; i++) l.Add(new() { Name = $"MIC {i + 1}", Main = new() { FaderDb = MinDb }, Cue = new() { FaderDb = MinDb } });
        for (int i = 0; i < 8; i++) l.Add(new() { Name = $"OPT {i + 1}", Main = new() { FaderDb = MinDb }, Cue = new() { FaderDb = MinDb } });
        // DAW 3/4 are silent by default, as on the official mixer
        l[2].Main.FaderDb = l[3].Main.FaderDb = MinDb;
        l[2].Cue.FaderDb = l[3].Cue.FaderDb = MinDb;
        return l;
    }

    public static bool IsPhysical(int input) => input >= 4;
    public static bool IsAnalogue(int input) => input is 4 or 5;
    public static bool IsOptical(int input) => input >= 6;
    public static bool IsDaw(int input) => input < 4;
    /// <summary>Feature unit 11 channel (1-based) of a physical mixer input.</summary>
    public static int PhysicalChannel(int input) => input - 3;

    public int? PairOf(int input)
    {
        int start = input - (input % 2);
        return Linked.Contains(start) ? start : null;
    }

    /// <summary>The channel whose level / cut / solo controls a strip (the left one of a linked pair).</summary>
    public InputChannel Owner(int input) => Inputs[PairOf(input) ?? input];

    /// <summary>The external microphone takes DAW 4 alone: DAW 3 keeps playing even when the two are linked.</summary>
    public bool IsTalkback(int input) => Monitor.TalkbackInput == input
        || (Monitor.TalkbackInput is int t && t != Protocol.ExternalTalkback && PairOf(t) is int p && PairOf(input) == p);

    /// <summary>State without the device-wide settings, for presets.</summary>
    public MixerState WithSystem(SystemSettings sys)
    {
        var c = FromJson(ToJson());
        c.System = new SystemSettings { SampleRate = sys.SampleRate, Clock = sys.Clock, Optical = sys.Optical, Record = sys.Record,
            TalkbackMicId = sys.TalkbackMicId, TalkbackMicName = sys.TalkbackMicName };
        return c;
    }

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static MixerState FromJson(string s)
    {
        var st = JsonSerializer.Deserialize<MixerState>(s, Json) ?? new MixerState();
        if (st.Inputs.Count != Protocol.MixerInputs) st.Inputs = DefaultInputs();
        st.View ??= new(); st.Monitor ??= new(); st.System ??= new(); st.Linked ??= new();
        if (st.Version < 2)        {
            // v1 used one balance knob per linked pair: give each side its own hard pan again
            foreach (int p in st.Linked)
            {
                st.Inputs[p].Main.Pan = st.Inputs[p].Cue.Pan = -1;
                st.Inputs[p + 1].Main.Pan = st.Inputs[p + 1].Cue.Pan = 1;
            }
        }
        // before v3 the optical format could not be chosen, so the stored value was never the user's
        if (st.Version < 3) st.System.Optical = OpticalFormat.Spdif;
        st.Version = CurrentVersion;
        foreach (var c in st.Inputs) { c.Name = Clip(c.Name); c.Main ??= new(); c.Cue ??= new(); }
        if (!SystemSettings.Rates.Contains(st.System.SampleRate)) st.System.SampleRate = 48000;
        return st;
    }

    public static string Clip(string? name) => (name ?? "").Trim() is var n && n.Length > 8 ? n[..8] : (name ?? "").Trim();

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, ToJson());
        File.Move(tmp, path, true);
    }

    public static MixerState Load(string path)
    {
        try { return File.Exists(path) ? FromJson(File.ReadAllText(path)) : new MixerState(); }
        catch { return new MixerState(); }
    }
}
