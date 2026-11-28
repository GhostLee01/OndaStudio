using OndaStudio.Core.Mixing;

namespace OndaStudio.Audio.Engine;

/// <summary>
/// Lleva lo que entra por el micrófono al hilo de salida para escucharlo (monitoreo por software).
/// <list type="bullet">
/// <item>El hilo de entrada escribe y el de salida lee, sin bloqueos (anillo SPSC).</item>
/// <item>En ASIO entrada y salida van en el mismo ciclo: se lee lo que acaba de entrar, sin retraso extra.</item>
/// <item>En WASAPI son dos dispositivos con relojes propios: se guarda un pequeño colchón y, si los relojes
/// se separan, se recorta lo sobrante (la entrada va más rápida) o se vuelve a llenar (va más lenta).</item>
/// </list>
/// </summary>
public sealed class InputMonitor
{
    private readonly SpscRing _ring;
    private readonly int _cushion;
    private bool _priming = true;
    private double _extra;
    private double _published;
    private int _dropouts;
    private int _trims;

    /// <param name="channels">Canales del dispositivo de entrada (todos; cada pista elige los suyos).</param>
    /// <param name="cushionFrames">Colchón contra los saltos entre relojes (0 si entrada y salida van en el mismo ciclo).</param>
    /// <param name="capacityFrames">Tamaño máximo del anillo.</param>
    public InputMonitor(int channels, int cushionFrames, int capacityFrames)
    {
        Channels = Math.Max(1, channels);
        _cushion = Math.Max(0, cushionFrames);
        _ring = new SpscRing(Math.Max(capacityFrames, 4 * (_cushion + 1024)) * Channels);
    }

    public int Channels { get; }
    public int CushionFrames => _cushion;

    /// <summary>Frames que, en promedio, esperan en el anillo antes de sonar (retraso añadido al de los dispositivos).</summary>
    public double ExtraFrames => Volatile.Read(ref _published);

    /// <summary>Veces que el anillo se quedó vacío (se oyó un hueco).</summary>
    public int Dropouts => Volatile.Read(ref _dropouts);

    /// <summary>Veces que se recortó lo sobrante para no acumular retraso.</summary>
    public int Trims => Volatile.Read(ref _trims);

    /// <summary>Hilo de entrada: bloque intercalado con todos los canales. Si no cabe, se descarta el resto.</summary>
    public void Write(ReadOnlySpan<float> interleaved) => _ring.Write(interleaved);

    /// <summary>
    /// Hilo de salida: llena <paramref name="destination"/> (frames × canales). Devuelve false (y silencio)
    /// mientras se reúne el colchón o si la entrada no llegó a tiempo.
    /// </summary>
    public bool Read(Span<float> destination)
    {
        int frames = destination.Length / Channels;
        int available = _ring.Available / Channels;
        if (_priming)
        {
            if (available < frames + _cushion)
            {
                destination.Clear();
                return false;
            }
            _priming = false;
        }
        else if (available < frames)
        {
            // La entrada se atrasó: hueco de silencio y se vuelve a juntar el colchón.
            destination.Clear();
            _priming = true;
            Interlocked.Increment(ref _dropouts);
            return false;
        }

        // La entrada se adelantó (o nadie leyó un rato): se tira lo viejo para no sumar retraso.
        int slack = Math.Max(frames, _cushion);
        if (available > frames + _cushion + 2 * slack)
        {
            int excess = available - frames - _cushion;
            _ring.Skip(excess * Channels);
            available -= excess;
            Interlocked.Increment(ref _trims);
        }

        _ring.Read(destination[..(frames * Channels)]);
        _extra = _extra == 0 ? available - frames : 0.95 * _extra + 0.05 * (available - frames);
        Volatile.Write(ref _published, _extra);
        return true;
    }

    /// <summary>
    /// Suma a <paramref name="track"/> (frames × <paramref name="trackChannels"/>) los canales de entrada de la pista,
    /// tomados de <paramref name="block"/> desde el frame <paramref name="offset"/>. Igual que al grabar:
    /// mono usa la entrada elegida; estéreo, esa y la siguiente.
    /// </summary>
    public static void AddInput(ReadOnlySpan<float> block, int deviceChannels, int offset, Span<float> track, int trackChannels,
        int frames, int firstInput, bool duplicateMono = false)
    {
        int first = Math.Clamp(firstInput, 0, Math.Max(0, deviceChannels - (duplicateMono ? 1 : trackChannels)));
        for (int f = 0; f < frames; f++)
        {
            int src = (offset + f) * deviceChannels;
            for (int c = 0; c < trackChannels; c++)
                track[f * trackChannels + c] += block[src + Math.Min(first + (duplicateMono ? 0 : c), deviceChannels - 1)];
        }
    }
}
