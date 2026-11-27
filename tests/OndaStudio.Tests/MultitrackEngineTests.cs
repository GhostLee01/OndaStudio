using NAudio.Wave;
using OndaStudio.Audio;
using OndaStudio.Audio.Engine;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Mixing;

namespace OndaStudio.Tests;

/// <summary>
/// Pruebas del motor multipista con el dispositivo simulado (sin micrófono ni altavoces).
/// En modo lazo, la salida vuelve por la entrada con latencias conocidas: si la compensación
/// funciona, lo grabado cae en la misma muestra que lo que sonaba.
/// </summary>
public sealed class MultitrackEngineTests : IDisposable
{
    private const int Rate = 48000;
    private readonly string _dir = Directory.CreateTempSubdirectory("onda-multipista-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static EngineSettings Simulated(SimulatedInput input, int outputLatency = 1440, int inputLatency = 720) => new()
    {
        Backend = AudioBackend.Simulated,
        SampleRate = Rate,
        SimulatedInput = input,
        SimulatedOutputLatencyFrames = outputLatency,
        SimulatedInputLatencyFrames = inputLatency,
        SimulatedRealTime = false,
    };

    /// <summary>WAV mono con impulsos cuadrados de 32 muestras en las posiciones dadas.</summary>
    private string Impulses(string name, int lengthFrames, params int[] at)
    {
        string path = Path.Combine(_dir, name);
        var data = new float[lengthFrames];
        foreach (int p in at)
            for (int i = 0; i < 32; i++) data[p + i] = 0.8f;
        using var w = new WavWriter(path, Rate, 1, SampleFormat.Float32);
        w.Write(data);
        return path;
    }

    private static async Task WaitForPosition(AudioEngine engine, long frame)
    {
        var timeout = DateTime.UtcNow.AddSeconds(20);
        while (engine.Position < frame)
        {
            if (DateTime.UtcNow > timeout) throw new TimeoutException($"El transporte no llegó a {frame} (está en {engine.Position}).");
            await Task.Delay(5);
        }
    }

    /// <summary>Inicios de impulsos de una toma, convertidos a posiciones de la línea de tiempo.</summary>
    private static int[] TakeOnsetsOnTimeline(RecordedTake take)
    {
        using var reader = new WaveFileReader(take.Path);
        var samples = new float[reader.SampleCount * reader.WaveFormat.Channels];
        reader.ToSampleProvider().Read(samples);
        long fileToTimeline = take.Start - take.Offset;
        return MixingTests.Onsets(samples, reader.WaveFormat.Channels, 0.2f, 4000)
            .Select(f => (int)(f + fileToTimeline))
            .Where(p => p >= take.Start)
            .ToArray();
    }

    [Theory]
    [InlineData(1440, 720)]
    [InlineData(4800, 2400)]
    public async Task Overdub_LaTomaQuedaAlineadaConLaPistaQueSonaba(int outputLatency, int inputLatency)
    {
        int[] hits = [12000, 36000, 60000, 84000];
        string guide = Impulses("guia.wav", 120000, hits);

        using var engine = new AudioEngine();
        engine.MetronomeEnabled = false;
        engine.Metronome.Tempo = new TempoMap(120, 4, 4);
        engine.Open(Simulated(SimulatedInput.Loopback, outputLatency, inputLatency), withInput: true);
        engine.SetTracks([new TrackSetup("guia", 1, [new ClipSource(guide, 0, 0, 120000)], new TrackMix())]);

        string takePath = Path.Combine(_dir, "voz.wav");
        engine.StartRecording(0, [new ArmedTrack("voz", 1, 0, takePath)], countInBars: 1, SampleFormat.Float32, null, 0);
        await WaitForPosition(engine, 100000);
        var take = Assert.Single(await engine.StopRecordingAsync());

        Assert.Equal(0, take.Start);
        Assert.Equal(hits, TakeOnsetsOnTimeline(take));
        Assert.Equal(0, engine.Underruns);
        Assert.False(File.Exists(takePath + ".grabando"));
    }

    [Fact]
    public async Task ConteoPrevio_LosClicsNoEntranEnLaToma()
    {
        using var engine = new AudioEngine();
        engine.MetronomeEnabled = false;
        engine.Metronome.Tempo = new TempoMap(120, 4, 4);
        engine.Open(Simulated(SimulatedInput.Loopback), withInput: true);

        engine.StartRecording(48000, [new ArmedTrack("a", 1, 0, Path.Combine(_dir, "conteo.wav"))], countInBars: 2, SampleFormat.Float32, null, 0);
        await WaitForPosition(engine, 48000 + 24000);
        var take = Assert.Single(await engine.StopRecordingAsync());

        Assert.Equal(48000, take.Start);
        Assert.Empty(TakeOnsetsOnTimeline(take));
    }

    [Fact]
    public async Task Solo_SoloSuenaLaPistaSoloYMuteSilencia()
    {
        string a = Impulses("a.wav", 96000, 12000);
        string b = Impulses("b.wav", 96000, 36000);
        var mixA = new TrackMix { Solo = true };
        var mixB = new TrackMix();

        using var engine = new AudioEngine();
        engine.MetronomeEnabled = false;
        engine.Open(Simulated(SimulatedInput.Loopback), withInput: true);
        engine.SetTracks(
        [
            new TrackSetup("a", 1, [new ClipSource(a, 0, 0, 96000)], mixA),
            new TrackSetup("b", 1, [new ClipSource(b, 0, 0, 96000)], mixB),
        ]);

        engine.StartRecording(0, [new ArmedTrack("rec", 1, 0, Path.Combine(_dir, "solo.wav"))], 0, SampleFormat.Float32, null, 0);
        await WaitForPosition(engine, 60000);
        var soloTake = Assert.Single(await engine.StopRecordingAsync());
        Assert.Equal(new[] { 12000 }, TakeOnsetsOnTimeline(soloTake));

        mixA.Solo = false;
        mixA.Mute = true;
        engine.StartRecording(0, [new ArmedTrack("rec", 1, 0, Path.Combine(_dir, "mute.wav"))], 0, SampleFormat.Float32, null, 0);
        await WaitForPosition(engine, 60000);
        var muteTake = Assert.Single(await engine.StopRecordingAsync());
        Assert.Equal(new[] { 36000 }, TakeOnsetsOnTimeline(muteTake));
    }

    [Fact]
    public async Task VariasPistasArmadas_CadaUnaGrabaSusEntradas()
    {
        using var engine = new AudioEngine();
        engine.MetronomeEnabled = false;
        engine.Open(Simulated(SimulatedInput.Tone), withInput: true);
        engine.StartRecording(0,
        [
            new ArmedTrack("mono", 1, 1, Path.Combine(_dir, "entrada2.wav")),
            new ArmedTrack("estereo", 2, 0, Path.Combine(_dir, "entradas12.wav")),
        ], 0, SampleFormat.Pcm24, null, 0);
        await WaitForPosition(engine, 30000);
        var takes = await engine.StopRecordingAsync();

        Assert.Equal(2, takes.Count);
        using var mono = new WaveFileReader(takes.Single(t => t.TrackId == "mono").Path);
        using var stereo = new WaveFileReader(takes.Single(t => t.TrackId == "estereo").Path);
        Assert.Equal((1, 24), (mono.WaveFormat.Channels, mono.WaveFormat.BitsPerSample));
        Assert.Equal(2, stereo.WaveFormat.Channels);
        Assert.True(takes.All(t => t.Peaks.PeakAbsolute() > 0.1f));
    }

    [Fact]
    public async Task Limite_PideDetenerLaGrabacion()
    {
        using var engine = new AudioEngine();
        var stop = new TaskCompletionSource<string>();
        engine.AutoStopRequested += reason => stop.TrySetResult(reason);
        engine.Open(Simulated(SimulatedInput.Tone), withInput: true);
        engine.StartRecording(0, [new ArmedTrack("a", 1, 0, Path.Combine(_dir, "limite.wav"))], 0, SampleFormat.Pcm16, TimeSpan.FromSeconds(0.5), 0);
        Assert.Contains("límite", await stop.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        await Task.Delay(300); // aunque se tarde en detener, la toma no pasa del límite
        var take = Assert.Single(await engine.StopRecordingAsync());
        Assert.Equal(24000, take.Length);
    }

    [Fact]
    public async Task Reproduccion_AvanzaYCambiarPistasSigueDesdeLaMismaPosicion()
    {
        string a = Impulses("a.wav", 96000, 100);
        using var engine = new AudioEngine();
        engine.Open(Simulated(SimulatedInput.Tone), withInput: false);
        engine.Play(1000);
        await WaitForPosition(engine, 20000);
        engine.SetTracks([new TrackSetup("a", 1, [new ClipSource(a, 0, 0, 96000)], new TrackMix())]);
        Assert.True(engine.IsPlaying);
        Assert.InRange(engine.Position, 20000, 40000);
        engine.Stop();
        long stopped = engine.Position;
        await Task.Delay(50);
        Assert.Equal(stopped, engine.Position);
        Assert.Equal(0, engine.Underruns);
    }
}
