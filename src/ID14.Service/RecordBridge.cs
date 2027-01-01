using ID14.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ID14.Service;

/// <summary>
/// Carries the iD14's inputs into Windows. The card's capture stream goes through an asynchronous
/// resampler and is played into the render side of a second virtual audio cable (one that is not
/// the system-sound cable); Windows apps then record from that cable's other end. Inputs map in
/// order onto the cable's channels: a stereo cable gets Mic 1 on the left and Mic 2 on the right,
/// or both microphones on both sides while <see cref="Mono"/> is set.
/// Without such a cable the card is still recorded (diagnostics), the audio just goes nowhere.
/// </summary>
public sealed class RecordBridge : IDisposable
{
    /// <summary>Render endpoints of virtual cables that can carry the inputs, in order of preference.</summary>
    static readonly string[] Targets = { "Hi-Fi Cable Input", "CABLE-A Input", "CABLE-B Input", "CABLE-C Input", "CABLE-D Input" };

    readonly ILogger _log;
    readonly Thread _thread;
    readonly object _lock = new();
    readonly ManualResetEventSlim _stopEvt = new(false);
    volatile AsyncResampler? _rs;
    WaveFormat? _fmt;          // the cable's format while it plays
    int _inRate;               // card capture rate, 0 = not capturing
    volatile bool _mono;

    /// <summary>Mix Mic 1 and Mic 2 onto both channels; can change while recording.</summary>
    public bool Mono { get => _mono; set => _mono = value; }

    public RecordBridge(ILogger log)
    {
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "record bridge" };
        _thread.Start();
    }

    public void Attach(int cardRate) { lock (_lock) { _inRate = cardRate; _rs = _fmt == null ? null : New(_fmt, cardRate); } }
    public void Detach() { lock (_lock) { _inRate = 0; _rs = null; } }

    static AsyncResampler New(WaveFormat f, int cardRate) => new(f.Channels, cardRate, f.SampleRate, targetMs: 30);

    /// <summary>USB capture thread: frames from the card.</summary>
    public void Write(ReadOnlySpan<float> interleaved, int frames) => _rs?.Write(interleaved, UsbCapture.Channels);

    void Run()
    {
        string? lastError = null;
        while (!_stopEvt.IsSet)
        {
            try
            {
                using var en = new MMDeviceEnumerator();
                var all = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
                var dev = Targets.Select(t => all.FirstOrDefault(d => d.FriendlyName.StartsWith(t, StringComparison.OrdinalIgnoreCase)))
                                 .FirstOrDefault(d => d != null)
                          ?? throw new InvalidOperationException("no second virtual audio cable (e.g. VB-Audio Hi-Fi Cable) is installed, so recording does not reach Windows");
                var mix = dev.AudioClient.MixFormat;
                var fmt = WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels);
                using var outp = new WasapiOut(dev, AudioClientShareMode.Shared, true, 20);
                var stopped = new ManualResetEventSlim(false);
                Exception? why = null;
                outp.PlaybackStopped += (_, e) => { why = e.Exception; stopped.Set(); };
                lock (_lock) { _fmt = fmt; if (_inRate > 0) _rs = New(fmt, _inRate); }
                outp.Init(new SampleToWaveProvider(new Source(this, fmt)));
                outp.Play();
                _log.LogInformation("record bridge: iD14 inputs -> {name} ({rate} Hz, {ch} ch)", dev.FriendlyName, fmt.SampleRate, fmt.Channels);
                lastError = null;
                var last = DateTime.UtcNow;
                var waits = new[] { stopped.WaitHandle, _stopEvt.WaitHandle };
                while (WaitHandle.WaitAny(waits, 10000) == WaitHandle.WaitTimeout)
                    if (_rs is { } rs)
                        _log.LogInformation("record bridge: {inR} -> {outR} Hz, buffer {fill:F1} ms, clock correction {ppm:F0} ppm, underruns {u}, overruns {o}",
                            rs.InputRate, rs.OutputRate, rs.FillMs, (rs.Correction - 1) * 1e6, rs.Underruns, rs.Overruns);
                if (!_stopEvt.IsSet) _log.LogWarning("record bridge stopped ({why}); restarting", why?.Message ?? "device changed");
                try { outp.Stop(); } catch { }
            }
            catch (Exception e)
            {
                if (e.Message != lastError) _log.LogWarning("record bridge: {msg}", e.Message);
                lastError = e.Message;
            }
            lock (_lock) { _fmt = null; _rs = null; }
            _stopEvt.Wait(3000);
        }
    }

    /// <summary>Pulled by WASAPI: resampled card input, silence while the card is not capturing.</summary>
    sealed class Source(RecordBridge owner, WaveFormat fmt) : ISampleProvider
    {
        public WaveFormat WaveFormat => fmt;
        public int Read(float[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public int Read(Span<float> span)
        {
            AudioThread.EnsureCurrent(m => owner._log.LogInformation("{msg}", m), "record bridge");
            int count = span.Length;
            var rs = owner._rs;
            span.Clear();
            if (rs == null) return count;
            rs.Read(span, fmt.Channels, count / fmt.Channels);
            if (owner._mono) RecordMix.ToMono(span, fmt.Channels);
            return count;
        }
    }

    public void Dispose() { _stopEvt.Set(); _thread.Join(3000); }
}
