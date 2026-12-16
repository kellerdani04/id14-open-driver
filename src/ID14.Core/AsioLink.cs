using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ID14.Core;

/// <summary>
/// The service's end of the ASIO driver link. The ASIO DLL runs inside the DAW's process, while
/// only the service may talk to the card, so the two share one block of memory: the card's input
/// frames go into a ring the DLL reads, the DLL's output frames into a ring the playback stream
/// mixes onto DAW 1-4. Both rings run on the card's own clock (capture arrives at its rate,
/// playback is consumed at its rate), so nothing is resampled. A tick event wakes the DLL each time
/// input arrives (every millisecond); it does one ASIO buffer switch per buffer of input.
///
/// The layout is mirrored in src/ID14.Asio/link.h; change both together and bump <see cref="Version"/>.
/// </summary>
public sealed unsafe class AsioLink : IDisposable
{
    public const string MappingName = @"Global\iD14OpenDriverAsio";
    public const string TickName = @"Global\iD14OpenDriverAsioTick";
    public const uint Magic = 0x34314469;   // "iD14"
    public const uint Version = 1;
    public const int RingFrames = 16384;    // power of two, ~170 ms at 96 kHz
    public const int InChannels = UsbCapture.Channels, OutChannels = UsbPlayback.Channels;
    const int HeaderBytes = 256;
    static readonly long Bytes = HeaderBytes + (long)RingFrames * (InChannels + OutChannels) * sizeof(float);

    // header offsets
    const int OMagic = 0, OVersion = 4, ORate = 8, ORequestedRate = 12, OInCh = 16, OOutCh = 20, ORing = 24,
        OClientPid = 28, OInWritten = 32, OOutWritten = 40, OOutRead = 48, OClientActive = 56,
        OPlayLatency = 60, OHeartbeat = 64, OOutUnderruns = 72, OGeneration = 76;

    readonly IntPtr _map, _tick;
    readonly byte* _base;
    readonly float* _in, _out;
    readonly Action<string> _log;
    readonly Timer _watch;
    long _inWritten;
    bool _wasActive;

    /// <summary>The DLL asks for another sample rate (raised on a timer thread).</summary>
    public event Action<int>? RateRequested;

