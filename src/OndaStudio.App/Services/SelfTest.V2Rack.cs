using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;
using Windows.Graphics;
using WinRT.Interop;

namespace OndaStudio.App.Services;

internal static partial class SelfTest
{
    private static async Task V2RackAsync(MainWindow window, string folder, CheckFn Check)
    {
        var vm = window.ViewModel;
        await vm.NewProjectAsync();
        vm.ShowMultitrack();
        vm.MetronomeOn = false;
        vm.SetSelection(0, 0);
        await vm.ImportAudioAsync(Path.Combine(folder, "editor-onda-tono.wav"), vm.Tracks[0], 0);
        var clip = vm.SelectedClip ?? throw new InvalidOperationException("El rack requiere un clip de prueba.");
        var source = vm.TrackOf(clip)!;
        var bus = vm.AddBus(TrackKind.Bus)!;
        vm.SetOutput(source, bus.Id);

        var rack = window.OpenTrackRack(bus);
        if (rack.AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsAlwaysOnTop = true;
        rack.Add(RackKind.ParametricEq);
        await Task.Delay(400);
        var elements = RackControls((DependencyObject)rack.Content).ToArray();
        var frequency = elements.OfType<NumberBox>().Single(c => c.Header as string == "Frecuencia (Hz)");
        var gain = elements.OfType<NumberBox>().Single(c => c.Header as string == "Ganancia (dB)");
        frequency.Value = 1500;
        gain.Value = 9;
        var listen = elements.OfType<Button>().Single(b => b.Content as string == "Preescuchar en bucle");
        InvokeRackButton(listen);
        await WaitForAnalysis(() => rack.HasLiveSpectrum && bus.Mix.Rack is { InputPeak: > 0.05f, OutputPeak: > 0.23f });
        Check("rack-bus-ecualiza-en-vivo", vm.IsPlaying && vm.LoopEnabled && rack.HasLiveSpectrum
            && bus.Mix.Rack is { InputPeak: > 0.05f, OutputPeak: > 0.23f });
        var handle = WindowNative.GetWindowHandle(rack);
        await WindowCapture.SavePngAsync(handle, Path.Combine(folder, "25-rack-grafico.png"));

        var mode = elements.OfType<ComboBox>().Single(c => c.Items.Contains("Vista numérica rápida"));
        mode.SelectedIndex = 1;
        uint dpi = MainWindow.GetDpiForWindow(handle);
        rack.AppWindow.Resize(new SizeInt32((int)(552 * dpi / 96), (int)(445 * dpi / 96)));
        await Task.Delay(250);
        Check("rack-vista-numerica-sincronizada", gain.Value == 9 && frequency.Value == 1500 && vm.IsPlaying,
            new { dpi, ancho = rack.AppWindow.Size.Width, alto = rack.AppWindow.Size.Height });
        await WindowCapture.SavePngAsync(handle, Path.Combine(folder, "26-rack-numerico-angosto.png"));

        var bypass = elements.OfType<ToggleSwitch>().Single(c => c.OnContent as string == "Rack en bypass");
        bypass.IsOn = true;
        await WaitForAnalysis(() => bus.Mix.Rack is { InputPeak: > 0.05f } meter && meter.InputPeak == meter.OutputPeak);
        Check("rack-bypass-en-vivo", vm.IsPlaying && bus.Mix.Rack is { InputPeak: > 0.05f } bypassed && bypassed.InputPeak == bypassed.OutputPeak);
        bypass.IsOn = false;
        var favoriteName = elements.OfType<TextBox>().Single(t => t.PlaceholderText == "Nombre de la cadena");
        favoriteName.Text = "Voz de prueba";
        InvokeRackButton(elements.OfType<Button>().Single(b => b.Content as string == "Guardar en Favoritos"));
        Check("rack-cadena-en-favoritos", vm.RackFavorites.Any(f => f.Name == "Voz de prueba" && f.Rack.Effects[0].Values[1] == 9));
        rack.Close();
        Check("rack-restaura-transporte-tras-preescucha", !vm.IsPlaying && !vm.LoopEnabled && !vm.HasSelection);

        string voiceId = clip.Data.Id, busId = bus.Id, original = clip.FullPath;
        byte[] before = await File.ReadAllBytesAsync(original);
        string project = vm.ProjectPath!;
        vm.SaveNow();
        await vm.LoadProjectAsync(project);
        var reopenedBus = vm.Tracks.Single(t => t.Id == busId);
        Check("rack-cadena-reabre-con-el-proyecto", reopenedBus.Data.Rack is { Bypassed: false, Effects.Length: 1 } stored
            && stored.Effects[0].Values[0] == 1500 && stored.Effects[0].Values[1] == 9);

        var reopenedClip = vm.Tracks.SelectMany(t => t.Clips).Single(c => c.Data.Id == voiceId);
        vm.ShowEditor(reopenedClip);
        vm.SetSelection(256, 4096);
        var selection = window.OpenSelectionRack() ?? throw new InvalidOperationException("No se abrió el rack de selección.");
        selection.Add(RackKind.TimeStretch);
        bool keepsDraft = ReferenceEquals(selection, window.OpenSelectionRack());
        await Task.Delay(300);
        var selectionControls = RackControls((DependencyObject)selection.Content).ToArray();
        selectionControls.OfType<NumberBox>().Single(c => c.Header as string == "Duración (%)").Value = 150;
        InvokeRackButton(selectionControls.OfType<Button>().Single(b => b.Content as string == "Aplicar a la selección"));
        await WaitForAnalysis(() => vm.SelectedClip?.Data.Name?.EndsWith(" · Rack", StringComparison.Ordinal) == true);
        byte[] after = await File.ReadAllBytesAsync(original);
        Check("rack-procesa-seleccion-y-conserva-origen", keepsDraft && vm.SelectedClip is { Data.Start: 256, Data.Length: 5760 }
            && vm.SelectionEnd == 6016 && before.AsSpan().SequenceEqual(after));
        vm.Undo();
        Check("rack-procesamiento-se-deshace", vm.Tracks.SelectMany(t => t.Clips).Any(c => c.Data.Id == voiceId && c.FullPath == original));
    }

    private static IEnumerable<DependencyObject> RackControls(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in RackControls(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static void InvokeRackButton(Button button)
    {
        if (new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
            throw new InvalidOperationException("El botón del rack no expone su acción.");
        invoke.Invoke();
    }
}
