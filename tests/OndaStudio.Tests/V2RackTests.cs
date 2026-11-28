using System.Runtime.CompilerServices;
using NAudio.Wave;
using OndaStudio.Audio;
using OndaStudio.Audio.Engine;
using OndaStudio.Audio.Files;
using OndaStudio.Audio.Output;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;

namespace OndaStudio.Tests;

public sealed class V2RackTests : IDisposable
{
    private const int Rate = 48000;
    private readonly string _folder = Directory.CreateTempSubdirectory("onda-rack-").FullName;
    private string ProjectPath => Path.Combine(_folder, "prueba.onda");
    public void Dispose() => Directory.Delete(_folder, true);

    private static AudioFiles Files([CallerFilePath] string file = "") =>
        new(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "tools")));

    private ClipData Wave(string name, float[] samples)
    {
        using var writer = new WavWriter(Path.Combine(_folder, name), Rate, 1, SampleFormat.Float32);
        writer.Write(samples);
        return new ClipData { File = name, Length = samples.Length };
    }

    private static float[] Read(string path)
    {
        using var reader = new WaveFileReader(path);
        var samples = new float[reader.SampleCount * reader.WaveFormat.Channels];
        return samples[..reader.ToSampleProvider().Read(samples)];
    }

    private static RackEffect Effect(RackKind kind, params (int Index, double Value)[] changes)
    {
        var effect = RackCatalog.Create(kind);
        foreach (var (index, value) in changes) effect = effect.WithValue(index, value);
        return effect;
    }

    private static float[] Sine(double hz, double amplitude, int frames = Rate) =>
        Enumerable.Range(0, frames).Select(i => (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / Rate))).ToArray();

    private static double Rms(ReadOnlySpan<float> samples)
    {
        double power = 0;
        foreach (float value in samples) power += value * value;
        return Math.Sqrt(power / samples.Length);
    }

    [Fact]
    public void RackOrderAndBypassChangeTheSignalAndKeepSampleCount()
    {
        var gain = Effect(RackKind.Gain, (0, 12));
        var compression = Effect(RackKind.Compressor, (0, -20), (1, 10), (2, 1));
        var first = new RackProcessor(new([gain, compression]), Rate, 1, 120);
        var second = new RackProcessor(new([compression, gain]), Rate, 1, 120);
        var a = Enumerable.Repeat(0.14f, 8192).ToArray();
        var b = (float[])a.Clone();
        first.Process(a);
        second.Process(b);
        Assert.InRange(a[^1], 0.11, 0.13);
        Assert.InRange(b[^1], 0.4, 0.43);
        Assert.InRange(first.ReductionDb, 12, 15);
        first.Bypassed = true;
        a.AsSpan().Fill(0.14f);
        first.Process(a);
        Assert.All(a, value => Assert.Equal(0.14f, value));
        Assert.Equal(first.InputPeak, first.OutputPeak);
    }

    [Fact]
    public void DelayUsesTheProjectTempoAndHasFeedback()
    {
        var delay = Effect(RackKind.Delay, (1, 0.5), (2, 50), (3, 100));
        foreach (double bpm in new[] { 60d, 120d })
        {
            var processor = new RackProcessor(new([delay]), Rate, 2, bpm);
            var data = new float[(Rate + 1) * 2];
            data[0] = 1;
            processor.Process(data);
            int echo = (int)(Rate * 30 / bpm);
            Assert.Equal(0, data[0]);
            Assert.Equal(1, data[echo * 2]);
            Assert.Equal(0, data[echo * 2 + 1]);
            Assert.Equal(0.5f, data[echo * 4]);
        }
    }

    [Fact]
    public void SpectralAndModulationStagesMatchAcrossBlockSizesWithoutAllocation()
    {
        var rack = new EffectRack([Effect(RackKind.FftFilter, (0, 100), (1, 2200)), Effect(RackKind.Chorus),
            Effect(RackKind.Flanger), Effect(RackKind.Reverb), Effect(RackKind.Delay), Effect(RackKind.PitchShift, (0, 5))]);
        var batch = new RackProcessor(rack, Rate, 1, 120);
        var realtime = new RackProcessor(rack, Rate, 1, 120) { CaptureSpectrum = true };
        var input = Sine(700, 0.32);
        var one = (float[])input.Clone();
        batch.Process(one);
        var many = (float[])input.Clone();
        realtime.Process(many.AsSpan(0, 127));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 127; i < many.Length; i += 173) realtime.Process(many.AsSpan(i, Math.Min(173, many.Length - i)));
        long delta = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, delta);
        Assert.Equal(one, many);
        Assert.True(Rms(many) > 0.02);
        Assert.True(realtime.TryCopySpectrum(new float[RackProcessor.SpectrumSize]));
    }

    [Fact]
    public void ProfileIsLearnedFromTheNoiseAndSuppressesIt()
    {
        var signal = Sine(1500, 0.035);
        var noise = Wave("ruido.wav", signal);
        var profile = AudioFiles.LearnNoiseProfile(ProjectPath, [noise], 1, Rate, signal.Length, default);
        Assert.Equal(RackCatalog.ProfileBands, profile.Length);
        Assert.True(profile.Max() > -37);
        Assert.True(profile.Min() < -75);
        var processor = new RackProcessor(new([Effect(RackKind.NoiseReduction, (0, 30), (1, 18)) with { NoiseProfile = profile }]), Rate, 1, 120);
        double original = Rms(signal);
        processor.Process(signal);
        Assert.True(Rms(signal.AsSpan(processor.Latency * 2)) < original * 0.23);
    }

    [Fact]
    public void DspSettingsRoundTripAndInvalidTrackEffectsAreSanitized()
    {
        var profile = Enumerable.Repeat(-42.0, RackCatalog.ProfileBands).ToArray();
        var rack = new EffectRack([Effect(RackKind.GraphicEq30, (29, -12)),
            Effect(RackKind.NoiseReduction) with { NoiseProfile = profile, Bypassed = true }, Effect(RackKind.TimeStretch)], Bypassed: true);
        ProjectStore.Save(new ProjectData { Tracks = [new() { Rack = rack }, new()] }, ProjectPath);
        var loaded = ProjectStore.Load(ProjectPath);
        var result = Assert.IsType<EffectRack>(loaded.Tracks[0].Rack);
        Assert.True(result.Bypassed);
        Assert.Equal(2, result.Effects.Length);
        Assert.Equal(-12, result.Effects[0].Values[29]);
        Assert.True(result.Effects[1].Bypassed);
        Assert.Equal(profile, result.Effects[1].NoiseProfile);
        Assert.Null(loaded.Tracks[1].Rack);
    }

    [Theory]
    [InlineData(RackKind.TimeStretch, 150, 72000)]
    [InlineData(RackKind.MatchTempo, 3, 96000)]
    public async Task DurationEffectsKeepPitchAndPublishExactFrames(RackKind kind, double value, int frames)
    {
        var clip = Wave("tono.wav", Sine(750, 0.28));
        string original = Path.Combine(_folder, clip.File), output = Path.Combine(_folder, "rack.wav");
        byte[] before = await File.ReadAllBytesAsync(original);
        var settings = new EffectRack([Effect(RackKind.FftFilter), Effect(kind, (0, value)), Effect(RackKind.Gain, (0, -2))]);
        var result = await Files().RenderRackSelectionAsync(ProjectPath, [clip], 1, Rate, 90, Rate, settings, output);
        Assert.Equal(frames, result.Frames);
        Assert.Equal(3, result.FormatTag);
        var signal = Read(output);
        Assert.True(Rms(signal.AsSpan(frames / 4, frames / 2)) > 0.09);
        var fft = new SpectrumAnalyzer(4096);
        var bins = new float[fft.Bins];
        fft.Analyze(signal.AsSpan(frames / 2, fft.Size), 1, bins);
        Assert.Equal(64, Array.IndexOf(bins, bins.Max()));
        byte[] after = await File.ReadAllBytesAsync(original);
        Assert.Equal(before, after);
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp.wav"));
    }

    [Fact]
    public void PlaybackAndExportUseIdenticalTrackAndBusRacks()
    {
        var source = new TrackData
        {
            Output = "bus",
            Clips = [Wave("fuente.wav", Sine(700, 0.3))],
            Rack = new([Effect(RackKind.ParametricEq, (0, 700), (1, 5)), Effect(RackKind.Compressor)]),
        };
        var bus = new TrackData
        {
            Id = "bus", Kind = TrackKind.Bus, Channels = 2,
            Rack = new([Effect(RackKind.FftFilter), Effect(RackKind.Delay, (1, 0.125))]),
        };
        var project = new ProjectData { Tracks = [source, bus] };
        using var engine = new AudioEngine();
        var output = new PulledOutput();
        engine.OpenWith(output, new EngineSettings { SampleRate = Rate });
        engine.MetronomeEnabled = false;
        engine.SetTracks(AudioFiles.Setups(project, ProjectPath));
        engine.Play(0);
        const int frames = 9557;
        var played = new float[frames * 2];
        for (int i = 0; i < frames; i += 529)
            output.Pull(played.AsSpan(i * 2, Math.Min(529, frames - i) * 2));
        Assert.Equal(0, engine.Underruns);

        string destination = Path.Combine(_folder, "exportado.wav");
        AudioFiles.RenderMix(project, ProjectPath, destination, 0, frames);
        var exported = Read(destination);
        Assert.Equal(played, exported);
        engine.Stop();
        engine.Play(0);
        var restarted = new float[4096];
        output.Pull(restarted);
        Assert.Equal(played[..restarted.Length], restarted);
    }

    private sealed class PulledOutput : IAudioOutput
    {
        private RenderHandler? _render;
        public string Description => "Salida de prueba";
        public string DeviceName => "Prueba";
        public int SampleRate => Rate;
        public double LatencyMs => 0;
        public int Glitches => 0;
        public event Action<Exception?>? Stopped { add { } remove { } }
        public void Start(RenderHandler render) => _render = render;
        public void Stop() { }
        public void Dispose() { }
        public void Pull(Span<float> stereo) => _render!(stereo, 0);
    }
}
