namespace OndaStudio.Core.Audio;

internal sealed class RackDelay : RackStage
{
    private readonly float[] _ring;
    private readonly RackKind _kind;
    private readonly int _channels, _frames;
    private readonly double _base, _depth, _increment, _feedback, _wet;
    private readonly bool _identity;
    private int _head;
    private double _phase;

    public RackDelay(RackEffect effect, int rate, int channels, double bpm)
    {
        _kind = effect.Kind;
        _channels = channels;
        var v = effect.Values;
        switch (_kind)
        {
            case RackKind.Delay:
                _base = RackCatalog.DelayMilliseconds(v, bpm) * rate / 1000;
                _feedback = v[2] / 100;
                _wet = v[3] / 100;
                break;
            case RackKind.Chorus:
            case RackKind.Flanger:
                bool chorus = _kind == RackKind.Chorus;
                _base = rate * (chorus ? 0.013 : 0.0008);
                _depth = rate * v[1] / 1000;
                _increment = v[0] / rate;
                _feedback = chorus ? 0 : v[2] / 100;
                _wet = v[chorus ? 2 : 3] / 100;
                break;
            case RackKind.PitchShift:
                _base = 2;
                _depth = 0.045 * rate;
                _increment = (1 - Math.Pow(2, v[0] / 12)) / _depth;
                _wet = 1;
                _identity = v[0] == 0;
                break;
        }
        _frames = _identity || _wet == 0 ? 2 : (int)Math.Ceiling(_base + _depth) + 3;
        _ring = new float[_frames * _channels];
    }

    public override void Process(Span<float> audio)
    {
        if (_identity || _wet == 0) return;
        for (int i = 0; i < audio.Length; i += _channels)
        {
            for (int ch = 0; ch < _channels; ch++)
            {
                double processed = _kind switch
                {
                    RackKind.Delay => Read(_base, ch),
                    RackKind.PitchShift => Pitch(ch),
                    _ => Read(_base + _depth * (0.5 + 0.5 * Math.Sin(2 * Math.PI * _phase + ch * Math.PI / 2)), ch),
                };
                double dry = audio[i + ch];
                _ring[_head * _channels + ch] = (float)(dry + processed * _feedback);
                audio[i + ch] = (float)(dry * (1 - _wet) + processed * _wet);
            }
            if (++_head == _frames) _head = 0;
            _phase += _increment;
            if (_phase >= 1) _phase -= 1;
            else if (_phase < 0) _phase += 1;
        }
    }

    private double Pitch(int channel)
    {
        double phase2 = _phase + 0.5;
        if (phase2 >= 1) phase2 -= 1;
        double weight = 0.5 - 0.5 * Math.Cos(2 * Math.PI * _phase);
        return Read(_base + _phase * _depth, channel) * weight + Read(_base + phase2 * _depth, channel) * (1 - weight);
    }

    private double Read(double delay, int channel)
    {
        double position = _head - Math.Max(1, delay);
        if (position < 0) position += _frames;
        int first = (int)position, second = first + 1;
        if (second == _frames) second = 0;
        double a = _ring[first * _channels + channel], b = _ring[second * _channels + channel];
        return a + (b - a) * (position - first);
    }
}

internal sealed class RackReverb : RackStage
{
    private static readonly double[] CombMs = [29.7, 37.1, 41.1, 43.7], DiffuserMs = [5, 1.7];
    private readonly Line[][] _comb, _diffuser;
    private readonly int _channels;
    private readonly double _wet;

    private sealed class Line(int frames, double feedback)
    {
        private readonly float[] _buffer = new float[frames];
        private int _position;
        private double _damped;

        public double Comb(double input, double damping)
        {
            double delayed = _buffer[_position];
            _damped = delayed + (_damped - delayed) * damping;
            Put(input + _damped * feedback);
            return delayed;
        }

        public double Diffuse(double input)
        {
            double delayed = _buffer[_position], output = delayed - input * feedback;
            Put(input + output * feedback);
            return output;
        }

        private void Put(double value)
        {
            _buffer[_position] = (float)value;
            if (++_position == frames) _position = 0;
        }
    }

    private readonly double _damping;

    public RackReverb(int rate, int channels, double[] values)
    {
        _channels = channels;
        _damping = values[1] / 100;
        _wet = values[2] / 100;
        _comb = new Line[channels][];
        _diffuser = new Line[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            double spread = ch * 0.83;
            _comb[ch] = CombMs.Select(ms => new Line((int)(rate * (ms + spread) / 1000),
                Math.Pow(10, -3 * (ms + spread) / (1000 * values[0])))).ToArray();
            _diffuser[ch] = DiffuserMs.Select(ms => new Line((int)(rate * (ms + spread) / 1000), 0.5)).ToArray();
        }
    }

    public override void Process(Span<float> audio)
    {
        if (_wet == 0) return;
        for (int ch = 0; ch < _channels; ch++)
        {
            var comb = _comb[ch];
            var diffuser = _diffuser[ch];
            for (int i = ch; i < audio.Length; i += _channels)
            {
                double dry = audio[i], sum = 0;
                foreach (var line in comb) sum += line.Comb(dry, _damping);
                double wet = sum / comb.Length;
                foreach (var line in diffuser) wet = line.Diffuse(wet);
                audio[i] = (float)(dry * (1 - _wet) + wet * _wet);
            }
        }
    }
}
