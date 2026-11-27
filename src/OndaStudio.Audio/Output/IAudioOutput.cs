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

    event Action<Exception?>? Stopped;

    void Start(RenderHandler render);

    void Stop();
}
