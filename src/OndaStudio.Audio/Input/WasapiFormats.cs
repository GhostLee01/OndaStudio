using NAudio.CoreAudioApi;
using NAudio.Wave;
using OndaStudio.Core.Audio;

namespace OndaStudio.Audio.Input;

/// <summary>Utilidades compartidas por la captura y la salida WASAPI.</summary>
internal static class WasapiFormats
{
    public const int AudclntEBufferSizeNotAligned = unchecked((int)0x88890019);
    public const long TicksPerMs = 10_000;

    public sealed record Candidate(WaveFormat Format, PcmEncoding Encoding, int ValidBits);

    /// <summary>Formatos a probar en modo exclusivo, del más fiel al más compatible.</summary>
    public static IEnumerable<Candidate> Exclusive(int rate, IEnumerable<int> channelOptions)
    {
        foreach (int ch in channelOptions.Distinct())
        {
            int mask = ch == 1 ? 0x4 : ch == 2 ? 0x3 : 0;
            yield return new(new WaveFormatExtensible(rate, 32, ch, true, 32, mask), PcmEncoding.Float32, 32);
            yield return new(new WaveFormatExtensible(rate, 32, ch, false, 24, mask), PcmEncoding.Int32, 24);
            yield return new(new WaveFormatExtensible(rate, 24, ch, false, 24, mask), PcmEncoding.Int24, 24);
            yield return new(new WaveFormatExtensible(rate, 32, ch, false, 32, mask), PcmEncoding.Int32, 32);
            yield return new(new WaveFormatExtensible(rate, 16, ch, false, 16, mask), PcmEncoding.Int16, 16);
        }
    }

    /// <summary>Codificación de un formato compartido (el de mezcla de Windows suele ser flotante de 32 bits).</summary>
    public static PcmEncoding SharedEncoding(WaveFormat f) => f.BitsPerSample switch
    {
        16 => PcmEncoding.Int16,
        24 => PcmEncoding.Int24,
        _ => PcmEncoding.Float32,
    };

    /// <summary>
    /// Inicializa en modo exclusivo; si el driver pide un búfer alineado a su bloque,
    /// repite con el tamaño que propone. <paramref name="newClient"/> debe devolver un cliente sin usar.
    /// </summary>
    public static AudioClient InitializeExclusive(Func<AudioClient> newClient, WaveFormat format, double bufferMs, string deviceName)
    {
        var client = newClient();
        long period = Math.Max(client.MinimumDevicePeriod, (long)(bufferMs * TicksPerMs));
        try
        {
            try
            {
                client.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.EventCallback, period, period, format, Guid.Empty);
            }
            catch (Exception ex) when (ex.HResult == AudclntEBufferSizeNotAligned)
            {
                int frames = client.BufferSize;
                client.Dispose();
                period = (long)(10_000_000.0 * frames / format.SampleRate + 0.5);
                client = newClient();
                client.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.EventCallback, period, period, format, Guid.Empty);
            }
            return client;
        }
        catch (Exception ex)
        {
            client.Dispose();
            throw new AudioDeviceException(
                $"No se pudo abrir «{deviceName}» en modo exclusivo. Puede que otra app lo esté usando o que Windows no permita el control exclusivo (Configuración de sonido › Propiedades del dispositivo).", ex);
        }
    }

    public static Candidate? FindExclusive(Func<AudioClient> newClient, int rate, IEnumerable<int> channelOptions)
    {
        foreach (var candidate in Exclusive(rate, channelOptions))
        {
            try
            {
                using var probe = newClient();
                if (probe.IsFormatSupported(AudioClientShareMode.Exclusive, candidate.Format)) return candidate;
            }
            catch
            {
                // Formato no aceptado: se prueba el siguiente.
            }
        }
        return null;
    }
}
