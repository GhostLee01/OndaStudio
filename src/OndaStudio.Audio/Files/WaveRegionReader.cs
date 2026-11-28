using OndaStudio.Audio.Engine;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;

namespace OndaStudio.Audio.Files;

/// <summary>Lee fragmentos de una edición con los mismos efectos de clip que usa la reproducción.</summary>
public sealed class WaveRegionReader : IDisposable
{
    private readonly TrackReader _reader;

    public WaveRegionReader(string projectPath, IReadOnlyList<ClipData> clips, int channels, int rate, bool validate = false)
    {
        var sources = clips.Select(c =>
            new ClipSource(ProjectStore.Resolve(projectPath, c.File), c.Start, c.Offset, c.Length, c)).ToArray();
        if (validate)
        {
            foreach (var source in sources)
            {
                if (source.Edits?.Muted == true) continue;
                var info = WavFile.ReadInfo(source.Path);
                if (info.SampleRate != rate || source.Offset + source.Length > info.Frames)
                    throw new InvalidDataException("Un archivo editado está truncado o tiene otra frecuencia: " + source.Path);
            }
        }
        _reader = new TrackReader(channels, sources);
    }

    public void Read(long position, Span<float> destination) => _reader.Read(position, destination);

    public static void Render(string projectPath, IReadOnlyList<ClipData> clips, int channels, int rate,
        long from, long to, string destination, CancellationToken cancellation)
    {
        using var reader = new WaveRegionReader(projectPath, clips, channels, rate, validate: true);
        using var writer = new WavWriter(destination, rate, channels, SampleFormat.Float32);
        var buffer = new float[4096 * channels];
        for (long frame = from; frame < to;)
        {
            cancellation.ThrowIfCancellationRequested();
            int count = (int)Math.Min(4096, to - frame);
            var samples = buffer.AsSpan(0, count * channels);
            reader.Read(frame, samples);
            writer.Write(samples);
            frame += count;
        }
    }

    public void Dispose() => _reader.Dispose();
}
