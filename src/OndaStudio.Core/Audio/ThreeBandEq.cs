namespace OndaStudio.Core.Audio;

/// <summary>
/// Ecualizador de tres bandas para una pista, usado en el hilo de audio y en la exportación.
/// Los cambios de ganancia se aplican poco a poco (en tramos cortos) para que no se oigan chasquidos.
/// No reserva memoria al procesar.
/// </summary>
public sealed class ThreeBandEq
{
    private const int Step = 64;
    private const double MaxChangeDb = 0.5;
    private static readonly double[] Frequencies = [120, 1000, 8000];

    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly double[] _db = new double[3];
    private readonly double[,] _k = new double[3, 5];
    private readonly double[,,] _z;
    private bool _started;

    public ThreeBandEq(int sampleRate, int channels)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _z = new double[3, channels, 2];
        for (int band = 0; band < 3; band++) Update(band);
    }

    public void Process(Span<float> interleaved, float lowDb, float midDb, float highDb)
    {
        // La primera vez se parte directamente de los valores guardados.
        if (!_started)
        {
            _started = true;
            _db[0] = lowDb; _db[1] = midDb; _db[2] = highDb;
            for (int band = 0; band < 3; band++) Update(band);
        }
        int frames = interleaved.Length / _channels;
        for (int start = 0; start < frames; start += Step)
        {
            int end = Math.Min(frames, start + Step);
            for (int band = 0; band < 3; band++)
            {
                double target = band == 0 ? lowDb : band == 1 ? midDb : highDb;
                if (_db[band] != target)
                {
                    _db[band] += Math.Clamp(target - _db[band], -MaxChangeDb, MaxChangeDb);
                    Update(band);
                }
                // Banda plana: la señal no se toca.
                if (_db[band] == 0)
                {
                    for (int c = 0; c < _channels; c++) _z[band, c, 0] = _z[band, c, 1] = 0;
                    continue;
                }
                for (int c = 0; c < _channels; c++)
                {
                    double z1 = _z[band, c, 0], z2 = _z[band, c, 1];
                    for (int f = start; f < end; f++)
                    {
                        int i = f * _channels + c;
                        double x = interleaved[i];
                        double y = _k[band, 0] * x + z1;
                        z1 = _k[band, 1] * x - _k[band, 3] * y + z2;
                        z2 = _k[band, 2] * x - _k[band, 4] * y;
                        interleaved[i] = (float)y;
                    }
                    _z[band, c, 0] = z1;
                    _z[band, c, 1] = z2;
                }
            }
        }
    }

    // RBJ peaking EQ, con las mismas frecuencias que el ecualizador de clip.
    private void Update(int band)
    {
        double frequency = Math.Min(Frequencies[band], _sampleRate * 0.4);
        double a = Math.Pow(10, _db[band] / 40), w = 2 * Math.PI * frequency / _sampleRate;
        double alpha = Math.Sin(w) / 1.4, cos = Math.Cos(w), a0 = 1 + alpha / a;
        _k[band, 0] = (1 + alpha * a) / a0;
        _k[band, 1] = -2 * cos / a0;
        _k[band, 2] = (1 - alpha * a) / a0;
        _k[band, 3] = -2 * cos / a0;
        _k[band, 4] = (1 - alpha / a) / a0;
    }
}
