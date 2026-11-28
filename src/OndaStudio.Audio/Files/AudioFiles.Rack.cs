using System.Globalization;
using NAudio.Wave;
using OndaStudio.Audio.Vst3;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;

namespace OndaStudio.Audio.Files;

public sealed partial class AudioFiles
{
    public static int RackChannels(TrackData track) => track.IsBus || track.IsMidi || track.Channels == 2
        || track.Clips.Any(c => c.Automation?.Pan is { Length: > 0 }) ? 2 : 1;

    public static RackProcessor? CreateRack(TrackData track, int rate, double bpm) => track.Rack is { Effects.Length: > 0 } rack
        ? new RackProcessor(rack, rate, RackChannels(track), bpm) : null;

    public static long RackTailFrames(ProjectData project)
    {
        double seconds = 0;
        foreach (var track in project.Tracks)
        {
            if (track.Rack is not { Bypassed: false } rack) continue;
            foreach (var effect in rack.Effects)
            {
                if (effect.Bypassed) continue;
                var v = effect.Values;
                seconds += effect.Kind switch
                {
                    RackKind.Reverb when v[2] > 0 => v[0],
                    RackKind.Delay when v[3] > 0 => RackCatalog.DelayMilliseconds(v, project.Bpm) / 1000
                        * (v[2] == 0 ? 1 : Math.Ceiling(Math.Log(0.001) / Math.Log(v[2] / 100))),
                    RackKind.Chorus when v[2] > 0 => 0.025,
                    RackKind.Flanger when v[3] > 0 => 0.040,
                    RackKind.PitchShift when v[0] != 0 => 0.046,
                    RackKind.FftFilter or RackKind.NoiseReduction => (double)RackProcessor.SpectrumSize / project.SampleRate,
                    RackKind.Declick => 1d / project.SampleRate,
                    _ => 0,
                };
            }
        }
        return (long)Math.Ceiling(Math.Min(30, seconds) * project.SampleRate);
    }

    public static double[] LearnNoiseProfile(string projectPath, IReadOnlyList<ClipData> clips, int channels, int rate,
        long frames, CancellationToken cancellation)
    {
        using var reader = new WaveRegionReader(projectPath, clips, channels, rate, validate: true);
        const int size = RackProcessor.SpectrumSize;
        var fft = new SpectrumAnalyzer(size);
        var block = new float[size * channels];
        var bins = new float[fft.Bins];
        var powers = new double[bins.Length];
        int windows = (int)Math.Clamp((frames - 1) / (size / 2) + 1, 1L, 180L);
        for (int i = 0; i < windows; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            long start = windows == 1 ? 0 : Math.Max(0, frames - size) * i / (windows - 1);
            var span = block.AsSpan(0, (int)Math.Min(size, frames - start) * channels);
            reader.Read(start, span);
            block.AsSpan(span.Length).Clear();
            fft.Analyze(block, channels, bins);
            for (int b = 0; b < bins.Length; b++) powers[b] += Math.Pow(10, bins[b] / 10.0);
        }
        var profile = new double[RackCatalog.ProfileBands];
        for (int i = 0; i < profile.Length; i++)
        {
            double lower = i == 0 ? 0 : Math.Sqrt(RackCatalog.ProfileFrequency(i - 1) * RackCatalog.ProfileFrequency(i));
            double upper = i == profile.Length - 1 ? rate / 2.0
                : Math.Sqrt(RackCatalog.ProfileFrequency(i + 1) * RackCatalog.ProfileFrequency(i));
            int from = Math.Clamp((int)Math.Round(lower * size / rate), 1, powers.Length - 1);
            int to = Math.Clamp((int)Math.Round(upper * size / rate), from, powers.Length - 1);
            double peak = 0;
            for (int b = from; b <= to; b++) peak = Math.Max(peak, powers[b]);
            profile[i] = Math.Clamp(10 * Math.Log10(Math.Max(1e-12, peak / windows)), -120, 0);
        }
        return profile;
    }

