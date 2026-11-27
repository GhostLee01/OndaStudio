using NAudio.Wave;
using OndaStudio.Audio;
using OndaStudio.Audio.Engine;
using OndaStudio.Audio.Files;
using OndaStudio.Audio.Midi;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Midi;
using OndaStudio.Core.Project;

namespace OndaStudio.Tests;

public sealed class Phase4Tests : IDisposable
{
    private const int Rate = 48000;
    private readonly string _dir = Directory.CreateTempSubdirectory("onda-fase4-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static MidiNote Note(long start, long length, int key = 60, int velocity = 100) => new() { Start = start, Length = length, Key = key, Velocity = velocity };

    private static float Peak(ReadOnlySpan<float> data)
    {
        float peak = 0;
        foreach (float v in data) peak = Math.Max(peak, Math.Abs(v));
        return peak;
    }

    [Fact]
    public void Schedule_RespectsClipWindowAndPutsNoteOffFirst()
    {
        var notes = new List<MidiNote> { Note(0, 100, 60), Note(100, 100, 62), Note(450, 200, 64), Note(900, 50, 65) };
        // Ventana del clip: frames 100..600 del origen, colocada en la línea de tiempo en 1000.
        var events = MidiSchedule.Build([new MidiClipSource(1000, 100, 500, notes)], 0);
        Assert.Equal([(1000L, 0x90), (1100L, 0x80), (1350L, 0x90), (1500L, 0x80)], events.Select(e => (e.Frame, (int)e.Status)).ToArray());
        Assert.Equal(64, events[2].Data1); // la nota que cruza el final se corta en el borde (1500)
        // Una nota que termina justo donde empieza otra: primero el note off.
        var touching = MidiSchedule.Build([new MidiClipSource(0, 0, 400, [Note(0, 100, 60), Note(100, 100, 60)])], 0);
        Assert.True(touching[1].IsNoteOff && touching[1].Frame == 100 && !touching[2].IsNoteOff);
        Assert.Empty(MidiSchedule.Build([new MidiClipSource(0, 0, 400, notes, Muted: true)], 0));
        Assert.Equal(2, MidiSchedule.IndexAt(events, 1101));
    }

    [Fact]
    public void Recorder_SustainPedalAndCountIn()
    {
        var recorder = new MidiRecorder("t", punchIn: 48000, Rate);
        recorder.Add(0x90, 50, 90, 10000);          // durante el conteo: se descarta
        recorder.Add(0x80, 50, 0, 20000);
        recorder.Add(0x90, 60, 100, 48000 - 1000);  // un poco antes del punto: se coloca en él
        recorder.Add(0x80, 60, 0, 50000);
        recorder.Add(0xB0, 64, 127, 51000);         // pedal abajo
        recorder.Add(0x90, 62, 80, 52000);
        recorder.Add(0x80, 62, 0, 53000);           // soltada, pero el pedal la sostiene
        recorder.Add(0xB0, 64, 0, 60000);           // pedal arriba: termina aquí
        recorder.Add(0x90, 64, 70, 61000);          // queda pulsada al parar
        var notes = recorder.Finish(70000);
        Assert.Equal(3, notes.Count);
        Assert.Equal((0L, 2000L, 60), (notes[0].Start, notes[0].Length, notes[0].Key));
        Assert.Equal((4000L, 8000L, 62), (notes[1].Start, notes[1].Length, notes[1].Key));
        Assert.Equal((13000L, 9000L, 64), (notes[2].Start, notes[2].Length, notes[2].Key));
    }

    [Fact]
    public void BuiltInSynth_PlaysScheduledNotesAndNothingHangsAfterSeek()
    {
        var synth = SynthFactory.BuiltIn.Create(Rate);
        var events = MidiSchedule.Build([new MidiClipSource(0, 0, Rate * 4, [Note(4800, Rate * 3, 57)])], 0);
        var playback = new MidiPlayback(synth, events, program: 0, drums: false);
        var left = new float[4800];
        var right = new float[4800];
        playback.Render(0, left, right);
        Assert.Equal(0, Peak(left));                 // antes de la nota: silencio
        playback.Render(4800, left, right);
        Assert.True(Peak(left) > 0.01f);             // la nota suena
        // Salto a un punto sin notas: la nota que sonaba se apaga sola (no queda colgada).
        for (long p = Rate * 5; p < Rate * 8; p += 4800) playback.Render(p, left, right);
        Assert.True(Peak(left) < 1e-3f, $"pico {Peak(left)}");
        Assert.Equal(0, synth.ActiveVoices);
    }

    [Fact]
    public void BuiltInSynth_DrumsAndEveryFamilyProduceSound()
    {
        foreach (int program in new[] { 0, 4, 11, 16, 24, 30, 33, 48, 56, 65, 73, 80, 81, 89 })
        {
            var synth = SynthFactory.BuiltIn.Create(Rate);
            synth.Message(0xC0, program, 0);
            synth.Message(0x90, 60, 100);
            var l = new float[9600];
            var r = new float[9600];
            synth.Render(l, r);
            Assert.True(Peak(l) is > 0.005f and < 1.5f, $"programa {program}: {Peak(l)}");
        }
        var drums = SynthFactory.BuiltIn.Create(Rate);
        foreach (int key in new[] { 36, 38, 42, 46, 49 }) drums.Message(0x99, key, 110);
        var dl = new float[9600];
        drums.Render(dl, new float[9600]);
        Assert.True(Peak(dl) > 0.01f);
    }

    [Fact]
    public async Task Engine_MidiTrackPlaysAndKeyboardSoundsWhileStopped()
    {
        using var engine = new AudioEngine();
        engine.Open(new EngineSettings { Backend = AudioBackend.Simulated, SampleRate = Rate, SimulatedRealTime = false }, false);
        engine.MetronomeEnabled = false;
        var mix = new TrackMix();
        var setup = new MidiTrackSetup(0, false, [new MidiClipSource(0, 0, Rate * 2, [Note(0, Rate, 60), Note(Rate / 2, Rate, 67)])]);
        engine.SetTracks([new TrackSetup("midi", 2, [], mix, setup)]);

        // Parado: lo que llega del teclado suena en la pista monitorizada.
        var peaks = new float[2];
        engine.MasterMeter.Read(peaks);
        engine.MonitorTrackId = "midi";
        engine.ReceiveMidi(0x90, 64, 100, System.Diagnostics.Stopwatch.GetTimestamp());
        await Task.Delay(150);
        engine.MasterMeter.Read(peaks);
        Assert.True(peaks[0] > 0.01f, $"en vivo {peaks[0]}");
        engine.ReceiveMidi(0x80, 64, 0, System.Diagnostics.Stopwatch.GetTimestamp());
        await Task.Delay(500);

        engine.Play(0);
        await Task.Delay(200);
        engine.MasterMeter.Read(peaks);
        Assert.True(peaks[0] > 0.01f, $"reproducción {peaks[0]}");
        engine.Stop();
        Assert.Equal(0, engine.Underruns);
    }

    [Fact]
    public async Task Engine_RecordsMidiWhereItWasHeard()
    {
        using var engine = new AudioEngine();
        engine.Open(new EngineSettings
        {
            Backend = AudioBackend.Simulated, SampleRate = Rate, SimulatedRealTime = false,
            SimulatedOutputLatencyFrames = 2400, SimulatedInputLatencyFrames = 960,
        }, false);
        engine.SetTracks([new TrackSetup("midi", 2, [], new TrackMix(), new MidiTrackSetup(0, false, []))]);
        engine.StartRecording(Rate, [], countInBars: 1, Core.Audio.SampleFormat.Float32, null, 0, ["midi"]);
        Assert.False(engine.InputEnabled); // solo MIDI: el micrófono no se abre
        var timeout = DateTime.UtcNow.AddSeconds(20);
        while (engine.Position < Rate * 2 && DateTime.UtcNow < timeout) await Task.Delay(5);
        // Se toca exactamente cuando suena el frame 1,5 s (y se suelta en 1,75 s).
        Assert.True(engine.TryTicksAt(Rate * 3 / 2, out long on));
        Assert.True(engine.TryTicksAt(Rate * 7 / 4, out long off));
        engine.ReceiveMidi(0x90, 72, 100, on);
        engine.ReceiveMidi(0x80, 72, 0, off);
        await engine.StopRecordingAsync();
        var take = Assert.Single(engine.LastMidiTakes);
        var note = Assert.Single(take.Notes);
        Assert.Equal(Rate, take.Start);
        Assert.InRange(note.Start, Rate / 2 - 1, Rate / 2 + 1);
        Assert.InRange(note.Length, Rate / 4 - 2, Rate / 4 + 2);
    }

    [Fact]
    public void MidiFile_RoundTripKeepsTimingProgramAndDrums()
    {
        string path = Path.Combine(_dir, "prueba.mid");
        var melody = new List<MidiNote> { Note(0, Rate / 2, 60, 90), Note(Rate / 2, Rate / 2, 64, 80), Note(Rate, Rate, 67, 70) };
        var beat = new List<MidiNote> { Note(0, Rate / 8, 36), Note(Rate / 2, Rate / 8, 38) };
        MidiFiles.Export(path, [(melody, 24, false, "Guitarra"), (beat, 0, true, "Batería")], bpm: 100, Rate);
        var file = MidiFiles.Import(path, Rate);
        Assert.Equal(100, file.Bpm, 1);
        var guitar = file.Tracks.Single(t => !t.Drums);
        var drums = file.Tracks.Single(t => t.Drums);
        Assert.Equal(24, guitar.Program);
        Assert.Equal("Guitarra", guitar.Name);
        Assert.Equal(melody.Select(n => n.Key), guitar.Notes.Select(n => n.Key));
        for (int i = 0; i < melody.Count; i++)
        {
            Assert.InRange(guitar.Notes[i].Start, melody[i].Start - 60, melody[i].Start + 60); // resolución de 480 ppq
            Assert.InRange(guitar.Notes[i].Length, melody[i].Length - 60, melody[i].Length + 60);
            Assert.Equal(melody[i].Velocity, guitar.Notes[i].Velocity);
        }
        Assert.Equal([36, 38], drums.Notes.Select(n => n.Key));
        Assert.Throws<InvalidDataException>(() => MidiFiles.Import(WriteText("no.mid", "no es midi"), Rate));
    }

    private string WriteText(string name, string text)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void Export_IncludesMidiTracksAndRespectsMute()
    {
        var project = new ProjectData { SampleRate = Rate };
        var track = new TrackData { IsMidi = true, Channels = 2, Program = 0, Clips = [new ClipData { Start = 0, Length = Rate, Notes = [Note(0, Rate / 2, 60)] }] };
        project.Tracks.Add(track);
        string projectPath = Path.Combine(_dir, "p.ondaproj");
        string output = Path.Combine(_dir, "mix.wav");
        double peak = AudioFiles.RenderMix(project, projectPath, output, 0, Rate);
        Assert.True(peak > 0.01, $"pico {peak}");
        track.Mute = true;
        Assert.Equal(0, AudioFiles.RenderMix(project, projectPath, Path.Combine(_dir, "mute.wav"), 0, Rate));
        using var reader = new WaveFileReader(output);
        Assert.Equal(Rate, reader.SampleCount);
    }

    [Fact]
    public void Split_MidiClipKeepsEachNoteInOnePiece()
    {
        var clip = new ClipData { Start = 1000, Length = 4000, Notes = [Note(0, 500, 60), Note(1500, 1000, 62), Note(3000, 500, 64)] };
        var right = ClipEdits.Split(clip, 3000); // corte a 2000 frames del inicio
        Assert.Equal([60, 62], clip.Notes!.Select(n => n.Key));
        Assert.Equal([64], right.Notes!.Select(n => n.Key));
        Assert.Equal((3000L, 2000L, 2000L), (right.Start, right.Offset, right.Length));
        // Copiar duplica las notas (no comparten objetos).
        var copy = ClipEdits.Copy(clip);
        copy.Notes![0].Key = 30;
        Assert.Equal(60, clip.Notes[0].Key);
    }

    [Fact]
    public void History_MergesRepeatedNudgesIntoOneUndo()
    {
        var data = new ProjectData { Tracks = [new TrackData { Clips = [new ClipData { Length = 10 }] }] };
        var history = new EditHistory();
        for (int i = 0; i < 5; i++)
        {
            string before = EditHistory.Snapshot(data);
            data.Tracks[0].Clips[0].Start += 100;
            history.Record("Mover clip", before, data, "nudge");
        }
        Assert.Equal(1, history.Count);
        Assert.Equal(0, history.Undo()!.Tracks[0].Clips[0].Start);
        // Volver al punto de partida no deja una entrada vacía.
        data.Tracks[0].Clips[0].Start = 0;
        string b1 = EditHistory.Snapshot(data);
        data.Tracks[0].Clips[0].Start = 50;
        history.Record("Mover", b1, data, "x");
        string b2 = EditHistory.Snapshot(data);
        data.Tracks[0].Clips[0].Start = 0;
        history.Record("Mover", b2, data, "x");
        Assert.Equal(0, history.Count);
    }

    [Fact]
    public void Presets_ApplyToneAndKeepFadesUnlessIncluded()
    {
        var clip = new ClipData { Length = Rate * 10, FadeIn = 1234, FadeOut = 999, Invert = true };
        var voice = EffectPresets.BuiltIn.First(p => p.Name == "Voz clara");
        voice.ApplyTo(clip, Rate);
        Assert.Equal((voice.LowDb, voice.MidDb, voice.HighDb, true), (clip.LowDb, clip.MidDb, clip.HighDb, clip.Compressor));
        Assert.Equal((1234L, 999L, true), (clip.FadeIn, clip.FadeOut, clip.Invert));
        EffectPresets.BuiltIn.First(p => p.FadeInSeconds is not null).ApplyTo(clip, Rate);
        Assert.Equal(Rate / 2, clip.FadeIn);
        var mine = EffectPreset.From("Mía", clip, Rate, includeFades: false);
        var merged = EffectPresets.Merge([mine, mine with { Name = "Voz clara" }]);
        Assert.Equal("Mía", merged[0].Name);
        Assert.Single(merged, p => p.Name == "Voz clara");
    }

    [Fact]
    public void ProjectStore_LoadsMidiProjectsAndCleansNotes()
    {
        var project = new ProjectData { FormatVersion = 3 };
        project.Tracks.Add(new TrackData
        {
            IsMidi = true, Channels = 1, Program = 300,
            Clips = [new ClipData { Length = 1000, Notes = [Note(500, 10, 200, 0), Note(0, 0), Note(100, 10, 60, 90)] }],
        });
        project.Tracks.Add(new TrackData { Clips = [new ClipData { File = "a.wav", Length = 10, Notes = [Note(0, 1)] }] });
        string path = Path.Combine(_dir, "midi.ondaproj");
        ProjectStore.Save(project, path);
        var loaded = ProjectStore.Load(path);
        var midi = loaded.Tracks[0];
        Assert.Equal((2, 127), (midi.Channels, midi.Program));
        Assert.Equal([(100L, 60, 90), (500L, 127, 1)], midi.Clips[0].Notes!.Select(n => (n.Start, n.Key, n.Velocity)));
        Assert.Null(loaded.Tracks[1].Clips[0].Notes); // un clip de audio no lleva notas
        project.FormatVersion = 99;
        ProjectStore.Save(project, path);
        Assert.Throws<InvalidDataException>(() => ProjectStore.Load(path));
    }

    [Fact]
    public void SoundFont_InvalidFileIsReported()
    {
        Assert.Throws<FileNotFoundException>(() => SynthFactory.Load(Path.Combine(_dir, "no-existe.sf2")));
        Assert.Throws<InvalidDataException>(() => SynthFactory.Load(WriteText("malo.sf2", "RIFF?")));
    }

    [Fact]
    public void Quantize_AlignsToTimelineGrid()
    {
        var notes = new List<MidiNote> { Note(130, 10), Note(260, 10), Note(1010, 10) };
        // Clip colocado en 1000 con offset 0: la cuadrícula (cada 250) se alinea con la línea de tiempo.
        MidiEdits.Quantize(notes, 250, origin: 0 - 1000);
        Assert.Equal([250L, 250L, 1000L], notes.Select(n => n.Start)); // 1130→1250, 1260→1250, 2010→2000 en la línea de tiempo
        Assert.True(MidiEdits.CanTranspose(notes, 67));
        Assert.False(MidiEdits.CanTranspose(notes, 68));
        Assert.Equal("Do4", GeneralMidi.KeyName(60));
        Assert.Equal(GeneralMidi.Instruments.Count - 1, GeneralMidi.IndexOf(0, drums: true));
    }
}
