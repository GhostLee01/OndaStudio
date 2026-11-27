namespace OndaStudio.Core.Audio;

/// <summary>
/// Resumen de picos (mínimo y máximo por bloque) en varios niveles de detalle.
/// Crece mientras se graba o se lee un archivo y permite dibujar horas de audio
/// sin tener las muestras en memoria: una hora estéreo a 48 kHz ocupa unos 15 MB.
/// Se puede escribir desde un hilo y leer desde otro.
/// </summary>
public sealed class PeakStore
{
    public const int BlockSize = 256;
    private const int Factor = 4;

    private readonly object _lock = new();
    private readonly List<Level>[] _levels;
    private readonly float[] _accMin;
    private readonly float[] _accMax;
    private int _accCount;
    private long _frames;

    public PeakStore(int channels, int sampleRate)
    {
        Channels = channels;
        SampleRate = sampleRate;
        _levels = new List<Level>[channels];
        for (int c = 0; c < channels; c++) _levels[c] = [new Level()];
        _accMin = new float[channels];
        _accMax = new float[channels];
        ResetAccumulator();
    }

    public int Channels { get; }
    public int SampleRate { get; }

    public long Frames
    {
        get { lock (_lock) return _frames; }
    }

    public void Append(ReadOnlySpan<float> interleaved)
    {
        int frames = interleaved.Length / Channels;
        lock (_lock)
        {
            for (int f = 0, i = 0; f < frames; f++)
            {
                for (int c = 0; c < Channels; c++, i++)
                {
                    float v = interleaved[i];
                    if (v < _accMin[c]) _accMin[c] = v;
                    if (v > _accMax[c]) _accMax[c] = v;
                }
                if (++_accCount == BlockSize) PushBlock();
            }
            _frames += frames;
        }
    }

    /// <summary>
    /// Rellena columnas de dibujo: la columna i cubre los frames
    /// [start + i·framesPerColumn, start + (i+1)·framesPerColumn).
    /// Devuelve cuántas columnas tienen datos.
    /// </summary>
    public int Fill(int channel, double startFrame, double framesPerColumn, Span<float> mins, Span<float> maxs)
    {
        lock (_lock)
        {
            var levels = _levels[channel];
            int L = 0;
            while (L + 1 < levels.Count && levels[L + 1].BlockFrames * 2 <= framesPerColumn && levels[L + 1].Count > 0) L++;
            var level = levels[L];
            double block = level.BlockFrames;
            int count = level.Count;
            int filled = 0;
            for (int x = 0; x < mins.Length; x++)
            {
                double s = startFrame + x * framesPerColumn;
                if (s >= (long)count * level.BlockFrames) break;
                int b0 = (int)Math.Max(0, Math.Floor(s / block));
                int b1 = (int)Math.Min(count, Math.Max(b0 + 1, Math.Ceiling((s + framesPerColumn) / block)));
                float lo = float.MaxValue, hi = float.MinValue;
                for (int b = b0; b < b1; b++)
                {
                    if (level.Min[b] < lo) lo = level.Min[b];
                    if (level.Max[b] > hi) hi = level.Max[b];
                }
                mins[x] = lo;
                maxs[x] = hi;
                filled = x + 1;
            }
            return filled;
        }
    }

    /// <summary>Pico absoluto de todo lo almacenado.</summary>
    public float PeakAbsolute()
    {
        lock (_lock)
        {
            float p = 0;
            foreach (var levels in _levels)
            {
                var level = levels[0];
                for (int b = 0; b < level.Count; b++) p = Math.Max(p, Math.Max(-level.Min[b], level.Max[b]));
            }
            return p;
        }
    }

    private void PushBlock()
    {
        for (int c = 0; c < Channels; c++) Push(c, 0, _accMin[c], _accMax[c]);
        ResetAccumulator();
    }

    private void Push(int channel, int levelIndex, float min, float max)
    {
        var levels = _levels[channel];
        if (levelIndex == levels.Count) levels.Add(new Level { BlockFrames = levels[^1].BlockFrames * Factor });
        var level = levels[levelIndex];
        level.Add(min, max);
        if (level.Count % Factor == 0)
        {
            float lo = float.MaxValue, hi = float.MinValue;
            for (int b = level.Count - Factor; b < level.Count; b++)
            {
                lo = Math.Min(lo, level.Min[b]);
                hi = Math.Max(hi, level.Max[b]);
            }
            Push(channel, levelIndex + 1, lo, hi);
        }
    }

    private void ResetAccumulator()
    {
        Array.Fill(_accMin, float.MaxValue);
        Array.Fill(_accMax, float.MinValue);
        _accCount = 0;
    }

    private sealed class Level
    {
        public long BlockFrames = BlockSize;
        public float[] Min = new float[1024];
        public float[] Max = new float[1024];
        public int Count;

        public void Add(float min, float max)
        {
            if (Count == Min.Length)
            {
                Array.Resize(ref Min, Count * 2);
                Array.Resize(ref Max, Count * 2);
            }
            Min[Count] = min;
            Max[Count] = max;
            Count++;
        }
    }
}
