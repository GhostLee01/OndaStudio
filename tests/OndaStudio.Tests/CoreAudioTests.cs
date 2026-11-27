using NAudio.Wave;
using OndaStudio.Core;
using OndaStudio.Core.Audio;

namespace OndaStudio.Tests;

public sealed class CoreAudioTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("onda-pruebas-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static float[] Sine(int frames, int channels, double freq = 440, int rate = 48000, double amp = 0.5)
    {
        var data = new float[frames * channels];
        for (int f = 0; f < frames; f++)
            for (int c = 0; c < channels; c++)
                data[f * channels + c] = (float)(amp * Math.Sin(2 * Math.PI * freq * (c + 1) * f / rate));
        return data;
    }

    [Theory]
    [InlineData(SampleFormat.Pcm16, 16, 1, 1.5 / 32768)] // redondeo + dither TPDF (±1 LSB)
    [InlineData(SampleFormat.Pcm24, 24, 2, 1.0 / 8388608)]
    [InlineData(SampleFormat.Float32, 32, 2, 0)]
    public void WavWriter_IdaYVuelta_ConLectorDeNAudio(SampleFormat format, int bits, int channels, double tolerance)
    {
        string path = Path.Combine(_dir, $"prueba-{bits}.wav");
        var data = Sine(10_000, channels);
        using (var writer = new WavWriter(path, 48000, channels, format))
        {
            writer.Write(data.AsSpan(0, 4000 * channels));
            writer.Write(data.AsSpan(4000 * channels));
            Assert.Equal(10_000, writer.FramesWritten);
        }

        var info = WavFile.ReadInfo(path);
        Assert.True(info.HeaderMatchesFile);
        Assert.Equal(10_000, info.Frames);
        Assert.Equal(bits, info.BitsPerSample);

        using var reader = new WaveFileReader(path);
        Assert.Equal(48000, reader.WaveFormat.SampleRate);
        Assert.Equal(channels, reader.WaveFormat.Channels);
        var back = new float[data.Length];
        int read = reader.ToSampleProvider().Read(back);
        Assert.Equal(data.Length, read);
        for (int i = 0; i < data.Length; i++)
            Assert.True(Math.Abs(back[i] - data[i]) <= tolerance + 1e-7, $"muestra {i}: {back[i]} vs {data[i]}");
    }

    [Fact]
    public void Pcm16_MuestrasExactasNoRecibenDither()
    {
        float[] exact = [0f, 0.5f, -0.25f, 1000f / 32768f, -1f];
        var bytes = new byte[exact.Length * 2];
        uint state = 1;
        SampleConversion.Encode(exact, bytes, SampleFormat.Pcm16, ref state);
        var back = new float[exact.Length];
        SampleConversion.Decode(bytes, back, PcmEncoding.Int16);
        Assert.Equal(exact, back);
    }

    [Fact]
    public void Decode_Int24_Y_Int32()
    {
        byte[] int24 = [0x00, 0x00, 0x80, 0xFF, 0xFF, 0x7F, 0x00, 0x00, 0x00];
        var f24 = new float[3];
        SampleConversion.Decode(int24, f24, PcmEncoding.Int24);
        Assert.Equal(-1f, f24[0]);
        Assert.Equal(8388607f / 8388608f, f24[1]);
        Assert.Equal(0f, f24[2]);

        byte[] int32 = [0x00, 0x00, 0x00, 0x40];
        var f32 = new float[1];
        SampleConversion.Decode(int32, f32, PcmEncoding.Int32);
        Assert.Equal(0.5f, f32[0]);
    }

    [Fact]
    public void Reparar_TomaInterrumpidaRecuperaTodoLoEscrito()
    {
        string path = Path.Combine(_dir, "corte.wav");
        var data = Sine(48000, 2);
        var writer = new WavWriter(path, 48000, 2, SampleFormat.Pcm24);
        writer.Write(data.AsSpan(0, 24000 * 2));
        writer.UpdateHeader(flushToDisk: true);
        writer.Write(data.AsSpan(24000 * 2));
        writer.AbandonWithoutHeader(); // corte de luz: el encabezado dice 24000 frames

        var before = WavFile.ReadInfo(path);
        Assert.False(before.HeaderMatchesFile);
        Assert.Equal(48000, before.Frames);

        Assert.True(WavFile.Repair(path));
        var after = WavFile.ReadInfo(path);
        Assert.True(after.HeaderMatchesFile);
        using (var reader = new WaveFileReader(path)) Assert.Equal(48000, reader.SampleCount);
        Assert.False(WavFile.Repair(path));
    }

    [Fact]
    public void Reparar_FlotanteActualizaTambienElBloqueFact()
    {
        string path = Path.Combine(_dir, "corte-float.wav");
        var writer = new WavWriter(path, 44100, 1, SampleFormat.Float32);
        writer.Write(Sine(1000, 1));
        writer.UpdateHeader(false);
        writer.Write(Sine(500, 1));
        writer.AbandonWithoutHeader();

        Assert.True(WavFile.Repair(path));
        using var reader = new WaveFileReader(path);
        Assert.Equal(1500, reader.SampleCount);
    }

    [Fact]
    public void ChannelRouter_EligeYDuplicaCanales()
    {
        float[] quad = [1, 2, 3, 4, 5, 6, 7, 8];
        var mono = new float[2];
        ChannelRouter.Route(quad, 4, mono, 1, firstChannel: 2);
        Assert.Equal([3f, 7f], mono);

        float[] single = [0.1f, 0.2f];
        var stereo = new float[4];
        ChannelRouter.Route(single, 1, stereo, 2, firstChannel: 0);
        Assert.Equal([0.1f, 0.1f, 0.2f, 0.2f], stereo);
    }

    [Fact]
    public void PeakStore_ResumeBienEnTodosLosNiveles()
    {
        var store = new PeakStore(1, 48000);
        var data = Sine(48000 * 20, 1, freq: 50);
        for (int i = 0; i < data.Length; i += 4800) store.Append(data.AsSpan(i, 4800));
        Assert.Equal(48000 * 20, store.Frames);

        var mins = new float[100];
        var maxs = new float[100];
        int filled = store.Fill(0, 0, 48000 * 20 / 100.0, mins, maxs);
        Assert.Equal(100, filled);
        Assert.All(maxs, m => Assert.InRange(m, 0.49f, 0.5f));
        Assert.All(mins, m => Assert.InRange(m, -0.5f, -0.49f));
        Assert.InRange(store.PeakAbsolute(), 0.49f, 0.5f);

        filled = store.Fill(0, 48000 * 30, 1000, mins, maxs);
        Assert.Equal(0, filled);
    }

    [Theory]
    [InlineData(0, "00:00:00.000", "0:00.000")]
    [InlineData(83.4567, "00:01:23.457", "1:23.457")]
    [InlineData(3723.5, "01:02:03.500", "1:02:03.500")]
    [InlineData(59.9996, "00:01:00.000", "1:00.000")]
    public void TimeFormat_RelojYCorto(double seconds, string clock, string shortText)
    {
        Assert.Equal(clock, TimeFormat.Clock(seconds));
        Assert.Equal(shortText, TimeFormat.Short(seconds));
    }

    [Fact]
    public void TimeFormat_ReglaSegunElPaso()
    {
        Assert.Equal("1:05", TimeFormat.Ruler(65, 5));
        Assert.Equal("0:01.5", TimeFormat.Ruler(1.5, 0.5));
        Assert.Equal("0:00.25", TimeFormat.Ruler(0.25, 0.05));
    }
}
