using System.Buffers.Binary;
using System.Text;

namespace OndaStudio.Core.Audio;

/// <summary>Datos básicos del encabezado de un WAV.</summary>
public sealed record WavInfo(
    int FormatTag,
    int Channels,
    int SampleRate,
    int BitsPerSample,
    int BlockAlign,
    long DataOffset,
    long DeclaredDataLength,
    long ActualDataLength,
    long FactOffset)
{
    public long Frames => ActualDataLength / BlockAlign;
    public double Seconds => (double)Frames / SampleRate;
    public bool HeaderMatchesFile => DeclaredDataLength == ActualDataLength;
}

public static class WavFile
{
    /// <summary>Lee el encabezado. Tolera archivos sin cerrar (tamaño 0 o mayor que el archivo).</summary>
    public static WavInfo ReadInfo(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return ReadInfo(fs);
    }

    public static WavInfo ReadInfo(Stream stream)
    {
        long length = stream.Length;
        Span<byte> head = stackalloc byte[12];
        stream.Position = 0;
        stream.ReadExactly(head);
        if (Encoding.ASCII.GetString(head[..4]) != "RIFF" || Encoding.ASCII.GetString(head[8..12]) != "WAVE")
            throw new InvalidDataException("El archivo no es un WAV válido.");

        int formatTag = 0, channels = 0, sampleRate = 0, bits = 0, blockAlign = 0;
        long factOffset = -1;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> fmt = stackalloc byte[40];
        long pos = 12;
        while (pos + 8 <= length)
        {
            stream.Position = pos;
            stream.ReadExactly(chunk);
            string id = Encoding.ASCII.GetString(chunk[..4]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            long body = pos + 8;
            if (id == "fmt ")
            {
                if (size < 16) throw new InvalidDataException("El formato del WAV está incompleto.");
                int n = (int)Math.Min(size, (uint)fmt.Length);
                stream.ReadExactly(fmt[..n]);
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..]);
                sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt[4..]);
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmt[12..]);
                bits = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..]);
                if (formatTag == 0xFFFE && n >= 26) formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmt[24..]);
            }
            else if (id == "fact")
            {
                factOffset = body;
            }
            else if (id == "data")
            {
                if (blockAlign == 0) throw new InvalidDataException("El WAV no tiene bloque de formato antes de los datos.");
                long available = length - body;
                // Un WAV cerrado puede tener metadatos después de data. Una toma interrumpida
                // tiene el tamaño RIFF desactualizado y se recupera usando el tamaño físico.
                uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
                long audioBytes = size <= available && riffSize + 8L == length ? size : available;
                long actual = audioBytes / blockAlign * blockAlign;
                return new WavInfo(formatTag, channels, sampleRate, bits, blockAlign, body, size, actual, factOffset);
            }
            pos = body + size + (size & 1);
        }
        throw new InvalidDataException("El WAV no contiene datos de audio.");
    }

    /// <summary>
    /// Ajusta los tamaños del encabezado a los datos que realmente hay en disco
    /// (grabaciones interrumpidas). Devuelve true si tuvo que corregir algo.
    /// </summary>
    public static bool Repair(string path)
    {
        // Primero solo se lee: si el encabezado ya está bien no hace falta abrir para escribir.
        if (ReadInfo(path).HeaderMatchesFile) return false;
        using var fs = OpenForRepair(path);
        var info = ReadInfo(fs);
        if (info.HeaderMatchesFile) return false;

        uint data = (uint)Math.Min(info.ActualDataLength, uint.MaxValue - info.DataOffset);
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)(info.DataOffset - 8) + data);
        fs.Position = 4;
        fs.Write(u32);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, data);
        fs.Position = info.DataOffset - 4;
        fs.Write(u32);
        if (info.FactOffset > 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)Math.Min(info.Frames, uint.MaxValue));
            fs.Position = info.FactOffset;
            fs.Write(u32);
        }
        // Si quedó un fragmento de muestra incompleto al final, se descarta.
        long end = info.DataOffset + info.ActualDataLength;
        if (fs.Length > end) fs.SetLength(end);
        fs.Flush(true);
        return true;
    }

    /// <summary>
    /// Abre para escribir reintentando un momento: justo después de cerrar un archivo,
    /// el antivirus o el indexador de Windows pueden tenerlo abierto unos milisegundos.
    /// </summary>
    private static FileStream OpenForRepair(string path)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (IOException) when (clock.ElapsedMilliseconds < 1500 && File.Exists(path))
            {
                Thread.Sleep(50);
            }
        }
    }
}
