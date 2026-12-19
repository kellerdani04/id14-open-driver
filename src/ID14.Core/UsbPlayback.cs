using System.Buffers.Binary;

namespace ID14.Core;

/// <summary>
/// Continuous playback to the iD14's 4 USB output channels (the mixer's DAW 1-4 inputs) over the
/// WinUSB-bound audio function: interface 1 alt 1, isochronous OUT 0x01 (24-bit in 4-byte subslots)
/// with the asynchronous feedback endpoint 0x81.
///
/// Each transfer carries exactly one 1 ms USB frame scheduled at an explicit frame number (WinUSB
/// packs it into the first microframes), eight transfers in flight. How many audio frames go into
/// each millisecond follows the card's feedback (its own clock), accumulated fractionally, so the
/// stream neither starves nor floods the card at any sample rate.
/// </summary>
public sealed class UsbPlayback : IDisposable
{
    public const int Channels = 4;
    const byte PlayIfIndex = 0, PlayEp = 0x01, FbEp = 0x81;
    const int PlayMps = 208, Subslot = 4, Slots = 16;   // 16 ms in flight: rides out scheduler hiccups

    /// <summary>Fills interleaved float frames (4 channels, -1..1) for the next millisecond.</summary>
    public delegate void Source(Span<float> interleaved, int frames);

    readonly WinUsbDevice _dev;
    readonly int _rate;
    readonly Source _source;
    readonly Action<string> _log;
    readonly Thread _thread;
    volatile bool _stop;
    IsochPipe? _pipe, _fb;
    IntPtr _play;

    public int Rate => _rate;
    /// <summary>Frames between handing samples to the stream and the card playing them (the transfers in flight).</summary>
    public static int LatencyFrames(int rate) => Slots * rate / 1000;
    /// <summary>Sample rate the card actually consumes, from its feedback endpoint.</summary>
    public double MeasuredRate { get; private set; }
    public long Errors { get; private set; }
    /// <summary>Times this thread came back too late to keep the card's queue filled.</summary>
    public long Late { get; private set; }
    public bool Running => _thread.IsAlive && !_stop;
    public event Action<Exception>? Failed;

