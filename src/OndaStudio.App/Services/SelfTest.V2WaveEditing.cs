using OndaStudio.Audio.Files;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;
using Windows.System;
using WinRT.Interop;

namespace OndaStudio.App.Services;

internal static partial class SelfTest
{
    private static async Task V2WaveEditingAsync(MainWindow window, string folder, CheckFn Check)
    {
        var vm = window.ViewModel;
        await vm.NewProjectAsync();
        int rate = vm.Project.SampleRate;
        const int length = 8192;
        string path = Path.Combine(folder, "editor-onda-tono.wav");
        var samples = Enumerable.Range(0, length).Select(i => (float)(0.2 * Math.Sin(2 * Math.PI * i / 32))).ToArray();
        using (var writer = new WavWriter(path, rate, 1, SampleFormat.Float32)) writer.Write(samples);
        await vm.ImportAudioAsync(path, vm.Tracks[0], 0);
        var clip = vm.SelectedClip ?? throw new InvalidOperationException("No se importó el audio del editor.");
        string sourcePath = clip.FullPath;
        var sourceBytes = await File.ReadAllBytesAsync(sourcePath);
        vm.ShowEditor(clip);
        await Task.Delay(350);
        window.Editor.ZoomToSamples();
        vm.SetSelection(100, 100);
        vm.Seek(100);
        bool handled = window.Editor.HandleKey(VirtualKey.Right, ctrl: false, shift: true, alt: false);
        bool oneSample = vm.SelectionStart == 100 && vm.SelectionEnd == 101;
        Check("onda-seleccion-de-una-muestra", oneSample,
            new { vm.IsEditorView, vm.CanEdit, manejada = handled, vm.CursorFrame, vm.SelectionStart, vm.SelectionEnd, clip.Data.Start, clip.Data.Length });
        if (!oneSample) return;

        vm.CutClip();
        var pieces = vm.ContiguousRun(vm.EditorClip!).Select(c => c.Data).ToArray();
        Check("onda-corte-sin-hueco", pieces.Length == 2 && pieces.Sum(c => c.Length) == length - 1
            && pieces[1].Start == 100 && pieces[1].Offset == 101);
        vm.Undo();
        vm.SetSelection(200, 200);
        vm.Seek(200);
        vm.PasteClip();
        pieces = vm.ContiguousRun(vm.EditorClip!).Select(c => c.Data).ToArray();
        Check("onda-pegar-una-muestra", pieces.Sum(c => c.Length) == length + 1
            && pieces.Any(c => c.Start == 200 && c.Offset == 100 && c.Length == 1));
        vm.Undo();

        vm.SetSelection(240, 242);
        vm.SilenceWaveSelection();
        pieces = vm.ContiguousRun(vm.EditorClip!).Select(c => c.Data).ToArray();
        Check("onda-silenciar-seleccion", pieces.Where(c => c.Muted).Sum(c => c.Length) == 2);
        vm.Undo();
        vm.SetSelection(245, 248);
        vm.ApplyEffects(new ClipData { GainDb = -6, Invert = true }, 0, 0);
        pieces = vm.ContiguousRun(vm.EditorClip!).Select(c => c.Data).ToArray();
        Check("onda-procesar-seleccion", pieces.Where(c => c.GainDb == -6 && c.Invert).Sum(c => c.Length) == 3);
        vm.Undo();

        vm.SetSelection(0, 512);
        vm.CopyClip();
        vm.SetSelection(1024, 1024);
        vm.Seek(1024);
        await vm.MixPasteWaveAsync();
        pieces = vm.ContiguousRun(vm.EditorClip!).Select(c => c.Data).ToArray();
        var mixed = pieces.SingleOrDefault(c => c.Start == 1024 && c.Length == 512);
        var actual = new float[1];
        if (mixed is not null)
        {
            using var reader = new WaveRegionReader(vm.ProjectPath!, pieces, 1, rate);
            reader.Read(1032, actual);
        }
        byte[] after = await File.ReadAllBytesAsync(sourcePath);
        Check("onda-pegar-mezcla-y-conservar-origen", mixed is not null && Math.Abs(actual[0] - 0.4f) < 0.0003
            && sourceBytes.AsSpan().SequenceEqual(after), actual[0]);

        window.Editor.Fit();
        window.Editor.SetWaveDisplay(2);
        await WaitForAnalysis(() => window.Editor.HasSpectrogram);
        Check("onda-espectrograma-dividido", window.Editor.HasSpectrogram);
        await Task.Delay(250);
        await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "23-espectrograma.png"));
        vm.Seek(4096);
        var spectrum = window.Editor.OpenSpectrum();
        await WaitForAnalysis(() => spectrum?.HasSpectrum == true);
        Check("onda-fft-flotante", spectrum?.HasSpectrum == true);
        if (spectrum is not null)
        {
            await Task.Delay(250);
            await WindowCapture.SavePngAsync(WindowNative.GetWindowHandle(spectrum), Path.Combine(folder, "24-fft.png"));
            spectrum.Close();
        }

        string project = vm.ProjectPath!;
        vm.SaveNow();
        await vm.LoadProjectAsync(project);
        var reopened = vm.Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Data.Id == mixed?.Id);
        if (reopened is not null) vm.ShowEditor(reopened);
        Check("onda-reabre-fragmentos-en-formato-5", reopened is not null && vm.Project.FormatVersion == 5
            && vm.ContiguousRun(reopened).Sum(c => c.Data.Length) == length);
    }

    private static async Task WaitForAnalysis(Func<bool> ready)
    {
        for (int i = 0; i < 100 && !ready(); i++) await Task.Delay(50);
    }
}
