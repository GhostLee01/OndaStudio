using OndaStudio.Core.Project;
using OndaStudio.Core.Editing;

namespace OndaStudio.Core.Audio;

/// <summary>Ecualizador de tres bandas y compresor enlazado en estéreo. Se ejecuta en el lector de disco.</summary>
public sealed class ClipDsp
{
    private readonly ClipData _clip;
    private readonly int _channels;
    private readonly Biquad[][] _filters;
    private readonly double _attack, _release;
    private readonly AutomationPoint[]? _volume, _wetDry;
    private readonly float[]? _dry;
    private double _envelope;

    public ClipDsp(ClipData clip, int sampleRate, int channels)
    {
        _clip = clip;
        _channels = channels;
        if (clip.Automation?.Volume is { Length: > 0 } volume) _volume = volume;
        if (clip.Automation?.WetDry is { Length: > 0 } wetDry)
        {
            _wetDry = wetDry;
            _dry = new float[channels];
        }
        _attack = Math.Exp(-1.0 / (sampleRate * 0.010));
        _release = Math.Exp(-1.0 / (sampleRate * 0.100));
        _filters = Enumerable.Range(0, channels).Select(_ => new[]
        {
            new Biquad(sampleRate, 120, clip.LowDb),
            new Biquad(sampleRate, 1000, clip.MidDb),
            new Biquad(sampleRate, Math.Min(8000, sampleRate * 0.4), clip.HighDb)
        }).ToArray();
    }

    public void Reset()
    {
        _envelope = 0;
        foreach (var channel in _filters) foreach (var filter in channel) filter.Reset();
    }

    public void Process(Span<float> samples, long localStart)
    {
        float gain = (float)Math.Pow(10, _clip.GainDb / 20) * (_clip.Invert ? -1 : 1);
        for (int f = 0; f < samples.Length / _channels; f++)
        {
            long localFrame = localStart + f;
            long sourceFrame = _clip.Offset + localFrame;
            double peak = 0;
            for (int c = 0; c < _channels; c++)
            {
                float value = samples[f * _channels + c];
                if (_dry is not null) _dry[c] = value;
                foreach (var filter in _filters[c]) value = filter.Process(value);
                samples[f * _channels + c] = value;
                peak = Math.Max(peak, Math.Abs(value));
            }
            double compression = 1;
            if (_clip.Compressor)
            {
                double coefficient = peak > _envelope ? _attack : _release;
                _envelope = coefficient * _envelope + (1 - coefficient) * peak;
                double db = 20 * Math.Log10(Math.Max(1e-10, _envelope));
                double over = Math.Max(0, db - _clip.ThresholdDb);
                compression = Math.Pow(10, -over * (1 - 1 / _clip.Ratio) / 20);
            }
            float envelope = ClipEdits.Envelope(_clip, localFrame);
            float automationGain = 1;
            if (_volume is not null)
                automationGain = (float)Math.Pow(10, AutomationData.ValueAt(_volume, sourceFrame) / 20);
            if (_wetDry is not null)
            {
                float level = gain * envelope * automationGain;
                float wet = (float)AutomationData.ValueAt(_wetDry, sourceFrame);
                for (int c = 0; c < _channels; c++)
                {
                    int i = f * _channels + c;
                    samples[i] = level * (_dry![c] * (1f - wet) + wet * samples[i] * (float)compression);
                }
            }
            else
            {
                float multiplier = gain * (float)compression * envelope * automationGain;
                for (int c = 0; c < _channels; c++) samples[f * _channels + c] *= multiplier;
            }
        }
    }

    // RBJ peaking EQ; los filtros con 0 dB se omiten sin modificar la señal.
    private sealed class Biquad
    {
        private readonly bool _bypass;
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _z1, _z2;
        public Biquad(int rate, double frequency, double db)
        {
            _bypass = Math.Abs(db) < 0.0001;
            double a = Math.Pow(10, db / 40), w = 2 * Math.PI * frequency / rate;
            double alpha = Math.Sin(w) / 1.4, cos = Math.Cos(w), a0 = 1 + alpha / a;
            _b0 = (1 + alpha * a) / a0; _b1 = -2 * cos / a0; _b2 = (1 - alpha * a) / a0;
            _a1 = -2 * cos / a0; _a2 = (1 - alpha / a) / a0;
        }
        public void Reset() { _z1 = _z2 = 0; }
        public float Process(float x)
        {
            if (_bypass) return x;
            double y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return (float)y;
        }
    }
}

