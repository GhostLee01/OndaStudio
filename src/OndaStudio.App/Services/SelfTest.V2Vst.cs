using Microsoft.UI.Windowing;
using System.Runtime.InteropServices;
using OndaStudio.Audio.Files;
using OndaStudio.Audio.Vst3;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;
using Windows.Graphics;
using WinRT.Interop;

namespace OndaStudio.App.Services;

internal static partial class SelfTest
{
    private static async Task V2VstAsync(MainWindow window, string folder, CheckFn Check)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        Check("vst3-ejecutable-x64-incluido", VstHost.Available);
        string? fixture = Environment.GetEnvironmentVariable("ONDA_VST_TEST_PLUGIN");
        if (string.IsNullOrWhiteSpace(fixture)) return;
        var vm = window.ViewModel;
        await vm.NewProjectAsync();
        vm.ShowMultitrack();
        vm.MetronomeOn = false;
        string wave = Path.Combine(folder, "Tono de medición.wav");
        await vm.ImportAudioAsync(wave, vm.Tracks[0], 0);
        var track = vm.Tracks[0];
        var found = await vm.ScanVstAsync([fixture], new Progress<string>(), default);
        var plugin = found.Single().Plugin ?? throw new InvalidOperationException(found.Single().Error);
        var rack = window.OpenTrackRack(track);
        rack.AddVst(plugin);
        var slot = track.Data.Rack?.Effects.Single().Vst ?? throw new InvalidOperationException("No se colocó el VST3.");
        var live = vm.LiveVst(track, slot) ?? throw new InvalidOperationException("No se inició el VST3.");
        await live.Initialization.WaitAsync(TimeSpan.FromSeconds(15));
        Check("vst3-entra-en-el-rack", live.IsReady, live.Error);
        vm.SetSelection(0, vm.Project.SampleRate);
        vm.LoopEnabled = true;
        vm.Seek(0);
        vm.PlayStop();
        await WaitForAnalysis(() => live.HasProcessedAudio);
        Check("vst3-devuelve-audio-al-rack", vm.IsPlaying && live.HasProcessedAudio && track.Mix.Rack?.OutputPeak > 0.01);
        vm.StopPlayback();
        vm.LoopEnabled = false;
        vm.SetSelection(0, 0);

        var rackHandle = WindowNative.GetWindowHandle(rack);
        uint dpi = MainWindow.GetDpiForWindow(rackHandle);
        if (rack.AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsAlwaysOnTop = true;
        rack.AppWindow.Resize(new SizeInt32((int)(560 * dpi / 96), (int)(460 * dpi / 96)));
        await Task.Delay(250);
        await WindowCapture.SavePngAsync(rackHandle, Path.Combine(folder, "31-rack-vst3.png"));
        if (rack.AppWindow.Presenter is OverlappedPresenter resized) resized.IsAlwaysOnTop = false;

        var editor = await live.CommandAsync(new("editor", Value: 1));
        Check("vst3-abre-su-editor-nativo", live.HasEditor && editor.EditorHandle != 0);
        await Task.Delay(300);
        if (editor.EditorHandle != 0)
            await WindowCapture.SavePngAsync(new IntPtr(editor.EditorHandle), Path.Combine(folder, "30-editor-vst3.png"));
        bool captured = await vm.CaptureVstStateAsync(track, slot);
        vm.SaveNow();
        string path = vm.ProjectPath!;
        byte[]? stored = ProjectStore.Load(path).Tracks[0].Rack?.Effects[0].Vst?.State;
        Check("vst3-estado-en-proyecto", captured && stored is { Length: > 0 });
        rack.Close();
        await vm.NewProjectAsync();
        await vm.LoadProjectAsync(path);
        var reopened = vm.Tracks[0];
        var restored = reopened.Data.Rack!.Effects[0].Vst!;
        var second = vm.LiveVst(reopened, restored)!;
        await second.Initialization.WaitAsync(TimeSpan.FromSeconds(15));
        Check("vst3-estado-restaurado", second.IsReady && restored.State.AsSpan().SequenceEqual(stored), second.Error);

        string mix = Path.Combine(folder, "mezcla-vst3.wav");
        int rate = vm.Project.SampleRate;
        await vm.ExportAsync(mix, selectionOnly: false, new ExportOptions(ExportFormat.Wav, rate, Bits: 32));
        var rendered = File.Exists(mix) ? WavFile.ReadInfo(mix) : null;
        Check("vst3-exporta-mezcla-con-el-efecto", rendered is { Channels: 2, FormatTag: 3 } && rendered.SampleRate == rate
            && rendered.Frames == vm.ProjectEnd && AudioFiles.MeasureFile(mix).TruePeakDb > -40, vm.StatusText);
        await vm.NewProjectAsync();
    }
}
