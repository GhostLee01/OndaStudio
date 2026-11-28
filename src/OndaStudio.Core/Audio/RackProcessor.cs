namespace OndaStudio.Core.Audio;

internal abstract class RackStage
{
    public virtual int Latency => 0;
    public virtual float ReductionDb => 0;
    public abstract void Process(Span<float> audio);
}

/// <summary>Procesa audio intercalado. Se prepara fuera del callback y se usa desde un único hilo de audio.</summary>
public sealed class RackProcessor
{
    public const int SpectrumSize = 1024;
    private readonly RackStage[] _stages;
    private readonly RackEffect[] _effects;
    private readonly int _channels, _rate;
    private readonly double _bpm;
    private readonly Func<VstSlot, IExternalRackEffect?>? _external;
    private readonly float[] _spectrum = new float[SpectrumSize];
    private int _spectrumFrame, _spectrumState;
    private volatile float _input, _output, _reduction;
    private long _lastProcessed;
    public volatile bool CaptureSpectrum;
    public volatile bool Bypassed;

    public RackProcessor(EffectRack rack, int rate, int channels, double bpm, RackProcessor? previous = null,
        Func<VstSlot, IExternalRackEffect?>? external = null)
    {
        _channels = channels;
        _rate = rate;
        _bpm = bpm;
        _external = external;
        Settings = rack;
        Bypassed = rack.Bypassed;
        _effects = rack.Sanitize().Effects.Where(e => !e.Bypassed).ToArray();
        _stages = new RackStage[_effects.Length];
        for (int i = 0; i < _effects.Length; i++)
        {
            var effect = _effects[i];
            _stages[i] = effect.Kind == RackKind.Vst3 ? new ExternalStage(external?.Invoke(effect.Vst!))
                : previous is not null && previous._rate == rate && previous._channels == channels
                && (effect.Kind != RackKind.Delay || previous._bpm == bpm)
                && i < previous._effects.Length && Same(effect, previous._effects[i])
                ? previous._stages[i] : CreateStage(effect, rate, channels, bpm);
        }
        Latency = _stages.Sum(stage => stage.Latency);
    }

    public EffectRack Settings { get; }
    public int Channels => _channels;
    public int Latency { get; }
    public float InputPeak => _input;
    public float OutputPeak => _output;
    public float ReductionDb => _reduction;
    public long LastProcessed => Volatile.Read(ref _lastProcessed);

    public bool Matches(EffectRack rack, int rate, int channels, double bpm) => ReferenceEquals(Settings, rack)
        && _rate == rate && _channels == channels && _bpm == bpm;

    public RackProcessor Restart()
    {
        foreach (var stage in _stages)
            if (stage is ExternalStage external) external.Restart();
        return new(Settings, _rate, _channels, _bpm, external: _external) { Bypassed = Bypassed, CaptureSpectrum = CaptureSpectrum };
    }

    private sealed class ExternalStage(IExternalRackEffect? effect) : RackStage
    {
        public override int Latency => effect?.Latency ?? 0;
        public override void Process(Span<float> audio) => effect?.Process(audio);
        public void Restart() => effect?.Restart();
    }

    private static bool Same(RackEffect a, RackEffect b) => a.Kind == b.Kind && a.Values.AsSpan().SequenceEqual(b.Values)
        && a.NoiseProfile.AsSpan().SequenceEqual(b.NoiseProfile);

    public void Process(Span<float> audio)
    {
        _input = Peak(audio);
        if (CaptureSpectrum)
        {
            Interlocked.Increment(ref _spectrumState);
            int from = Math.Max(0, audio.Length - SpectrumSize * _channels);
            for (int i = from; i < audio.Length; i += _channels)
            {
                _spectrum[_spectrumFrame] = _channels == 1 ? audio[i] : (audio[i] + audio[i + 1]) * 0.5f;
                _spectrumFrame = (_spectrumFrame + 1) & (SpectrumSize - 1);
            }
            Interlocked.Increment(ref _spectrumState);
        }
        bool bypassed = Bypassed;
        float reduction = 0;
        if (!bypassed)
        {
            foreach (var stage in _stages)
            {
                stage.Process(audio);
                reduction = Math.Max(reduction, stage.ReductionDb);
            }
        }
        _reduction = reduction;
        _output = bypassed ? _input : Peak(audio);
        Volatile.Write(ref _lastProcessed, Environment.TickCount64);
    }

    public bool TryCopySpectrum(Span<float> samples)
    {
        int state = Volatile.Read(ref _spectrumState);
        if (state == 0 || (state & 1) != 0) return false;
        int start = _spectrumFrame;
        _spectrum.AsSpan(start).CopyTo(samples);
        _spectrum.AsSpan(0, start).CopyTo(samples[(SpectrumSize - start)..]);
        Thread.MemoryBarrier();
        return state == Volatile.Read(ref _spectrumState);
    }

