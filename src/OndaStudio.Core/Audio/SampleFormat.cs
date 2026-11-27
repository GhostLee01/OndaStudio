namespace OndaStudio.Core.Audio;

/// <summary>Resolución con la que se guarda el audio en disco.</summary>
public enum SampleFormat
{
    Pcm16 = 16,
    Pcm24 = 24,
    Float32 = 32,
}

public static class SampleFormatExtensions
{
    public static int BytesPerSample(this SampleFormat format) => format switch
    {
        SampleFormat.Pcm16 => 2,
        SampleFormat.Pcm24 => 3,
        _ => 4,
    };

    public static bool IsFloat(this SampleFormat format) => format == SampleFormat.Float32;

    public static string Label(this SampleFormat format) => format switch
    {
        SampleFormat.Pcm16 => "16 bits",
        SampleFormat.Pcm24 => "24 bits",
        _ => "32 bits flotante",
    };
}

/// <summary>Codificación de las muestras que entrega un dispositivo de captura.</summary>
public enum PcmEncoding
{
    Float32,
    Int16,
    Int24,
    /// <summary>Entero en contenedor de 32 bits (24 o 32 bits válidos).</summary>
    Int32,
}
