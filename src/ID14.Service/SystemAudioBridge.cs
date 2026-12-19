using System.Runtime.InteropServices;
using ID14.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ID14.Service;

/// <summary>
/// Carries Windows system sound to the iD14. Apps play to the virtual cable's render endpoint
/// ("Speakers (VB-Audio Virtual Cable)"); this captures the cable's other end ("CABLE Output")
/// with WASAPI and feeds it through an asynchronous resampler into the USB playback stream, so the
/// Windows audio clock and the card's crystal never have to agree. System L/R land on DAW 1/2.
/// The capture side survives everything: missing cable, format changes, device resets.
/// The cable's render endpoint claims hardware volume, so Windows leaves its volume slider and mute
/// to the driver, which ignores them; the bridge reads them and applies them here instead.
/// </summary>
public sealed class SystemAudioBridge : IDisposable
{
    const string CableCapture = "CABLE Output";
    const string CableRender = "CABLE Input";
    readonly ILogger _log;
    readonly Thread _thread;
    readonly object _lock = new();
    readonly ManualResetEventSlim _stopEvt = new(false);
    volatile AsyncResampler? _rs;
    WaveFormat? _fmt;
    int _outRate;
    float[] _conv = Array.Empty<float>();
    DateTime _lastStats = DateTime.UtcNow;
    float _peak;
    volatile float _gainTarget = 1f;   // Windows volume of "CABLE Input", linear; 0 when muted
    float _gain = 1f;                  // ramped toward the target per frame, so slider moves don't click
    float _volDb = float.NaN;         // NaN: not read (no endpoint), unity gain
    bool _muted;

