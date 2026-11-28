using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OndaStudio.Audio.Files;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;
using Windows.Graphics;
using WinRT.Interop;

namespace OndaStudio.App.Services;

internal static partial class SelfTest
{
    private static async Task V2DeliveryAsync(MainWindow window, string folder, CheckFn Check)
    {
        var vm = window.ViewModel;
        await vm.NewProjectAsync();
        vm.ShowMultitrack();
        int rate = vm.Project.SampleRate;
        string movie = Path.Combine(folder, "Video de referencia.mkv");
        await CreateVideoFixtureAsync(movie);
        await vm.AddMediaAsync(movie);
        var entry = vm.MediaEntries().Single(item => item.FullPath == movie);
        await vm.PlaceMediaAsync(entry, at: rate / 2);
        var reference = vm.Project.Video ?? throw new InvalidOperationException("No se colocó el video de referencia.");
        var viewer = window.ShowReferenceVideo() ?? throw new InvalidOperationException("No se abrió el visor de video.");
        if (viewer.AppWindow.Presenter is OverlappedPresenter videoPresenter) videoPresenter.IsAlwaysOnTop = true;
        await WaitForAnalysis(() => viewer.IsReady);
        var proxy = await vm.Files.InspectAsync(ProjectStore.Resolve(vm.ProjectPath!, reference.File));
        Check("video-pista-silenciosa", entry.Kind == MediaKind.Video && viewer.IsReady && proxy.HasVideo && proxy.Audio is null
            && reference.Start == rate / 2 && vm.TimelineEnd == reference.End(rate) && !vm.CanExport);

        vm.Seek(reference.Start + rate);
        await WaitForAnalysis(() => viewer.RefreshedStills > 0 && Math.Abs(viewer.PlayerPosition.TotalSeconds - 1) < 0.12);
        Check("video-sigue-el-cursor", !viewer.PlayerRunning && viewer.RefreshedStills > 0
            && Math.Abs(viewer.PlayerPosition.TotalSeconds - 1) < 0.12,
            viewer.PlayerPosition.TotalSeconds);

        long loopEnd = reference.Start + rate * 5 / 4;
        vm.SetSelection(reference.Start + rate / 2, loopEnd);
        vm.LoopEnabled = true;
        vm.Seek(loopEnd - rate / 5);
        vm.PlayStop();
        double RelativeAudio() => (vm.Engine.AudiblePosition - reference.Start) / (double)rate;
        await WaitForAnalysis(() => viewer.PlayerRunning && RelativeAudio() >= 0.5 && RelativeAudio() < 0.95
            && Math.Abs(viewer.PlayerPosition.TotalSeconds - RelativeAudio()) < 0.18);
        double at = RelativeAudio();
        Check("video-resincroniza-en-bucle", vm.IsPlaying && viewer.PlayerRunning && at >= 0.49 && at < 1.25
            && Math.Abs(viewer.PlayerPosition.TotalSeconds - at) < 0.19, new { audio = at, video = viewer.PlayerPosition.TotalSeconds });
        vm.StopPlayback();
        vm.LoopEnabled = false;
        vm.SetSelection(0, 0);
        vm.Seek(reference.Start + rate);
        await Task.Delay(350);
        await WindowCapture.SavePngAsync(WindowNative.GetWindowHandle(viewer), Path.Combine(folder, "27-video-referencia.png"));
        viewer.Close();

        vm.MoveReferenceVideo(rate);
        bool moved = vm.Project.Video?.Start == rate;
        vm.Undo();
        string project = vm.ProjectPath!;
        await vm.LoadProjectAsync(project);
        Check("video-guarda-su-posicion-y-se-deshace", moved && vm.Project.Video == reference);

        string wave = Path.Combine(folder, "Tono de medición.wav");
        var tone = new float[rate * 4];
        for (int i = 0; i < tone.Length; i++) tone[i] = (float)(0.1 * Math.Sin(2 * Math.PI * 1000 * i / rate));
        using (var writer = new WavWriter(wave, rate, 1, SampleFormat.Float32)) writer.Write(tone);
        await vm.ImportAudioAsync(wave, vm.Tracks[0], 0);
        vm.Engine.ResetLoudness();
        vm.MetronomeOn = true;
        vm.Seek(0);
        vm.PlayStop();
        await WaitForAnalysis(() => double.IsFinite(vm.Engine.ReadLoudness().ShortTermLufs));
        vm.StopPlayback();
        var meter = vm.Engine.ReadLoudness();
        Check("master-lufs-y-pico-real-sin-metronomo", double.IsFinite(meter.IntegratedLufs)
            && Math.Abs(meter.IntegratedLufs + 23) < 0.15 && Math.Abs(meter.TruePeakDb + 23) < 0.20,
            new { lufs = double.IsFinite(meter.IntegratedLufs) ? (double?)meter.IntegratedLufs : null,
                dbtp = double.IsFinite(meter.TruePeakDb) ? (double?)meter.TruePeakDb : null });
        await Task.Delay(200);
        if (window.AppWindow.Presenter is OverlappedPresenter mainPresenter)
        {
            mainPresenter.IsAlwaysOnTop = true;
            try { await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "28-video-y-medidores.png")); }
            finally { mainPresenter.IsAlwaysOnTop = false; }
        }
        vm.Engine.ResetLoudness();
        Check("master-medicion-reiniciable", double.IsNegativeInfinity(vm.Engine.ReadLoudness().IntegratedLufs)
            && double.IsNegativeInfinity(vm.Engine.ReadLoudness().TruePeakDb));

        string bad = Path.Combine(folder, "archivo-invalido.opus");
        await File.WriteAllTextAsync(bad, "No es audio");
        string batchFolder = Path.Combine(folder, "Lote");
        Directory.CreateDirectory(batchFolder);
        var batch = window.OpenBatch();
        if (batch.AppWindow.Presenter is OverlappedPresenter batchPresenter) batchPresenter.IsAlwaysOnTop = true;
        batch.AddSources([bad, wave]);
        batch.SetDestination(batchFolder);
        await Task.Delay(200);
        var controls = RackControls((DependencyObject)batch.Content);
        controls.OfType<CheckBox>().Single(box => box.Content as string == "Normalizar sonoridad").IsChecked = true;
        var result = await batch.RunAsync();
        var good = result?.LastOrDefault();
        Check("lote-continua-despues-de-un-error", result?.Count == 2 && result[0].Error is not null
            && good?.Output is { } output && File.Exists(output) && Math.Abs(AudioFiles.MeasureFile(output).IntegratedLufs + 23) < 0.12);
        await Task.Delay(200);
        uint dpi = MainWindow.GetDpiForWindow(WindowNative.GetWindowHandle(batch));
        batch.AppWindow.Resize(new SizeInt32((int)(520 * dpi / 96), (int)(480 * dpi / 96)));
        await Task.Delay(220);
        await WindowCapture.SavePngAsync(WindowNative.GetWindowHandle(batch), Path.Combine(folder, "29-lote.png"));
        batch.Close();
    }

    private static async Task CreateVideoFixtureAsync(string path)
    {
        var command = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        foreach (string argument in new[] { "-nostdin", "-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=24:d=4",
                     "-f", "lavfi", "-i", "sine=frequency=600:duration=4", "-shortest", "-c:v", "libx264", "-c:a", "aac", path })
            command.ArgumentList.Add(argument);
        using var process = Process.Start(command)!;
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException(await error);
    }
}
