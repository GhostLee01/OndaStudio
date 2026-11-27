using System.Diagnostics;
using NAudio.Midi;
using OndaStudio.Core.Midi;
using OndaStudio.Core.Project;

namespace OndaStudio.Audio.Midi;

public sealed record MidiInputInfo(int Index, string Name);

/// <summary>Teclados y controladores MIDI conectados (API clásica de Windows, compatible con casi todos).</summary>
public static class MidiDevices
{
    public static IReadOnlyList<MidiInputInfo> Inputs()
    {
        var list = new List<MidiInputInfo>();
        try
        {
            for (int i = 0; i < MidiIn.NumberOfDevices; i++)
            {
                string name;
                try
                {
                    name = MidiIn.DeviceInfo(i).ProductName;
                }
                catch
                {
                    name = $"Entrada MIDI {i + 1}";
                }
                list.Add(new MidiInputInfo(i, name));
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"MIDI: {ex.Message}");
        }
        return list;
    }
}

/// <summary>
/// Un teclado MIDI abierto. Cada mensaje llega con el instante (ticks del Stopwatch) en que se
/// recibió: el motor lo usa para colocar la nota donde se estaba escuchando.
/// </summary>
public sealed class MidiInputPort : IDisposable
{
    private readonly MidiIn _input;

    public delegate void MessageHandler(int status, int data1, int data2, long ticks);

    public MidiInputPort(MidiInputInfo device)
    {
        Device = device;
        try
        {
            _input = new MidiIn(device.Index);
        }
        catch (Exception ex)
        {
            throw new AudioDeviceException($"No se pudo abrir «{device.Name}». Puede que otra aplicación lo esté usando. ({ex.Message})", ex);
        }
        _input.MessageReceived += OnMessage;
        _input.Start();
    }

    public MidiInputInfo Device { get; }

    public event MessageHandler? Received;

    private void OnMessage(object? sender, MidiInMessageEventArgs e)
    {
        long ticks = Stopwatch.GetTimestamp();
        int raw = e.RawMessage;
        int status = raw & 0xFF;
        if (status < 0x80 || status >= 0xF0) return; // reloj, sensado activo, sysex: no se usan
        Received?.Invoke(status, (raw >> 8) & 0x7F, (raw >> 16) & 0x7F, ticks);
    }

    public void Dispose()
    {
        _input.MessageReceived -= OnMessage;
        try
        {
            _input.Stop();
            _input.Close();
        }
        catch
        {
        }
        _input.Dispose();
    }
}

/// <summary>Una pista leída de un archivo .mid, ya en frames del proyecto.</summary>
public sealed record ImportedMidiTrack(string Name, int Program, bool Drums, List<MidiNote> Notes, long Length);

public sealed record ImportedMidiFile(IReadOnlyList<ImportedMidiTrack> Tracks, double Bpm, int BeatsPerBar, int BeatUnit);

/// <summary>Lectura y escritura de archivos MIDI estándar (.mid).</summary>
public static class MidiFiles
{
    public static readonly string[] Extensions = [".mid", ".midi"];

