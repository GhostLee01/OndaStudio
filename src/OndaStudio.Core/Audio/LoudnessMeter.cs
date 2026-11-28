namespace OndaStudio.Core.Audio;

public readonly record struct LoudnessReading(double IntegratedLufs, double MomentaryLufs, double ShortTermLufs, double TruePeakDb);

/// <summary>Sonoridad BS.1770 mono o estéreo y pico reconstruido. Un productor de audio y una interfaz lectora.</summary>
public sealed class LoudnessMeter
{
    private const double AbsoluteGate = -70, LufsOffset = -0.691;
    private const int BinsPerLu = 100, BinCount = 160 * BinsPerLu + 1;
    private readonly int _channels, _hop;
    private readonly double[] _window = new double[30];
    private readonly double[] _energy = new double[BinCount];
    private readonly long[] _counts = new long[BinCount];
    private readonly Filter _pre, _rlb;
    private State _preLeft, _preRight, _rlbLeft, _rlbRight;
    private readonly TruePeak _peak;
    private int _frames, _windowIndex, _filled, _sequence;
    private long _absoluteCount;
    private double _absoluteEnergy, _block, _peakValue;
    private double _momentary = double.NegativeInfinity, _shortTerm = double.NegativeInfinity;

    public LoudnessMeter(int rate, int channels)
    {
        if (rate is < 8000 or > 384000) throw new ArgumentOutOfRangeException(nameof(rate));
        if (channels is < 1 or > 2) throw new ArgumentOutOfRangeException(nameof(channels));
        _channels = channels;
        _hop = (rate + 5) / 10;
        _pre = Filter.Prefilter(rate);
        _rlb = Filter.Rlb(rate);
        _peak = new TruePeak(rate);
    }

    public void Process(ReadOnlySpan<float> samples)
    {
        double peak = _peakValue;
        for (int i = 0; i < samples.Length; i += _channels)
        {
            float left = float.IsFinite(samples[i]) ? samples[i] : 0;
            float right = _channels == 2 && float.IsFinite(samples[i + 1]) ? samples[i + 1] : 0;
            peak = _peak.Push(left, right, peak);
            double l = _rlb.Apply(_pre.Apply(left, ref _preLeft), ref _rlbLeft);
            double r = _rlb.Apply(_pre.Apply(right, ref _preRight), ref _rlbRight);
            _block += l * l + r * r;
            if (++_frames == _hop) CompleteHop();
        }
        Volatile.Write(ref _peakValue, peak);
    }

    /// <summary>Completa la interpolación al final y reinicia las ventanas cortas sem detener el integrado.</summary>
    public void EndSegment()
    {
        double peak = _peakValue;
        for (int i = 0; i < TruePeak.Taps; i++) peak = _peak.Push(0, 0, peak);
        Volatile.Write(ref _peakValue, peak);
        _frames = _windowIndex = _filled = 0;
        _block = 0;
        _preLeft = _preRight = _rlbLeft = _rlbRight = default;
    }

    public LoudnessReading Read()
    {
        double integrated;
        // El productor solo publica un bloque cada 100 ms y nunca espera a la interfaz.
        while (true)
        {
            int sequence = Volatile.Read(ref _sequence);
            if ((sequence & 1) != 0) continue;
            long count = _absoluteCount;
            double energy = _absoluteEnergy;
            if (count > 0)
            {
                double threshold = Lufs(energy / count) - 10;
                int first = Math.Clamp((int)Math.Ceiling((threshold - AbsoluteGate) * BinsPerLu), 0, BinCount - 1);
                for (int i = 0; i < first; i++)
                {
                    count -= _counts[i];
                    energy -= _energy[i];
                }
            }
            integrated = count > 0 ? Lufs(energy / count) : double.NegativeInfinity;
            Thread.MemoryBarrier();
            if (sequence == Volatile.Read(ref _sequence)) break;
        }
        double peak = Volatile.Read(ref _peakValue);
        return new(integrated, Volatile.Read(ref _momentary), Volatile.Read(ref _shortTerm),
            peak > 0 ? 20 * Math.Log10(peak) : double.NegativeInfinity);
    }

