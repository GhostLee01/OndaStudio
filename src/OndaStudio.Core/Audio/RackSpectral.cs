namespace OndaStudio.Core.Audio;

internal sealed class FftKernel
{
    private readonly int[] _reverse;
    private readonly double[] _cos, _sin;

    public FftKernel(int size)
    {
        _reverse = new int[size];
        _cos = new double[size / 2];
        _sin = new double[size / 2];
        for (int i = 1; i < size; i++) _reverse[i] = (_reverse[i >> 1] >> 1) | ((i & 1) * (size >> 1));
        for (int i = 0; i < size / 2; i++)
        {
            double angle = -2 * Math.PI * i / size;
            _cos[i] = Math.Cos(angle);
            _sin[i] = Math.Sin(angle);
        }
    }

    public void Transform(Span<double> real, Span<double> imaginary, bool inverse = false)
    {
        int size = _reverse.Length;
        for (int i = 0; i < size; i++)
        {
            int mirror = _reverse[i];
            if (mirror <= i) continue;
            (real[i], real[mirror]) = (real[mirror], real[i]);
            (imaginary[i], imaginary[mirror]) = (imaginary[mirror], imaginary[i]);
        }
        for (int width = 2; width <= size; width *= 2)
        {
            int half = width / 2, step = size / width;
            for (int begin = 0; begin < size; begin += width)
            {
                for (int i = 0; i < half; i++)
                {
                    int a = begin + i, b = a + half, twiddle = i * step;
                    double sin = inverse ? -_sin[twiddle] : _sin[twiddle];
                    double re = real[b] * _cos[twiddle] - imaginary[b] * sin;
                    double im = real[b] * sin + imaginary[b] * _cos[twiddle];
                    real[b] = real[a] - re;
                    imaginary[b] = imaginary[a] - im;
                    real[a] += re;
                    imaginary[a] += im;
                }
            }
        }
        if (!inverse) return;
        for (int i = 0; i < size; i++)
        {
            real[i] /= size;
            imaginary[i] /= size;
        }
    }
}

internal sealed class RackSpectral : RackStage
{
    private const int Size = RackProcessor.SpectrumSize, Hop = Size / 4, Mask = Size - 1;
    private readonly FftKernel _fft = new(Size);
    private readonly double[] _window = new double[Size], _real = new double[Size], _imag = new double[Size];
    private readonly double[] _bins = new double[Size / 2 + 1];
    private readonly double[][] _input, _output;
    private readonly int _channels;
    private readonly bool _noise;
    private readonly double _floor;
    private int _cursor;

    public RackSpectral(RackEffect effect, int rate, int channels)
    {
        _channels = channels;
        _input = new double[channels][];
        _output = new double[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            _input[ch] = new double[Size];
            _output[ch] = new double[Size];
        }
        _noise = effect.Kind == RackKind.NoiseReduction;
        _floor = RackProcessor.Db(-effect.Values[0]);
        for (int i = 0; i < Size; i++) _window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Size);
        for (int i = 0; i < _bins.Length; i++)
        {
            double f = rate * (double)i / Size;
            double db = _noise ? RackCatalog.ProfileLevel(effect.NoiseProfile, f, effect.Values[2]) + effect.Values[1]
                : RackResponse.FilterDb(effect.Values, f);
            _bins[i] = RackProcessor.Db(db) * (_noise ? Size / 4.0 : 1);
        }
    }

    public override int Latency => Size;

    public override void Process(Span<float> audio)
    {
        for (int i = 0; i < audio.Length; i += _channels)
        {
            for (int ch = 0; ch < _channels; ch++)
            {
                _input[ch][_cursor] = audio[i + ch];
                audio[i + ch] = (float)_output[ch][_cursor];
                _output[ch][_cursor] = 0;
            }
            _cursor = (_cursor + 1) & Mask;
            if ((_cursor & (Hop - 1)) == 0)
                for (int ch = 0; ch < _channels; ch++) TransformChannel(_input[ch], _output[ch]);
        }
    }

    private void TransformChannel(double[] input, double[] output)
    {
        for (int i = 0; i < Size; i++)
        {
            _real[i] = input[(_cursor + i) & Mask] * _window[i];
            _imag[i] = 0;
        }
        _fft.Transform(_real, _imag);
        for (int i = 0; i < _bins.Length; i++)
        {
            double gain = _bins[i];
            if (_noise)
            {
                double power = _real[i] * _real[i] + _imag[i] * _imag[i];
                gain = Math.Sqrt(Math.Max(_floor * _floor, 1 - gain * gain / Math.Max(power, 1e-24)));
            }
            _real[i] *= gain;
            _imag[i] *= gain;
            if (i == 0 || i == Size / 2) continue;
            _real[Size - i] *= gain;
            _imag[Size - i] *= gain;
        }
        _fft.Transform(_real, _imag, inverse: true);
        // La suma de cuatro Hann al cuadrado vale 1.5 con este salto de 1/4.
        for (int i = 0; i < Size; i++) output[(_cursor + i) & Mask] += _real[i] * _window[i] * (2.0 / 3);
    }
}
