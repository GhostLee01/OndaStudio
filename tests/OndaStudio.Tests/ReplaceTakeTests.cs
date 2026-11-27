using NAudio.Wave;
using OndaStudio.Audio;
using OndaStudio.Audio.Engine;
using OndaStudio.Audio.Midi;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Midi;
using OndaStudio.Core.Project;

namespace OndaStudio.Tests;

/// <summary>Grabar otra vez en una pista reemplaza lo que había debajo (no se suma encima).</summary>
public sealed class ReplaceTakeTests : IDisposable
{
    private const int Rate = 48000;
    private readonly string _dir = Directory.CreateTempSubdirectory("onda-reemplazo-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static ClipData Clip(long start, long length, long offset = 0) => new() { Start = start, Offset = offset, Length = length, File = "a.wav" };

    [Fact]
    public void ClearRange_TrimsSplitsAndRemovesWhatIsUnderneath()
    {
        var before = Clip(0, 1000);            // empieza antes: se recorta al punto de grabación
        var inside = Clip(1200, 300);          // queda debajo entero: se quita
        var after = Clip(1800, 1000, 50);      // termina después: se recorta por delante
        var outside = Clip(5000, 100);         // fuera del tramo: no se toca
        var clips = new List<ClipData> { before, inside, after, outside };
        long replaced = ClipEdits.ClearRange(clips, 600, 2000);
        Assert.Equal(400 + 300 + 200, replaced);
        Assert.DoesNotContain(inside, clips);
        Assert.Equal((0L, 600L), (before.Start, before.Length));
        Assert.Equal((2000L, 250L, 800L), (after.Start, after.Offset, after.Length)); // sigue sonando el mismo audio
        Assert.Equal((5000L, 100L), (outside.Start, outside.Length));
        Assert.All(clips.Zip(clips.Skip(1)), p => Assert.True(p.First.End <= p.Second.Start || p.Second.End <= p.First.Start));
    }

    [Fact]
    public void ClearRange_SplitsALongClipAroundTheNewTake()
    {
        var take = Clip(0, 10000);
        var clips = new List<ClipData> { take };
        ClipEdits.ClearRange(clips, 3000, 4000);
        Assert.Equal(2, clips.Count);
        Assert.Equal((0L, 0L, 3000L), (clips[0].Start, clips[0].Offset, clips[0].Length));
        Assert.Equal((4000L, 4000L, 6000L), (clips[1].Start, clips[1].Offset, clips[1].Length));
        Assert.NotEqual(clips[0].Id, clips[1].Id);
        // MIDI: cada nota queda en su lado; las que empezaban en el tramo reemplazado desaparecen.
        var midi = new ClipData { Length = 10000, Notes = [new() { Start = 1000, Length = 100 }, new() { Start = 3500, Length = 100 }, new() { Start = 8000, Length = 100 }] };
        var list = new List<ClipData> { midi };
        ClipEdits.ClearRange(list, 3000, 4000);
        Assert.Equal([1000L], list[0].Notes!.Select(n => n.Start));
        Assert.Equal([8000L], list[1].Notes!.Select(n => n.Start));
    }

    /// <summary>
    /// En lazo (lo que sale vuelve por la entrada): mientras se graba encima de una pista, su toma
    /// anterior suena hasta el punto de grabación y desde ahí se calla, así no se mezcla con la nueva.
    /// </summary>
    [Fact]
    public async Task Recording_SilencesTheOldTakeOfThatTrackFromThePunchIn()
    {
        string old = Path.Combine(_dir, "vieja.wav");
        using (var writer = new WavWriter(old, Rate, 1, SampleFormat.Float32)) writer.Write(Enumerable.Repeat(0.5f, Rate * 4).ToArray());
        using var engine = new AudioEngine();
        engine.Open(new EngineSettings { Backend = AudioBackend.Simulated, SampleRate = Rate, SimulatedInput = SimulatedInput.Loopback, SimulatedRealTime = false }, false);
        engine.MetronomeEnabled = false;
        engine.SetTracks([
            new TrackSetup("voz", 1, [new ClipSource(old, 0, 0, Rate * 4)], new TrackMix()),
            new TrackSetup("otra", 1, [], new TrackMix()),
        ]);

        async Task<float[]> Record(string trackId)
        {
            string path = Path.Combine(_dir, trackId + Guid.NewGuid().ToString("N") + ".wav");
            engine.StartRecording(Rate, [new ArmedTrack(trackId, 1, 0, path)], 0, SampleFormat.Float32, null, 0);
            var timeout = DateTime.UtcNow.AddSeconds(20);
            while (engine.Position < Rate * 2 && DateTime.UtcNow < timeout) await Task.Delay(5);
            var take = Assert.Single(await engine.StopRecordingAsync());
            using var reader = new WaveFileReader(take.Path);
            var data = new float[reader.SampleCount];
            reader.ToSampleProvider().Read(data);
            return data[(int)take.Offset..].Take((int)take.Length).ToArray();
        }

        // Grabando en «voz»: desde el punto de grabación su toma vieja ya no suena.
        var replacing = await Record("voz");
        Assert.True(replacing.Length > Rate / 2);
        Assert.True(replacing.Max(Math.Abs) < 0.001f, $"pico {replacing.Max(Math.Abs)}");
        // Grabando en otra pista, «voz» sigue sonando (control).
        var overdub = await Record("otra");
        Assert.True(overdub.Skip(Rate / 10).Max(Math.Abs) > 0.3f);
    }

    [Fact]
    public void MidiPlayback_DoesNotStartOldNotesWhileRecordingOver()
    {
        var synth = SynthFactory.BuiltIn.Create(Rate);
        var events = MidiSchedule.Build([new MidiClipSource(0, 0, Rate * 2, [new() { Start = Rate, Length = Rate / 2, Key = 60 }])], 0);
        var playback = new MidiPlayback(synth, events, 0, false);
        var left = new float[Rate * 2];
        var right = new float[Rate * 2];
        playback.Render(0, left, right, silenceFrom: Rate / 2);
        Assert.True(left.Max(Math.Abs) == 0);
        // Lo tocado en vivo sí suena aunque se esté grabando encima.
        playback.Live(0x90, 64, 100);
        playback.Render(Rate * 2, left.AsSpan(0, 4800), right.AsSpan(0, 4800), silenceFrom: 0);
        Assert.True(left.AsSpan(0, 4800).ToArray().Max(Math.Abs) > 0.01f);
    }
}
