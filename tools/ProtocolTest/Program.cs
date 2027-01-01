// Compares what StateCompiler would write with what the original iD 4.4.2 was seen to write
// (docs/protocol.md). Needs no card and sends nothing over USB.
using ID14.Core;

int failed = 0;
var all = new HashSet<string> { Cap.SampleRate, Cap.Clock, Cap.Boost, Cap.TalkbackSource, Cap.MonoMode, Cap.DimLevel,
    Cap.Routing, Cap.Phones, Cap.OpticalFormat, Cap.IdButton };

void Check(string what, byte entity, byte selector, byte channel, string hex, Action<MixerState> set)
{
    var s = new MixerState();
    set(s);
    var regs = StateCompiler.Compile(s, all);
    string got = regs.TryGetValue(new RegKey(entity, selector, channel), out var v) ? Convert.ToHexString(v) : "nothing";
    bool ok = got == hex;
    if (!ok) failed++;
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}{(ok ? "" : $": expected {hex}, got {got}")}");
}

Check("+10 dB on", 0x0b, 0x0b, 1, "000A", s => s.Inputs[4].Boost = true);
Check("+10 dB off", 0x0b, 0x0b, 1, "0000", s => { });
Check("phase, Mic 1", 0x0b, 0x0d, 1, "01", s => s.Inputs[4].Phase = true);
Check("cue solo on", 0x36, 0x15, 0, "01", s => s.CueSolo = true);
Check("cue solo leaves the router alone", 0x33, 0x06, 0, "14", s => s.CueSolo = true);
Check("speaker cut", 0x36, 0x04, 0, "01", s => s.Monitor.SpeakerMute = true);
Check("headphone mute L", 0x0a, 0x01, 3, "01", s => s.Monitor.PhonesMute = true);
Check("headphone mute R", 0x0a, 0x01, 4, "01", s => s.Monitor.PhonesMute = true);
Check("headphone mute off", 0x0a, 0x01, 3, "00", s => { });
foreach (byte ch in new byte[] { 3, 4 })
{
    Check($"headphone level -58 dB, channel {ch}", 0x0a, 0x02, ch, "00C6", s => s.Monitor.PhonesDb = -58);
    Check($"headphone level -126 dB, channel {ch}", 0x0a, 0x02, ch, "0082", s => s.Monitor.PhonesDb = -126);
    Check($"headphone knob all the way down, channel {ch}", 0x0a, 0x02, ch, "0080", s => s.Monitor.PhonesDb = Protocol.OffDb);
}
Check("speaker level -72 dB", 0x36, 0x12, 0, "00B8", s => s.Monitor.SpeakerDb = -72);
Check("speaker knob all the way down", 0x36, 0x12, 0, "0080", s => s.Monitor.SpeakerDb = Protocol.OffDb);
Check("speakers main L", 0x33, 0x06, 0, "14", s => { });
Check("speakers main R", 0x33, 0x06, 1, "15", s => { });
Check("speakers cue L", 0x33, 0x06, 0, "10", s => s.Speakers = OutputSource.CueMix);
Check("speakers cue R", 0x33, 0x06, 1, "11", s => s.Speakers = OutputSource.CueMix);
Check("headphones main L", 0x33, 0x06, 2, "18", s => { });
Check("headphones main R", 0x33, 0x06, 3, "19", s => { });
Check("headphones cue L", 0x33, 0x06, 2, "10", s => s.Headphones = OutputSource.CueMix);
Check("headphones cue R", 0x33, 0x06, 3, "11", s => s.Headphones = OutputSource.CueMix);
Check("mono mode left", 0x36, 0x01, 0, "01", s => s.Monitor.MonoMode = MonoMode.LeftSpeaker);
Check("mono mode right", 0x36, 0x01, 0, "02", s => s.Monitor.MonoMode = MonoMode.RightSpeaker);
Check("mono mode centre", 0x36, 0x01, 0, "00", s => { });
Check("iD button scroll", 0x36, 0x10, 0, "FFFF", s => s.Monitor.IdButton = IdButtonMode.ScrollControl);
Check("iD button mono", 0x36, 0x10, 0, "0000", s => s.Monitor.IdButton = IdButtonMode.Mono);
Check("iD button mono + polarity", 0x36, 0x10, 0, "0300", s => s.Monitor.IdButton = IdButtonMode.MonoPolarity);
Check("iD button dim", 0x36, 0x10, 0, "0500", s => s.Monitor.IdButton = IdButtonMode.Dim);
Check("iD button talkback", 0x36, 0x10, 0, "0700", s => s.Monitor.IdButton = IdButtonMode.Talkback);
Check("optical ADAT", 0x01, 0x00, 0, "00000000", s => s.System.Optical = OpticalFormat.Adat);
Check("optical S/PDIF", 0x01, 0x00, 0, "01000000", s => s.System.Optical = OpticalFormat.Spdif);
Check("talkback source Mic 1", 0x36, 0x08, 0, "04", s => s.Monitor.TalkbackInput = 4);
Check("talkback source Mic 2", 0x36, 0x08, 0, "05", s => s.Monitor.TalkbackInput = 5);
Check("talkback source Digi 1", 0x36, 0x08, 0, "06", s => s.Monitor.TalkbackInput = 6);
Check("talkback source none", 0x36, 0x08, 0, "FF", s => { });
Check("dim level -14.5 dB", 0x36, 0x06, 0, "80F1", s => s.Monitor.DimLevelDb = -14.5);
Check("dim level -23 dB", 0x36, 0x06, 0, "00E9", s => s.Monitor.DimLevelDb = -23);
Check("fader -1 dB, centred: L", 0x3c, 0x01, 0, "FBF8", s => s.Inputs[4].Main.FaderDb = -1);
Check("sample rate 96 kHz", 0x29, 0x01, 0, "00770100", s => s.System.SampleRate = 96000);
Check("sample rate 48 kHz", 0x29, 0x01, 0, "80BB0000", s => { });
Check("clock internal", 0x28, 0x01, 0, "01", s => { });

