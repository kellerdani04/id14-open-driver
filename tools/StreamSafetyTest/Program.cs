// Checks, without a card, the rules that keep USB playback from crashing Windows (see FullFramePacer)
// and setup's choice of driver packages to remove. Exit code 0 = all passed.
using ID14.Core;
using ID14.Setup;

int failed = 0;
void Check(string what, bool ok, string detail = "")
{
    if (!ok) failed++;
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}{(detail == "" ? "" : $" ({detail})")}");
}

const int Mps = 208, FrameBytes = UsbPlayback.Channels * 4, N = UsbPlayback.FramesPerTransfer;
int[] rates = { 44100, 48000, 88200, 96000 };

Check("a transfer fills eight packets exactly", N * FrameBytes == 8 * Mps, $"{N} audio frames, {N * FrameBytes} bytes");
foreach (int r in rates)
    Check($"{r} Hz never filled a frame when one went out every millisecond (the old way)", r / 1000.0 * FrameBytes < 8 * Mps, $"{Math.Ceiling(r / 1000.0 * FrameBytes / Mps)} of 8 packets");

// the API leaves no way to send a partly filled frame
var send = typeof(IsochPipe).GetMethod(nameof(IsochPipe.SubmitAtFrame))!;
Check("SubmitAtFrame takes no length", send.GetParameters().Select(p => p.Name).SequenceEqual(new[] { "slot", "frame" }));
Check("the unscheduled write is not declared", typeof(Native).GetMethod("WinUsb_WriteIsochPipeAsap") == null);

foreach (int rate in rates)
foreach (double ppm in new[] { -10000.0, -100, 0, 100, 10000 })
{
    double perMs = rate / 1000.0 * (1 + ppm / 1e6);
    var pacer = new FullFramePacer(N);
    int slots = UsbPlayback.SlotsFor(rate);
    var flying = new Queue<uint>();
    uint now = uint.MaxValue - 5000, first = 0, last = 0;     // crosses the wrap of the frame counter
    long sent = 0; bool order = true, lead = true; int lates = 0, minGap = int.MaxValue, maxGap = 0;
    for (int i = 0; i < 200_000; i++)
    {
        if (flying.Count == slots) { uint done = flying.Dequeue(); if ((int)(done + 1 - now) > 0) now = done + 1; }
        uint f = pacer.Next(now, perMs, out bool late);
        if (late) lates++;
        if (sent > 0) { int gap = (int)(f - last); order &= gap >= 1; minGap = Math.Min(minGap, gap); maxGap = Math.Max(maxGap, gap); } else first = f;
        lead &= (int)(f - now) >= FullFramePacer.MinLead;
        last = f; sent++; flying.Enqueue(f);
    }
    double got = (sent - 1) * (double)N / (last - first);
    bool rateOk = Math.Abs(got / perMs - 1) < 1e-5;
    if (ppm == 0 || !(order && lead && rateOk && lates == 0))
        Check($"{rate} Hz {ppm:+0;-0;0} ppm: rate, order and lead", order && lead && rateOk && lates == 0, $"{got * 1000:F1} Hz, a transfer every {minGap}-{maxGap} ms, {slots} in flight, {lates} late");
}

// the playback thread is held up at random, for up to 200 ms
foreach (int rate in rates)
{
    var rnd = new Random(14);
    var pacer = new FullFramePacer(N);
    uint now = 1000, last = 0; bool ok = true, any = false; int lates = 0;
    for (int i = 0; i < 100_000; i++)
    {
        now += (uint)(rnd.Next(50) == 0 ? rnd.Next(200) : rnd.Next(3));
        uint f = pacer.Next(now, rate / 1000.0, out bool late);
        if (late) lates++;
        ok &= (int)(f - now) >= FullFramePacer.MinLead && (!any || (int)(f - last) >= 1);
        any = true; last = f;
    }
    Check($"{rate} Hz with hold-ups: nothing is scheduled late or twice", ok && lates > 0, $"{lates} skips");
}

var fresh = new FullFramePacer(N);
fresh.Next(100, 48, out bool firstLate);
Check("the first transfer does not count as late", !firstLate);
bool refused = false; try { fresh.Next(100, 105, out _); } catch (ArgumentOutOfRangeException) { refused = true; }
Check("a rate above one transfer per millisecond is refused", refused && !FullFramePacer.Fits(176.4, N) && rates.All(r => FullFramePacer.Fits(r / 1000.0, N)));
foreach (int rate in rates)
{
    double ms = UsbPlayback.LatencyFrames(rate) * 1000.0 / rate;
    Check($"{rate} Hz: 16 to 19 ms in flight", ms is >= 16 and < 19, $"{ms:F1} ms");
}

// setup: removing old driver packages (0.3.0 removed the one it had just added when the card was unplugged)
const string en = "Microsoft PnP Utility\n\nAdding driver package:  id14.inf\nDriver package added successfully.\nPublished Name:         oem1.inf\n\nTotal driver packages:  1\n";
const string hu = "Illesztőcsomag hozzáadása:  id14.inf\nKözzétett név:         OEM12.inf\n";
Check("the published name is found in any language", PublishedDriver.NameFrom(en) == "oem1.inf" && PublishedDriver.NameFrom(hu) == "oem12.inf");
Check("no name or several names: unknown", PublishedDriver.NameFrom("id14.inf") == null && PublishedDriver.NameFrom("oem1.inf oem2.inf") == null);
Check("the package just added stays", PublishedDriver.Outdated(new[] { "oem1.inf" }, "oem1.inf").Count == 0);
Check("older copies go, similar names are not mixed up", PublishedDriver.Outdated(new[] { "oem1.inf", "OEM12.inf", "oem112.inf" }, "oem12.inf").SequenceEqual(new[] { "oem1.inf", "oem112.inf" }));
Check("unknown published name: nothing is removed", PublishedDriver.Outdated(new[] { "oem1.inf" }, null).Count == 0);

Console.WriteLine(failed == 0 ? "all passed" : $"{failed} failed");
return failed == 0 ? 0 : 1;
