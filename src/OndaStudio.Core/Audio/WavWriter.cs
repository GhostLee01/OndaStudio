using System.Buffers.Binary;
using System.Diagnostics;

namespace OndaStudio.Core.Audio;

/// <summary>
/// Escribe un WAV en streaming. El encabezado se actualiza cada poco y los datos se
/// envían al disco periódicamente: si el programa o el equipo se cae, el archivo
/// conserva lo grabado hasta ese momento (y <see cref="WavFile.Repair"/> lo deja exacto).
/// </summary>
public sealed class WavWriter : IDisposable
{
    /// <summary>Límite del formato WAV clásico (tamaños de 32 bits).</summary>
    public const long MaxDataBytes = uint.MaxValue - 1024;

    private readonly FileStream _stream;
    private readonly int _dataSizeOffset;
    private readonly int _headerLength;
    private readonly int _bytesPerFrame;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private byte[] _buffer = new byte[64 * 1024];
    private uint _ditherState = 0x2545F491;
    private long _dataBytes;
    private long _lastHeaderMs;
    private long _lastFlushMs;
    private bool _disposed;

    public WavWriter(string path, int sampleRate, int channels, SampleFormat format)
    {
        Path = path;
        SampleRate = sampleRate;
        Channels = channels;
        Format = format;
        _bytesPerFrame = channels * format.BytesPerSample();
        _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16, FileOptions.SequentialScan);

        bool isFloat = format.IsFloat();
        int fmtBody = isFloat ? 18 : 16;
        _headerLength = 12 + 8 + fmtBody + (isFloat ? 12 : 0) + 8;
        _dataSizeOffset = _headerLength - 4;
        WriteHeader();
    }

    public string Path { get; }
    public int SampleRate { get; }
    public int Channels { get; }
    public SampleFormat Format { get; }
    public long FramesWritten => _dataBytes / _bytesPerFrame;
    public bool IsFull => _dataBytes + _bytesPerFrame * 4096L > MaxDataBytes;

    /// <summary>Escribe muestras flotantes intercaladas.</summary>
    public void Write(ReadOnlySpan<float> interleaved)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int bytes = interleaved.Length * Format.BytesPerSample();
        if (interleaved.Length % Channels != 0) throw new ArgumentException("El bloque debe contener frames completos.", nameof(interleaved));
        if (_dataBytes + bytes > MaxDataBytes)
            throw new IOException("Se alcanzó el límite de 4 GB por archivo WAV. La toma anterior se ha conservado; inicia otra toma para continuar.");
        if (_buffer.Length < bytes) _buffer = new byte[Math.Max(bytes, _buffer.Length * 2)];
        int n = SampleConversion.Encode(interleaved, _buffer, Format, ref _ditherState);
        _stream.Write(_buffer, 0, n);
        _dataBytes += n;

        long now = _clock.ElapsedMilliseconds;
        if (now - _lastHeaderMs >= 1000) UpdateHeader(flushToDisk: now - _lastFlushMs >= 5000);
    }

    /// <summary>Actualiza los tamaños del encabezado; con flushToDisk los datos llegan físicamente al disco.</summary>
    public void UpdateHeader(bool flushToDisk)
    {
        long position = _stream.Position;
        WriteHeader();
        _stream.Position = position;
        _stream.Flush(flushToDisk);
        _lastHeaderMs = _clock.ElapsedMilliseconds;
        if (flushToDisk) _lastFlushMs = _lastHeaderMs;
    }

    private void WriteHeader()
    {
        Span<byte> h = stackalloc byte[_headerLength];
        bool isFloat = Format.IsFloat();
        int bytesPerSample = Format.BytesPerSample();
        uint data = (uint)Math.Min(_dataBytes, uint.MaxValue - _headerLength);
        int o = 0;
        WriteTag(h, ref o, "RIFF");
        WriteU32(h, ref o, (uint)(_headerLength - 8) + data);
        WriteTag(h, ref o, "WAVE");
        WriteTag(h, ref o, "fmt ");
        WriteU32(h, ref o, isFloat ? 18u : 16u);
        WriteU16(h, ref o, isFloat ? (ushort)3 : (ushort)1);
        WriteU16(h, ref o, (ushort)Channels);
        WriteU32(h, ref o, (uint)SampleRate);
        WriteU32(h, ref o, (uint)(SampleRate * Channels * bytesPerSample));
        WriteU16(h, ref o, (ushort)(Channels * bytesPerSample));
        WriteU16(h, ref o, (ushort)(bytesPerSample * 8));
        if (isFloat)
        {
            WriteU16(h, ref o, 0); // cbSize
            WriteTag(h, ref o, "fact");
            WriteU32(h, ref o, 4);
            WriteU32(h, ref o, (uint)Math.Min(FramesWritten, uint.MaxValue));
        }
        WriteTag(h, ref o, "data");
        WriteU32(h, ref o, data);
        Debug.Assert(o == _headerLength && _dataSizeOffset == _headerLength - 4);
        _stream.Position = 0;
        _stream.Write(h);
    }

    private static void WriteTag(Span<byte> h, ref int o, string tag)
    {
        for (int i = 0; i < 4; i++) h[o + i] = (byte)tag[i];
        o += 4;
    }

    private static void WriteU32(Span<byte> h, ref int o, uint v)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(h[o..], v);
        o += 4;
    }

    private static void WriteU16(Span<byte> h, ref int o, ushort v)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(h[o..], v);
        o += 2;
    }

    public void Dispose()
    {
        if (_disposed) return;
        try { UpdateHeader(flushToDisk: true); }
        finally { _disposed = true; _stream.Dispose(); }
    }

    /// <summary>Solo para pruebas: cierra el archivo sin actualizar el encabezado, como un corte de luz.</summary>
    internal void AbandonWithoutHeader()
    {
        _stream.Flush(true);
        _disposed = true;
        _stream.Dispose();
    }
}
