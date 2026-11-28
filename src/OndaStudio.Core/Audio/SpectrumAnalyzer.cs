namespace OndaStudio.Core.Audio;

/// <summary>FFT de muestras intercaladas con ventana Hann. Cada bin conserva el canal de mayor nivel.</summary>
public sealed class SpectrumAnalyzer
{
    private readonly int[] _reverse;
    private readonly double[] _window, _real, _imaginary, _cos, _sin;
    private readonly double _scale;

    public SpectrumAnalyzer(int size)
    {
        if (size < 4 || size > 65536 || (size & (size - 1)) != 0) throw new ArgumentOutOfRangeException(nameof(size));
        Size = size;
        _reverse = new int[size];
        _window = new double[size];
        _real = new double[size];
        _imaginary = new double[size];
        _cos = new double[size / 2];
        _sin = new double[size / 2];
        for (int i = 1; i < size; i++) _reverse[i] = (_reverse[i >> 1] >> 1) | ((i & 1) * (size >> 1));
        for (int i = 0; i < size; i++) _window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / size);
        for (int i = 0; i < size / 2; i++)
        {
            double angle = -2 * Math.PI * i / size;
            _cos[i] = Math.Cos(angle);
            _sin[i] = Math.Sin(angle);
        }
        _scale = 2 / _window.Sum();
    }

    public int Size { get; }
    public int Bins => Size / 2 + 1;

    public void Analyze(ReadOnlySpan<float> samples, int channels, Span<float> decibels)
    {
        if (channels <= 0 || samples.Length != Size * channels) throw new ArgumentException("La ventana de audio está incompleta.", nameof(samples));
        var bins = decibels[..Bins];
        bins.Clear();
        for (int channel = 0; channel < channels; channel++)
        {
            Array.Clear(_imaginary);
            for (int i = 0; i < Size; i++)
            {
                float sample = samples[i * channels + channel];
                _real[_reverse[i]] = float.IsFinite(sample) ? sample * _window[i] : 0;
            }
            for (int width = 2; width <= Size; width *= 2)
            {
                int half = width / 2, step = Size / width;
                for (int begin = 0; begin < Size; begin += width)
                {
                    for (int i = 0; i < half; i++)
                    {
                        int a = begin + i, b = a + half, twiddle = i * step;
                        double re = _real[b] * _cos[twiddle] - _imaginary[b] * _sin[twiddle];
                        double im = _real[b] * _sin[twiddle] + _imaginary[b] * _cos[twiddle];
                        _real[b] = _real[a] - re;
                        _imaginary[b] = _imaginary[a] - im;
                        _real[a] += re;
                        _imaginary[a] += im;
                    }
                }
            }
            for (int i = 0; i < bins.Length; i++)
                bins[i] = Math.Max(bins[i], (float)(_real[i] * _real[i] + _imaginary[i] * _imaginary[i]));
        }
        for (int i = 0; i < bins.Length; i++)
        {
            double scale = i == 0 || i == Size / 2 ? _scale / 2 : _scale;
            bins[i] = (float)(10 * Math.Log10(Math.Max(1e-12, bins[i] * scale * scale)));
        }
    }
}