    /// <summary>
    /// Lee un .mid respetando sus cambios de tempo: cada nota se convierte a segundos y luego a frames.
    /// Separa por pista y canal (el canal 10 es batería).
    /// </summary>
    public static ImportedMidiFile Import(string path, int sampleRate)
    {
        MidiFile file;
        try
        {
            file = new MidiFile(path, false);
        }
        catch (Exception ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException and not UnauthorizedAccessException)
        {
            throw new InvalidDataException("El archivo no es un MIDI estándar válido: " + ex.Message, ex);
        }
        int ppq = Math.Max(1, file.DeltaTicksPerQuarterNote);

        // Mapa de tempo: (tick, µs por negra), de todas las pistas.
        var tempos = new SortedDictionary<long, int>();
        int beats = 4, unit = 4;
        bool signatureSeen = false;
        for (int t = 0; t < file.Tracks; t++)
        {
            foreach (var e in file.Events[t])
            {
                if (e is TempoEvent tempo) tempos[e.AbsoluteTime] = Math.Max(1, tempo.MicrosecondsPerQuarterNote);
                else if (e is TimeSignatureEvent sig && !signatureSeen)
                {
                    signatureSeen = true;
                    beats = Math.Clamp(sig.Numerator, 1, 16);
                    unit = 1 << Math.Clamp(sig.Denominator, 1, 4);
                }
            }
        }
        if (!tempos.ContainsKey(0)) tempos[0] = tempos.Count > 0 ? tempos.First().Value : 500000;
        var points = tempos.ToArray();
        var seconds = new double[points.Length];
        for (int i = 1; i < points.Length; i++)
            seconds[i] = seconds[i - 1] + (points[i].Key - points[i - 1].Key) * points[i - 1].Value / 1e6 / ppq;

        long Frames(long tick)
        {
            int i = points.Length - 1;
            while (i > 0 && points[i].Key > tick) i--;
            double s = seconds[i] + (tick - points[i].Key) * points[i].Value / 1e6 / ppq;
            return (long)Math.Round(s * sampleRate);
        }

        var tracks = new List<ImportedMidiTrack>();
        for (int t = 0; t < file.Tracks; t++)
        {
            string? trackName = file.Events[t].OfType<TextEvent>().FirstOrDefault(x => x.MetaEventType == MetaEventType.SequenceTrackName)?.Text?.Trim();
            var programs = new Dictionary<int, int>();
            var byChannel = new SortedDictionary<int, List<MidiNote>>();
            foreach (var e in file.Events[t])
            {
                if (e is PatchChangeEvent patch && !programs.ContainsKey(patch.Channel)) programs[patch.Channel] = Math.Clamp(patch.Patch, 0, 127);
                if (e is not NoteOnEvent on || on.Velocity == 0) continue;
                long startTick = on.AbsoluteTime;
                long endTick = on.OffEvent?.AbsoluteTime ?? startTick + ppq / 2;
                long start = Frames(startTick), end = Math.Max(start + 1, Frames(endTick));
                if (!byChannel.TryGetValue(on.Channel, out var notes)) byChannel[on.Channel] = notes = [];
                notes.Add(new MidiNote { Start = start, Length = end - start, Key = Math.Clamp(on.NoteNumber, 0, 127), Velocity = Math.Clamp(on.Velocity, 1, 127) });
            }
            foreach (var (channel, notes) in byChannel)
            {
                bool drums = channel == 10;
                int program = programs.TryGetValue(channel, out int p) ? p : 0;
                notes.Sort(MidiNoteOrder.Instance);
                string name = drums ? "Batería" : !string.IsNullOrEmpty(trackName) ? trackName! : GeneralMidi.NameOf(program, false);
                if (byChannel.Count > 1 && !drums && !string.IsNullOrEmpty(trackName)) name += $" (canal {channel})";
                tracks.Add(new ImportedMidiTrack(name, program, drums, notes, notes.Max(n => n.End)));
            }
        }
        if (tracks.Count == 0) throw new InvalidDataException("El archivo MIDI no contiene notas.");
        double bpm = Math.Clamp(Math.Round(60e6 / points[0].Value, 1), 20, 300);
        return new ImportedMidiFile(tracks, bpm, beats, unit is 2 or 4 or 8 or 16 ? unit : 4);
    }

    /// <summary>Escribe notas como un .mid de una pista (para probar la importación y para exportar).</summary>
    public static void Export(string path, IEnumerable<(IReadOnlyList<MidiNote> Notes, int Program, bool Drums, string Name)> tracks, double bpm, int sampleRate, int ppq = 480)
    {
        var collection = new MidiEventCollection(1, ppq);
        double ticksPerFrame = ppq * bpm / 60.0 / sampleRate;
        int index = 0;
        foreach (var (notes, program, drums, name) in tracks)
        {
            var list = collection.AddTrack();
            int channel = drums ? 10 : Math.Min(16, index + 1 + (index >= 9 ? 1 : 0));
            if (index == 0) list.Add(new TempoEvent((int)Math.Round(60e6 / bpm), 0));
            list.Add(new TextEvent(name, MetaEventType.SequenceTrackName, 0));
            if (!drums) list.Add(new PatchChangeEvent(0, channel, program));
            foreach (var note in notes)
            {
                long start = (long)Math.Round(note.Start * ticksPerFrame);
                long length = Math.Max(1, (long)Math.Round(note.Length * ticksPerFrame));
                list.Add(new NoteOnEvent(start, channel, note.Key, note.Velocity, (int)length));
                list.Add(new NoteEvent(start + length, channel, MidiCommandCode.NoteOff, note.Key, 0));
            }
            index++;
        }
        collection.PrepareForExport();
        MidiFile.Export(path, collection);
    }
}
