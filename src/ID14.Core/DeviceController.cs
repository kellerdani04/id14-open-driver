using System.Buffers.Binary;

namespace ID14.Core;

/// <summary>
/// Owns the iD14 control interface: finds it, reconnects after unplug / reset, discovers what the
/// firmware supports, pushes the whole mixer state on every connect and then only changes, follows
/// the front-panel encoder, and reads meters. All USB traffic happens on one thread, never
/// concurrently, and is kept light: a burst of requests can lock up the card's control plane, in
/// which case every request stalls until the card is reset. That state is detected
/// (<see cref="ResetRequested"/>) instead of being mistaken for unsupported controls.
/// </summary>
public sealed class DeviceController : IDisposable
{
    readonly Func<MixerState> _getState;
    readonly Action<Action<MixerState>> _updateFromHardware;
    readonly Action<string> _log;
    readonly Thread _thread;
    readonly CancellationTokenSource _cts = new();
    readonly AutoResetEvent _wake = new(false);
    readonly Dictionary<RegKey, byte[]> _written = new();
    readonly HashSet<RegKey> _unsupported = new();   // controls the firmware refuses; survives reconnects
    readonly HashSet<string> _caps = new();
    readonly object _capsLock = new();
    DeviceLimits _limits = new();
    volatile bool _dirty = true;
    ID14Device? _dev;
    DateTime _quietUntil = DateTime.MinValue, _reconnectAfter = DateTime.MinValue;
    int _consecutiveErrors, _pollPhase;
    DateTime _lastClockPoll = DateTime.MinValue;

    public bool Connected => _dev != null;
    public string Status { get; private set; } = "Searching for iD14...";
    public DeviceInfo Info { get; private set; } = new();
    public string[] Caps { get { lock (_capsLock) return _caps.ToArray(); } }
    public event Action? ConnectionChanged;
    public event Action? InfoChanged;
    public event Action<byte[]>? Meters;
    /// <summary>The control plane stopped answering; the card needs a USB reset (the service does it).</summary>
    public event Action? ResetRequested;
    /// <summary>Start audio streaming to the card at this rate (raised on the USB thread).</summary>
    public event Action<WinUsbDevice, int>? StreamStart;
    /// <summary>Stop audio streaming: the card is going away or about to change rate.</summary>
    public event Action? StreamStop;

    int _streamRate;                 // rate the stream runs at, 0 = stopped
    volatile bool _streamFailed;
    DateTime _streamRetryAfter = DateTime.MinValue;

    /// <summary>The playback stream died on its own; it is restarted after a short pause.</summary>
    public void StreamFailed() { _streamFailed = true; _wake.Set(); }

    void StopStream()
    {
        if (_streamRate == 0) return;
        _streamRate = 0;
        try { StreamStop?.Invoke(); } catch (Exception e) { _log("stream stop: " + e.Message); }
    }

    void SyncStream()
    {
        if (_streamFailed)
        {
            _streamFailed = false;
            StopStream();
            _streamRetryAfter = DateTime.UtcNow.AddSeconds(2);
        }
        int rate = Info.SampleRate ?? 0;
        if (_streamRate == rate || DateTime.UtcNow < _streamRetryAfter) return;
        StopStream();
        if (rate <= 0 || StreamStart == null || _dev == null) return;
        try { StreamStart(_dev.Usb, rate); _streamRate = rate; }
        catch (Exception e) { _log("stream start failed: " + e.Message); _streamRetryAfter = DateTime.UtcNow.AddSeconds(5); }
    }

