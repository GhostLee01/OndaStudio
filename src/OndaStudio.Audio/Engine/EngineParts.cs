using System.Buffers;
using System.Threading.Channels;
using NAudio.Wave;
using OndaStudio.Audio.Midi;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Midi;
using OndaStudio.Core.Mixing;
using OndaStudio.Core.Project;

namespace OndaStudio.Audio.Engine;

/// <summary>Parámetros de mezcla de una pista, compartidos sin bloqueos entre la interfaz y el hilo de audio.</summary>
public sealed class TrackMix
{
    public volatile float Gain = 1f;
    public volatile float Pan;
    public volatile bool Mute;
    public volatile bool Solo;

    /// <summary>Ecualizador de pista en dB.</summary>
    public volatile float LowDb;
    public volatile float MidDb;
    public volatile float HighDb;
    public volatile RackProcessor? Rack;
    public volatile RackAudition? Audition;

    /// <summary>Se escucha la entrada a través de la pista (con su EQ, volumen y paneo).</summary>
    public volatile bool Monitor;

    /// <summary>Primera entrada del dispositivo de la pista (la misma con la que graba).</summary>
    public volatile int Input;

    /// <summary>Nivel después del fader y el paneo (L/R).</summary>
    public PeakMeter Meter { get; } = new(2);
}

public sealed record RackAudition(long From, long To, RackProcessor Processor);

/// <summary>Un envío a un bus, compartido sin bloqueos entre la interfaz y el hilo de audio.</summary>
public sealed class SendMix
{
    /// <summary>Nivel lineal del envío.</summary>
    public volatile float Level = 1f;

    /// <summary>Antes del volumen de la pista (después del EQ y el paneo).</summary>
    public volatile bool PreFader;

    /// <summary>Nivel que suena ahora, camino de <see cref="Level"/> (solo lo toca el grafo de mezcla; NaN = aún no sonó).</summary>
    internal float Smoothed = float.NaN;
}

/// <summary>
/// Valores que suenan ahora en una pista, camino de los pedidos (volumen, paneo y mute/solo).
/// Los cambios llegan en rampa de unos milisegundos: mover un fader o silenciar no suena a chasquido.
/// Solo los toca el grafo de mezcla; NaN = la pista aún no sonó (el primer valor se toma tal cual).
/// </summary>
internal sealed class MixSmoothing
{
    public float Gain = float.NaN;
    public float Left;
    public float Right;
    public float Audible;
}

/// <summary>Un envío de una pista: a qué bus va y su nivel.</summary>
public sealed record SendSetup(string Target, SendMix Mix);

/// <summary>
/// Ruteo de una pista: si es un bus (suma lo que recibe, estéreo y sin clips), a qué bus sale (null = Master) y sus envíos.
/// </summary>
public sealed record TrackRouting(bool IsBus, string? Output, IReadOnlyList<SendSetup> Sends)
{
    public static TrackRouting Master { get; } = new(false, null, []);
}

/// <summary>Un clip listo para leer: archivo absoluto y ubicación en la línea de tiempo.</summary>
public sealed record ClipSource(string Path, long Start, long Offset, long Length, ClipData? Edits = null);

/// <summary>Lo que el motor necesita saber de una pista para reproducirla (las pistas MIDI traen <paramref name="Midi"/>).</summary>
public sealed record TrackSetup(string Id, int Channels, IReadOnlyList<ClipSource> Clips, TrackMix Mix, MidiTrackSetup? Midi = null,
    TrackRouting? Routing = null, AutomationData? Automation = null, CrossfadeSpan[]? Crossfades = null)
{
    public bool IsBus => Routing?.IsBus == true;
}

/// <summary>Instrumento y clips de una pista MIDI.</summary>
public sealed record MidiTrackSetup(int Program, bool Drums, IReadOnlyList<MidiClipSource> Clips);

/// <summary>Toma MIDI terminada: notas relativas a <paramref name="Start"/>.</summary>
public sealed record RecordedMidiTake(string TrackId, long Start, long Length, List<MidiNote> Notes);

/// <summary>Toma MIDI en curso (para dibujarla mientras se graba).</summary>
public sealed record LiveMidiTake(string TrackId, long Start, List<MidiNote> Notes);

/// <summary>Pista armada para grabar: qué entradas usa y dónde se guarda la toma.</summary>
public sealed record ArmedTrack(string TrackId, int Channels, int FirstInput, string Path);

/// <summary>Toma terminada, lista para colocarse como clip.</summary>
public sealed record RecordedTake(string TrackId, string Path, long Start, long Offset, long Length, PeakStore Peaks);

