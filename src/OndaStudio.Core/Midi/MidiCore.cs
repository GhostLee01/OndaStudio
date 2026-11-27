using OndaStudio.Core.Project;

namespace OndaStudio.Core.Midi;

/// <summary>Un instrumento que se ofrece en la lista de las pistas MIDI.</summary>
public sealed record Instrument(string Name, int Program, bool Drums = false);

/// <summary>Instrumentos General MIDI más usados, con nombres en español.</summary>
public static class GeneralMidi
{
    public const int DrumChannel = 9;

    public static IReadOnlyList<Instrument> Instruments { get; } =
    [
        new("Piano de cola", 0),
        new("Piano brillante", 1),
        new("Piano eléctrico", 4),
        new("Clavecín", 6),
        new("Celesta / campanitas", 8),
        new("Vibráfono", 11),
        new("Marimba", 12),
        new("Órgano", 16),
        new("Órgano de iglesia", 19),
        new("Acordeón", 21),
        new("Guitarra acústica (nailon)", 24),
        new("Guitarra acústica (acero)", 25),
        new("Guitarra eléctrica limpia", 27),
        new("Guitarra distorsionada", 30),
        new("Bajo acústico", 32),
        new("Bajo eléctrico", 33),
        new("Bajo sintetizado", 38),
        new("Violín", 40),
        new("Violonchelo", 42),
        new("Cuerdas en pizzicato", 45),
        new("Arpa", 46),
        new("Orquesta de cuerdas", 48),
        new("Cuerdas sintetizadas", 50),
        new("Coro", 52),
        new("Trompeta", 56),
        new("Trombón", 57),
        new("Sección de metales", 61),
        new("Saxofón alto", 65),
        new("Saxofón tenor", 66),
        new("Clarinete", 71),
        new("Flauta", 73),
        new("Sintetizador cuadrado", 80),
        new("Sintetizador sierra", 81),
        new("Pad cálido", 89),
        new("Pad etéreo", 91),
        new("Batería", 0, Drums: true),
    ];

    public static int IndexOf(int program, bool drums)
    {
        for (int i = 0; i < Instruments.Count; i++)
            if (Instruments[i].Drums == drums && (drums || Instruments[i].Program == program)) return i;
        // Programa fuera de la lista (por ejemplo, de un archivo .mid): el más cercano por debajo.
        int best = 0;
        for (int i = 0; i < Instruments.Count; i++)
            if (!Instruments[i].Drums && Instruments[i].Program <= program) best = i;
        return best;
    }

    public static string NameOf(int program, bool drums) =>
        drums ? "Batería" : Instruments.FirstOrDefault(i => !i.Drums && i.Program == program)?.Name ?? $"Programa GM {program + 1}";

    private static readonly string[] NoteNames = ["Do", "Do♯", "Re", "Re♯", "Mi", "Fa", "Fa♯", "Sol", "Sol♯", "La", "La♯", "Si"];

    /// <summary>Nombre de una tecla: 60 → «Do4» (convención: Do central = Do4).</summary>
    public static string KeyName(int key) => NoteNames[((key % 12) + 12) % 12] + (key / 12 - 1);

    public static bool IsBlackKey(int key) => (((key % 12) + 12) % 12) is 1 or 3 or 6 or 8 or 10;
}

/// <summary>Un mensaje MIDI programado en la línea de tiempo (frames absolutos).</summary>
public readonly record struct ScheduledMidi(long Frame, byte Status, byte Data1, byte Data2)
{
    public bool IsNoteOff => (Status & 0xF0) == 0x80;
}

/// <summary>Lo que necesita el motor de un clip MIDI.</summary>
public sealed record MidiClipSource(long Start, long Offset, long Length, IReadOnlyList<MidiNote> Notes, bool Muted = false);

public static class MidiSchedule
{
    /// <summary>
    /// Convierte los clips de una pista en una lista ordenada de note on/off en la línea de tiempo.
    /// Solo suena lo que cae dentro de la ventana de cada clip; una nota que pasa del final del clip
    /// se corta en el borde. Ante el mismo instante, los note off van antes que los note on.
    /// </summary>
    public static ScheduledMidi[] Build(IEnumerable<MidiClipSource> clips, int channel)
    {
        var events = new List<ScheduledMidi>();
        byte on = (byte)(0x90 | (channel & 0x0F)), off = (byte)(0x80 | (channel & 0x0F));
        foreach (var clip in clips)
        {
            if (clip.Muted) continue;
            long windowEnd = clip.Offset + clip.Length;
            foreach (var note in clip.Notes)
            {
                if (note.Start < clip.Offset || note.Start >= windowEnd || note.Length <= 0) continue;
                long start = clip.Start + note.Start - clip.Offset;
                long end = clip.Start + Math.Min(note.End, windowEnd) - clip.Offset;
                if (end <= start) end = start + 1;
                events.Add(new ScheduledMidi(start, on, (byte)Math.Clamp(note.Key, 0, 127), (byte)Math.Clamp(note.Velocity, 1, 127)));
                events.Add(new ScheduledMidi(end, off, (byte)Math.Clamp(note.Key, 0, 127), 0));
            }
        }
        events.Sort((a, b) =>
        {
            int c = a.Frame.CompareTo(b.Frame);
            if (c != 0) return c;
            return b.IsNoteOff.CompareTo(a.IsNoteOff); // note off primero
        });
        return events.ToArray();
    }

