using OndaStudio.Audio;
using OndaStudio.Audio.Engine;
using OndaStudio.Core.Mixing;
using OndaStudio.Core.Project;

namespace OndaStudio.Tests;

/// <summary>Onda Studio 2.0, fase 2, bloque 1: monitoreo de entrada y búfer automático.</summary>
public sealed class V2Phase2Tests
{
    private const int Rate = 48000;

    /// <summary>Rampa: la muestra i (de un canal) vale i, para saber exactamente qué se leyó.</summary>
    private static float[] Ramp(int from, int frames, int channels = 1)
    {
        var data = new float[frames * channels];
        for (int f = 0; f < frames; f++)
            for (int c = 0; c < channels; c++) data[f * channels + c] = from + f + c * 0.5f;
        return data;
    }

    [Fact]
    public void SpscRing_SkipDiscardsOnlyWhatIsThere()
    {
        var ring = new SpscRing(16);
        ring.Write([1, 2, 3, 4, 5]);
        Assert.Equal(3, ring.Skip(3));
        var rest = new float[4];
        Assert.Equal(2, ring.Read(rest));
        Assert.Equal([4f, 5f], rest[..2]);
        Assert.Equal(0, ring.Skip(10));
    }

    [Fact]
    public void Monitor_SameCycle_HearsTheBlockThatJustCameIn()
    {
        // ASIO: entra un bloque y en el mismo ciclo se pide la salida. Sin colchón, sin retraso.
        var monitor = new InputMonitor(2, 0, Rate / 2);
        var block = new float[256 * 2];
        for (int cycle = 0; cycle < 10; cycle++)
        {
            var input = Ramp(cycle * 256, 256, 2);
            monitor.Write(input);
            Assert.True(monitor.Read(block));
            Assert.Equal(input, block);
        }
        Assert.Equal(0, monitor.ExtraFrames, 6);
        Assert.Equal(0, monitor.Dropouts);
        Assert.Equal(0, monitor.Trims);
    }

    [Fact]
    public void Monitor_SeparateClocks_WaitsForCushionThenPlaysInOrder()
    {
        var monitor = new InputMonitor(1, 480, Rate / 2);
        var block = new float[128];
        monitor.Write(Ramp(0, 400));
        Assert.False(monitor.Read(block)); // aún no hay colchón: silencio
        Assert.All(block, s => Assert.Equal(0f, s));

        monitor.Write(Ramp(400, 400));
        Assert.True(monitor.Read(block));
        Assert.Equal(Ramp(0, 128), block); // nada se perdió mientras se juntaba el colchón
        Assert.True(monitor.Read(block));
        Assert.Equal(128f, block[0]);
    }

    [Fact]
    public void Monitor_InputLate_LeavesAGapAndRefillsTheCushion()
    {
        var monitor = new InputMonitor(1, 100, Rate / 2);
        var block = new float[64];
        monitor.Write(Ramp(0, 200));
        Assert.True(monitor.Read(block));
        Assert.True(monitor.Read(block)); // quedan 72
        Assert.True(monitor.Read(block)); // quedan 8
        Assert.False(monitor.Read(block)); // la entrada no llegó: hueco
        Assert.Equal(1, monitor.Dropouts);
        monitor.Write(Ramp(200, 100));
        Assert.False(monitor.Read(block)); // 108 < 64 + 100: sigue juntando colchón
        monitor.Write(Ramp(300, 100));
        Assert.True(monitor.Read(block));
        Assert.Equal(192f, block[0]); // retoma donde quedó, sin repetir ni saltar
    }

    [Fact]
    public void Monitor_InputFast_DropsTheBacklogToKeepLatencyLow()
    {
        var monitor = new InputMonitor(1, 100, Rate / 2);
        var block = new float[64];
        monitor.Write(Ramp(0, 5000)); // p. ej. nadie leyó durante un rato
        Assert.True(monitor.Read(block));
        Assert.Equal(1, monitor.Trims);
        // Se conserva lo más reciente: después de este bloque solo queda el colchón.
        Assert.Equal(5000 - 64 - 100, block[0]);
        Assert.True(monitor.ExtraFrames <= 100);
    }