/// <summary>
/// Correspondencia entre el reloj (ticks) y la línea de tiempo: «en el instante t sonaba la posición p».
/// La escribe el hilo de salida y la lee el de entrada (seqlock, sin bloqueos).
/// </summary>
internal sealed class ClockMap
{
    private int _sequence;
    private long _position;
    private long _ticks;
    private bool _valid;

    public void Update(long position, long ticks)
    {
        Interlocked.Increment(ref _sequence);
        _position = position;
        _ticks = ticks;
        _valid = true;
        Interlocked.Increment(ref _sequence);
    }

    public void Invalidate()
    {
        Interlocked.Increment(ref _sequence);
        _valid = false;
        Interlocked.Increment(ref _sequence);
    }

    public bool TryMap(long ticks, int sampleRate, out double position)
    {
        while (true)
        {
            int s1 = Volatile.Read(ref _sequence);
            if ((s1 & 1) != 0)
            {
                Thread.SpinWait(10);
                continue;
            }
            long p = _position, t = _ticks;
            bool valid = _valid;
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref _sequence) != s1) continue;
            position = valid ? p + AudioClock.TicksToFrames(ticks - t, sampleRate) : 0;
            return valid;
        }
    }

    /// <summary>Inverso de <see cref="TryMap"/>: en qué instante sonó (o sonará) una posición.</summary>
    public bool TryUnmap(long position, int sampleRate, out long ticks)
    {
        while (true)
        {
            int s1 = Volatile.Read(ref _sequence);
            if ((s1 & 1) != 0)
            {
                Thread.SpinWait(10);
                continue;
            }
            long p = _position, t = _ticks;
            bool valid = _valid;
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref _sequence) != s1) continue;
            ticks = valid ? t + AudioClock.FramesToTicks(position - p, sampleRate) : 0;
            return valid;
        }
    }
}

/// <summary>
/// Lee el audio de una pista para cualquier tramo de la línea de tiempo, componiendo sus clips
/// desde disco. Solo lo usa el hilo de lectura anticipada (nunca el hilo de audio).
/// </summary>
internal sealed class TrackReader(int channels, IReadOnlyList<ClipSource> clips, bool stereo = false, CrossfadeSpan[]? crossfades = null) : IDisposable
{
    private readonly ClipSource[] _clips = clips.OrderBy(c => c.Start).ToArray();
    private readonly Dictionary<ClipSource, OpenClip?> _open = [];
    private readonly Dictionary<ClipSource, List<FadePart>>? _fades = AssignCrossfades(clips, crossfades);
    private float[] _temp = new float[16384];

    private readonly record struct FadePart(CrossfadeSpan Span, ClipSource Other, bool Incoming);

    private static Dictionary<ClipSource, List<FadePart>>? AssignCrossfades(IReadOnlyList<ClipSource> sources, CrossfadeSpan[]? fades)
    {
        if (fades is not { Length: > 0 }) return null;
        var byId = new Dictionary<string, ClipSource>(StringComparer.Ordinal);
        foreach (var source in sources)
            if (source.Edits is { } edit) byId.TryAdd(edit.Id, source);
        var assigned = new Dictionary<ClipSource, List<FadePart>>();
        foreach (var fade in fades)
        {
            if (!fade.Enabled || !byId.TryGetValue(fade.Outgoing, out var outgoing) || !byId.TryGetValue(fade.Incoming, out var incoming))
                continue;
            Assign(outgoing, new(fade, incoming, false));
            Assign(incoming, new(fade, outgoing, true));
        }
        return assigned;

        void Assign(ClipSource source, FadePart part)
        {
            if (!assigned.TryGetValue(source, out var list)) assigned[source] = list = [];
            list.Add(part);
        }
    }

    private sealed class OpenClip(WaveFileReader reader, ClipData edits) : IDisposable
    {
        public WaveFileReader Reader { get; } = reader;
        public ISampleProvider Samples { get; } = reader.ToSampleProvider();
        public int Channels => Reader.WaveFormat.Channels;
        public long NextFrame { get; set; }
        public ClipDsp Dsp { get; } = new(edits, reader.WaveFormat.SampleRate, reader.WaveFormat.Channels);

        public void Dispose() => Reader.Dispose();
    }

    public int Channels => stereo ? 2 : channels;

