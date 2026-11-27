using System.Diagnostics;

namespace OndaStudio.Audio;

public enum AudioBackend
{
    /// <summary>WASAPI compartido: convive con otras apps; Windows convierte la frecuencia si hace falta.</summary>
    WasapiShared,
    /// <summary>WASAPI exclusivo: acceso directo al dispositivo, menor latencia, sin conversiones.</summary>
    WasapiExclusive,
    /// <summary>ASIO: entrada y salida en el mismo ciclo del driver, la menor latencia.</summary>
    Asio,
    /// <summary>Dispositivo simulado (pruebas y autoprueba, sin micrófono ni altavoces).</summary>
    Simulated,
}

public enum SimulatedInput
{
    /// <summary>Un tono con pulsos, como alguien tocando.</summary>
    Tone,
    /// <summary>La salida vuelve a la entrada con las latencias indicadas (micrófono frente al altavoz).</summary>
    Loopback,
}

/// <summary>Configuración del motor de audio.</summary>
public sealed record EngineSettings
{
    public AudioBackend Backend { get; init; } = AudioBackend.WasapiShared;

    /// <summary>Id del micrófono/entrada WASAPI, o nombre del driver ASIO. Vacío = predeterminado.</summary>
    public string? InputDeviceId { get; init; }

    /// <summary>Id de la salida WASAPI. Vacío = predeterminada. (En ASIO se usa el mismo driver.)</summary>
    public string? OutputDeviceId { get; init; }

    public int SampleRate { get; init; } = 48000;

    /// <summary>Búfer WASAPI en milisegundos (en ASIO se elige en el panel del driver).</summary>
    public double BufferMs { get; init; } = 10;

    public SimulatedInput SimulatedInput { get; init; } = SimulatedInput.Tone;
    public int SimulatedOutputLatencyFrames { get; init; } = 1440;
    public int SimulatedInputLatencyFrames { get; init; } = 720;

    /// <summary>Simulado en tiempo real (true) o lo más rápido posible (pruebas).</summary>
    public bool SimulatedRealTime { get; init; } = true;

    public bool IsWasapi => Backend is AudioBackend.WasapiShared or AudioBackend.WasapiExclusive;
}

/// <summary>Error de dispositivo con un mensaje pensado para el usuario.</summary>
public sealed class AudioDeviceException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Conversión entre frames, el reloj de alta precisión (Stopwatch/QPC) y las marcas de WASAPI.</summary>
public static class AudioClock
{
    public static long FramesToTicks(double frames, int sampleRate) => (long)Math.Round(frames * Stopwatch.Frequency / sampleRate);

    public static double TicksToFrames(long ticks, int sampleRate) => (double)ticks * sampleRate / Stopwatch.Frequency;

    /// <summary>WASAPI da las marcas QPC en unidades de 100 ns; se pasan a ticks de Stopwatch sin desbordar.</summary>
    public static long FromHundredNanoseconds(long value)
    {
        long f = Stopwatch.Frequency;
        if (f == 10_000_000) return value;
        return value / 10_000_000 * f + value % 10_000_000 * f / 10_000_000;
    }
}