    [Theory]
    [InlineData(1, 4, 2, new[] { 2 })]
    [InlineData(2, 4, 2, new[] { 2, 3 })]
    [InlineData(2, 4, 3, new[] { 2, 3 })] // estéreo en la última entrada: se usan las dos últimas
    [InlineData(2, 1, 0, new[] { 0, 0 })] // micrófono mono en pista estéreo: en ambos lados
    public void Monitor_TakesTheTrackInputsLikeRecording(int trackChannels, int deviceChannels, int firstInput, int[] expected)
    {
        var device = new float[2 * deviceChannels];
        for (int f = 0; f < 2; f++)
            for (int c = 0; c < deviceChannels; c++) device[f * deviceChannels + c] = 10 * f + c;
        var track = new float[2 * trackChannels];
        InputMonitor.AddInput(device, deviceChannels, 1, track, trackChannels, 1, firstInput);
        Assert.Equal(expected.Select(c => 10f + c), track[..trackChannels]);
    }

    [Fact]
    public void BufferTuner_RaisesOnlyAfterRepeatedGlitches()
    {
        var tuner = new BufferTuner();
        Assert.Equal(0, tuner.CurrentMs);
        Assert.False(tuner.Observe(0, 0));
        Assert.False(tuner.Observe(1, 1000)); // un corte suelto (mover una ventana): nada
        Assert.False(tuner.Observe(2, 20_000)); // lejos del anterior: tampoco
        Assert.False(tuner.Observe(3, 21_000));
        Assert.True(tuner.Observe(4, 22_000)); // tres en diez segundos: sube
        Assert.Equal(3, tuner.CurrentMs);

        // Al reabrir el dispositivo el contador vuelve a cero.
        Assert.False(tuner.Observe(0, 23_000));
        Assert.True(tuner.Observe(3, 24_000));
        Assert.Equal(5, tuner.CurrentMs);
    }

    [Fact]
    public void BufferTuner_StopsAtTheLargestStepAndResets()
    {
        var tuner = new BufferTuner(20);
        Assert.Equal(20, tuner.CurrentMs);
        Assert.False(tuner.Observe(0, 0)); // la primera lectura es la base
        Assert.True(tuner.Observe(3, 50));
        Assert.True(tuner.AtMaximum);
        Assert.False(tuner.Observe(10, 100));
        Assert.Equal(50, tuner.CurrentMs);
        tuner.Reset();
        Assert.Equal(0, tuner.CurrentMs);
        Assert.Equal(5, new BufferTuner(4).CurrentMs); // un valor guardado raro se ajusta al escalón siguiente
    }

