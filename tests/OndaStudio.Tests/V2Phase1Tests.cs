using System.Runtime.CompilerServices;
using NAudio.Wave;
using OndaStudio.Audio.Files;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;

namespace OndaStudio.Tests;

/// <summary>Onda Studio 2.0, fase 1: formato .onda, curvas de fundido y ecualizador de pista.</summary>
public sealed class V2Phase1Tests : IDisposable
{
    private const int Rate = 48000;
    private readonly string _dir = Directory.CreateTempSubdirectory("onda-v2-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    [InlineData(FadeCurve.Linear)]
    [InlineData(FadeCurve.Logarithmic)]
    [InlineData(FadeCurve.Exponential)]
    [InlineData(FadeCurve.SCurve)]
    public void FadeCurves_GoFromSilenceToUnityWithoutGoingBack(FadeCurve curve)
    {
        Assert.Equal(0, ClipEdits.Shape(curve, 0), 9);
        Assert.Equal(1, ClipEdits.Shape(curve, 1), 9);
        double previous = 0;
        for (int i = 1; i <= 100; i++)
        {
            double value = ClipEdits.Shape(curve, i / 100.0);
            Assert.True(value >= previous);
            previous = value;
        }
    }

    [Fact]
    public void Envelope_UsesTheChosenCurveOnEachSide()
    {
        var clip = new ClipData { Length = 1000, FadeIn = 200, FadeOut = 200, FadeInCurve = FadeCurve.Logarithmic, FadeOutCurve = FadeCurve.Exponential };
        Assert.Equal((float)ClipEdits.Shape(FadeCurve.Logarithmic, 0.5), ClipEdits.Envelope(clip, 100));
        Assert.Equal(1f, ClipEdits.Envelope(clip, 500));
        Assert.Equal((float)ClipEdits.Shape(FadeCurve.Exponential, 0.5), ClipEdits.Envelope(clip, 899));
        Assert.Equal(0f, ClipEdits.Envelope(clip, 999));
    }

    [Fact]
    public void SetFade_OnASplitClip_KeepsTheVisiblePartOfTheOtherFade()
    {
        var left = new ClipData { Length = 1000, FadeIn = 400, FadeOut = 300 };
        var right = ClipEdits.Split(left, 250);
        Assert.Equal(150, ClipEdits.VisibleFade(right, fadeIn: true));
        ClipEdits.SetFade(right, fadeIn: false, 100);
        Assert.Equal((150L, 100L, 0L, 750L), (right.FadeIn, right.FadeOut, right.EnvelopeOffset, right.EnvelopeLength));
    }

    [Fact]
    public void FadeRange_SplitsAtTheSelectionAndFadesOnlyThatPart()
    {
        var clip = new ClipData { Start = 100, Length = 1000 };
        var clips = new List<ClipData> { clip };
        var middle = ClipEdits.FadeRange(clips, clip, 300, 500, fadeIn: true);
        Assert.Equal(3, clips.Count);
        Assert.Equal((300L, 200L, 200L), (middle.Start, middle.Length, middle.FadeIn));
        Assert.Equal(1000, clips.Sum(c => c.Length));
        Assert.All(clips.Where(c => c != middle), c => Assert.Equal((0L, 0L), (c.FadeIn, c.FadeOut)));
    }

    [Fact]
    public void Project_SavesVersion4FieldsAndStillOpensTheOldExtension()
    {
        Assert.Equal(".onda", ProjectStore.Extension);
        string legacy = Path.Combine(_dir, "viejo" + ProjectStore.LegacyExtension);
        File.WriteAllText(legacy, """{"FormatVersion":3,"Name":"viejo","SampleRate":48000,"Tracks":[{"Name":"A","Clips":[{"File":"Audio/a.wav","Length":10,"FadeIn":5}]}]}""");
        var data = ProjectStore.Load(legacy);
        var clip = data.Tracks[0].Clips[0];
        Assert.Equal((FadeCurve.Linear, false, 0.0), (clip.FadeInCurve, data.Tracks[0].Locked, data.Tracks[0].LowDb));
        Assert.Empty(data.Media);

        clip.FadeInCurve = FadeCurve.SCurve;
        data.Tracks[0].Locked = true;
        data.Tracks[0].HighDb = 40;
        data.Media.Add(new MediaItem { File = "Audio/a.wav", Name = "a" });
        data.FormatVersion = ProjectStore.CurrentVersion;
        string path = Path.Combine(_dir, "nuevo" + ProjectStore.Extension);
        ProjectStore.Save(data, path);
        var loaded = ProjectStore.Load(path);
        Assert.Equal(FadeCurve.SCurve, loaded.Tracks[0].Clips[0].FadeInCurve);
        Assert.True(loaded.Tracks[0].Locked);
        Assert.Equal(18, loaded.Tracks[0].HighDb);
        Assert.Single(loaded.Media);
        Assert.True(ProjectStore.IsProjectFile(path) && ProjectStore.IsProjectFile(legacy));
    }

    [Fact]
    public void SaveAs_CopiesTheFilesTheProjectUses()
    {
        string source = ProjectStore.CreateNew(_dir, "origen", new ProjectData());
        File.WriteAllText(Path.Combine(ProjectStore.AudioFolder(source), "a.wav"), "datos");
        var data = ProjectStore.Load(source);
        data.Tracks.Add(new TrackData { Clips = [new ClipData { File = Path.Combine("Audio", "a.wav"), Length = 1 }] });
        string copy = ProjectStore.SaveAs(data, source, _dir, "copia");
        Assert.EndsWith("copia.onda", copy);
        Assert.Equal("datos", File.ReadAllText(Path.Combine(ProjectStore.AudioFolder(copy), "a.wav")));
        Assert.Equal("copia", ProjectStore.Load(copy).Name);
        Assert.Empty(ProjectStore.Load(source).Tracks);
    }

    [Fact]
    public void TrackEq_FlatLeavesTheSignalUntouchedAndBoostRaisesItsBand()
    {
        float[] tone = Enumerable.Range(0, Rate).Select(i => 0.1f * (float)Math.Sin(2 * Math.PI * 120 * i / Rate)).ToArray();
        var flat = (float[])tone.Clone();
        new ThreeBandEq(Rate, 1).Process(flat, 0, 0, 0);
        Assert.Equal(tone, flat);

        var boosted = (float[])tone.Clone();
        new ThreeBandEq(Rate, 1).Process(boosted, 12, 0, 0);
        double gain = boosted.Skip(Rate / 2).Max() / tone.Skip(Rate / 2).Max();
        Assert.InRange(20 * Math.Log10(gain), 11.5, 12.5);
    }

    [Fact]
    public void TrackEq_ChangesGraduallyWhileRunning()
    {
        var eq = new ThreeBandEq(Rate, 1);
        var block = Enumerable.Repeat(0.1f, 64).ToArray();
        eq.Process(block, 0, 0, 0);
        Array.Fill(block, 0.1f);
        eq.Process(block, 18, 0, 0);
        // Un salto de 18 dB en un bloque haría un chasquido: el primer tramo sube como mucho 0,5 dB.
        Assert.True(block.Max() < 0.1 * Math.Pow(10, 1.0 / 20));
    }

    [Fact]
    public void Export_IncludesTheTrackEq()
    {
        string wav = Path.Combine(_dir, "tono.wav");
        float[] tone = Enumerable.Range(0, Rate).Select(i => 0.1f * (float)Math.Sin(2 * Math.PI * 120 * i / Rate)).ToArray();
        using (var writer = new WavWriter(wav, Rate, 1, SampleFormat.Float32)) writer.Write(tone);
        var track = new TrackData { Clips = [new ClipData { File = "tono.wav", Length = Rate }] };
        var project = new ProjectData { SampleRate = Rate, Tracks = [track] };
        double flat = AudioFiles.RenderMix(project, Path.Combine(_dir, "p.onda"), Path.Combine(_dir, "a.wav"), 0, Rate);
        track.LowDb = 6;
        double boosted = AudioFiles.RenderMix(project, Path.Combine(_dir, "p.onda"), Path.Combine(_dir, "b.wav"), 0, Rate);
        Assert.InRange(20 * Math.Log10(boosted / flat), 5, 7);
    }
}