    public UsbPlayback(WinUsbDevice dev, int rate, Source source, Action<string> log)
    {
        _dev = dev; _rate = rate; _source = source; _log = log; MeasuredRate = rate;
        _thread = new Thread(Run) { IsBackground = true, Name = "iD14 playback", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    void Run()
    {
        IntPtr mmcss = AudioThread.Enter(_log, "playback");
        IntPtr play = IntPtr.Zero;
        try
        {
            play = _play = _dev.Associated(PlayIfIndex);
            UsbStreams.Ensure(_dev, PlayIfIndex, 1);
            _pipe = new IsochPipe(play, PlayEp, PlayMps, 1, Slots);
            _fb = new IsochPipe(play, FbEp, 4, 4, 4, packetsPerMs: 1);
            for (int i = 0; i < _fb.Slots; i++) _fb.Submit(i);

            double nominalPerMs = _rate / 1000.0, perMs = nominalPerMs, acc = 0;
            int maxFrames = (int)Math.Ceiling(nominalPerMs * 1.02) + 1;
            var buf = new float[maxFrames * Channels];

            int Fill(int slot)
            {
                acc += perMs;
                int frames = Math.Min((int)acc, maxFrames);
                acc -= frames;
                var span = buf.AsSpan(0, frames * Channels);
                span.Clear();
                try { _source(span, frames); } catch { span.Clear(); }
                var dst = _pipe!.SlotBuffer(slot);
                for (int i = 0; i < span.Length; i++)
                {
                    float x = span[i];
                    int v = x >= 1f ? 8388607 : x <= -1f ? -8388608 : (int)(x * 8388607f);
                    BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(i * Subslot), v << 8);
                }
                return frames * Channels * Subslot;
            }

            uint frame = _pipe.CurrentFrame() + 4;
            for (int i = 0; i < Slots; i++) { int n = Fill(i); _pipe.SubmitAtFrame(i, n, ref frame); }
            _log($"playback streaming at {_rate} Hz");

            int consecutiveErrors = 0;
            long fbPackets = 0, fbRejected = 0;
            var lastStats = DateTime.UtcNow;
            long lastFbTick = Environment.TickCount64, lastLoop = lastFbTick;
            while (!_stop)
            {
                int slot = _pipe.TryWaitOldest(500, out _, out int err);
                if (_stop) break;
                // after sleep / modern standby the card stops sending feedback and the stream turns
                // choppy without failing outright: restart the streams instead of limping on
                long tick = Environment.TickCount64;
                long gap = tick - lastLoop;
                if (tick - lastLoop > 3000) throw new TimeoutException($"playback stalled for {(tick - lastLoop) / 1000} s (system sleep?)");
                lastLoop = tick;
                if (tick - lastFbTick > 2000) throw new TimeoutException("the card stopped sending clock feedback");
                if (slot < 0) throw new TimeoutException("playback transfers stopped completing");
                if (err != 0)
                {
                    Errors++;
                    if (err is 995 or 22 or 1167 or 433 or 6) throw new UsbTransferException(err, 0, 0, PlayEp, 0);
                    if (Errors <= 5 || Errors % 1000 == 0) _log($"playback transfer failed: error {err} (total {Errors})");
                    if (++consecutiveErrors > 200) throw new UsbTransferException(err, 0, 0, PlayEp, 0);
                    // fell behind the bus (or the host dropped a frame): reschedule from just ahead of now
                    uint now = _pipe.CurrentFrame();
                    if ((int)(frame - now) < 2) frame = now + 3;
                }
                else consecutiveErrors = 0;
                // this thread was held up for most of the queue: the next frame may already have passed.
                // Catch up before filling, or a whole queue of audio is sent to the past and lost.
                if (gap >= Slots / 2)
                {
                    uint now = _pipe.CurrentFrame();
                    if ((int)(frame - now) < 2) { frame = now + 3; Late++; }
                }
                int bytes = Fill(slot);
                _pipe.SubmitAtFrame(slot, bytes, ref frame);

                // feedback: 16.16 frames per microframe, the card's own clock
                int fs = _fb.TryWaitOldest(0, out _, out int fbErr);
                if (fs >= 0)
                {
                    if (fbErr == 0)
                        foreach (var p in _fb.SlotPackets(fs))
                        {
                            if (p.Status != 0 || p.Length < 3) continue;
                            fbPackets++;
                            lastFbTick = Environment.TickCount64;
                            uint raw = BinaryPrimitives.ReadUInt32LittleEndian(_fb.SlotBuffer(fs).Slice((int)p.Offset));
                            if (p.Length == 3) raw &= 0xFFFFFF;
                            double fpms = raw / 65536.0 * 8;
                            if (Math.Abs(fpms - nominalPerMs) < nominalPerMs * 0.01)
                            {
                                perMs = fpms;
                                MeasuredRate = MeasuredRate * 0.99 + fpms * 1000 * 0.01;
                            }
                            else if (fbRejected++ < 3) _log($"feedback value {raw:X8} ({fpms * 1000:F0} Hz) ignored");
                        }
                    if (fbErr != 0) _fb.RestartStream();
                    try { _fb.Submit(fs); } catch (UsbTransferException) { }   // all slots lost -> watchdog above
                }
                if ((DateTime.UtcNow - lastStats).TotalSeconds >= 10)
                {
                    lastStats = DateTime.UtcNow;
                    _log($"playback: card clock {MeasuredRate:F1} Hz, feedback packets {fbPackets}, transfer errors {Errors}, late {Late}");
                }
            }
        }
        catch (Exception e) when (!_stop)
        {
            _log("playback stopped: " + e.Message);
            Failed?.Invoke(e);
        }
        catch (Exception) { /* stopping: aborted transfers end here */ }
        finally
        {
            try { _pipe?.Dispose(); } catch { }
            try { _fb?.Dispose(); } catch { }
            if (mmcss != IntPtr.Zero) Native.AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    public void Dispose()
    {
        _stop = true;
        // cancel the transfers in flight so the streaming thread wakes up at once; it cleans up itself
        if (_play != IntPtr.Zero) { Native.WinUsb_AbortPipe(_play, PlayEp); Native.WinUsb_AbortPipe(_play, FbEp); }
        _thread.Join(3000);
    }
}
