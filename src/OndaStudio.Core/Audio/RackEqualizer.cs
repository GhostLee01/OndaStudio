namespace OndaStudio.Core.Audio;

public readonly record struct RackBiquad(double B0, double B1, double B2, double A1, double A2)
{
    public static RackBiquad Peaking(double frequency, double db, double q, int rate)
    {
        double w = 2 * Math.PI * Math.Clamp(frequency, 1, rate * 0.49) / rate;
        double a = Math.Pow(10, db / 40), alpha = Math.Sin(w) / (2 * q);
        double a0 = 1 + alpha / a, middle = -2 * Math.Cos(w) / a0;
        return new((1 + alpha * a) / a0, middle, (1 - alpha * a) / a0, middle, (1 - alpha / a) / a0);
    }

    public double Decibels(double frequency, int rate)
    {
        double w = 2 * Math.PI * frequency / rate;
        double c = Math.Cos(w), s = Math.Sin(w), c2 = Math.Cos(2 * w), s2 = Math.Sin(2 * w);
        double nr = B0 + B1 * c + B2 * c2, ni = B1 * s + B2 * s2;
        double dr = 1 + A1 * c + A2 * c2, di = A1 * s + A2 * s2;
        return 10 * Math.Log10(Math.Max(1e-12, (nr * nr + ni * ni) / (dr * dr + di * di)));
    }
}

public static class RackResponse
{
    public static RackBiquad[] Equalizer(RackEffect effect, int rate)
    {
        var values = effect.Values;
        if (effect.Kind == RackKind.ParametricEq)
            return values[1] == 0 ? [] : [RackBiquad.Peaking(values[0], values[1], values[2], rate)];
        var frequencies = effect.Kind == RackKind.GraphicEq10 ? RackCatalog.Eq10Frequencies : RackCatalog.Eq30Frequencies;
        double q = effect.Kind == RackKind.GraphicEq10 ? 1.41 : 4.32;
        return frequencies.Select((frequency, i) => (frequency, gain: values[i]))
            .Where(band => band.gain != 0 && band.frequency < rate * 0.49)
            .Select(band => RackBiquad.Peaking(band.frequency, band.gain, q, rate)).ToArray();
    }

    public static double FilterDb(double[] values, double frequency)
    {
        double low = Math.Min(values[0], values[1]), high = Math.Max(values[0], values[1]);
        double f = Math.Max(1, frequency);
        return Math.Max(-120, Math.Min(0, Math.Min(Math.Log2(f / low), Math.Log2(high / f))) * values[2]);
    }

    public static double CompressedDb(double input, double threshold, double ratio) =>
        input > threshold ? threshold + (input - threshold) / ratio : input;
}

internal sealed class RackEqualizer(RackBiquad[] filters, int channels) : RackStage
{
    private readonly double[] _state = new double[filters.Length * channels * 2];

    public override void Process(Span<float> audio)
    {
        for (int b = 0; b < filters.Length; b++)
        {
            int state = b * channels * 2;
            var cf = filters[b];
            for (int ch = 0; ch < channels; ch++)
            {
                double z1 = _state[state + ch * 2], z2 = _state[state + ch * 2 + 1];
                for (int i = ch; i < audio.Length; i += channels)
                {
                    double input = audio[i], value = cf.B0 * input + z1;
                    z1 = cf.B1 * input - cf.A1 * value + z2;
                    z2 = cf.B2 * input - cf.A2 * value;
                    audio[i] = (float)value;
                }
                _state[state + ch * 2] = Math.Abs(z1) < 1e-25 ? 0 : z1;
                _state[state + ch * 2 + 1] = Math.Abs(z2) < 1e-25 ? 0 : z2;
            }
        }
    }
}
