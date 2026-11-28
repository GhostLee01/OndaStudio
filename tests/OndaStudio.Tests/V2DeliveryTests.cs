using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using OndaStudio.Audio.Files;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;

namespace OndaStudio.Tests;

public sealed class V2DeliveryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("onda-fase5-").FullName;
    private const int Rate = 48000;
    private static string Tools([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "tools"));
    private readonly AudioFiles _files = new(Tools());
    public void Dispose() => Directory.Delete(_folder, recursive: true);
    private string PathOf(string file) => Path.Combine(_folder, file);

    private static async Task<string> FfmpegAsync(params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Tools(), "ffmpeg.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string error = await output;
        Assert.True(process.ExitCode == 0, error);
        return error;
    }

    private string Tone(string name, double amplitude, int rate = Rate, int channels = 1)
    {
        string path = PathOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new WavWriter(path, rate, channels, SampleFormat.Float32);
        var block = new float[rate * channels];
        for (int frame = 0; frame < rate; frame++)
        {
            float sample = (float)(amplitude * Math.Sin(2 * Math.PI * 1000 * frame / rate));
            for (int channel = 0; channel < channels; channel++) block[frame * channels + channel] = sample;
        }
        for (int second = 0; second < 4; second++) writer.Write(block);
        return path;
    }

    [Theory]
    [InlineData(44100, 1)]
    [InlineData(48000, 2)]
    [InlineData(96000, 2)]
    public async Task IntegratedLoudnessAndTruePeakMatchFfmpeg(int rate, int channels)
    {
        string path = PathOf("programa.wav");
        using (var writer = new WavWriter(path, rate, channels, SampleFormat.Float32))
        {
            for (int second = 0; second < 8; second++)
            {
                var data = new float[rate * channels];
                double amplitude = second < 3 ? 0.1 : second < 5 ? 0.002 : 0.17;
                for (int i = 0; i < rate; i++)
                {
                    double ramp = Math.Clamp(Math.Min(i, rate - 1 - i) / 480d, 0, 1);
                    float sample = (float)(amplitude * ramp * Math.Sin(2 * Math.PI * 1000 * i / rate));
                    for (int channel = 0; channel < channels; channel++) data[i * channels + channel] = sample;
                }
                writer.Write(data);
            }
        }
        var actual = AudioFiles.MeasureFile(path);
        string log = await FfmpegAsync("-nostdin", "-hide_banner", "-nostats", "-i", path, "-af", "ebur128=peak=true", "-f", "null", "-");
        string summary = log[log.LastIndexOf("Summary:", StringComparison.Ordinal)..];
        double integrated = Field(@"I:\s+(-?\d+\.\d+)\s+LUFS"), peak = Field(@"Peak:\s+(-?\d+\.\d+)\s+dBFS");
        Assert.InRange(actual.IntegratedLufs, integrated - 0.15, integrated + 0.15);
        Assert.InRange(actual.TruePeakDb, peak - 0.20, peak + 0.20);
        Assert.True(double.IsFinite(actual.ShortTermLufs));

        double Field(string pattern) => double.Parse(Regex.Match(summary, pattern).Groups[1].Value, CultureInfo.InvariantCulture);
    }

    [Fact]
    public void TruePeakSeesIntersamplePeaksWithoutAllocatingInTheCallback()
    {
        var meter = new LoudnessMeter(Rate, 1);
        var samples = new float[Rate];
        for (int i = 0; i < samples.Length; i++)
        {
            double envelope = Math.Clamp(Math.Min(i, samples.Length - 1 - i) / 500d, 0, 1);
            samples[i] = (float)(envelope * Math.Sin(Math.PI * 0.5 * i + Math.PI / 4));
        }
        meter.Process(samples.AsSpan(0, 512));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int start = 512; start < samples.Length; start += 512)
            meter.Process(samples.AsSpan(start, Math.Min(512, samples.Length - start)));
        meter.EndSegment();
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        Assert.InRange(samples.Max(), 0.70f, 0.71f);
        Assert.InRange(meter.Read().TruePeakDb, -0.25, 0.25);
    }

    [Fact]
    public void IntegratedGateIgnoresSilenceAndSurvivesTransportBreaks()
    {
        var meter = new LoudnessMeter(Rate, 1);
        meter.Process(new float[Rate]);
        Assert.True(double.IsNegativeInfinity(meter.Read().IntegratedLufs));
        var signal = Enumerable.Range(0, Rate).Select(i => (float)(0.1 * Math.Sin(2 * Math.PI * 1000 * i / Rate))).ToArray();
        meter.EndSegment();
        meter.Process(signal);
        var initial = meter.Read();
        Assert.InRange(initial.IntegratedLufs, -23.1, -22.9);
        meter.EndSegment();
        meter.Process(new float[Rate * 3]);
        Assert.Equal(initial.IntegratedLufs, meter.Read().IntegratedLufs, 8);
        Assert.True(double.IsNegativeInfinity(meter.Read().ShortTermLufs));
    }

    [Theory]
    [InlineData("mp4", "libx264")]
    [InlineData("mkv", "libvpx-vp9")]
    [InlineData("mov", "libx264")]
    public async Task ReferenceVideoIsSilentPortableAndPlacedAtItsOwnStart(string extension, string codec)
    {
        string input = PathOf("original." + extension);
        await FfmpegAsync("-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=1.5",
            "-f", "lavfi", "-i", "sine=frequency=600:duration=1.5", "-shortest", "-c:v", codec, "-threads", "2", "-c:a", "aac", input);
        byte[] original = await File.ReadAllBytesAsync(input);
        string project = ProjectStore.CreateNew(_folder, "Video", new ProjectData());
        string proxy = Path.Combine(ProjectStore.FolderOf(project), "referencia.mp4");
        double duration = await _files.PrepareReferenceVideoAsync(input, proxy);
        Assert.InRange(duration, 1.46, 1.54);
        var media = await _files.InspectAsync(proxy);
        Assert.True(media.HasVideo);
        Assert.Null(media.Audio);
        byte[] after = await File.ReadAllBytesAsync(input);
        Assert.Equal(original, after);
        var video = new ReferenceVideo("referencia.mp4", input, "Referencia", Rate / 2, duration);
        var data = new ProjectData { Video = video };
        ProjectStore.Save(data, project);
        var moved = ProjectStore.SaveAs(ProjectStore.Load(project), project, _folder, "Copia");
        var restored = Assert.IsType<ReferenceVideo>(ProjectStore.Load(moved).Video);
        Assert.Equal(video, restored);
        Assert.True(File.Exists(ProjectStore.Resolve(moved, restored.File)));
        Assert.Equal(TimeSpan.FromSeconds(0.25), restored.OffsetAt(3 * Rate / 4, Rate));
        Assert.Null(restored.OffsetAt(Rate / 4, Rate));
        Assert.Null(restored.OffsetAt(restored.End(Rate), Rate));
        Assert.Empty(Directory.GetFiles(ProjectStore.FolderOf(project), "*.tmp.mp4"));
    }

    [Fact]
    public async Task BatchNormalizesAndKeepsNamesUniqueAfterAnInvalidItem()
    {
        string quiet = Tone("one/voz.wav", 0.025), louder = Tone("two/voz.wav", 0.1), bad = PathOf("bad.opus");
        await File.WriteAllTextAsync(bad, "No es audio");
        string output = PathOf("result");
        Directory.CreateDirectory(output);
        string existing = Path.Combine(output, "voz.wav");
        await File.WriteAllTextAsync(existing, "Reserva");
        var progress = new List<BatchProgress>();
        byte[] original = await File.ReadAllBytesAsync(quiet);
        var rack = new EffectRack([RackCatalog.Create(RackKind.Gain).WithValue(0, -3)]);
        var results = await _files.ProcessBatchAsync([quiet, bad, louder], output,
            new BatchOptions(new ExportOptions(ExportFormat.Wav, 44100), rack, TargetLufs: -23),
            new ImmediateProgress<BatchProgress>(progress.Add));
        Assert.Equal("voz (2).wav", Path.GetFileName(results[0].Output));
        Assert.NotNull(results[1].Error);
        Assert.Null(results[1].Output);
        Assert.Equal("voz (3).wav", Path.GetFileName(results[2].Output));
        Assert.Equal("Reserva", await File.ReadAllTextAsync(existing));
        byte[] after = await File.ReadAllBytesAsync(quiet);
        Assert.Equal(original, after);
        Assert.True(results[0].GainDb > 14);
        Assert.All(results.Where(i => i.Output is not null), item =>
        {
            Assert.Equal(44100, WavFile.ReadInfo(item.Output!).SampleRate);
            Assert.InRange(AudioFiles.MeasureFile(item.Output!).IntegratedLufs, -23.06, -22.94);
        });
        Assert.Equal(3, progress.Last().Completed);
        Assert.Empty(Directory.GetDirectories(output, ".onda-lote-*"));
    }

    [Fact]
    public async Task BatchCancellationKeepsCommittedFilesOnly()
    {
        string first = Tone("first.wav", 0.05), second = Tone("second.wav", 0.08), output = PathOf("result");
        using var cancel = new CancellationTokenSource();
        var progress = new ImmediateProgress<BatchProgress>(item => { if (item.Result?.Output is not null) cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _files.ProcessBatchAsync([first, second], output,
            new BatchOptions(new ExportOptions(ExportFormat.Flac)), progress, cancel.Token));
        Assert.Equal("first.flac", Path.GetFileName(Assert.Single(Directory.GetFiles(output))));
        Assert.Empty(Directory.GetDirectories(output, ".onda-lote-*"));
    }

    [Fact]
    public void SavingRetriesATransientFileLockAndKeepsTheVideo()
    {
        string path = PathOf("referencia.onda");
        var video = new ReferenceVideo("referencia.mp4", "original.mkv", "Plano", 0, 1.5);
        var data = new ProjectData { Name = "Primero", Video = video };
        ProjectStore.Save(data, path);
        using var snapshot = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = new Thread(() =>
        {
            Thread.Sleep(45);
            snapshot.Dispose();
        });
        data.Name = "Segundo";
        data.Video = video with { Start = Rate };
        release.Start();
        try { ProjectStore.Save(data, path); }
        finally { release.Join(); }
        var saved = ProjectStore.Load(path);
        Assert.Equal("Segundo", saved.Name);
        Assert.Equal(Rate, saved.Video?.Start);
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    private sealed class ImmediateProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
