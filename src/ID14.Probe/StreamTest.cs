using System.Buffers.Binary;
using ID14.Core;

static class StreamTest
{
    // iD14 MkI streaming layout (from its descriptors)
    const byte PlayIfIndex = 0, CapIfIndex = 1;   // associated-interface index: interface 1 and 2
    const byte PlayEp = 0x01, FbEp = 0x81, CapEp = 0x82;
    const int PlayCh = 4, CapCh = 10, Subslot = 4;
    const int PlayMps = 208, CapMps = 520;

    static void SetRate(WinUsbDevice d, int hz)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, hz);
        d.Control(0x21, 1, 0x0100, 0x2900, b, 4);
        var r = new byte[4];
        d.Control(0xA1, 1, 0x0100, 0x2900, r, 4);
        var v = new byte[1];
        d.Control(0xA1, 1, 0x0200, 0x2900, v, 1);
        Console.WriteLine($"rate set {hz}, reads back {BinaryPrimitives.ReadInt32LittleEndian(r)}, clock valid={v[0]}");
    }

    public static void Capture(WinUsbDevice d, int seconds)
    {
        SetRate(d, 48000);
        var cap = d.Associated(CapIfIndex);
        if (!Native.WinUsb_SetCurrentAlternateSetting(cap, 1)) throw new System.ComponentModel.Win32Exception();
        using var pipe = new IsochPipe(cap, CapEp, CapMps, 4, 4);
        for (int i = 0; i < pipe.Slots; i++) pipe.Submit(i);
        var peak = new int[CapCh];
        var sizes = new Dictionary<uint, int>();
        long frames = 0; int bad = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            int slot = pipe.WaitOldest(500, out _);
            var buf = pipe.SlotBuffer(slot);
            foreach (var p in pipe.SlotPackets(slot))
            {
                if (p.Status != 0) { bad++; continue; }
                sizes[p.Length] = sizes.GetValueOrDefault(p.Length) + 1;
                int n = (int)p.Length / (CapCh * Subslot);
                for (int f = 0; f < n; f++)
                    for (int c = 0; c < CapCh; c++)
                    {
                        int s = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice((int)p.Offset + (f * CapCh + c) * Subslot)) >> 8;
                        peak[c] = Math.Max(peak[c], Math.Abs(s));
                    }
                frames += n;
            }
            pipe.Submit(slot);
        }
        Console.WriteLine($"captured {frames} frames in {sw.Elapsed.TotalSeconds:F2}s = {frames / sw.Elapsed.TotalSeconds:F0} Hz, bad packets {bad}");
        Console.WriteLine("packet sizes: " + string.Join(", ", sizes.OrderBy(k => k.Key).Select(k => $"{k.Key}B x{k.Value}")));
        for (int c = 0; c < CapCh; c++) Console.WriteLine($"  in {c + 1,2}: peak {20 * Math.Log10(Math.Max(1, peak[c]) / 8388608.0),6:F1} dBFS");
        Native.WinUsb_SetCurrentAlternateSetting(cap, 0);
    }

    public static void Play(WinUsbDevice d, int seconds, double freq)
    {
        SetRate(d, 48000);
        var play = d.Associated(PlayIfIndex);
        if (!Native.WinUsb_SetCurrentAlternateSetting(play, 1)) throw new System.ComponentModel.Win32Exception();
        const int rate = 48000, perTransfer = UsbPlayback.FramesPerTransfer;
        int slots = UsbPlayback.SlotsFor(rate);
        IsochPipe.Require(play, 1, PlayEp, PlayMps, 1);
        using var pipe = new IsochPipe(play, PlayEp, PlayMps, 1, slots);   // one full 1 ms frame per transfer
        using var fb = new IsochPipe(play, FbEp, 4, 4, 4, packetsPerMs: 1);
        for (int i = 0; i < fb.Slots; i++) fb.Submit(i);
        double phase = 0, step = 2 * Math.PI * freq / rate, amp = 0.1 * 8388607;
        var pacer = new FullFramePacer(perTransfer);
        long sent = 0; int late = 0;
        void Fill(int slot)
        {
            var buf = pipe.SlotBuffer(slot);
            for (int f = 0; f < perTransfer; f++)
            {
                int v = (int)(Math.Sin(phase) * amp) << 8;
                phase += step;
                for (int c = 0; c < PlayCh; c++)
                    BinaryPrimitives.WriteInt32LittleEndian(buf.Slice((f * PlayCh + c) * Subslot), c < 2 ? v : 0);
            }
            sent += perTransfer;
        }
        void Send(int slot)
        {
            uint at = pacer.Next(pipe.CurrentFrame(), rate / 1000.0, out bool l);
            if (l) late++;
            pipe.SubmitAtFrame(slot, at);
        }
        for (int i = 0; i < slots; i++) Fill(i);
        for (int i = 0; i < slots; i++) Send(i);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int done = 0, errors = 0; uint lastFb = 0;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            int slot = pipe.TryWaitOldest(500, out _, out int err);
            if (slot < 0) throw new TimeoutException("playback transfers stopped completing");
            if (err != 0) { errors++; Console.WriteLine($"transfer failed: error {err}"); }
            Fill(slot); Send(slot); done++;
            try
            {
                int fs = fb.WaitOldest(0, out _);
                foreach (var p in fb.SlotPackets(fs))
                    if (p.Status == 0 && p.Length >= 3) lastFb = BinaryPrimitives.ReadUInt32LittleEndian(fb.SlotBuffer(fs).Slice((int)p.Offset));
                fb.Submit(fs);
            }
            catch (TimeoutException) { }
        }
        double secs = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"{done} transfers in {secs:F3}s ({done / secs:F1}/s, expect {(double)rate / perTransfer:F1}/s); {sent} frames sent = {sent / secs:F0} Hz incl. prefill; errors {errors}; late {late}");
        Console.WriteLine($"feedback raw=0x{lastFb:X8} = {lastFb / 65536.0:F4} frames/microframe = {lastFb / 65536.0 * 8000:F1} Hz");
        Native.WinUsb_SetCurrentAlternateSetting(play, 0);
    }
}
