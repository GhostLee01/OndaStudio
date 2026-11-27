using OndaStudio.App.ViewModels;
using OndaStudio.Audio;

namespace OndaStudio.App.Services;

internal static partial class SelfTest
{
    /// <summary>Onda Studio 2.0, fase 2: monitoreo de entrada, latencia en la barra de estado y panel de audio.</summary>
    private static async Task V2Phase2Async(MainWindow window, string folder, CheckFn Check)
    {
        var vm = window.ViewModel;
        Task Capture(string name) => WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, name));
        vm.InfoOpen = false;
        if (vm.IsPlaying) vm.StopPlayback();
        foreach (var t in vm.Tracks)
        {
            t.Armed = false;
            t.Solo = false;
            t.Mute = false;
        }
        // Nunca en lazo: monitorear lo que sale por el altavoz simulado sería un acople.
        vm.UseSimulatedInput(SimulatedInput.Tone);
        await Task.Delay(300);
        Check("entrada-cerrada-sin-uso", !vm.Engine.InputEnabled, vm.Engine.InputDescription);

        var track = vm.Tracks.First(t => t.IsAudio);
        vm.SelectedTrack = track;
        track.Monitoring = true;
        Check("monitoreo-abre-la-entrada", vm.Engine.InputEnabled && vm.IsMonitoring, vm.Engine.InputDescription);
        vm.ResetLastMasterPeak();
        await Task.Delay(900);
        Check("monitoreo-suena-parado", vm.LastMasterPeak > 0.05f, vm.LastMasterPeak);
        Check("latencia-en-barra-de-estado", vm.LatencyStatus.StartsWith("Monitoreo", StringComparison.Ordinal) && vm.Engine.MonitorLatencyMs > 0,
            new { vm.LatencyStatus, vm.LatencyStatusDetail });
        await Capture("16-monitoreo.png");

        track.Mute = true;
        await Task.Delay(200);
        vm.ResetLastMasterPeak();
        await Task.Delay(600);
        Check("monitoreo-respeta-mute", vm.LastMasterPeak < 1e-4f, vm.LastMasterPeak);
        track.Mute = false;

        // Deshacer reconstruye las pistas: el monitoreo debe seguir encendido.
        vm.AddTrack(1);
        vm.Undo();
        track = vm.Tracks.First(t => t.Id == track.Id);
        Check("monitoreo-sobrevive-a-deshacer", track.Monitoring && track.Mix.Monitor && vm.Engine.InputEnabled);

        // No se guarda: al volver a abrir, el micrófono no suena de golpe.
        vm.SaveNow();
        await vm.LoadProjectAsync(vm.ProjectPath!);
        Check("monitoreo-no-se-guarda", vm.Tracks.All(t => !t.Monitoring) && !vm.Engine.InputEnabled);
        await Task.Delay(700);
        Check("latencia-sin-monitoreo", vm.LatencyStatus.StartsWith("Salida", StringComparison.Ordinal), vm.LatencyStatus);

        // El panel de audio muestra los ajustes (sistema, dispositivos, búfer, grabación y MIDI).
        window.ShowAudioSettings();
        await Task.Delay(600);
        await Capture("17-panel-audio.png");
        window.HideAudioSettings();
        Check("buffer-automatico-disponible", MainViewModel.Buffers[0] == 0 && vm.BufferNames[0].StartsWith("Automático", StringComparison.Ordinal));
    }
}
