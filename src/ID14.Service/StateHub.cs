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
    UsbPlayback? _play;

    public event Action<object?>? Changed;      // state or connection changed; arg = client that caused it
    public event Action<int[]>? MetersReady;

    public StateHub(ILogger<StateHub> log, PnpWatchdog watchdog)
    {
        _log = log; _watchdog = watchdog;
        _state = MixerState.Load(StatePath);
        _saveTimer = new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
        _bridge = new SystemAudioBridge(log);
    }

    public bool Connected => _ctl?.Connected ?? false;
    public string Status => _ctl?.Status ?? "starting";
    public string[] Caps => _ctl?.Caps ?? Array.Empty<string>();
    public DeviceInfo Info => _ctl?.Info ?? new DeviceInfo();

    public MixerState Snapshot() { lock (_lock) return MixerState.FromJson(_state.ToJson()); }

    public void Replace(MixerState s, object? origin = null)
    {
        lock (_lock) _state = s;
        _ctl?.StateChanged();
        _saveTimer.Change(1000, Timeout.Infinite);
        Changed?.Invoke(origin);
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
            _bridge.Attach(rate);
            var p = new UsbPlayback(usb, rate, _bridge.Fill, m => _log.LogInformation("{msg}", m));
            p.Failed += _ => _ctl.StreamFailed();
            _play = p;
        };
        _ctl.StreamStop += () =>
        {
            _play?.Dispose(); _play = null;
            _bridge.Detach();
            _log.LogInformation("playback stream stopped");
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
        stop.Register(() => { _ctl.Dispose(); _bridge.Dispose(); Save(); });
        return Task.CompletedTask;
    }
}
