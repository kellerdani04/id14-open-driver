namespace ID14.Core;

/// <summary>
/// Asynchronous sample-rate converter between two independent clocks (e.g. the Windows audio engine
/// and the iD14's crystal). A producer writes interleaved frames at the input rate, a consumer reads
/// at the output rate; the ratio follows the nominal rates and is trimmed by a slow PI controller
/// that keeps the FIFO at its target fill, so neither side ever drifts into an underrun or overrun.
/// Interpolation is a 32-tap Kaiser-windowed sinc (512 phases, linearly interpolated), with the
/// cutoff lowered when downsampling. Thread-safe: one writer and one reader thread.
/// </summary>
public sealed class AsyncResampler
{
    const int Taps = 32, Half = Taps / 2, Phases = 512;
    readonly object _lock = new();
    readonly int _channels;
    readonly float[] _table;                // (Phases + 1) rows of Taps coefficients
    readonly float[][] _buf;
    readonly int _cap;                       // frames per channel ring (power of two)
    readonly double _inRate, _outRate, _step0, _targetFrames;
    long _written;                           // absolute input frames written
    double _pos;                             // absolute input position of the next output frame
    bool _primed;
    double _avgFill, _integral, _corr = 1;

    public int Channels => _channels;
    public double InputRate => _inRate;
    public double OutputRate => _outRate;
    /// <summary>Current clock correction (1 = the clocks agree).</summary>
    public double Correction { get { lock (_lock) return _corr; } }
    /// <summary>Buffered input in milliseconds.</summary>
    public double FillMs { get { lock (_lock) return (_written - _pos) / _inRate * 1000; } }
    public long Underruns { get; private set; }
    public long Overruns { get; private set; }

    public AsyncResampler(int channels, double inRate, double outRate, double targetMs = 20)
    {
        _channels = channels; _inRate = inRate; _outRate = outRate;
        _step0 = inRate / outRate;
        _targetFrames = targetMs / 1000 * inRate;
        _cap = 1; while (_cap < inRate) _cap <<= 1;           // about a second of input
        _buf = Enumerable.Range(0, channels).Select(_ => new float[_cap]).ToArray();
        _table = BuildTable(Math.Min(1.0, outRate / inRate) * 0.94);
    }

    static float[] BuildTable(double fc)
    {
        const double beta = 8.6;
        double i0b = I0(beta);
        var t = new float[(Phases + 1) * Taps];
        for (int p = 0; p <= Phases; p++)
        {
            double frac = (double)p / Phases, sum = 0;
            var row = new double[Taps];
            for (int j = 0; j < Taps; j++)
            {
                double x = j - Half + 1 - frac;                     // distance from the output point, in input samples
                double r = x / Half;
                double w = Math.Abs(r) >= 1 ? 0 : I0(beta * Math.Sqrt(1 - r * r)) / i0b;
                double u = fc * x;
                double sinc = Math.Abs(u) < 1e-9 ? 1 : Math.Sin(Math.PI * u) / (Math.PI * u);
                row[j] = fc * sinc * w;
                sum += row[j];
            }
            for (int j = 0; j < Taps; j++) t[p * Taps + j] = (float)(row[j] / sum);   // unity gain at DC
        }
        return t;
    }

    static double I0(double x)
    {
        double s = 1, term = 1;
        for (int k = 1; k < 40; k++) { term *= (x / (2 * k)) * (x / (2 * k)); s += term; if (term < 1e-12 * s) break; }
        return s;
    }

    /// <summary>Appends interleaved input (srcChannels per frame); extra channels are dropped, missing ones are silent.</summary>
    public void Write(ReadOnlySpan<float> interleaved, int srcChannels)
    {
        int frames = interleaved.Length / srcChannels;
        lock (_lock)
        {
            for (int f = 0; f < frames; f++)
            {
                int at = (int)((_written + f) & (_cap - 1));
                for (int c = 0; c < _channels; c++)
                    _buf[c][at] = c < srcChannels ? interleaved[f * srcChannels + c] : 0f;
            }
            _written += frames;
            // overrun (the reader stalled): jump to the target distance behind the writer
            if (_written - _pos > _cap - Taps - 1) { _pos = _written - _targetFrames; Overruns++; }
        }
    }

    /// <summary>
    /// Produces <paramref name="frames"/> output frames into interleaved <paramref name="dst"/> with
    /// dstChannels per frame (channels beyond <see cref="Channels"/> are left untouched).
    /// </summary>
    public void Read(Span<float> dst, int dstChannels, int frames)
    {
        lock (_lock)
        {
            double avail = _written - _pos;
            if (!_primed)
            {
                if (avail < _targetFrames + Half) { Silence(dst, dstChannels, 0, frames); return; }
                _primed = true;
                _pos = _written - _targetFrames;
                _avgFill = _targetFrames; _integral = 0;
            }

            // clock tracking: keep the FIFO at its target fill
            double dt = frames / _outRate;
            _avgFill += (avail - _avgFill) * Math.Min(1, dt / 0.5);          // ~0.5 s smoothing
            double err = (_avgFill - _targetFrames) / _inRate;                 // seconds of excess input
            _integral = Math.Clamp(_integral + err * dt, -0.2, 0.2);
            _corr = 1 + Math.Clamp(0.05 * err + 0.01 * _integral, -0.005, 0.005);
            double step = _step0 * _corr;

            for (int f = 0; f < frames; f++)
            {
                long n0 = (long)Math.Floor(_pos);
                if (n0 + Half >= _written)
                {
                    // underrun: the producer stopped or fell behind - fade to silence and re-prime
                    Silence(dst, dstChannels, f, frames - f);
                    _primed = false; Underruns++;
                    return;
                }
                double ph = (_pos - n0) * Phases;
                int p = (int)ph;
                float a = (float)(ph - p);
                int r0 = p * Taps, r1 = r0 + Taps;
                long start = n0 - Half + 1;
                for (int c = 0; c < _channels; c++)
                {
                    var b = _buf[c];
                    float acc = 0;
                    for (int j = 0; j < Taps; j++)
                    {
                        float h = _table[r0 + j] + a * (_table[r1 + j] - _table[r0 + j]);
                        acc += h * b[(int)((start + j) & (_cap - 1))];
                    }
                    dst[f * dstChannels + c] = acc;
                }
                _pos += step;
            }
        }
    }

    void Silence(Span<float> dst, int dstChannels, int from, int count)
    {
        for (int f = from; f < from + count; f++)
            for (int c = 0; c < Math.Min(_channels, dstChannels); c++) dst[f * dstChannels + c] = 0;
    }
}