    /// <summary>Rellena <paramref name="destination"/> (frames × canales de la pista) desde <paramref name="position"/>.</summary>
    public void Read(long position, Span<float> destination)
    {
        destination.Clear();
        int outputChannels = Channels;
        int frames = destination.Length / outputChannels;
        foreach (var clip in _clips)
        {
            if (clip.Edits?.Muted == true) continue;
            long from = Math.Max(position, clip.Start);
            long to = Math.Min(position + frames, clip.Start + clip.Length);
            if (to <= from) continue;
            var open = Open(clip);
            if (open is null) continue;

            long sourceFrame = clip.Offset + (from - clip.Start);
            int count = (int)(to - from);
            if (open.NextFrame != sourceFrame)
            {
                open.Reader.Position = Math.Min(sourceFrame * open.Reader.WaveFormat.BlockAlign, open.Reader.Length);
                open.NextFrame = sourceFrame;
                open.Dsp.Reset();
            }
            int srcChannels = open.Channels;
            int needed = count * srcChannels;
            if (_temp.Length < needed) _temp = new float[needed * 2];
            int read = 0;
            while (read < needed)
            {
                int n = open.Samples.Read(_temp.AsSpan(read, needed - read));
                if (n <= 0) break;
                read += n;
            }
            int got = read / srcChannels;
            open.NextFrame += got;
            open.Dsp.Process(_temp.AsSpan(0, got * srcChannels), from - clip.Start);
            if (_fades is not null && _fades.TryGetValue(clip, out var fades))
                ApplyCrossfades(fades, from, got, srcChannels);

            var target = destination.Slice((int)(from - position) * outputChannels, count * outputChannels);
            var pan = clip.Edits?.Automation?.Pan;
            for (int f = 0; f < got; f++)
            {
                int input = f * srcChannels;
                float left = _temp[input], right = _temp[input + Math.Min(1, srcChannels - 1)];
                if (channels == 1 && srcChannels > 1)
                {
                    float sum = left;
                    for (int c = 1; c < srcChannels; c++) sum += _temp[input + c];
                    left = right = sum / srcChannels;
                }
                if (outputChannels == 1)
                {
                    target[f] += left;
                    continue;
                }
                if (pan is { Length: > 0 })
                {
                    PanLaw.Gains((float)AutomationData.ValueAt(pan, sourceFrame + f), 2, out float panL, out float panR);
                    left *= panL;
                    right *= panR;
                }
                target[2 * f] += left;
                target[2 * f + 1] += right;
            }
        }
    }

    private void ApplyCrossfades(List<FadePart> fades, long from, int frames, int channels)
    {
        foreach (var fade in fades)
        {
            long start = Math.Max(from, fade.Span.Start), end = Math.Min(from + frames, fade.Span.End);
            if (end <= start || fade.Other.Edits?.Muted == true || Open(fade.Other) is null) continue;
            for (long frame = start; frame < end; frame++)
            {
                double progress = fade.Span.IncomingGain(frame);
                float gain = (float)(fade.Incoming ? progress : 1 - progress);
                int index = (int)(frame - from) * channels;
                for (int c = 0; c < channels; c++) _temp[index + c] *= gain;
            }
        }
    }

    private OpenClip? Open(ClipSource clip)
    {
        if (_open.TryGetValue(clip, out var open)) return open;
        try
        {
            open = new OpenClip(new WaveFileReader(clip.Path), clip.Edits ?? new ClipData { Length = clip.Length });
        }
        catch
        {
            open = null; // archivo ausente o dañado: la pista suena en silencio en ese tramo
        }
        _open[clip] = open;
        return open;
    }

    public void Dispose()
    {
        foreach (var o in _open.Values) o?.Dispose();
        _open.Clear();
    }
}

/// <summary>Estado de reproducción de una pista en el motor (audio desde disco, o MIDI con su sintetizador).</summary>
internal sealed class TrackPlayback : IDisposable
{
    public TrackPlayback(TrackSetup setup, int ringFrames, int sampleRate, ISynth? synth = null)
    {
        Setup = setup;
        bool clipPan = setup.Channels == 1 && setup.Clips.Any(c => c.Edits?.Automation?.Pan is { Length: > 0 });
        Channels = clipPan || setup.IsBus || setup.Midi is not null ? 2 : setup.Channels;
        Eq = new ThreeBandEq(sampleRate, Channels);
        if (setup.IsBus)
        {
            // Un bus no lee del disco: suma lo que le llega (lo hace el grafo de mezcla).
            Ring = new SpscRing(2);
            Reader = new TrackReader(2, []);
        }
        else if (setup.Midi is { } midi && synth is not null)
        {
            Midi = new MidiPlayback(synth, MidiSchedule.Build(midi.Clips, midi.Drums ? GeneralMidi.DrumChannel : 0), midi.Program, midi.Drums);
            Ring = new SpscRing(2);
            Reader = new TrackReader(Setup.Channels, []);
        }
        else
        {
            Ring = new SpscRing(ringFrames * Channels);
            Reader = new TrackReader(setup.Channels, setup.Clips, stereo: clipPan, crossfades: setup.Crossfades);
        }
    }

