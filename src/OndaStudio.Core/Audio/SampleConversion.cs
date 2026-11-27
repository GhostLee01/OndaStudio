using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace OndaStudio.Core.Audio;

/// <summary>Conversión entre muestras flotantes y PCM entero.</summary>
public static class SampleConversion
{
    /// <summary>
    /// Codifica muestras flotantes intercaladas en <paramref name="format"/>.
    /// En 16 bits aplica dither TPDF solo a las muestras que no caben exactas,
    /// así una señal que ya era de 16 bits se guarda idéntica.
    /// </summary>
    public static int Encode(ReadOnlySpan<float> source, Span<byte> destination, SampleFormat format, ref uint ditherState)
    {
        switch (format)
        {
            case SampleFormat.Pcm16:
                for (int i = 0; i < source.Length; i++)
                {
                    float s = source[i] * 32768f;
                    float r = MathF.Round(s);
                    if (s != r && !float.IsNaN(s)) r = MathF.Round(s + Tpdf(ref ditherState));
                    int v = Math.Clamp((int)r, short.MinValue, short.MaxValue);
                    BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(i * 2, 2), (short)v);
                }
                return source.Length * 2;

            case SampleFormat.Pcm24:
                for (int i = 0, p = 0; i < source.Length; i++, p += 3)
                {
                    int v = Math.Clamp((int)MathF.Round(source[i] * 8388608f), -8388608, 8388607);
                    destination[p] = (byte)v;
                    destination[p + 1] = (byte)(v >> 8);
                    destination[p + 2] = (byte)(v >> 16);
                }
                return source.Length * 3;

            default:
                MemoryMarshal.AsBytes(source).CopyTo(destination);
                return source.Length * 4;
        }
    }

    /// <summary>Codifica flotantes al formato nativo de un dispositivo de salida (sin dither).</summary>
    public static void EncodeDevice(ReadOnlySpan<float> source, Span<byte> destination, PcmEncoding encoding)
    {
        switch (encoding)
        {
            case PcmEncoding.Float32:
                MemoryMarshal.AsBytes(source).CopyTo(destination);
                break;
            case PcmEncoding.Int16:
                for (int i = 0; i < source.Length; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(i * 2, 2), (short)Math.Clamp((int)MathF.Round(source[i] * 32768f), short.MinValue, short.MaxValue));
                break;
            case PcmEncoding.Int24:
                for (int i = 0, p = 0; i < source.Length; i++, p += 3)
                {
                    int v = Math.Clamp((int)MathF.Round(source[i] * 8388608f), -8388608, 8388607);
                    destination[p] = (byte)v;
                    destination[p + 1] = (byte)(v >> 8);
                    destination[p + 2] = (byte)(v >> 16);
                }
                break;
            case PcmEncoding.Int32:
                for (int i = 0; i < source.Length; i++)
                {
                    double v = Math.Clamp(Math.Round(source[i] * 2147483648.0), int.MinValue, int.MaxValue);
                    BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(i * 4, 4), (int)v);
                }
                break;
        }
    }

    /// <summary>Decodifica bytes de un dispositivo de captura a flotantes en [-1, 1].</summary>
    public static void Decode(ReadOnlySpan<byte> source, Span<float> destination, PcmEncoding encoding)
    {
        switch (encoding)
        {
            case PcmEncoding.Float32:
                MemoryMarshal.Cast<byte, float>(source)[..destination.Length].CopyTo(destination);
                break;
            case PcmEncoding.Int16:
                for (int i = 0; i < destination.Length; i++)
                    destination[i] = BinaryPrimitives.ReadInt16LittleEndian(source.Slice(i * 2, 2)) / 32768f;
                break;
            case PcmEncoding.Int24:
                for (int i = 0, p = 0; i < destination.Length; i++, p += 3)
                {
                    int v = source[p] | (source[p + 1] << 8) | ((sbyte)source[p + 2] << 16);
                    destination[i] = v / 8388608f;
                }
                break;
            case PcmEncoding.Int32:
                for (int i = 0; i < destination.Length; i++)
                    destination[i] = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(i * 4, 4)) / 2147483648f;
                break;
        }
    }

    /// <summary>Ruido triangular de ±1 LSB (xorshift32, sin asignaciones).</summary>
    private static float Tpdf(ref uint state) => Next(ref state) - Next(ref state);

    private static float Next(ref uint state)
    {
        uint x = state == 0 ? 0x9E3779B9u : state;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        state = x;
        return (x >> 8) * (1f / 16777216f);
    }
}

/// <summary>Elige y duplica canales: del dispositivo (N canales) a mono o estéreo.</summary>
public static class ChannelRouter
{
    /// <param name="firstChannel">Índice (desde 0) del primer canal del dispositivo que se usa.</param>
    public static void Route(ReadOnlySpan<float> source, int sourceChannels, Span<float> destination, int destinationChannels, int firstChannel)
    {
        int frames = source.Length / sourceChannels;
        if (sourceChannels == destinationChannels && firstChannel == 0)
        {
            source[..(frames * sourceChannels)].CopyTo(destination);
            return;
        }
        Span<int> map = stackalloc int[destinationChannels];
        for (int c = 0; c < destinationChannels; c++) map[c] = Math.Min(firstChannel + c, sourceChannels - 1);
        for (int f = 0; f < frames; f++)
        {
            int si = f * sourceChannels;
            int di = f * destinationChannels;
            for (int c = 0; c < destinationChannels; c++) destination[di + c] = source[si + map[c]];
        }
    }
}

public static class Decibels
{
    public static double FromGain(double gain) => gain > 0 ? 20 * Math.Log10(gain) : double.NegativeInfinity;

    public static double ToGain(double db) => Math.Pow(10, db / 20);

    public static string Format(double db) =>
        double.IsFinite(db) ? $"{db:0.0} dB".Replace('-', '−') : "−∞ dB";
}
