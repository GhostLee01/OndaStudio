namespace OndaStudio.Core.Mixing;

/// <summary>Ganancias izquierda/derecha según el paneo.</summary>
public static class PanLaw
{
    /// <summary>
    /// Pistas mono: ley de potencia constante (−3 dB en el centro), así el volumen percibido no cambia al panear.
    /// Pistas estéreo: balance (se atenúa el lado contrario).
    /// </summary>
    public static void Gains(float pan, int channels, out float left, out float right)
    {
        pan = Math.Clamp(pan, -1f, 1f);
        if (channels == 1)
        {
            double angle = (pan + 1) * Math.PI / 4;
            left = (float)Math.Cos(angle);
            right = (float)Math.Sin(angle);
        }
        else
        {
            left = pan <= 0 ? 1f : 1f - pan;
            right = pan >= 0 ? 1f : 1f + pan;
        }
    }
}

/// <summary>
/// Búfer circular de un productor y un consumidor sin bloqueos: el hilo de disco escribe
/// y el hilo de audio lee, sin que ninguno espere al otro.
/// </summary>
public sealed class SpscRing
{
    private readonly float[] _buffer;
    private readonly int _mask;
    private long _write;
    private long _read;

    public SpscRing(int minimumCapacity)
    {
        int capacity = 1;
        while (capacity < minimumCapacity) capacity <<= 1;
        _buffer = new float[capacity];
        _mask = capacity - 1;
    }

    public int Capacity => _buffer.Length;
    public int Available => (int)(Volatile.Read(ref _write) - Volatile.Read(ref _read));
    public int Free => Capacity - Available;

    public int Write(ReadOnlySpan<float> source)
    {
        long w = _write;
        int free = Capacity - (int)(w - Volatile.Read(ref _read));
        int n = Math.Min(free, source.Length);
        int start = (int)(w & _mask);
        int first = Math.Min(n, Capacity - start);
        source[..first].CopyTo(_buffer.AsSpan(start));
        source[first..n].CopyTo(_buffer);
        Volatile.Write(ref _write, w + n);
        return n;
    }

    public int Read(Span<float> destination)
    {
        long r = _read;
        int available = (int)(Volatile.Read(ref _write) - r);
        int n = Math.Min(available, destination.Length);
        int start = (int)(r & _mask);
        int first = Math.Min(n, Capacity - start);
        _buffer.AsSpan(start, first).CopyTo(destination);
        _buffer.AsSpan(0, n - first).CopyTo(destination[first..]);
        Volatile.Write(ref _read, r + n);
        return n;
    }

    /// <summary>Descarta hasta <paramref name="count"/> muestras sin copiarlas (lo usa el consumidor).</summary>
    public int Skip(int count)
    {
        long r = _read;
        int n = Math.Min((int)(Volatile.Read(ref _write) - r), Math.Max(0, count));
        Volatile.Write(ref _read, r + n);
        return n;
    }

    /// <summary>Vacía el búfer. Solo con productor y consumidor detenidos.</summary>
    public void Reset()
    {
        Volatile.Write(ref _read, 0);
        Volatile.Write(ref _write, 0);
    }
}

/// <summary>Tempo y compás.</summary>
public sealed record TempoMap(double Bpm, int BeatsPerBar, int BeatUnit)
{
    public static TempoMap Default { get; } = new(120, 4, 4);

    public double FramesPerBeat(int sampleRate) => sampleRate * 60.0 / Bpm;

    public double FramesPerBar(int sampleRate) => FramesPerBeat(sampleRate) * BeatsPerBar;

    /// <summary>Compás y tiempo (desde 1) de una posición; las posiciones negativas son el conteo previo.</summary>
    public (long Bar, int Beat) BarBeat(long frame, int sampleRate)
    {
        long beat = (long)Math.Floor(frame / FramesPerBeat(sampleRate) + 1e-9);
        long bar = (long)Math.Floor((double)beat / BeatsPerBar);
        int inBar = (int)(beat - bar * BeatsPerBar);
        return (bar + 1, inBar + 1);
    }

    public string Format(long frame, int sampleRate)
    {
        var (bar, beat) = BarBeat(frame, sampleRate);
        return $"{bar}.{beat}";
    }
}

/// <summary>
/// Metrónomo exacto a la muestra: el clic depende solo de la posición, así que no se
/// desfasa al saltar, al parar ni durante el conteo previo.
/// </summary>
public sealed class Metronome
{
    private readonly int _sampleRate;
    private readonly float[] _accent;
    private readonly float[] _beat;
    private TempoMap _tempo = TempoMap.Default;

    public Metronome(int sampleRate)
    {
        _sampleRate = sampleRate;
        _accent = Click(sampleRate, 1760, 0.045);
        _beat = Click(sampleRate, 1320, 0.035);
    }

    public TempoMap Tempo
    {
        get => Volatile.Read(ref _tempo);
        set => Volatile.Write(ref _tempo, value);
    }

    /// <summary>Suma los clics que caen en [position, position + frames) a un búfer estéreo intercalado.</summary>
    public void Render(Span<float> stereo, long position, float gain)
    {
        if (gain <= 0) return;
        int frames = stereo.Length / 2;
        var tempo = Tempo;
        double fpb = tempo.FramesPerBeat(_sampleRate);
        long firstBeat = (long)Math.Ceiling((position - _accent.Length) / fpb);
        long lastBeat = (long)Math.Floor((position + frames - 1) / fpb);
        for (long b = firstBeat; b <= lastBeat; b++)
        {
            long beatFrame = (long)Math.Round(b * fpb);
            var click = Modulo(b, tempo.BeatsPerBar) == 0 ? _accent : _beat;
            long from = Math.Max(position, beatFrame);
            long to = Math.Min(position + frames, beatFrame + click.Length);
            for (long f = from; f < to; f++)
            {
                float v = click[f - beatFrame] * gain;
                int i = (int)(f - position) * 2;
                stereo[i] += v;
                stereo[i + 1] += v;
            }
        }
    }

    private static long Modulo(long a, long m) => ((a % m) + m) % m;

    private static float[] Click(int sampleRate, double frequency, double seconds)
    {
        int n = (int)(sampleRate * seconds);
        var data = new float[n];
        double attack = sampleRate * 0.001;
        double decay = seconds / 5;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / sampleRate;
            double envelope = Math.Min(1, i / attack) * Math.Exp(-t / decay);
            data[i] = (float)(0.8 * envelope * Math.Sin(2 * Math.PI * frequency * t));
        }
        return data;
    }
}