    public AsioLink(Action<string> log)
    {
        _log = log;
        // SYSTEM and administrators full access, interactive users (the DAW runs as the user) read/write
        // the memory and wait on the event (SYNCHRONIZE comes with GENERIC_EXECUTE on events)
        _map = WithSecurity("D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;IU)", (ref Native.SECURITY_ATTRIBUTES sa) =>
            Native.CreateFileMappingW(new IntPtr(-1), ref sa, 0x04 /*PAGE_READWRITE*/, (uint)(Bytes >> 32), (uint)Bytes, MappingName), "CreateFileMapping " + MappingName, out bool existed);
        _tick = WithSecurity("D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGX;;;IU)", (ref Native.SECURITY_ATTRIBUTES sa) =>
            Native.CreateEventW(ref sa, false, false, TickName), "CreateEvent " + TickName, out _);
        _base = (byte*)Native.MapViewOfFile(_map, 0x0002 | 0x0004 /*FILE_MAP_WRITE|READ*/, 0, 0, (nuint)Bytes);
        if (_base == null) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "MapViewOfFile");
        _in = (float*)(_base + HeaderBytes);
        _out = _in + (long)RingFrames * InChannels;
        if (existed && I32(OMagic) == (int)Magic && I32(OVersion) == (int)Version && I32(ORing) == RingFrames
            && I32(OInCh) == InChannels && I32(OOutCh) == OutChannels)
        {
            // the service restarted while a DAW kept the memory open: carry on from where it was,
            // keep the DAW's claim, and make it resync (new generation)
            _inWritten = Volatile.Read(ref I64(OInWritten));
            Volatile.Write(ref I32(ORate), 0);
            Interlocked.Increment(ref I32(OGeneration));
            _log("ASIO link: reusing the memory a running ASIO program still holds");
        }
        else
        {
            if (existed) _log("ASIO link: an older layout is still held by an ASIO program; it must be restarted");
            Volatile.Write(ref I32(OMagic), 0);
            NativeMemory.Clear(_base, (nuint)Bytes);
            I32(OInCh) = InChannels; I32(OOutCh) = OutChannels; I32(ORing) = RingFrames;
            I32(OVersion) = (int)Version;
            Volatile.Write(ref I32(OMagic), (int)Magic);
        }
        _watch = new Timer(_ => Watch(), null, 200, 200);
    }

    delegate IntPtr Creator(ref Native.SECURITY_ATTRIBUTES sa);
    static IntPtr WithSecurity(string sddl, Creator create, string what, out bool existed)
    {
        if (!Native.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out IntPtr sd, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "security descriptor");
        try
        {
            var sa = new Native.SECURITY_ATTRIBUTES { nLength = sizeof(Native.SECURITY_ATTRIBUTES), lpSecurityDescriptor = sd };
            IntPtr h = create(ref sa);
            existed = Marshal.GetLastWin32Error() == 183;   // ERROR_ALREADY_EXISTS
            if (h == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), what);
            return h;
        }
        finally { Native.LocalFree(sd); }
    }

    ref int I32(int off) => ref *(int*)(_base + off);
    ref long I64(int off) => ref *(long*)(_base + off);

    /// <summary>The card streams at this rate (or 0: stopped). A new generation tells the DLL to resync.</summary>
    public void Attach(int rate, int playLatencyFrames)
    {
        Volatile.Write(ref I32(OPlayLatency), playLatencyFrames);
        Interlocked.Increment(ref I32(OGeneration));
        Volatile.Write(ref I32(ORate), rate);
    }

    public void Detach() => Volatile.Write(ref I32(ORate), 0);

    /// <summary>A DAW holds the driver and is running.</summary>
    public bool Active => Volatile.Read(ref I32(OClientActive)) != 0 && Volatile.Read(ref I32(ORate)) != 0;

    /// <summary>Capture thread: the card's input frames (10 channels interleaved).</summary>
    public void PushInput(ReadOnlySpan<float> interleaved, int frames)
    {
        if (_disposed) return;
        long w = _inWritten;
        for (int f = 0; f < frames; f++)
        {
            float* dst = _in + ((w + f) & (RingFrames - 1)) * InChannels;
            for (int c = 0; c < InChannels; c++) dst[c] = interleaved[f * InChannels + c];
        }
        _inWritten = w + frames;
        Volatile.Write(ref I64(OInWritten), _inWritten);
        Interlocked.Increment(ref I64(OHeartbeat));
        Native.SetEvent(_tick);
    }

    /// <summary>Playback thread: adds the DAW's output (4 channels) onto the next frames for the card.</summary>
    public void MixOutput(Span<float> dst, int frames)
    {
        if (_disposed) return;
        bool active = Active;
        if (active != _wasActive) { _wasActive = active; _log(active ? "ASIO client started" : "ASIO client stopped"); }
        if (!active) return;
        long written = Volatile.Read(ref I64(OOutWritten));
        long read = Volatile.Read(ref I64(OOutRead));
        long avail = written - read;
        if (avail > RingFrames) { Volatile.Write(ref I64(OOutRead), written); return; }   // the client jumped: drop
        if (avail < frames)
        {
            // late: play what is there and keep the clock moving, so the latency does not creep up;
            // the DLL sees it fell behind and puts a fresh cushion ahead of us
            Interlocked.Increment(ref I32(OOutUnderruns));
            if (avail < 0) avail = 0;
            frames = (int)avail;
        }
        for (int f = 0; f < frames; f++)
        {
            float* src = _out + ((read + f) & (RingFrames - 1)) * OutChannels;
            for (int c = 0; c < OutChannels; c++) dst[f * OutChannels + c] += src[c];
        }
        Volatile.Write(ref I64(OOutRead), read + frames);   // never past what the client wrote
    }

    void Watch()
    {
        try
        {
            int req = Interlocked.Exchange(ref I32(ORequestedRate), 0);
            if (req != 0) { _log($"ASIO client asks for {req} Hz"); RateRequested?.Invoke(req); }
            // release the driver when the DAW holding it is gone (crashed or killed)
            int pid = Volatile.Read(ref I32(OClientPid));
            if (pid != 0 && !Alive(pid))
            {
                if (Interlocked.CompareExchange(ref I32(OClientPid), 0, pid) == pid)
                {
                    _log($"ASIO client process {pid} is gone; releasing the driver");
                    Volatile.Write(ref I32(OClientActive), 0);
                }
            }
        }
        catch (Exception e) { _log("ASIO link: " + e.Message); }
    }

    static bool Alive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
        catch { return true; }   // no access: it exists
    }

    volatile bool _disposed;

    /// <summary>
    /// Stops using the memory. The view itself stays mapped until the process exits: a stream
    /// thread that has not noticed yet must never touch an unmapped page.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        using (var done = new ManualResetEvent(false)) { if (_watch.Dispose(done)) done.WaitOne(2000); }
        Volatile.Write(ref I32(ORate), 0);
        _disposed = true;
    }
}