    [Fact]
    public void Project_MonitorIsNotSaved()
    {
        // Al abrir un proyecto el micrófono no debe sonar de golpe por los altavoces.
        string dir = Directory.CreateTempSubdirectory("onda-monitor-").FullName;
        try
        {
            string path = Path.Combine(dir, "p" + ProjectStore.Extension);
            var project = new ProjectData { Name = "p" };
            project.Tracks.Add(new TrackData { Name = "Voz", Monitor = true, Armed = true });
            ProjectStore.Save(project, path);
            var loaded = ProjectStore.Load(path);
            Assert.False(loaded.Tracks[0].Monitor);
            Assert.True(loaded.Tracks[0].Armed);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static EngineSettings Simulated() => new()
    {
        Backend = AudioBackend.Simulated,
        SampleRate = Rate,
        SimulatedInput = SimulatedInput.Tone,
        SimulatedRealTime = false,
    };

    /// <summary>Pico de la pista durante un rato (el tono simulado tiene un pulso cada 1,3 s de audio).</summary>
    private static async Task<float> TrackPeak(TrackMix mix, int ms = 450)
    {
        var peaks = new float[2];
        mix.Meter.Read(peaks);
        await Task.Delay(ms);
        mix.Meter.Read(peaks);
        return Math.Max(peaks[0], peaks[1]);
    }

    private static async Task<float> MasterPeak(AudioEngine engine, int ms = 450)
    {
        var peaks = new float[2];
        engine.MasterMeter.Read(peaks);
        await Task.Delay(ms);
        engine.MasterMeter.Read(peaks);
        return Math.Max(peaks[0], peaks[1]);
    }

    [Fact]
    public async Task Engine_MonitoredInputSoundsThroughTheTrack()
    {
        using var engine = new AudioEngine();
        engine.Open(Simulated(), withInput: true);
        engine.MetronomeEnabled = false;
        var mix = new TrackMix { Input = 0 };
        engine.SetTracks([new TrackSetup("voz", 1, [], mix)]);

        Assert.True(await MasterPeak(engine) < 1e-6, "sin monitoreo no se oye la entrada");

        // Al encender, lo acumulado mientras nadie escuchaba se descarta una vez (no suma retraso).
        mix.Monitor = true;
        float flat = await TrackPeak(mix);
        int trims = engine.MonitorTrims;
        Assert.True(trims <= 1, $"recortes al encender: {trims}");
        Assert.True(flat > 0.3f, $"parado, con monitoreo: {flat}");
        Assert.True(engine.MonitorLatencyMs >= engine.InputLatencyMs + engine.OutputLatencyMs, $"{engine.MonitorLatencyMs} ms");
        Assert.True(engine.MonitorLatencyMs < engine.InputLatencyMs + engine.OutputLatencyMs + 15, $"{engine.MonitorLatencyMs} ms");

        // Los efectos de la pista (EQ, volumen) actúan sobre lo que se monitorea.
        mix.LowDb = -24;
        await Task.Delay(100);
        float cut = await TrackPeak(mix);
        Assert.True(cut < flat * 0.7f, $"EQ: {flat} → {cut}");
        mix.LowDb = 0;
        mix.Gain = 0.25f;
        await Task.Delay(100);
        float quiet = await TrackPeak(mix);
        Assert.InRange(quiet / flat, 0.18f, 0.32f);
        mix.Gain = 1;

        mix.Mute = true;
        await Task.Delay(50);
        Assert.True(await MasterPeak(engine) < 1e-6, "silenciada");
        mix.Mute = false;

        // También mientras suena el transporte (pista sin clips: solo la entrada).
        engine.Play(0);
        Assert.True(await MasterPeak(engine) > 0.2f, "reproduciendo");
        engine.Stop();

        mix.Monitor = false;
        await Task.Delay(50);
        Assert.True(await MasterPeak(engine) < 1e-6, "monitoreo apagado");
        Assert.Equal(trims, engine.MonitorTrims);
        Assert.Equal(0, engine.MonitorDropouts);
    }

    [Fact]
    public async Task Engine_MonitoredInputFollowsALiveRoutingChange()
    {
        using var engine = new AudioEngine();
        engine.Open(Simulated(), withInput: true);
        engine.MetronomeEnabled = false;
        var mix = new TrackMix { Monitor = true };
        engine.SetTracks([new TrackSetup("voz", 1, [], mix)]);
        Assert.True(await TrackPeak(mix) > 0.3f);

        // Como en la app: primero se agrega el bus y después la pista sale por él, sin reconstruir el motor.
        var bus = new TrackMix();
        Assert.True(engine.TryUpdateRouting([
            new TrackSetup("voz", 1, [], mix, null, TrackRouting.Master),
            new TrackSetup("bus", 2, [], bus, null, new TrackRouting(true, null, [])),
        ]));
        Assert.True(engine.TryUpdateRouting([
            new TrackSetup("voz", 1, [], mix, null, new TrackRouting(false, "bus", [])),
            new TrackSetup("bus", 2, [], bus, null, new TrackRouting(true, null, [])),
        ]));
        float through = await TrackPeak(bus);
        Assert.True(through > 0.2f, $"por el bus: {through}");
    }

    [Fact]
    public async Task Engine_MonitorFollowsTheChosenInputAndSolo()
    {
        using var engine = new AudioEngine();
        engine.Open(Simulated(), withInput: true);
        engine.MetronomeEnabled = false;
        // El tono simulado entra más fuerte por la entrada 1 que por la 2 (0,9×).
        var left = new TrackMix { Monitor = true, Input = 0, Pan = -1 };
        var right = new TrackMix { Monitor = true, Input = 1, Pan = 1 };
        engine.SetTracks([new TrackSetup("a", 1, [], left), new TrackSetup("b", 1, [], right)]);
        await Task.Delay(100);
        float a = await TrackPeak(left), b = await TrackPeak(right);
        Assert.InRange(b / a, 0.85f, 0.95f);

        right.Solo = true;
        await Task.Delay(50);
        var peaks = new float[2];
        engine.MasterMeter.Read(peaks);
        await Task.Delay(450);
        engine.MasterMeter.Read(peaks);
        Assert.True(peaks[0] < 1e-6 && peaks[1] > 0.2f, $"solo: L {peaks[0]} R {peaks[1]}");
    }
}
