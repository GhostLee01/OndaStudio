using NAudio.Wave;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;

namespace OndaStudio.Audio.Files;

public sealed record BatchOptions(ExportOptions Output, EffectRack? Rack = null, double Bpm = 120, double? TargetLufs = null);
public sealed record BatchItemResult(string Source, string? Output, string? Error, double GainDb = 0, bool PeakLimited = false);
public sealed record BatchProgress(int Completed, int Total, string Source, BatchItemResult? Result = null);

public sealed partial class AudioFiles
{
    public async Task<IReadOnlyList<BatchItemResult>> ProcessBatchAsync(IEnumerable<string> sources, string destination,
        BatchOptions options, IProgress<BatchProgress>? progress = null, CancellationToken cancellation = default)
    {
        if (!Enum.IsDefined(options.Output.Format) || options.Output.SampleRate is < 8000 or > 192000
            || !double.IsFinite(options.Bpm) || options.Bpm is < 20 or > 300
            || (options.TargetLufs is double target && (!double.IsFinite(target) || target is < -36 or > -12)))
            throw new ArgumentOutOfRangeException(nameof(options));
        var inputs = sources.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (inputs.Length == 0) return [];
        destination = Path.GetFullPath(destination);
        string working = Path.Combine(destination, ".onda-lote-" + Guid.NewGuid().ToString("N"));
        cancellation.ThrowIfCancellationRequested();
        Directory.CreateDirectory(working);
        var results = new List<BatchItemResult>(inputs.Length);
        var rack = options.Rack?.Sanitize(selection: true);
        try
        {
            foreach (string source in inputs)
            {
                cancellation.ThrowIfCancellationRequested();
                progress?.Report(new(results.Count, inputs.Length, source));
                BatchItemResult result;
                try
                {
                    result = await ProcessBatchItemAsync(source, destination, working, options, rack, cancellation).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
                {
                    result = new(source, null, ex.Message);
                }
                results.Add(result);
                progress?.Report(new(results.Count, inputs.Length, source, result));
            }
            return results;
        }
        finally
        {
            try { Directory.Delete(working); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<BatchItemResult> ProcessBatchItemAsync(string source, string destination, string working,
        BatchOptions options, EffectRack? rack, CancellationToken cancellation)
    {
        string raw = Path.Combine(working, "input.wav"), processed = Path.Combine(working, "rack.wav"), encoded = Path.Combine(working, "output");
        try
        {
            int rate = EncodingRate(options.Output);
            var info = await ImportAsync(source, raw, rate, cancellation: cancellation).ConfigureAwait(false);
            if (info.Frames == 0) throw new InvalidDataException("El archivo no contiene muestras de audio.");
            string input = raw;
            if (rack is { Bypassed: false, Effects.Length: > 0 } && rack.Effects.Any(e => !e.Bypassed))
            {
                await RenderRackSelectionAsync(Path.Combine(working, "batch.onda"), [new ClipData { File = raw, Length = info.Frames }],
                    info.Channels, rate, options.Bpm, info.Frames, rack, processed, cancellation).ConfigureAwait(false);
                input = processed;
            }

            double gainDb = 0;
            bool peakLimited = false;
            if (options.TargetLufs is not null || options.Output.PreventClipping)
            {
                var reading = await Task.Run(() => MeasureFile(input, cancellation), cancellation).ConfigureAwait(false);
                if (options.TargetLufs is { } target && double.IsFinite(reading.IntegratedLufs))
                    gainDb = target - reading.IntegratedLufs;
                if (options.Output.PreventClipping && double.IsFinite(reading.TruePeakDb) && gainDb + reading.TruePeakDb > -1)
                {
                    gainDb = -1 - reading.TruePeakDb;
                    peakLimited = true;
                }
            }
            await EncodeAsync(input, encoded, options.Output, Math.Pow(10, gainDb / 20), cancellation).ConfigureAwait(false);
            string name = Path.GetFileNameWithoutExtension(source);
            if (string.IsNullOrWhiteSpace(name)) name = "Audio";
            string extension = "." + options.Output.Format.ToString().ToLowerInvariant();
            for (int i = 1; ; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                string output = Path.Combine(destination, (i == 1 ? name : $"{name} ({i})") + extension);
                if (File.Exists(output) || Directory.Exists(output)) continue;
                try
                {
                    File.Move(encoded, output);
                    return new(source, output, null, gainDb, peakLimited);
                }
                catch (IOException) when (File.Exists(output) || Directory.Exists(output)) { }
            }
        }
        finally
        {
            foreach (string temp in new[] { raw, processed, encoded })
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public static LoudnessReading MeasureFile(string input, CancellationToken cancellation = default)
    {
        using var reader = new WaveFileReader(input);
        var samples = reader.ToSampleProvider();
        var meter = new LoudnessMeter(reader.WaveFormat.SampleRate, reader.WaveFormat.Channels);
        var buffer = new float[4096 * reader.WaveFormat.Channels];
        int count;
        while ((count = samples.Read(buffer)) > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            meter.Process(buffer.AsSpan(0, count));
        }
        meter.EndSegment();
        return meter.Read();
    }
}