// external talkback: DAW 4 leaves the main mix and goes to both cue sides at -6 dB, only while talkback is on
void External(string what, int input, int output, string hex, bool on) =>
    Check("external talkback " + what, 0x3c, 0x01, (byte)(Protocol.HwMixerInput(input) * Protocol.MixerOutputs + output), hex, s =>
    {
        s.Monitor.TalkbackInput = Protocol.ExternalTalkback; s.Monitor.Talkback = on;
        s.Inputs[2].Main.FaderDb = s.Inputs[3].Main.FaderDb = 0;      // linked pair, as in the default state
    });
Check("external talkback source", 0x36, 0x08, 0, "03", s => s.Monitor.TalkbackInput = Protocol.ExternalTalkback);
External("on: cue L", 3, 2, "FBF9", true);
External("on: cue R", 3, 3, "FBF9", true);
External("on: not in main R", 3, 1, "0080", true);
External("off: cue L silent", 3, 2, "0080", false);
External("leaves DAW 3 in main L", 2, 0, "0000", true);

// not captured: follows from the card's descriptors (pin 2 = S/PDIF, pin 3 = ADAT; router code = input index)
Check("clock S/PDIF [descriptor]", 0x28, 0x01, 0, "02", s => s.System.Clock = ClockSource.Optical);
Check("clock ADAT [descriptor]", 0x28, 0x01, 0, "03", s => { s.System.Clock = ClockSource.Optical; s.System.Optical = OpticalFormat.Adat; });
Check("headphones DAW L [descriptor]", 0x33, 0x06, 2, "02", s => s.Headphones = OutputSource.DawThru);

// settings saved by earlier versions: the format was never the user's choice, hard pans must survive
var old = new MixerState { Version = 2 };
old.System.Optical = OpticalFormat.Adat; old.Inputs[0].Main.Pan = -0.5;
var moved = MixerState.FromJson(old.ToJson());
bool migrated = moved.System.Optical == OpticalFormat.Spdif && moved.Inputs[0].Main.Pan == -0.5 && moved.Version == MixerState.CurrentVersion;
if (!migrated) failed++;
Console.WriteLine($"{(migrated ? "ok  " : "FAIL")} settings from 0.2.x are taken over");
moved.System.Optical = OpticalFormat.Adat;
bool kept = MixerState.FromJson(moved.ToJson()).System.Optical == OpticalFormat.Adat;
if (!kept) failed++;
Console.WriteLine($"{(kept ? "ok  " : "FAIL")} a chosen optical format is kept");

// recording into Windows
void Mono(string what, int channels, float[] input, float[] expected)
{
    RecordMix.ToMono(input, channels);
    bool ok = input.Zip(expected).All(p => Math.Abs(p.First - p.Second) < 1e-6);
    if (!ok) failed++;
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} mono mix: {what}{(ok ? "" : $": got {string.Join(" ", input)}")}");
}
Mono("Mic 1 alone keeps its level", 2, new[] { 0.5f, 0f, -0.25f, 0f }, new[] { 0.5f, 0.5f, -0.25f, -0.25f });
Mono("Mic 2 alone is on both sides", 2, new[] { 0f, 0.5f }, new[] { 0.5f, 0.5f });
Mono("both are summed", 2, new[] { 0.25f, 0.5f }, new[] { 0.75f, 0.75f });
Mono("the sum stays within full scale", 2, new[] { 0.9f, 0.9f, -0.9f, -0.9f }, new[] { 1f, 1f, -1f, -1f });
Mono("other channels are untouched", 4, new[] { 0.1f, 0.2f, 0.3f, 0.4f, 0f, 0f, 0.5f, 0.6f }, new[] { 0.3f, 0.3f, 0.3f, 0.4f, 0f, 0f, 0.5f, 0.6f });
Mono("a one-channel cable is left alone", 1, new[] { 0.1f, 0.2f }, new[] { 0.1f, 0.2f });
var recording = new MixerState(); recording.System.Record = RecordMode.Mono;
bool recOk = new MixerState().System.Record == RecordMode.Stereo
    && MixerState.FromJson(recording.ToJson()).System.Record == RecordMode.Mono
    && new MixerState().WithSystem(recording.System).System.Record == RecordMode.Mono;   // loading a preset keeps it
if (!recOk) failed++;
Console.WriteLine($"{(recOk ? "ok  " : "FAIL")} recording mode: stereo by default, saved, kept when a preset is loaded");

Console.WriteLine(failed == 0 ? "all passed" : $"{failed} failed");
return failed == 0 ? 0 : 1;