    private void CompleteHop()
    {
        _window[_windowIndex] = _block / _hop;
        if (++_windowIndex == _window.Length) _windowIndex = 0;
        _filled = Math.Min(_window.Length, _filled + 1);
        _frames = 0;
        _block = 0;

        if (_filled == _window.Length)
        {
            double sum = 0;
            foreach (double power in _window) sum += power;
            Volatile.Write(ref _shortTerm, Lufs(sum / _window.Length));
        }
        if (_filled < 4) return;
        double momentary = 0;
        for (int i = 1; i <= 4; i++) momentary += _window[(_windowIndex + _window.Length - i) % _window.Length];
        double power400 = momentary / 4, lufs = Lufs(power400);
        Volatile.Write(ref _momentary, lufs);
        if (lufs <= AbsoluteGate) return;
        int bin = Math.Clamp((int)Math.Floor((lufs - AbsoluteGate) * BinsPerLu), 0, BinCount - 1);
        Interlocked.Increment(ref _sequence);
        _absoluteEnergy += power400;
        _absoluteCount++;
        _energy[bin] += power400;
        _counts[bin]++;
        Interlocked.Increment(ref _sequence);
    }

    private static double Lufs(double power) => power > 0 ? LufsOffset + 10 * Math.Log10(power) : double.NegativeInfinity;

    private struct State { public double First, Second; }

    private readonly record struct Filter(double B0, double B1, double B2, double A1, double A2)
    {
        public double Apply(double sample, ref State state)
        {
            double result = B0 * sample + state.First;
            state.First = B1 * sample - A1 * result + state.Second;
            state.Second = B2 * sample - A2 * result;
            return result;
        }

        public static Filter Prefilter(int rate)
        {
            double k = Math.Tan(Math.PI * 1681.974450955533 / rate);
            double q = 0.7071752369554196, high = Math.Pow(10, 3.999843853973347 / 20);
            double middle = Math.Pow(high, 0.4996667741545416);
            double normal = 1 + k / q + k * k;
            return new((high + middle * k / q + k * k) / normal, 2 * (k * k - high) / normal,
                (high - middle * k / q + k * k) / normal, 2 * (k * k - 1) / normal, (1 - k / q + k * k) / normal);
        }

        public static Filter Rlb(int rate)
        {
            double k = Math.Tan(Math.PI * 38.13547087602444 / rate), q = 0.5003270373238773;
            double normal = 1 + k / q + k * k;
            return new(1, -2, 1, 2 * (k * k - 1) / normal, (1 - k / q + k * k) / normal);
        }
    }

    private sealed class TruePeak
    {
        public const int Taps = 12;
        // BS.1770-5, anexo 2, expresado en unidades de 1/8192. Dos fases son imágenes especulares.
        private static readonly short[] Phase0 = [14, 90, -161, 272, -487, 1125, 7964, -838, 390, -218, 122, -68];
        private static readonly short[] Phase1 = [-239, 240, -424, 730, -1364, 3810, 6388, -1641, 832, -477, 271, -155];
        private static readonly float[][] Phases =
            [Normalize(Phase0, false), Normalize(Phase1, false), Normalize(Phase1, true), Normalize(Phase0, true)];
        private readonly float[] _left = new float[Taps * 2], _right = new float[Taps * 2];
        private readonly int _step;
        private int _head;

        public TruePeak(int rate) => _step = rate >= 96000 ? 2 : 1;

        private static float[] Normalize(short[] phase, bool mirror)
        {
            var result = new float[Taps];
            for (int i = 0; i < result.Length; i++) result[i] = phase[mirror ? Taps - 1 - i : i] / 8192f;
            return result;
        }

        public double Push(float left, float right, double peak)
        {
            peak = Math.Max(peak, Math.Max(Math.Abs(left), Math.Abs(right)));
            _head = _head == 0 ? Taps - 1 : _head - 1;
            _left[_head] = _left[_head + Taps] = left;
            _right[_head] = _right[_head + Taps] = right;
            for (int phase = 0; phase < Phases.Length; phase += _step)
            {
                float l = 0, r = 0;
                var weights = Phases[phase];
                for (int tap = 0; tap < Taps; tap++)
                {
                    float weight = weights[tap];
                    l += _left[_head + tap] * weight;
                    r += _right[_head + tap] * weight;
                }
                peak = Math.Max(peak, Math.Max(Math.Abs(l), Math.Abs(r)));
            }
            return peak;
        }
    }
}