    /// <summary>Se reemplaza al cambiar solo el ruteo (la pista sigue leyendo sin cortes).</summary>
    public TrackSetup Setup { get; internal set; }
    public ThreeBandEq Eq { get; }
    public MixSmoothing Smooth { get; } = new();
    public TrackMix Mix => Setup.Mix;
    public int Channels { get; }
    public bool IsBus => Setup.IsBus;
    public SpscRing Ring { get; }
    public TrackReader Reader { get; }
    public MidiPlayback? Midi { get; }
    public bool IsMidi => Midi is not null;
    public long FillPosition { get; set; }
    public bool HasClips => Setup.Clips.Count > 0;

    public void Dispose() => Reader.Dispose();
}

/// <summary>
/// Escribe una toma: el hilo de entrada encola bloques (sin esperar) y un hilo propio
/// los guarda en el WAV y calcula los picos para dibujarla mientras se graba.
/// </summary>
public sealed class TakeWriter
{
    private readonly Channel<(float[] Data, int Length)> _queue =
        Channel.CreateBounded<(float[], int)>(new BoundedChannelOptions(256) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly WavWriter _writer;
    private readonly Task _task;
    private volatile bool _completed;
    private int _overruns;

    public TakeWriter(ArmedTrack track, int sampleRate, SampleFormat format, long punchIn = 0)
    {
        Track = track;
        Peaks = new PeakStore(track.Channels, sampleRate);
        RecordingFiles.CreateMarker(track.Path, track.TrackId, punchIn);
        _writer = new WavWriter(track.Path, sampleRate, track.Channels, format);
        _task = Task.Factory.StartNew(WriteLoop, TaskCreationOptions.LongRunning);
    }

    public ArmedTrack Track { get; }
    public PeakStore Peaks { get; }
    public int Overruns => Volatile.Read(ref _overruns);
    public Exception? Error { get; private set; }

    /// <summary>Toma los canales de la pista de un bloque con todos los canales del dispositivo (hilo de entrada).</summary>
    public void Push(ReadOnlySpan<float> device, int deviceChannels, int skipFrames, int maxFrames = int.MaxValue)
    {
        int frames = Math.Min(device.Length / deviceChannels - skipFrames, maxFrames);
        if (frames <= 0) return;
        int ch = Track.Channels;
        var array = ArrayPool<float>.Shared.Rent(frames * ch);
        for (int f = 0; f < frames; f++)
        {
            int src = (f + skipFrames) * deviceChannels;
            for (int c = 0; c < ch; c++) array[f * ch + c] = device[src + Math.Min(Track.FirstInput + c, deviceChannels - 1)];
        }
        Enqueue(array, frames * ch);
    }

    /// <summary>Inserta silencio (para mantener la alineación si el dispositivo perdió datos).</summary>
    public void PushSilence(int frames)
    {
        const int chunk = 8192;
        for (int done = 0; done < frames; done += chunk)
        {
            int n = Math.Min(chunk, frames - done) * Track.Channels;
            var array = ArrayPool<float>.Shared.Rent(n);
            Array.Clear(array, 0, n);
            Enqueue(array, n);
        }
    }

    private void Enqueue(float[] array, int length)
    {
        if (_queue.Writer.TryWrite((array, length))) return;
        ArrayPool<float>.Shared.Return(array);
        if (!_completed) Interlocked.Increment(ref _overruns);
    }

    private void WriteLoop()
    {
        var reader = _queue.Reader;
        try
        {
            while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var block))
                {
                    try
                    {
                        if (Error is null)
                        {
                            var span = block.Data.AsSpan(0, block.Length);
                            _writer.Write(span);
                            Peaks.Append(span);
                        }
                    }
                    catch (IOException ex)
                    {
                        Error = ex;
                    }
                    finally
                    {
                        ArrayPool<float>.Shared.Return(block.Data);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Error ??= ex;
        }
    }

    /// <summary>Cierra la toma y devuelve cuántos frames se guardaron.</summary>
    public async Task<long> CompleteAsync()
    {
        _completed = true;
        _queue.Writer.TryComplete();
        await _task.ConfigureAwait(false);
        long frames = _writer.FramesWritten;
        try
        {
            _writer.Dispose();
        }
        catch (IOException ex)
        {
            Error ??= ex;
        }
        RecordingFiles.DeleteMarker(Track.Path);
        return frames;
    }
}
