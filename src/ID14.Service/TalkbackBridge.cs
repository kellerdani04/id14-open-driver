using System.Runtime.InteropServices;
using ID14.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ID14.Service;

/// <summary>
/// External talkback: plays a Windows recording device (e.g. a webcam microphone) into the card's DAW 4
/// input, as the original software does. The device is only open while it is the chosen talkback source;
/// whether it is heard is decided on the card (<see cref="StateCompiler"/> opens DAW 4's cue send while
/// talkback is on). A missing device never disturbs playback: DAW 4 then simply keeps its own signal.
/// </summary>
public sealed class TalkbackBridge : IDisposable
{
    readonly ILogger _log;
    readonly Thread _thread;
    readonly object _lock = new();
    readonly ManualResetEventSlim _stopEvt = new(false);
    readonly AutoResetEvent _changed = new(false);
    readonly float[] _out = new float[1024];      // playback thread only; a USB millisecond is at most ~100 frames
    float[] _mono = Array.Empty<float>();         // capture thread only
    volatile AsyncResampler? _rs;
    volatile string? _id;
    int _micRate;                                 // 0 = the microphone is not open
    int _cardRate;                                // 0 = the card is not playing

    public TalkbackBridge(ILogger log)
    {
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "external talkback" };
        _thread.Start();
    }

    /// <summary>Follows the mixer state: opens the chosen microphone, or closes it when it is not the talkback source.</summary>
    public void Update(MixerState s)
    {
        string? id = s.Monitor.TalkbackInput == Protocol.ExternalTalkback && s.System.TalkbackMicId is { Length: > 0 } d ? d : null;
        if (id == _id) return;
        _id = id;
        _changed.Set();
    }

    public void Attach(int cardRate) { lock (_lock) { _cardRate = cardRate; Renew(); } }
    public void Detach() { lock (_lock) { _cardRate = 0; _rs = null; } }

    void Renew() => _rs = _micRate > 0 && _cardRate > 0 ? new AsyncResampler(1, _micRate, _cardRate, targetMs: 40) : null;

    /// <summary>Playback thread: replaces channel 4 of the next frames with the microphone while it is open.</summary>
    public void Fill(Span<float> dst, int frames)
    {
        var rs = _rs;
        if (rs == null || frames > _out.Length) return;
        rs.Read(_out, 1, frames);
        for (int f = 0; f < frames; f++) dst[f * UsbPlayback.Channels + Protocol.ExternalTalkback] = _out[f];
    }

    void Run()
    {
        string? lastError = null;
        var idle = new WaitHandle[] { _stopEvt.WaitHandle, _changed };
        while (!_stopEvt.IsSet)
        {
            string? id = _id;
            if (id == null) { lastError = null; WaitHandle.WaitAny(idle); continue; }
            try
            {
                using var en = new MMDeviceEnumerator();
                var dev = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).FirstOrDefault(d => d.ID == id)
                          ?? throw new InvalidOperationException("the chosen microphone is not connected");
                using var cap = new WasapiCapture(dev, true, 100);
                var fmt = cap.WaveFormat;
                bool isFloat = fmt.BitsPerSample == 32 && (fmt.Encoding == WaveFormatEncoding.IeeeFloat
                    || (fmt is WaveFormatExtensible x && x.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT));
                if (!isFloat) throw new NotSupportedException($"unexpected sample format ({fmt.BitsPerSample}-bit {fmt.Encoding})");
                using var stopped = new ManualResetEvent(false);
                Exception? why = null;
                cap.DataAvailable += (_, e) => OnData(fmt.Channels, e.Buffer, e.BytesRecorded);
                cap.RecordingStopped += (_, e) => { why = e.Exception; try { stopped.Set(); } catch (ObjectDisposedException) { } };
                lock (_lock) { _micRate = fmt.SampleRate; Renew(); }
                cap.StartRecording();
                _log.LogInformation("external talkback: {name} -> DAW 4 ({rate} Hz, {ch} ch)", dev.FriendlyName, fmt.SampleRate, fmt.Channels);
                lastError = null;
                int woke;
                do woke = WaitHandle.WaitAny(new[] { _stopEvt.WaitHandle, _changed, stopped });
                while (woke == 1 && _id == id);
                Close();                                    // off the card first, then the device
                try { cap.StopRecording(); } catch { }
                stopped.WaitOne(1000);
                if (woke != 2) { _log.LogInformation("external talkback: microphone closed"); continue; }
                _log.LogWarning("external talkback stopped ({why}); restarting", why?.Message ?? "device changed");
            }
            catch (Exception e)
            {
                if (e.Message != lastError) _log.LogWarning("external talkback: {msg}", e.Message);
                lastError = e.Message;
            }
            Close();
            WaitHandle.WaitAny(idle, 3000);
        }
    }

    void Close() { lock (_lock) { _micRate = 0; _rs = null; } }

    void OnData(int channels, byte[] buf, int bytes)
    {
        AudioThread.EnsureCurrent(m => _log.LogInformation("{msg}", m), "external talkback");
        var rs = _rs;
        if (rs == null || bytes <= 0) return;
        var src = MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, bytes));
        int frames = src.Length / channels;
        if (_mono.Length < frames) _mono = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            float sum = 0;
            for (int c = 0; c < channels; c++) sum += src[f * channels + c];
            _mono[f] = sum / channels;
        }
        rs.Write(_mono.AsSpan(0, frames), 1);
    }

    public void Dispose() { _stopEvt.Set(); _thread.Join(3000); }
}