    private static float Peak(Span<float> audio)
    {
        float peak = 0;
        foreach (float sample in audio) peak = Math.Max(peak, Math.Abs(sample));
        return peak;
    }

    private static RackStage CreateStage(RackEffect effect, int rate, int channels, double bpm)
    {
        var v = effect.Values;
        return effect.Kind switch
        {
            RackKind.Gain => new RackGain(Db(v[0])),
            RackKind.Compressor or RackKind.Gate or RackKind.DeEsser => new RackDynamics(effect, rate, channels),
            RackKind.Declick => new RackDeclick(channels, v[0] / 100),
            RackKind.ParametricEq or RackKind.GraphicEq10 or RackKind.GraphicEq30 => new RackEqualizer(RackResponse.Equalizer(effect, rate), channels),
            RackKind.FftFilter or RackKind.NoiseReduction => new RackSpectral(effect, rate, channels),
            RackKind.Reverb => new RackReverb(rate, channels, v),
            RackKind.Delay or RackKind.Chorus or RackKind.Flanger or RackKind.PitchShift => new RackDelay(effect, rate, channels, bpm),
            _ => throw new ArgumentOutOfRangeException(nameof(effect)),
        };
    }

    internal static double Db(double db) => Math.Pow(10, db / 20);

    private sealed class RackGain(double gain) : RackStage
    {
        public override void Process(Span<float> audio)
        {
            for (int i = 0; i < audio.Length; i++) audio[i] *= (float)gain;
        }
    }
}

internal sealed class RackDynamics(RackEffect effect, int rate, int channels) : RackStage
{
    private readonly double[] _low = new double[channels];
    private readonly bool _gate = effect.Kind == RackKind.Gate, _deEss = effect.Kind == RackKind.DeEsser;
    private readonly double _threshold = effect.Kind == RackKind.DeEsser ? effect.Values[1] : effect.Values[0];
    private readonly double _ratio = effect.Values[effect.Kind == RackKind.DeEsser ? 2 : 1];
    private readonly double _attack = Envelope(rate, effect.Kind == RackKind.DeEsser ? 1 : effect.Values[2]);
    private readonly double _release = Envelope(rate, effect.Kind == RackKind.DeEsser ? 45 : effect.Values[3]);
    private readonly double _cross = 1 - Math.Exp(-2 * Math.PI * Math.Min(rate * 0.45, effect.Values[0]) / rate);
    private readonly double _makeup = effect.Kind == RackKind.Compressor ? RackProcessor.Db(effect.Values[4]) : 1;
    private double _gain = 1;
    private float _reduction;
    public override float ReductionDb => _reduction;
    private static double Envelope(int rate, double milliseconds) => 1 - Math.Exp(-1000 / (rate * milliseconds));

    public override void Process(Span<float> audio)
    {
        double threshold = RackProcessor.Db(_threshold);
        double closed = _gate ? RackProcessor.Db(-_ratio) : 1;
        for (int i = 0; i < audio.Length; i += channels)
        {
            double peak = 0;
            for (int ch = 0; ch < channels; ch++)
            {
                double value = audio[i + ch];
                if (_deEss)
                {
                    _low[ch] += (value - _low[ch]) * _cross;
                    value -= _low[ch];
                }
                peak = Math.Max(peak, Math.Abs(value));
            }
            double target = _gate ? (peak >= threshold ? 1 : closed)
                : peak > threshold ? Math.Pow(peak / threshold, 1 / _ratio - 1) : 1;
            bool attack = _gate ? target > _gain : target < _gain;
            _gain += (target - _gain) * (attack ? _attack : _release);
            for (int ch = 0; ch < channels; ch++)
            {
                double low = _deEss ? _low[ch] : 0;
                audio[i + ch] = (float)(low + (audio[i + ch] - low) * _gain * _makeup);
            }
        }
        _reduction = (float)(-20 * Math.Log10(Math.Max(1e-9, _gain)));
    }
}

internal sealed class RackDeclick(int channels, double threshold) : RackStage
{
    private readonly float[] _previous = new float[channels], _middle = new float[channels];
    public override int Latency => 1;

    public override void Process(Span<float> audio)
    {
        for (int i = 0; i < audio.Length; i += channels)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                float current = audio[i + ch], previous = _previous[ch], middle = _middle[ch];
                double trend = Math.Abs(current - previous);
                double deviation = Math.Abs(middle - (previous + current) * 0.5);
                audio[i + ch] = deviation > Math.Max(threshold, trend * 3) ? (previous + current) * 0.5f : middle;
                _previous[ch] = middle;
                _middle[ch] = current;
            }
        }
    }
}
