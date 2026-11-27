namespace OndaStudio.Audio.Engine;

/// <summary>
/// Acumula el pico por canal desde el hilo de audio y lo entrega a la interfaz.
/// Sin bloqueos: el hilo de audio nunca espera a la interfaz.
/// </summary>
public sealed class PeakMeter
{
    private readonly float[] _peaks;
    private int _clipMask;

    public PeakMeter(int channels)
    {
        Channels = channels;
        _peaks = new float[channels];
    }

    public int Channels { get; }

    public void Process(ReadOnlySpan<float> interleaved)
    {
        int ch = Channels;
        Span<float> local = stackalloc float[ch];
        for (int i = 0; i < interleaved.Length; i++)
        {
            float a = Math.Abs(interleaved[i]);
            int c = i % ch;
            if (a > local[c]) local[c] = a;
        }
        for (int c = 0; c < ch; c++)
        {
            if (local[c] > Volatile.Read(ref _peaks[c])) Volatile.Write(ref _peaks[c], local[c]);
            if (local[c] >= 0.999f) Interlocked.Or(ref _clipMask, 1 << c);
        }
    }

    /// <summary>Informa el pico ya calculado de un canal (desde el hilo de audio).</summary>
    public void Offer(int channel, float peak)
    {
        if (peak > Volatile.Read(ref _peaks[channel])) Volatile.Write(ref _peaks[channel], peak);
        if (peak >= 0.999f) Interlocked.Or(ref _clipMask, 1 << channel);
    }

    /// <summary>Copia los picos desde la última lectura y los pone a cero.</summary>
    public void Read(Span<float> destination)
    {
        for (int c = 0; c < Channels && c < destination.Length; c++)
            destination[c] = Interlocked.Exchange(ref _peaks[c], 0f);
    }

    /// <summary>Canales que saturaron desde la última lectura (bit por canal).</summary>
    public int TakeClips() => Interlocked.Exchange(ref _clipMask, 0);
}
