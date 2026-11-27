namespace OndaStudio.Audio.Input;

/// <summary>
/// Bloque capturado: muestras flotantes intercaladas con TODOS los canales del dispositivo
/// y la marca de tiempo (ticks de Stopwatch) del instante en que entró la primera muestra (0 si no se conoce).
/// </summary>
public delegate void AudioDataHandler(ReadOnlySpan<float> interleaved, long captureTicks);

/// <summary>Una entrada de audio abierta.</summary>
public interface IAudioInput : IDisposable
{
    string Description { get; }

    string DeviceName { get; }

    int SampleRate { get; }

    /// <summary>Canales del dispositivo que se entregan en cada bloque.</summary>
    int Channels { get; }

    /// <summary>Latencia de entrada estimada en milisegundos.</summary>
    double LatencyMs { get; }

    /// <summary>Huecos reportados por el dispositivo (datos perdidos por el driver).</summary>
    int Discontinuities { get; }

    /// <summary>Se invoca en el hilo de audio: el manejador debe ser rápido y no bloquear.</summary>
    event AudioDataHandler? Data;

    /// <summary>La entrada se detuvo; con excepción si fue por un error (p. ej. se desconectó).</summary>
    event Action<Exception?>? Stopped;

    void Start();

    void Stop();
}

/// <summary>
/// Entrada que va en el mismo ciclo que la salida (ASIO dúplex). Entrega el bloque recién captado justo
/// antes de pedir la salida, para escucharlo sin retraso extra. <see cref="IAudioInput.Data"/> sigue
/// llegando después, como siempre, para grabar.
/// </summary>
public interface ISameCycleInput
{
    event AudioDataHandler? EarlyData;
}
