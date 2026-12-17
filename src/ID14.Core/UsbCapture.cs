using System.Buffers.Binary;

namespace ID14.Core;

/// <summary>
/// Continuous recording from the iD14's 10 USB input channels (Mic 1-2, Optical 1-8) over the
/// WinUSB-bound audio function: interface 2 alt 1, isochronous IN 0x82, 24-bit in 4-byte subslots.
/// The card is the clock master; how many frames arrive per microframe follows its crystal, so the
/// consumer must resample asynchronously (see <see cref="AsyncResampler"/>).
/// </summary>
public sealed class UsbCapture : IDisposable
{
    public const int Channels = 10;
    const byte CapIfIndex = 1, CapEp = 0x82;
    const int CapMps = 520, Subslot = 4, Slots = 32, MsPerTransfer = 1;   // input every millisecond (ASIO), 32 ms in flight rides out stalls

    /// <summary>Receives interleaved float frames (10 channels, -1..1) as they arrive.</summary>
    public delegate void Sink(ReadOnlySpan<float> interleaved, int frames);

    readonly WinUsbDevice _dev;
    readonly int _rate;
    readonly Sink _sink;
    readonly Action<string> _log;
    readonly Thread _thread;
    volatile bool _stop;
    IntPtr _cap;

    public int Rate => _rate;
    public long Errors { get; private set; }
    /// <summary>Peak per channel since the last read (linear), for diagnostics.</summary>
    readonly float[] _peak = new float[Channels];
    public event Action<Exception>? Failed;

    public UsbCapture(WinUsbDevice dev, int rate, Sink sink, Action<string> log)
    {
        _dev = dev; _rate = rate; _sink = sink; _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "iD14 capture", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    /// <summary>Keeps the capture stream up on its own; its trouble never stops playback.</summary>
    void Run()
    {
        int attempt = 0;
        while (!_stop)
        {
            bool ran = RunOnce(attempt++ == 0);
            if (_stop) break;
            if (ran) attempt = 0;
            for (int i = 0; i < (attempt > 5 ? 100 : 20) && !_stop; i++) Thread.Sleep(100);
        }
    }

    void Describe(IntPtr cap)
    {
        var parts = new List<string>();
        for (byte alt = 0; alt < 6; alt++)
        {
            var d = new Native.USB_INTERFACE_DESCRIPTOR();
            if (!Native.WinUsb_QueryInterfaceSettings(cap, alt, ref d)) break;
            var eps = new List<string>();
            for (byte e = 0; e < d.bNumEndpoints; e++)
                if (Native.WinUsb_QueryPipe(cap, alt, e, out var pi)) eps.Add($"{pi.PipeId:X2} {pi.PipeType} mps {pi.MaximumPacketSize}");
            parts.Add($"if {d.bInterfaceNumber} alt {d.bAlternateSetting}: [{string.Join(", ", eps)}]");
        }
        _log("capture interface: " + string.Join("; ", parts));
    }

    /// <returns>whether the stream ran (so a later failure is not a start failure)</returns>
    bool RunOnce(bool first)
    {
        bool ran = false;
        uint task = 0;
        IntPtr mmcss = Native.AvSetMmThreadCharacteristicsW("Pro Audio", ref task);
        IntPtr cap = IntPtr.Zero;
        IsochPipe? pipe = null;
        try
        {
            cap = _cap = _dev.Associated(CapIfIndex);
            if (first) Describe(cap);
            UsbStreams.Ensure(_dev, CapIfIndex, 1);
            pipe = new IsochPipe(cap, CapEp, CapMps, MsPerTransfer, Slots);
            for (int i = 0; i < Slots; i++) pipe.Submit(i);
            _log($"capture streaming at {_rate} Hz");
            ran = true;

            var buf = new float[pipe.PacketsPerTransfer * (CapMps / Subslot)];
            int consecutiveErrors = 0;
            long frames = 0, badPackets = 0;
            var lastStats = DateTime.UtcNow;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!_stop)
            {
                int slot = pipe.TryWaitOldest(500, out _, out int err);
                if (_stop) break;
                if (slot < 0) throw new TimeoutException("capture transfers stopped completing");
                if (err != 0)
                {
                    Errors++;
                    if (err is 995 or 22 or 1167 or 433 or 6) throw new UsbTransferException(err, 0, 0, CapEp, 0);
                    if (Errors <= 5 || Errors % 1000 == 0) _log($"capture transfer failed: error {err} (total {Errors})");
                    if (++consecutiveErrors > 200) throw new UsbTransferException(err, 0, 0, CapEp, 0);
                    pipe.RestartStream();
                }
                else
                {
                    consecutiveErrors = 0;
                    var data = pipe.SlotBuffer(slot);
                    int n = 0;
                    foreach (var p in pipe.SlotPackets(slot))
                    {
                        if (p.Status != 0) { badPackets++; continue; }
                        int samples = (int)p.Length / Subslot / Channels * Channels;
                        var src = data.Slice((int)p.Offset, samples * Subslot);
                        for (int i = 0; i < samples; i++)
                        {
                            float x = (BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * Subslot)) >> 8) / 8388608f;
                            buf[n + i] = x;
                            float a = Math.Abs(x);
                            if (a > _peak[i % Channels]) _peak[i % Channels] = a;
                        }
                        n += samples;
                    }
                    if (n > 0)
                    {
                        frames += n / Channels;
                        try { _sink(buf.AsSpan(0, n), n / Channels); } catch { }
                    }
                }
                pipe.Submit(slot);

                if ((DateTime.UtcNow - lastStats).TotalSeconds >= 10)
                {
                    lastStats = DateTime.UtcNow;
                    double hz = frames / sw.Elapsed.TotalSeconds;
                    frames = 0; sw.Restart();
                    var pk = string.Join(" ", _peak.Select(v => (20 * Math.Log10(Math.Max(v, 1e-9))).ToString("F0")));
                    Array.Clear(_peak);
                    _log($"capture: {hz:F0} Hz, bad packets {badPackets}, transfer errors {Errors}, peak dBFS per input (mic 1-2, opt 1-8): {pk}");
                    // after sleep the input can keep trickling at a fraction of the rate: start over
                    if (hz < _rate * 0.5) throw new TimeoutException($"capture delivers only {hz:F0} Hz");
                }
            }
        }
        catch (Exception e) when (!_stop)
        {
            if (first || ran) _log("capture stopped: " + e.Message + "; retrying");
            Failed?.Invoke(e);
        }
        catch (Exception) { /* stopping */ }
        finally
        {
            try { pipe?.Dispose(); } catch { }
            if (mmcss != IntPtr.Zero) Native.AvRevertMmThreadCharacteristics(mmcss);
        }
        return ran;
    }

    public void Dispose()
    {
        _stop = true;
        if (_cap != IntPtr.Zero) Native.WinUsb_AbortPipe(_cap, CapEp);
        _thread.Join(3000);
    }
}
