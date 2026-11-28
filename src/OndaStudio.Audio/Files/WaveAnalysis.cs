using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;

namespace OndaStudio.Audio.Files;

/// <summary>Copias de los clips que puede leer un análisis fuera del hilo de la interfaz.</summary>
public sealed record WaveAnalysis(string ProjectPath, ClipData[] Clips, int Channels, int Rate)
{
    public const double MinimumFrequency = 30;

    public float[] Spectrum(long center, int size, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var reader = new WaveRegionReader(ProjectPath, Clips, Channels, Rate);
        var fft = new SpectrumAnalyzer(size);
        var samples = new float[size * Channels];
        var bins = new float[fft.Bins];
        reader.Read(center - size / 2, samples);
        fft.Analyze(samples, Channels, bins);
        return bins;
    }

    public byte[] Spectrogram(long from, long to, int width, int height, CancellationToken cancellation)
    {
        const int size = 2048;
        using var reader = new WaveRegionReader(ProjectPath, Clips, Channels, Rate);
        var fft = new SpectrumAnalyzer(size);
        var samples = new float[size * Channels];
        var bins = new float[fft.Bins];
        var pixels = new byte[width * height * 4];
        var rows = new (int Low, int High)[height];
        double ratio = Rate / (2 * MinimumFrequency);
        for (int y = 0; y < height; y++)
        {
            double upper = MinimumFrequency * Math.Pow(ratio, 1 - (double)y / height);
            double lower = MinimumFrequency * Math.Pow(ratio, 1 - (double)(y + 1) / height);
            rows[y] = (Math.Clamp((int)Math.Round(lower * size / Rate), 1, size / 2),
                Math.Clamp((int)Math.Round(upper * size / Rate), 1, size / 2));
        }
        for (int x = 0; x < width; x++)
        {
            cancellation.ThrowIfCancellationRequested();
            long center = from + (long)((to - from) * ((x + 0.5) / width));
            reader.Read(center - size / 2, samples);
            fft.Analyze(samples, Channels, bins);
            for (int y = 0; y < height; y++)
            {
                var (lo, hi) = rows[y];
                float db = bins[lo];
                for (int bin = lo + 1; bin <= hi; bin++) db = Math.Max(db, bins[bin]);
                Paint(pixels.AsSpan((y * width + x) * 4, 4), db);
            }
        }
        return pixels;
    }

    private static void Paint(Span<byte> pixel, float db)
    {
        float level = Math.Clamp((db + 95) / 85, 0, 1);
        ReadOnlySpan<byte> colors = [18, 15, 22, 50, 36, 117, 17, 159, 181, 249, 223, 106];
        int segment = Math.Min(2, (int)(level * 3)), start = segment * 3;
        float t = level * 3 - segment;
        for (int c = 0; c < 3; c++)
            pixel[2 - c] = (byte)(colors[start + c] + (colors[start + c + 3] - colors[start + c]) * t);
        pixel[3] = 255;
    }
}