    public DeviceController(Func<MixerState> getState, Action<Action<MixerState>> updateFromHardware, Action<string> log)
    {
        _getState = getState; _updateFromHardware = updateFromHardware; _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "iD14 USB" };
        _thread.Start();
    }

    /// <summary>Call after the mixer state changed; the USB thread writes the difference.</summary>
    public void StateChanged() { _dirty = true; _wake.Set(); }

    readonly System.Collections.Concurrent.ConcurrentQueue<(Func<ID14Device, string> op, TaskCompletionSource<string> done)> _raw = new();

    /// <summary>
    /// Developer access: runs one request on the USB thread (never concurrently with the mixer's own
    /// traffic). The result is the reply in hex, "ok" for a write, or "STALL" / an error.
    /// </summary>
    public Task<string> Raw(bool set, byte entity, byte selector, byte channel, byte[]? data, int len, byte request)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _raw.Enqueue((d =>
        {
            if (set) { d.Set(entity, selector, channel, data ?? Array.Empty<byte>()); return "ok"; }
            var b = d.Get(entity, selector, channel, len, request);
            return b == null ? "STALL" : Convert.ToHexString(b);
        }, tcs));
        _wake.Set();
        return tcs.Task;
    }

    void RunRaw()
    {
        while (_raw.TryDequeue(out var r))
        {
            if (_dev == null) { r.done.TrySetResult("not connected"); continue; }
            try { r.done.TrySetResult(r.op(_dev)); }
            catch (UsbTransferException e) when (!e.DeviceGone) { r.done.TrySetResult(e.Win32Error == 31 ? "STALL" : "error " + e.Win32Error); }
            catch (Exception e) { r.done.TrySetResult("error: " + e.Message); throw; }
        }
    }

    void Run()
    {
        var lastPoll = DateTime.MinValue;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                if (_dev == null)
                {
                    if (DateTime.UtcNow >= _reconnectAfter) TryConnect();
                    if (_dev == null) { _wake.WaitOne(1000); continue; }
                }
                bool quiet = DateTime.UtcNow < _quietUntil;
                if (_dirty && !quiet) { _dirty = false; Push(); }
                if (!quiet && (DateTime.UtcNow - lastPoll).TotalMilliseconds >= 100)
                {
                    lastPoll = DateTime.UtcNow;
                    Poll();
                }
                if (!quiet && _dev != null) SyncStream();
                if (!quiet) RunRaw();
                _consecutiveErrors = 0;
            }
            catch (UsbTransferException e) when (e.DeviceGone) { Disconnect("device removed: " + e.Message); }
            catch (ControlPlaneLockedException) { Locked(); }
            catch (UsbTransferException e)
            {
                // a stalled / timed-out request: back off, the firmware may be re-clocking
                _consecutiveErrors++;
                _log("transfer error: " + e.Message);
                _quietUntil = DateTime.UtcNow.AddSeconds(Math.Min(10, 2 * _consecutiveErrors));
                _dirty = true; // re-send whatever may not have landed
                if (_consecutiveErrors >= 3 && !Healthy()) Locked();
                else if (_consecutiveErrors >= 6) Disconnect("too many errors, reopening");
            }
            catch (Exception e) { _log("controller error: " + e); Disconnect("error"); }
            _wake.WaitOne(40);
        }
        StopStream();
        _dev?.Dispose();
    }

    void Locked()
    {
        _log("the iD14 control interface stopped answering; requesting a USB reset of the card");
        Disconnect("control interface locked up");
        SetStatus("iD14 not responding - resetting it");
        _reconnectAfter = DateTime.UtcNow.AddSeconds(5);
        ResetRequested?.Invoke();
    }

    sealed class ControlPlaneLockedException : Exception { }

    /// <summary>A request every iD14 answers. False means the control plane is locked up.</summary>
    bool Healthy()
    {
        try { return _dev?.GetInt32(Protocol.EntClockInternal, 0x01, 0) is > 0; }
        catch (UsbTransferException) { return false; }
    }

    void TryConnect()
    {
        var paths = WinUsbDevice.Enumerate();
        if (paths.Count == 0) { SetStatus("iD14 not connected"); return; }
        try
        {
            _dev = new ID14Device(WinUsbDevice.Open(paths[0]));
            _written.Clear();
            _dirty = true;
            _consecutiveErrors = 0;
            Thread.Sleep(300);   // give the firmware a moment after enumeration before talking to it
            if (!Healthy())
            {
                _log("connected, but the control interface does not answer");
                Locked();
                return;
            }
            Discover();
            _quietUntil = DateTime.UtcNow.AddMilliseconds(200);
            SetStatus("iD14 connected");
            _log($"connected: {paths[0]} (firmware {Info.Firmware}, {Info.SampleRate} Hz, caps: {string.Join(",", Caps)})");
            ConnectionChanged?.Invoke();
        }
        catch (Exception e) { _log("open failed: " + e.Message); _dev?.Dispose(); _dev = null; SetStatus("iD14 found but could not be opened"); }
    }

    /// <summary>Learns, with a handful of reads, which optional controls this firmware has.</summary>
    void Discover()
    {
        var d = _dev!;
        var caps = new HashSet<string>();
        var info = new DeviceInfo { Firmware = d.Firmware, Product = "Audient iD14" };

        if (d.GetInt32(Protocol.EntClockInternal, 0x01, 0) is int rate and > 0)
        {
            caps.Add(Cap.SampleRate);
            info.SampleRate = rate;
            // the card already runs at this rate: do not re-clock it just because we connected
            var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, rate);
            _written[StateCompiler.SampleRateKey] = b;
        }
        if (d.GetByte(Protocol.EntClockSelector, 0x01, 0) is int pin and > 0)
        {
            caps.Add(Cap.Clock);
            _written[StateCompiler.ClockSelectorKey] = new[] { (byte)pin };
        }
        // firmware 1.11 stalls this read but takes the writes: the original sends exactly 0 and +10 dB
        caps.Add(Cap.Boost);
        if (d.GetRange16(Protocol.EntInputs, Protocol.FuInputGain, 1) is { } gain && gain.max > gain.min)
        {
            _limits = new DeviceLimits { NoBoostRaw = Math.Max(gain.min, (short)0), BoostRaw = Math.Min(gain.max, (short)(10 * 256)) };
        }
        if (d.GetByte(Protocol.EntMonitor, Protocol.MonTalkbackSource, 0) is int) caps.Add(Cap.TalkbackSource);
        if (d.GetByte(Protocol.EntMonitor, Protocol.MonMonoMode, 0) is int) caps.Add(Cap.MonoMode);
        d.GetLevel(Protocol.EntMonitor, Protocol.MonDimLevel, 0, out bool dimOk);
        if (dimOk) caps.Add(Cap.DimLevel);
        if (d.ReadMeters(Protocol.MixerInputs * 2) is { Length: > 0 }) caps.Add(Cap.Meters);
        d.GetLevel(Protocol.EntOutputs, Protocol.FuVolume, Protocol.PhonesL, out bool phonesOk);
        if (phonesOk) caps.Add(Cap.Phones);
        // write-only as far as the original shows; a refusal removes the capability again (see Push)
        caps.Add(Cap.Routing); caps.Add(Cap.OpticalFormat); caps.Add(Cap.IdButton);
        // phase per physical channel, unless this firmware already refused it
        for (int ch = 1; ch <= Protocol.PhysicalInputs; ch++)
            if (!_unsupported.Contains(new RegKey(Protocol.EntInputs, Protocol.FuPhase, (byte)ch))) caps.Add($"phase{ch}");
        foreach (var k in _unsupported) if (CapOf(k) is string c) caps.Remove(c);

        lock (_capsLock) { _caps.Clear(); _caps.UnionWith(caps); }
        info.ClockValid = ReadClockValid();
        Info = info;
        InfoChanged?.Invoke();
    }

    static string? CapOf(RegKey k) => (k.Entity, k.Selector) switch
    {
        (Protocol.EntInputs, Protocol.FuPhase) => $"phase{k.Channel}",
        (Protocol.EntInputs, Protocol.FuInputGain) => Cap.Boost,
        (Protocol.EntOutputs, _) => Cap.Phones,
        (Protocol.EntInputTerminal, _) => Cap.OpticalFormat,
        (Protocol.EntMonitor, Protocol.MonIdButton) => Cap.IdButton,
        (Protocol.EntMonitor, Protocol.MonDimLevel) => Cap.DimLevel,
        (Protocol.EntMonitor, Protocol.MonMonoMode) => Cap.MonoMode,
        (Protocol.EntMonitor, Protocol.MonTalkbackSource) => Cap.TalkbackSource,
        (Protocol.EntClockSelector, _) => Cap.Clock,
        (Protocol.EntClockInternal, _) => Cap.SampleRate,
        (Protocol.EntRouter, _) => Cap.Routing,
        _ => null,
    };

    bool? ReadClockValid()
    {
        // validity of the clock the selector currently uses (pin 1 = internal 0x29, 2/3 = optical 0x2a/0x2b)
        int pin = _dev!.GetByte(Protocol.EntClockSelector, 0x01, 0) ?? 1;
        byte src = (byte)(Protocol.EntClockInternal + Math.Clamp(pin, 1, 3) - 1);
        return _dev.GetByte(src, 0x02, 0) is int v ? v != 0 : null;
    }

    void Disconnect(string why)
    {
        if (_dev == null) return;
        _log(why);
        StopStream();
        try { _dev.Dispose(); } catch { }
        _dev = null;
        SetStatus("iD14 not connected");
        ConnectionChanged?.Invoke();
    }

    void SetStatus(string s) { if (Status != s) { Status = s; } }

    void Push()
    {
        ISet<string> caps;
        lock (_capsLock) caps = new HashSet<string>(_caps);
        var regs = StateCompiler.Compile(_getState(), caps, _limits);
        bool capsChanged = false;
        foreach (var (k, v) in regs)
        {
            if (_unsupported.Contains(k)) continue;
            if (_written.TryGetValue(k, out var old) && old.AsSpan().SequenceEqual(v)) continue;
            if (k == StateCompiler.SampleRateKey) continue;   // written last, see below
            try { _dev!.Set(k.Entity, k.Selector, k.Channel, v); }
            catch (UsbTransferException e) when (!e.DeviceGone && e.Win32Error == 31 /* stalled */)
            {
                if (!Healthy()) throw new ControlPlaneLockedException();
                _unsupported.Add(k);
                _log($"device refuses entity {k.Entity:X2} selector {k.Selector:X2} channel {k.Channel}; skipping it from now on");
                if (CapOf(k) is string c) lock (_capsLock) capsChanged |= _caps.Remove(c);
                continue;
            }
            _written[k] = v;
        }
        if (capsChanged) InfoChanged?.Invoke();

        // a rate change re-clocks the card's DSP: stay off the bus for a while afterwards
        if (regs.TryGetValue(StateCompiler.SampleRateKey, out var rate) && !_unsupported.Contains(StateCompiler.SampleRateKey)
            && !(_written.TryGetValue(StateCompiler.SampleRateKey, out var cur) && cur.AsSpan().SequenceEqual(rate)))
        {
            _log($"switching sample rate to {BinaryPrimitives.ReadInt32LittleEndian(rate)} Hz");
            StopStream();   // the stream restarts at the new rate after the quiet window
            _dev!.Set(StateCompiler.SampleRateKey.Entity, StateCompiler.SampleRateKey.Selector, 0, rate);
            _written[StateCompiler.SampleRateKey] = rate;
            Info = new DeviceInfo { Product = Info.Product, Firmware = Info.Firmware, SampleRate = BinaryPrimitives.ReadInt32LittleEndian(rate), ClockValid = Info.ClockValid };
            _quietUntil = DateTime.UtcNow.AddSeconds(2);
            InfoChanged?.Invoke();
        }
    }

    void Poll()
    {
        var d = _dev!;
        // the front-panel encoder moves the speaker or the headphone level
        FollowLevel(new RegKey(Protocol.EntMonitor, Protocol.MonVolume, 0), null, (s, db) => s.Monitor.SpeakerDb = db);
        FollowLevel(new RegKey(Protocol.EntOutputs, Protocol.FuVolume, Protocol.PhonesL),
            new RegKey(Protocol.EntOutputs, Protocol.FuVolume, Protocol.PhonesR), (s, db) => s.Monitor.PhonesDb = db);

        // one monitor switch per tick, so the bus stays quiet
        var toggles = new (RegKey key, Action<MixerState, bool> apply)[]
        {
            (new(Protocol.EntMonitor, Protocol.MonDim, 0), (s, b) => s.Monitor.Dim = b),
            (new(Protocol.EntMonitor, Protocol.MonCut, 0), (s, b) => s.Monitor.SpeakerMute = b),
            (new(Protocol.EntMonitor, Protocol.MonMono, 0), (s, b) => { s.Monitor.Mono = b; if (!b) s.Monitor.Polarity = false; }),
            (new(Protocol.EntMonitor, Protocol.MonPolarity, 0), (s, b) => s.Monitor.Polarity = s.Monitor.Mono = b),
            (new(Protocol.EntMonitor, Protocol.MonTalkback, 0), (s, b) => s.Monitor.Talkback = b),
            (new(Protocol.EntOutputs, Protocol.FuMute, Protocol.PhonesL), (s, b) => s.Monitor.PhonesMute = b),
        };
        var (k, apply) = toggles[_pollPhase++ % toggles.Length];
        if (_written.ContainsKey(k) && d.GetByte(k.Entity, k.Selector, k.Channel) is int v && _written.TryGetValue(k, out var wb) && wb[0] != (byte)(v != 0 ? 1 : 0))
        {
            _written[k] = new[] { (byte)(v != 0 ? 1 : 0) };
            bool on = v != 0;
            _updateFromHardware(s => apply(s, on));
        }

        if ((DateTime.UtcNow - _lastClockPoll).TotalSeconds >= 1)
        {
            _lastClockPoll = DateTime.UtcNow;
            var valid = ReadClockValid();
            var rate = d.GetInt32(Protocol.EntClockInternal, 0x01, 0);
            if (valid != Info.ClockValid || (rate is int r && r != Info.SampleRate))
            {
                Info = new DeviceInfo { Product = Info.Product, Firmware = Info.Firmware, SampleRate = rate ?? Info.SampleRate, ClockValid = valid };
                InfoChanged?.Invoke();
            }
        }

        bool meters; lock (_capsLock) meters = _caps.Contains(Cap.Meters);
        if (meters && Meters != null)
        {
            var m = d.ReadMeters(Protocol.MixerInputs * 2);
            if (m == null) { lock (_capsLock) _caps.Remove(Cap.Meters); InfoChanged?.Invoke(); }
            else Meters(m);
        }
    }

    /// <summary>Takes over a level the user changed on the card itself.</summary>
    void FollowLevel(RegKey key, RegKey? twin, Action<MixerState, double> apply)
    {
        if (!_written.TryGetValue(key, out var w)) return;
        var db = _dev!.GetLevel(key.Entity, key.Selector, key.Channel, out bool ok);
        var raw = Protocol.Le16(Protocol.DbToRaw(db));
        if (!ok || raw.AsSpan().SequenceEqual(w)) return;
        _written[key] = raw;
        if (twin is RegKey t) _written[t] = raw;
        _updateFromHardware(s => apply(s, db ?? MixerState.MinDb));
    }

    public void Dispose() { _cts.Cancel(); _wake.Set(); _thread.Join(2000); }
}
