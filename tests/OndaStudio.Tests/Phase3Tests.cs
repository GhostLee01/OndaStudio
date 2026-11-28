using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using NAudio.Wave;
using OndaStudio.Audio;
using OndaStudio.Audio.Engine;
using OndaStudio.Audio.Files;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;

namespace OndaStudio.Tests;

public sealed class Phase3Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("onda-fase3-").FullName;
    private const int Rate = 48000;
    public void Dispose() => Directory.Delete(_dir, true);
    private string PathOf(string name) => Path.Combine(_dir, name);
    private static string Tools([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "tools"));
    private AudioFiles Files => new(Tools());
    private string Wave(string name, float[] samples, int channels = 1)
    {
        string path = PathOf(name);
        using var writer = new WavWriter(path, Rate, channels, SampleFormat.Float32);
        writer.Write(samples);
        return path;
    }
    private static float[] Read(string path)
    {
        using var reader = new WaveFileReader(path);
        var data = new float[reader.SampleCount * reader.WaveFormat.Channels];
        reader.ToSampleProvider().Read(data);
        return data;
    }
    private ProjectData Project(string file, int frames, int channels = 1) => new()
    {
        Tracks = [new TrackData { Channels = channels, Clips = [new ClipData { File = file, Length = frames }] }]
    };

    [Fact]
    public void SplitAndTrim_PreserveSamplesAndFadeEnvelope()
    {
        string path = Wave("source.wav", Enumerable.Repeat(0.5f, 1000).ToArray());
        var clip = new ClipData { Length = 1000, FadeIn = 400, FadeOut = 300, GainDb = -3 };
        var reference = new float[1000];
        using (var reader = new TrackReader(1, [new ClipSource(path, 0, 0, 1000, ClipEdits.Copy(clip))])) reader.Read(0, reference);
        var right = ClipEdits.Split(clip, 250);
        var edited = new float[1000];
        using (var reader = new TrackReader(1, [new ClipSource(path, clip.Start, clip.Offset, clip.Length, clip), new ClipSource(path, right.Start, right.Offset, right.Length, right)]))
            reader.Read(0, edited);
        Assert.Equal(reference, edited);
        ClipEdits.Trim(right, 400, 800);
        Assert.Equal((400L, 400L, 400L, 400L), (right.Start, right.Offset, right.Length, right.EnvelopeOffset));
        Assert.Equal(reference[400] / 0.5f, ClipEdits.Envelope(right, 0) * (float)Math.Pow(10, right.GainDb / 20), 5);
    }

    [Fact]
    public void History_Keeps50EditsAndClearsRedoOnBranch()
    {
        var data = new ProjectData();
        var history = new EditHistory();
        for (int i = 1; i <= 60; i++) { string before = EditHistory.Snapshot(data); data.Name = i.ToString(); history.Record("Nombre", before, data); }
        Assert.Equal(50, history.Count);
        for (int i = 0; i < 50; i++) data = history.Undo()!;
        Assert.Equal("10", data.Name);
        Assert.Null(history.Undo());
        data = history.Redo()!;
        Assert.Equal("11", data.Name);
        string snapshot = EditHistory.Snapshot(data); data.Name = "otra"; history.Record("Otra rama", snapshot, data);
        Assert.False(history.CanRedo);
    }

    [Fact]
    public void Dsp_InversionGainMuteAndFades_AreAudible()
    {
        string path = Wave("effects.wav", Enumerable.Repeat(0.25f, 2000).ToArray());
        var edits = new ClipData { Length = 2000, GainDb = 6.020599913, Invert = true, FadeIn = 100, FadeOut = 100 };
        var output = new float[2000];
        using (var reader = new TrackReader(1, [new ClipSource(path, 0, 0, 2000, edits)])) reader.Read(0, output);
        Assert.Equal(0, output[0]); Assert.Equal(-0.5f, output[1000], 5); Assert.Equal(0, output[^1]);
        edits.Muted = true;
        using (var reader = new TrackReader(1, [new ClipSource(path, 0, 0, 2000, edits)])) reader.Read(0, output);
        Assert.All(output, value => Assert.Equal(0, value));
    }

    [Fact]
    public void Dsp_CompressorIsStereoLinkedAndBlockIndependent()
    {
        var data = Enumerable.Range(0, Rate).SelectMany(_ => new[] { 0.8f, 0.4f }).ToArray();
        var edits = new ClipData { Length = Rate, Compressor = true, ThresholdDb = -18, Ratio = 4 };
        var full = data.ToArray(); var blocks = data.ToArray();
        new ClipDsp(edits, Rate, 2).Process(full, 0);
        var dsp = new ClipDsp(edits, Rate, 2);
        for (int f = 0; f < Rate; f += 257) dsp.Process(blocks.AsSpan(f * 2, Math.Min(257, Rate - f) * 2), f);
        Assert.Equal(full, blocks);
        Assert.InRange(full[^2], 0.18f, 0.23f);
        Assert.Equal(full[^2] / 2, full[^1], 5);
    }

    [Fact]
    public void Equalizer_BoostsItsCenterFrequency()
    {
        var signal = Enumerable.Range(0, Rate).Select(i => (float)(0.1 * Math.Sin(2 * Math.PI * 1000 * i / Rate))).ToArray();
        new ClipDsp(new ClipData { Length = Rate, MidDb = 6 }, Rate, 1).Process(signal, 0);
        Assert.InRange(signal.Skip(Rate / 2).Max(), 0.198f, 0.201f);
    }

    [Fact]
    public void MixExport_RespectsSelectionSoloPanAndClipEffects()
    {
        string source = Wave("mix.wav", Enumerable.Repeat(.4f, 20000).ToArray());
        var project = Project(source, 20000);
        project.Tracks[0].Pan = -1; project.Tracks[0].Solo = true;
        project.Tracks[0].Clips[0].GainDb = -6.020599913;
        project.Tracks.Add(new TrackData { Clips = [new ClipData { File = source, Length = 20000 }] });
        string output = PathOf("mix-out.wav");
        double peak = AudioFiles.RenderMix(project, PathOf("project.ondaproj"), output, 2000, 4000);
        Assert.InRange(peak, .19999, .20001);
        Assert.Equal(2000, WavFile.ReadInfo(output).Frames);
        var data = Read(output);
        for (int i = 0; i < data.Length; i += 2) { Assert.Equal(.2f, data[i], 5); Assert.Equal(0, data[i + 1]); }
    }

    [Fact]
    public void Normalization_MeasuresProcessedAudio()
    {
        string path = Wave("peak.wav", Enumerable.Repeat(.25f, 1000).ToArray());
        var clip = new ClipData { Length = 1000, GainDb = 6.020599913 };
        Assert.Equal(.5f, AudioFiles.MeasurePeak(new ClipSource(path, 0, 0, 1000, clip), 1), 5);
    }

    [Theory]
    [InlineData(ExportFormat.Wav, "wav", 24, 0)]
    [InlineData(ExportFormat.Wav, "wav", 16, 0)]
    [InlineData(ExportFormat.Wav, "wav", 32, 0)]
    [InlineData(ExportFormat.Mp3, "mp3", 24, 192)]
    [InlineData(ExportFormat.Flac, "flac", 24, 5)]
    [InlineData(ExportFormat.Ogg, "ogg", 24, 7)]
    public async Task ExportFormats_DecodeWithCorrectDurationAndRate(ExportFormat format, string extension, int bits, int quality)
    {
        string source = Wave("tone.wav", Enumerable.Range(0, Rate).Select(i => (float)(.3 * Math.Sin(2 * Math.PI * 440 * i / Rate))).ToArray());
        var project = Project(source, Rate);
        string output = PathOf("export." + extension);
        var result = await Files.ExportAsync(project, PathOf("project.ondaproj"), output, 12000, 36000, new ExportOptions(format, 44100, bits, quality));
        Assert.True(new FileInfo(output).Length > 100);
        var info = await Files.ProbeAsync(output);
        Assert.Equal(44100, info.SampleRate); Assert.Equal(2, info.Channels); Assert.InRange(info.Seconds, .48, .57);
        string decoded = PathOf("decoded.wav");
        var wav = await Files.ImportAsync(output, decoded, Rate);
        Assert.InRange(wav.Frames, 23900, 24100);
        Assert.InRange(Read(decoded).Max(v => Math.Abs(v)), .17f, .25f);
        if (format == ExportFormat.Wav) Assert.Equal(bits, WavFile.ReadInfo(output).BitsPerSample);
        Assert.Equal(0, result.AttenuationDb);
    }

    [Fact]
    public async Task ImportM4a_ResamplesAndDownmixes()
    {
        string source = Wave("source.wav", Enumerable.Range(0, Rate * 2).Select(i => (float)(.25 * Math.Sin(2 * Math.PI * 500 * (i / 2) / Rate))).ToArray(), 2);
        string m4a = PathOf("input.m4a");
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Tools(), "ffmpeg.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { "-v", "error", "-nostdin", "-y", "-i", source, "-c:a", "aac", "-b:a", "192k", m4a }) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        var imported = await Files.ImportAsync(m4a, PathOf("imported.wav"), 96000, 1);
        Assert.Equal(96000, imported.SampleRate); Assert.Equal(1, imported.Channels); Assert.InRange(imported.Seconds, .99, 1.03);
    }

    [Theory]
    [InlineData(".opus", "ogg", "libopus", 48000)]
    [InlineData(".ogg", "ogg", "libopus", 48000)]
    [InlineData("", "ogg", "libopus", 48000)]
    [InlineData(".webm", "webm", "libopus", 48000)]
    [InlineData(".aac", "adts", "aac", 44100)]
    [InlineData(".amr", "amr", "libopencore_amrnb", 8000)]
    [InlineData(".mp4", "mp4", "aac", 44100)]
    public async Task ImportsLocalVoiceAudioByContentAndPreservesOriginal(string extension, string container, string codec, int encodedRate)
    {
        string source = Wave("voice.wav", Enumerable.Range(0, Rate)
            .Select(i => (float)(0.22 * Math.Sin(2 * Math.PI * 510 * i / Rate))).ToArray());
        string voice = PathOf("Audio de WhatsApp" + extension), destination = PathOf("project-audio.wav");
        var command = new System.Diagnostics.ProcessStartInfo(Path.Combine(Tools(), "ffmpeg.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        foreach (string argument in new[] { "-v", "error", "-nostdin", "-i", source, "-ar", encodedRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "-c:a", codec, "-f", container, voice })
            command.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(command)!;
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await error);

        byte[] before = await File.ReadAllBytesAsync(voice);
        var inspection = await Files.InspectAsync(voice);
        Assert.False(inspection.HasVideo);
        Assert.NotNull(inspection.Audio);
        var audio = await Files.ImportAsync(voice, destination, 44100, 2, inspection: inspection);
        Assert.Equal(44100, audio.SampleRate);
        Assert.Equal(2, audio.Channels);
        Assert.Equal(3, audio.FormatTag);
        Assert.InRange(audio.Seconds, 0.94, 1.12);
        Assert.InRange(Read(destination).Max(s => Math.Abs(s)), 0.015f, 0.5f);
        byte[] after = await File.ReadAllBytesAsync(voice);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task RejectsNonMediaWithoutPublishingAnOutput()
    {
        string source = PathOf("texto.opus"), destination = PathOf("invalid.wav");
        await File.WriteAllTextAsync(source, "Esto no es audio.");
        await Assert.ThrowsAsync<InvalidDataException>(() => Files.ImportAsync(source, destination, Rate));
        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp.wav"));
    }

    [Fact]
    public async Task CancelOrMissingSource_PreservesExistingExport()
    {
        string output = PathOf("keep.wav");
        await File.WriteAllTextAsync(output, "anterior");
        var project = Project("missing.wav", Rate);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Files.ExportAsync(project, PathOf("project.ondaproj"), output, 0, Rate, new ExportOptions(ExportFormat.Wav), cancellation: new CancellationToken(true)));
        Assert.Equal("anterior", await File.ReadAllTextAsync(output));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Files.ExportAsync(project, PathOf("project.ondaproj"), output, 0, Rate, new ExportOptions(ExportFormat.Wav)));
        Assert.Equal("anterior", await File.ReadAllTextAsync(output));
        Assert.Empty(Directory.GetFiles(_dir, ".onda-*"));
    }

    [Fact]
    public async Task Export_AttenuatesClippingWithoutChangingSource()
    {
        string source = Wave("loud.wav", Enumerable.Repeat(0.9f, 10000).ToArray());
        var original = await File.ReadAllBytesAsync(source);
        var project = Project(source, 10000); project.Tracks[0].VolumeDb = 6;
        var result = await Files.ExportAsync(project, PathOf("project.ondaproj"), PathOf("safe.wav"), 0, 10000, new ExportOptions(ExportFormat.Wav));
        Assert.True(result.AttenuationDb < 0);
        Assert.InRange(Read(PathOf("safe.wav")).Max(), .890f, .892f);
        Assert.Equal(original, await File.ReadAllBytesAsync(source));
        await Assert.ThrowsAsync<IOException>(() => Files.ExportAsync(project, PathOf("project.ondaproj"), source, 0, 10000, new ExportOptions(ExportFormat.Wav)));
    }

    [Fact]
    public void WavMetadataAfterAudio_DoesNotBecomeExtraSamples()
    {
        string path = Wave("metadata.wav", new float[100]);
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = file.Length; file.Write("JUNK"u8);
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, 32); file.Write(bytes); file.Write(new byte[32]);
            file.Position = 4; BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)file.Length - 8); file.Write(bytes);
        }
        Assert.Equal(100, WavFile.ReadInfo(path).Frames);
        Assert.False(WavFile.Repair(path));
    }

    [Fact]
    public async Task Loop_WrapsThroughManyDiskBuffersWithoutSilence()
    {
        string source = Wave("loop.wav", Enumerable.Repeat(.5f, 10000).ToArray());
        using var engine = new AudioEngine();
        engine.Open(new EngineSettings { Backend = AudioBackend.Simulated, SimulatedRealTime = false }, false);
        engine.MetronomeEnabled = false;
        engine.SetTracks([new TrackSetup("track", 1, [new ClipSource(source, 0, 0, 10000)], new TrackMix())]);
        engine.SetLoop(123, 1934, true);
        engine.Play(0);
        await Task.Delay(350);
        var peaks = new float[2]; engine.MasterMeter.Read(peaks);
        await Task.Delay(200);
        engine.Stop(); engine.MasterMeter.Read(peaks);
        Assert.InRange(engine.Position, 123, 1933);
        Assert.InRange(peaks[0], .35f, .36f); Assert.Equal(0, engine.Underruns);
    }
}