    /// <summary>Primer evento en o después de <paramref name="frame"/> (búsqueda binaria).</summary>
    public static int IndexAt(ScheduledMidi[] events, long frame)
    {
        int lo = 0, hi = events.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (events[mid].Frame < frame) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}

/// <summary>
/// Convierte los mensajes que llegan de un teclado en notas, en la línea de tiempo. El pedal de
/// sostén alarga las notas hasta que se suelta (así queda grabado lo que se escuchó).
/// Seguro para varios hilos: escribe el hilo MIDI y lee la interfaz para dibujar.
/// </summary>
public sealed class MidiRecorder(string trackId, long punchIn, int sampleRate)
{
    private readonly object _gate = new();
    private readonly Dictionary<int, (long Start, int Velocity)> _open = [];
    private readonly HashSet<int> _sustained = [];
    private readonly List<MidiNote> _notes = [];
    private bool _pedal;

    public string TrackId { get; } = trackId;
    public long PunchIn { get; } = punchIn;

    /// <summary>Una nota tocada apenas antes del punto de grabación (anticipando el tiempo) se coloca en él.</summary>
    public long EarlyTolerance { get; } = sampleRate * 80L / 1000;

    public int Count
    {
        get
        {
            lock (_gate) return _notes.Count + _open.Count;
        }
    }

    /// <summary>Registra un mensaje en la posición (frames) en la que se escuchaba al tocarlo.</summary>
    public void Add(int status, int data1, int data2, long position)
    {
        int type = status & 0xF0;
        lock (_gate)
        {
            if (type == 0x90 && data2 > 0)
            {
                if (_open.ContainsKey(data1)) Close(data1, position);
                _sustained.Remove(data1);
                _open[data1] = (position, data2);
            }
            else if (type == 0x80 || type == 0x90)
            {
                if (!_open.ContainsKey(data1)) return;
                if (_pedal) _sustained.Add(data1);
                else Close(data1, position);
            }
            else if (type == 0xB0 && data1 == 64)
            {
                bool down = data2 >= 64;
                if (_pedal && !down)
                {
                    foreach (int key in _sustained) if (_open.ContainsKey(key)) Close(key, position);
                    _sustained.Clear();
                }
                _pedal = down;
            }
        }
    }

    private void Close(int key, long end)
    {
        var (start, velocity) = _open[key];
        _open.Remove(key);
        if (start < PunchIn - EarlyTolerance) return; // tocada durante el conteo previo
        start = Math.Max(start, PunchIn);
        if (end <= start) end = start + 1;
        _notes.Add(new MidiNote { Start = start - PunchIn, Length = end - start, Key = key, Velocity = velocity });
    }

    /// <summary>Copia de las notas (las que siguen pulsadas llegan hasta <paramref name="now"/>), relativas al punto de grabación.</summary>
    public List<MidiNote> Snapshot(long now)
    {
        lock (_gate)
        {
            var list = _notes.Select(n => n.Clone()).ToList();
            foreach (var (key, (start, velocity)) in _open)
            {
                if (start < PunchIn - EarlyTolerance) continue;
                long s = Math.Max(start, PunchIn);
                list.Add(new MidiNote { Start = s - PunchIn, Length = Math.Max(1, now - s), Key = key, Velocity = velocity });
            }
            return list;
        }
    }

    /// <summary>Cierra las notas pendientes y devuelve todas, ordenadas.</summary>
    public List<MidiNote> Finish(long end)
    {
        lock (_gate)
        {
            foreach (int key in _open.Keys.ToList()) Close(key, end);
            _sustained.Clear();
            _notes.Sort(MidiNoteOrder.Instance);
            return _notes.Select(n => n.Clone()).ToList();
        }
    }
}

/// <summary>Operaciones del editor de notas.</summary>
public static class MidiEdits
{
    /// <summary>Mueve el inicio de las notas a la cuadrícula. <paramref name="origin"/> alinea la cuadrícula con los compases.</summary>
    public static void Quantize(IEnumerable<MidiNote> notes, double grid, long origin = 0, double strength = 1)
    {
        if (grid <= 0) return;
        foreach (var note in notes)
        {
            double target = Math.Round((note.Start - origin) / grid) * grid + origin;
            long start = (long)Math.Round(note.Start + (target - note.Start) * Math.Clamp(strength, 0, 1));
            note.Start = Math.Max(0, start);
        }
    }

    public static void Transpose(IEnumerable<MidiNote> notes, int semitones)
    {
        foreach (var note in notes) note.Key = Math.Clamp(note.Key + semitones, 0, 127);
    }

    public static bool CanTranspose(IEnumerable<MidiNote> notes, int semitones) =>
        notes.All(n => n.Key + semitones is >= 0 and <= 127);
}
