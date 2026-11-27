using OndaStudio.Audio.Engine;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Mixing;
using OndaStudio.Core.Project;

namespace OndaStudio.Tests;

public sealed class MixingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("onda-mezcla-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void PanLaw_MonoPotenciaConstanteYEstereoBalance()
    {
        PanLaw.Gains(0, 1, out float l, out float r);
        Assert.Equal(Math.Sqrt(0.5), l, 5);
        Assert.Equal(Math.Sqrt(0.5), r, 5);
        PanLaw.Gains(-1, 1, out l, out r);
        Assert.Equal(1, l, 5);
        Assert.Equal(0, r, 5);
        PanLaw.Gains(0.5f, 2, out l, out r);
        Assert.Equal(0.5f, l);
        Assert.Equal(1f, r);
    }

    [Fact]
    public void SpscRing_DaLaVueltaSinPerderDatos()
    {
        var ring = new SpscRing(10);
        Assert.Equal(16, ring.Capacity);
        var read = new float[16];
        float next = 0, expect = 0;
        for (int round = 0; round < 50; round++)
        {
            var chunk = Enumerable.Range(0, 7).Select(_ => next++).ToArray();
            Assert.Equal(7, ring.Write(chunk));
            int n = ring.Read(read.AsSpan(0, 7));
            Assert.Equal(7, n);
            for (int i = 0; i < n; i++) Assert.Equal(expect++, read[i]);
        }
        Assert.Equal(16, ring.Write(new float[20]));
        Assert.Equal(0, ring.Free);
    }

    [Fact]
    public void Metronomo_ClicsEnCadaTiempoYConteoNegativo()
    {
        var metronome = new Metronome(48000) { Tempo = new TempoMap(120, 4, 4) };
        var whole = new float[2 * 48000 * 3];
        metronome.Render(whole, -48000, 1f);
        int[] onsets = Onsets(whole, 2, threshold: 0.05f, minGap: 4000);
        int[] beats = [0, 24000, 48000, 72000, 96000, 120000];
        Assert.Equal(beats.Length, onsets.Length);
        // El clic tiene una rampa de ataque de 1 ms: supera el umbral pocas muestras después del tiempo exacto.
        for (int i = 0; i < beats.Length; i++) Assert.InRange(onsets[i] - beats[i], 0, 10);
        Assert.Equal(0f, whole[0]);
        Assert.Equal(0f, whole[2 * 24000]);

        // Lo mismo renderizado en bloques pequeños da exactamente las mismas muestras.
        var chunked = new float[whole.Length];
        for (int pos = 0; pos < 48000 * 3; pos += 480)
            metronome.Render(chunked.AsSpan(pos * 2, 960), -48000 + pos, 1f);
        Assert.Equal(whole, chunked);
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(24000, 1, 2)]
    [InlineData(96000, 2, 1)]
    [InlineData(-24000, 0, 4)]
    public void Tempo_CompasYTiempo(long frame, long bar, int beat)
    {
        var (b, t) = new TempoMap(120, 4, 4).BarBeat(frame, 48000);
        Assert.Equal(bar, b);
        Assert.Equal(beat, t);
    }

    [Fact]
    public void Proyecto_SeGuardaYSeLeeIgual()
    {
        var project = new ProjectData { Bpm = 96, BeatsPerBar = 3, SampleRate = 44100 };
        project.Tracks.Add(new TrackData { Name = "Voz", Channels = 1, Input = 1, VolumeDb = -3, Pan = -0.25, Solo = true });
        project.Tracks[0].Clips.Add(new ClipData { File = "Audio/voz.wav", Start = 100, Offset = 10, Length = 5000 });

        string path = ProjectStore.CreateNew(_dir, "Mi canción", project);
        string second = ProjectStore.CreateNew(_dir, "Mi canción", new ProjectData());
        Assert.NotEqual(Path.GetDirectoryName(path), Path.GetDirectoryName(second));
        Assert.True(Directory.Exists(ProjectStore.AudioFolder(path)));

        var back = ProjectStore.Load(path);
        Assert.Equal(96, back.Bpm);
        Assert.Equal(3, back.BeatsPerBar);
        Assert.Equal(44100, back.SampleRate);
        var t = Assert.Single(back.Tracks);
        Assert.Equal(("Voz", 1, 1, -3.0, -0.25, true), (t.Name, t.Channels, t.Input, t.VolumeDb, t.Pan, t.Solo));
        var c = Assert.Single(t.Clips);
        Assert.Equal((100L, 10L, 5000L, 5100L), (c.Start, c.Offset, c.Length, c.End));
        Assert.Equal(Path.Combine(Path.GetDirectoryName(path)!, "Audio", "voz.wav"), ProjectStore.Resolve(path, c.File));
    }

    [Fact]
    public void LectorDePista_ComponeClipsConDesplazamientoYConversionDeCanales()
    {
        string ramp = Path.Combine(_dir, "rampa.wav");
        using (var w = new WavWriter(ramp, 48000, 1, SampleFormat.Float32))
            w.Write(Enumerable.Range(0, 1000).Select(i => i / 1000f).ToArray());
        string stereo = Path.Combine(_dir, "estereo.wav");
        using (var w = new WavWriter(stereo, 48000, 2, SampleFormat.Float32))
            w.Write(Enumerable.Range(0, 200).SelectMany(_ => new[] { 0.2f, 0.6f }).ToArray());

        using var reader = new TrackReader(1,
        [
            new ClipSource(ramp, Start: 100, Offset: 500, Length: 300),
            new ClipSource(stereo, Start: 350, Offset: 0, Length: 100),
        ]);
        var buffer = new float[600];
        reader.Read(0, buffer);
        Assert.Equal(0f, buffer[99]);
        Assert.Equal(0.5f, buffer[100], 5);       // frame 500 del archivo
        Assert.Equal(0.749f, buffer[349], 5);     // frame 749
        Assert.Equal(1.15f, buffer[350], 5);      // ambos clips se suman; el estéreo se convierte a mono
        Assert.Equal(0.4f, buffer[449], 5);
        Assert.Equal(0f, buffer[450]);            // ambos clips terminaron (el primero en 400)

        // Lectura en tramos consecutivos = lectura de una vez.
        var parts = new float[600];
        for (int p = 0; p < 600; p += 64) reader.Read(p, parts.AsSpan(p, Math.Min(64, 600 - p)));
        Assert.Equal(buffer, parts);
    }

    internal static int[] Onsets(ReadOnlySpan<float> interleaved, int channels, float threshold, int minGap)
    {
        var result = new List<int>();
        int last = -minGap;
        for (int f = 0; f < interleaved.Length / channels; f++)
        {
            if (Math.Abs(interleaved[f * channels]) > threshold && f - last >= minGap)
            {
                result.Add(f);
                last = f;
            }
        }
        return result.ToArray();
    }
}
