using System.Diagnostics;

namespace OndaStudio.Audio.Output;

/// <summary>
/// Pide al motor el siguiente bloque de salida (estéreo intercalado). <paramref name="audibleTicks"/>
/// es el instante (ticks de Stopwatch) en que la primera muestra del bloque sonará en el altavoz.
/// </summary>
public delegate void RenderHandler(Span<float> stereo, long audibleTicks);

/// <summary>Una salida de audio abierta. Es el reloj maestro del motor.</summary>
public interface IAudioOutput : IDisposable
{
    string Description { get; }

    string DeviceName { get; }

    int SampleRate { get; }

    /// <summary>Latencia de salida estimada en milisegundos.</summary>
    double LatencyMs { get; }

    /// <summary>Cortes detectados: el equipo no entregó un bloque a tiempo (búfer demasiado chico).</summary>
    int Glitches { get; }

    event Action<Exception?>? Stopped;

    void Start(RenderHandler render);

    void Stop();
}

/// <summary>
/// Detecta cortes por el ritmo de las llamadas del driver: si entre dos bloques pasó bastante más que
/// la duración de un bloque, el driver tuvo que repetir o callar uno (se oye como un clic).
/// </summary>
internal sealed class CallbackWatch
{
    private long _last;
    private int _glitches;

    public int Glitches => Volatile.Read(ref _glitches);

    /// <summary>Llamar al empezar cada bloque, desde el hilo de audio.</summary>
    public void Tick(int frames, int sampleRate)
    {
        long now = Stopwatch.GetTimestamp();
        long last = _last;
        _last = now;
        if (last == 0 || frames <= 0) return;
        long expected = AudioClock.FramesToTicks(frames, sampleRate);
        if (now - last > expected * 1.8 + Stopwatch.Frequency / 1000) Interlocked.Increment(ref _glitches);
    }

    /// <summary>Al detener: la próxima llamada no cuenta como hueco.</summary>
    public void Reset() => _last = 0;

    /// <summary>Corte informado por otra vía (p. ej. WASAPI compartido sin datos pendientes).</summary>
    public void Count() => Interlocked.Increment(ref _glitches);
}