    public SystemAudioBridge(ILogger log)
    {
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "system audio capture" };
        _thread.Start();
    }

    /// <summary>The card starts consuming at <paramref name="outRate"/>.</summary>
    public void Attach(int outRate)
    {
        lock (_lock)
        {
            _outRate = outRate;
            _rs = _fmt == null ? null : New(_fmt, outRate);
        }
    }

    public void Detach() { lock (_lock) { _outRate = 0; _rs = null; } }

    static AsyncResampler New(WaveFormat f, int outRate) =>
        new(UsbPlayback.Channels, f.SampleRate, outRate, targetMs: 60);   // rides out the Windows audio engine being late on a busy PC

    /// <summary>Playback-thread callback: the next frames for the card.</summary>
    public void Fill(Span<float> dst, int frames)
    {
        var rs = _rs;
        if (rs == null) return;
        rs.Read(dst, UsbPlayback.Channels, frames);
        ApplyGain(dst, frames);
        foreach (var x in dst) { float a = Math.Abs(x); if (a > _peak) _peak = a; }
        if ((DateTime.UtcNow - _lastStats).TotalSeconds >= 10)
        {
            _lastStats = DateTime.UtcNow;
            _log.LogInformation("system audio: {inR} -> {outR} Hz, buffer {fill:F1} ms, clock correction {ppm:F0} ppm, Windows volume {vol}, peak {pk:F1} dBFS, underruns {u}, overruns {o}",
                rs.InputRate, rs.OutputRate, rs.FillMs, (rs.Correction - 1) * 1e6, _muted ? "muted" : float.IsNaN(_volDb) ? "not applied" : $"{_volDb:F1} dB",
                20 * Math.Log10(Math.Max(_peak, 1e-9)), rs.Underruns, rs.Overruns);
            _peak = 0;
        }
    }

    /// <summary>Scales by the Windows volume, ramping over about 10 ms when it changes.</summary>
    void ApplyGain(Span<float> dst, int frames)
    {
        float target = _gainTarget, g = _gain;
        const int ch = UsbPlayback.Channels;
        if (g == target)
        {
            if (g != 1f) for (int i = 0; i < frames * ch; i++) dst[i] *= g;
            return;
        }
        float step = Math.Max(Math.Abs(target - g) / 480f, 1e-6f);   // whole change in <= ~480 frames
        for (int f = 0; f < frames; f++)
        {
            g = g < target ? Math.Min(g + step, target) : Math.Max(g - step, target);
            for (int c = 0; c < ch; c++) dst[f * ch + c] *= g;
        }
        _gain = g;
    }

    /// <summary>Reads the cable's Windows volume and mute; unity gain when it cannot be read.</summary>
    void PollVolume(AudioEndpointVolume? vol)
    {
        if (vol == null) { _volDb = float.NaN; _muted = false; _gainTarget = 1f; return; }
        float db = vol.MasterVolumeLevel;
        bool mute = vol.Mute;
        if (db != _volDb || mute != _muted)
        {
            _volDb = db; _muted = mute;
            _gainTarget = mute || db <= -95.5f ? 0f : MathF.Pow(10f, Math.Min(db, 0f) / 20f);
        }
    }

    void Run()
    {
        string? lastError = null;
        while (!_stopEvt.IsSet)
        {
            try
            {
                using var en = new MMDeviceEnumerator();
                var dev = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                            .FirstOrDefault(d => d.FriendlyName.StartsWith(CableCapture, StringComparison.OrdinalIgnoreCase))   // not "Hi-Fi Cable Output"
                          ?? throw new InvalidOperationException("the virtual audio cable (\"CABLE Output\") is not installed or disabled");
                using var cap = new WasapiCapture(dev, true, 100);   // room for a late callback; data still arrives every period
                var fmt = cap.WaveFormat;
                var stopped = new ManualResetEventSlim(false);
                Exception? why = null;
                cap.DataAvailable += (_, e) => OnData(fmt, e.Buffer, e.BytesRecorded);
                cap.RecordingStopped += (_, e) => { why = e.Exception; stopped.Set(); };
                lock (_lock) { _fmt = fmt; if (_outRate > 0) _rs = New(fmt, _outRate); }
                cap.StartRecording();
                _log.LogInformation("system audio bridge: capturing {name} ({rate} Hz, {ch} ch, {bits}-bit {enc})",
                    dev.FriendlyName, fmt.SampleRate, fmt.Channels, fmt.BitsPerSample, fmt.Encoding);
                lastError = null;
                AudioEndpointVolume? vol = null;
                try
                {
                    vol = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                            .FirstOrDefault(d => d.FriendlyName.StartsWith(CableRender, StringComparison.OrdinalIgnoreCase))
                            ?.AudioEndpointVolume;
                    if (vol == null) _log.LogWarning("system audio bridge: \"{name}\" not found, Windows volume is not applied", CableRender);
                }
                catch (Exception e) { _log.LogWarning("system audio bridge: cannot read the Windows volume ({msg})", e.Message); }
                var waits = new[] { stopped.WaitHandle, _stopEvt.WaitHandle };
                do
                {
                    try { PollVolume(vol); }
                    catch (Exception e) { _log.LogWarning("system audio bridge: Windows volume lost ({msg})", e.Message); vol = null; PollVolume(null); }
                }
                while (WaitHandle.WaitAny(waits, 30) == WaitHandle.WaitTimeout);
                if (!_stopEvt.IsSet) _log.LogWarning("system audio capture stopped ({why}); restarting", why?.Message ?? "device changed");
                try { cap.StopRecording(); } catch { }
            }
            catch (Exception e)
            {
                if (e.Message != lastError) _log.LogWarning("system audio bridge: {msg}", e.Message);
                lastError = e.Message;
            }
            lock (_lock) { _fmt = null; _rs = null; }
            _stopEvt.Wait(3000);
        }
    }

    void OnData(WaveFormat fmt, byte[] buf, int bytes)
    {
        AudioThread.EnsureCurrent(m => _log.LogInformation("{msg}", m), "system audio");
        var rs = _rs;
        if (rs == null || bytes <= 0) return;
        int ch = fmt.Channels;
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat
            || (fmt is WaveFormatExtensible x && x.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
        if (isFloat && fmt.BitsPerSample == 32)
        {
            rs.Write(MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, bytes)), ch);
            return;
        }
        int bps = fmt.BitsPerSample / 8, n = bytes / bps;
        if (_conv.Length < n) _conv = new float[n];
        var s = buf.AsSpan(0, bytes);
        for (int i = 0; i < n; i++)
        {
            int o = i * bps;
            _conv[i] = bps switch
            {
                2 => BitConverter.ToInt16(s.Slice(o, 2)) / 32768f,
                3 => ((s[o] << 8 | s[o + 1] << 16 | s[o + 2] << 24) >> 8) / 8388608f,
                4 => BitConverter.ToInt32(s.Slice(o, 4)) / 2147483648f,
                _ => 0f,
            };
        }
        rs.Write(_conv.AsSpan(0, n), ch);
    }

    public void Dispose() { _stopEvt.Set(); _thread.Join(3000); }
}
