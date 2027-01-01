using ID14.Core;

namespace ID14.Service;

/// <summary>Holds the one mixer state, persists it, and drives the device controller.</summary>
public sealed class StateHub : BackgroundService
{
    public static readonly string DataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "iD14 Open Driver");
    static readonly string StatePath = Path.Combine(DataDir, "state.json");

    readonly ILogger<StateHub> _log;
    readonly PnpWatchdog _watchdog;
    readonly object _lock = new();
    MixerState _state;
    DeviceController? _ctl;
    readonly Timer _saveTimer;
    readonly SystemAudioBridge _bridge;
    readonly RecordBridge _record;
    readonly TalkbackBridge _talkback;
    UsbPlayback? _play;
    UsbCapture? _cap;
    AsioLink? _asio;
    WinUsbDevice? _usb;

    public event Action<object?>? Changed;      // state or connection changed; arg = client that caused it
    public event Action<int[]>? MetersReady;

    public StateHub(ILogger<StateHub> log, PnpWatchdog watchdog)
    {
        _log = log; _watchdog = watchdog;
        _state = MixerState.Load(StatePath);
        _saveTimer = new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
        _bridge = new SystemAudioBridge(log);
        _record = new RecordBridge(log) { Mono = _state.System.Record == RecordMode.Mono };
        _talkback = new TalkbackBridge(log);
        _talkback.Update(_state);
        try
        {
            _asio = new AsioLink(m => _log.LogInformation("{msg}", m));
            _asio.RateRequested += rate =>
            {
                if (!SystemSettings.Rates.Contains(rate)) return;
                lock (_lock)
                {
                    if (_state.System.SampleRate == rate) return;
                    _state.System.SampleRate = rate;   // in place: never overwrites a panel change made meanwhile
                }
                _ctl?.StateChanged();
                _saveTimer.Change(1000, Timeout.Infinite);
                Changed?.Invoke(null);
            };
        }
        catch (Exception e) { _log.LogWarning("ASIO link unavailable: {msg}", e.Message); }
    }

    public bool Connected => _ctl?.Connected ?? false;
    public string Status => _ctl?.Status ?? "starting";
    public string[] Caps => _ctl?.Caps ?? Array.Empty<string>();
    public DeviceInfo Info => _ctl?.Info ?? new DeviceInfo();

    public MixerState Snapshot() { lock (_lock) return MixerState.FromJson(_state.ToJson()); }

    public void Replace(MixerState s, object? origin = null)
    {
        lock (_lock) _state = s;
        _record.Mono = s.System.Record == RecordMode.Mono;
        _talkback.Update(s);
        _ctl?.StateChanged();
        _saveTimer.Change(1000, Timeout.Infinite);
        Changed?.Invoke(origin);
    }

    public Task<string> Raw(RawRequest q)
    {
        var c = _ctl ?? throw new InvalidOperationException("not started");
        var t = c.Raw(q.Set, (byte)q.Entity, (byte)q.Selector, (byte)q.Channel,
            q.Data is { Length: > 0 } h ? Convert.FromHexString(h) : null, Math.Clamp(q.Len, 1, 256), (byte)q.Request);
        return t.WaitAsync(TimeSpan.FromSeconds(5));
    }

    void Save() { try { lock (_lock) _state.Save(StatePath); } catch (Exception e) { _log.LogWarning("save failed: {e}", e.Message); } }

    protected override Task ExecuteAsync(CancellationToken stop)
    {
        _ctl = new DeviceController(
            () => { lock (_lock) return _state; },
            change =>
            {
                lock (_lock) change(_state);
                _saveTimer.Change(1000, Timeout.Infinite);
                Changed?.Invoke(null);
            },
            msg => _log.LogInformation("{msg}", msg));
        _ctl.ConnectionChanged += () => Changed?.Invoke(null);
        _ctl.InfoChanged += () => Changed?.Invoke(null);
        _ctl.ResetRequested += _watchdog.ResetCard;
        _ctl.StreamStart += (usb, rate) =>
        {
            // both alternate settings must be chosen before anything streams (WinUSB refuses later);
            // playback is essential, recording is not: its failure only costs the inputs
            UsbStreams.Ensure(usb, UsbStreams.PlayIfIndex, 1);
            bool capOk = true;
            try { UsbStreams.Ensure(usb, UsbStreams.CapIfIndex, 1); }
            catch (Exception e) { capOk = false; _log.LogWarning("recording unavailable: {msg}", e.Message); }
            _usb = usb;
            _bridge.Attach(rate);
            _talkback.Attach(rate);
            var asio = _asio;
            var p = new UsbPlayback(usb, rate, (dst, frames) => { _bridge.Fill(dst, frames); asio?.MixOutput(dst, frames); _talkback.Fill(dst, frames); },
                m => _log.LogInformation("{msg}", m));
            p.Failed += _ => _ctl.StreamFailed();
            _play = p;
            if (capOk)
            {
                _record.Attach(rate);
                _cap = new UsbCapture(usb, rate, (src, frames) => { _record.Write(src, frames); asio?.PushInput(src, frames); },
                    m => _log.LogInformation("{msg}", m));
                asio?.Attach(rate, UsbPlayback.LatencyFrames(rate));
            }
        };
        _ctl.StreamStop += () =>
        {
            _play?.Dispose(); _play = null;
            _cap?.Dispose(); _cap = null;
            if (_usb != null) UsbStreams.Idle(_usb);
            _usb = null;
            _bridge.Detach();
            _record.Detach();
            _talkback.Detach();
            _asio?.Detach();
            _log.LogInformation("audio streams stopped");
        };
        var lastMeterLog = DateTime.MinValue;
        _ctl.Meters += raw =>
        {
            if ((DateTime.UtcNow - lastMeterLog).TotalSeconds >= 10)
            {
                lastMeterLog = DateTime.UtcNow;
                _log.LogInformation("meters raw: {m}", Convert.ToHexString(raw));
            }
            var h = MetersReady;
            if (h == null) return;
            var m = new int[Math.Min(Protocol.MixerInputs, raw.Length / 2)];
            for (int i = 0; i < m.Length; i++) m[i] = raw[Protocol.HwMixerInput(i) * 2];
            h(m);
        };
        stop.Register(() => { _ctl.Dispose(); _bridge.Dispose(); _record.Dispose(); _talkback.Dispose(); _asio?.Dispose(); Save(); });
        return Task.CompletedTask;
    }
}