    public async Task<WavInfo> RenderRackSelectionAsync(string projectPath, IReadOnlyList<ClipData> clips, int channels,
        int rate, double bpm, long frames, EffectRack rack, string destination, CancellationToken cancellation = default)
    {
        if (frames <= 0) throw new ArgumentOutOfRangeException(nameof(frames));
        rack = rack.Sanitize(selection: true);
        var intermediates = new List<string>();
        string Temporary()
        {
            string path = destination + "." + Guid.NewGuid().ToString("N") + ".tmp.wav";
            intermediates.Add(path);
            return path;
        }

        string input = Temporary();
        try
        {
            await Task.Run(() => WaveRegionReader.Render(projectPath, clips, channels, rate, 0, frames, input, cancellation), cancellation)
                .ConfigureAwait(false);
            var batch = new List<RackEffect>();
            async Task FlushAsync()
            {
                if (batch.Count == 0) return;
                string output = Temporary();
                await Task.Run(() =>
                {
                    using var vst = new VstOfflineScope(rate, channels, cancellation);
                    var processor = new RackProcessor(new(batch.ToArray()), rate, channels, bpm, external: vst.Create);
                    RenderRackPass(input, output, rate, channels, frames, processor, cancellation);
                }, cancellation)
                    .ConfigureAwait(false);
                input = output;
                batch.Clear();
            }

            foreach (var effect in rack.Bypassed ? [] : rack.Effects)
            {
                if (effect.Bypassed) continue;
                if (!RackCatalog.Get(effect.Kind).SelectionOnly)
                {
                    batch.Add(effect);
                    continue;
                }
                long requested = Math.Max(1, checked((long)Math.Round(effect.Kind == RackKind.TimeStretch
                    ? frames * (effect.Values[0] / 100) : effect.Values[0] * rate * 60 / bpm)));
                if (requested == frames) continue;
                await FlushAsync().ConfigureAwait(false);
                string output = Temporary();
                // Rubber Band admite un tempo de 0.01 a 100. Los pasos mantienen ese límite.
                double factor = (double)frames / requested;
                var filters = new List<string>();
                while (factor is < 0.01 or > 100)
                {
                    double step = Math.Clamp(factor, 0.01, 100);
                    filters.Add(FormattableString.Invariant($"rubberband=tempo={step:R}:transients=mixed:channels=together"));
                    factor /= step;
                }
                filters.Add(FormattableString.Invariant($"rubberband=tempo={factor:R}:transients=mixed:channels=together"));
                filters.Add("apad=whole_len=" + requested.ToString(CultureInfo.InvariantCulture));
                filters.Add("atrim=end_sample=" + requested.ToString(CultureInfo.InvariantCulture));
                await RunAsync("ffmpeg", ["-v", "error", "-nostdin", "-y", "-i", input, "-af", string.Join(',', filters),
                    "-c:a", "pcm_f32le", "-f", "wav", output], cancellation).ConfigureAwait(false);
                input = output;
                frames = requested;
            }
            await FlushAsync().ConfigureAwait(false);
            var info = WavFile.ReadInfo(input);
            if (info.Frames != frames || info.SampleRate != rate || info.Channels != channels)
                throw new InvalidDataException("El rack produjo una duración o un formato inesperados.");
            cancellation.ThrowIfCancellationRequested();
            File.Move(input, destination);
            return info;
        }
        finally
        {
            foreach (string file in intermediates)
            {
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static void RenderRackPass(string input, string output, int rate, int channels, long frames,
        RackProcessor processor, CancellationToken cancellation)
    {
        using var reader = new WaveFileReader(input);
        var samplesReader = reader.ToSampleProvider();
        using var writer = new WavWriter(output, rate, channels, SampleFormat.Float32);
        var buffer = new float[4096 * channels];
        long total = checked(frames + processor.Latency);
        for (long position = 0; position < total;)
        {
            cancellation.ThrowIfCancellationRequested();
            int count = (int)Math.Min(4096, total - position);
            int wanted = (int)Math.Clamp(frames - position, 0, count) * channels;
            int samples = samplesReader.Read(buffer.AsSpan(0, wanted));
            if (samples != wanted) throw new EndOfStreamException("El tramo de audio está incompleto.");
            var block = buffer.AsSpan(0, count * channels);
            block[samples..].Clear();
            processor.Process(block);
            int skip = (int)Math.Clamp(processor.Latency - position, 0, count);
            writer.Write(block[(skip * channels)..]);
            position += count;
        }
    }
}
