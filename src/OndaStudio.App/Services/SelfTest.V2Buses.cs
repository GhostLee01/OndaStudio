using OndaStudio.App.ViewModels;
using OndaStudio.Audio;
using OndaStudio.Audio.Files;
using OndaStudio.Core.Project;

namespace OndaStudio.App.Services;

internal static partial class SelfTest
{
    /// <summary>Onda Studio 2.0, fase 2, bloque 2: buses, grupos, «Out», envíos pre/post, ciclos bloqueados y exportación.</summary>
    private static async Task V2BusesAsync(MainWindow window, string folder, CheckFn Check)
    {
        var vm = window.ViewModel;
        int rate = vm.Project.SampleRate;
        Task Capture(string name) => WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, name));
        vm.InfoOpen = false;
        if (vm.IsPlaying) vm.StopPlayback();
        foreach (var t in vm.Tracks)
        {
            t.Armed = false;
            t.Solo = false;
            t.Mute = false;
        }
        vm.UseSimulatedInput(SimulatedInput.Tone); // nunca en lazo: sería un acople
        TrackViewModel Find(string id) => vm.Tracks.First(t => t.Id == id);

        // Pico de una pista o bus durante un rato. El medidor se vacía en cada lectura y la interfaz también lo lee
        // en cada fotograma: se lee a menudo y se guarda el máximo (una sola lectura al final podía dar 0).
        async Task<float> Peak(TrackViewModel track, int ms = 1500)
        {
            var peaks = new float[2];
            await Task.Delay(150); // lo que quedó del estado anterior
            track.Mix.Meter.Read(peaks);
            // 1,5 s: el tono simulado tiene un pulso cada 1,33 s, así cada medida incluye uno.
            float max = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < ms)
            {
                await Task.Delay(5);
                track.Mix.Meter.Read(peaks);
                max = Math.Max(max, Math.Max(peaks[0], peaks[1]));
            }
            return max;
        }

        // La entrada monitoreada pasa por el grafo igual que los clips: sirve para oír el ruteo sin reproducir.
        var source = vm.Tracks.First(t => t.IsAudio);
        string sourceId = source.Id;
        vm.SelectedTrack = source;
        source.Monitoring = true;

        var bus = vm.AddBus(TrackKind.Bus)!;
        string busId = bus.Id;
        bus.Armed = true;
        bus.Monitoring = true;
        Check("bus-creado", bus.IsBus && bus.Data.Channels == 2 && !bus.Armed && !bus.Monitoring && vm.Project.FormatVersion == ProjectStore.CurrentVersion
            && source.OutputOptions.Contains(bus.Name), new { bus.Name, opciones = source.OutputOptions.ToArray() });

        // «Out» desde la cabecera: la pista suena por el bus.
        source.OutputIndex = source.OutputOptions.IndexOf(bus.Name);
        float throughBus = await Peak(bus);
        Check("ruteo-out-a-bus", source.Data.Output == busId && throughBus > 0.05f, new { source.Data.Output, throughBus });
        bus.Mute = true;
        await Task.Delay(200);
        vm.ResetLastMasterPeak();
        await Task.Delay(600);
        Check("bus-mute-silencia-lo-que-recibe", vm.LastMasterPeak < 1e-4f, vm.LastMasterPeak);
        bus.Mute = false;

        // Sin ciclos: bus → bus 2 deja fuera a «bus» de las salidas de «bus 2», y el modelo lo rechaza igual.
        var bus2 = vm.AddBus(TrackKind.Bus)!;
        string bus2Id = bus2.Id;
        bus = Find(busId);
        bus.OutputIndex = bus.OutputOptions.IndexOf(bus2.Name);
        bool rejected = !vm.SetOutput(bus2, busId) && !vm.SetSend(bus2, busId, true);
        Check("ciclo-bloqueado", bus.Data.Output == bus2Id && rejected && !bus2.OutputOptions.Contains(bus.Name) && !bus2.SendOptions.Any(n => n.EndsWith(bus.Name))
            && bus2.Data.Output is null, new { salidas = bus2.OutputOptions.ToArray(), envios = bus2.SendOptions.ToArray() });

        // Envíos: post-fader sigue al volumen de la pista; pre-fader no.
        vm.SetOutput(source, null);
        source.ShowSendTo(bus2Id);
        source.SendEnabled = true;
        source.VolumeDb = -60;
        float post = await Peak(bus2);
        Check("envio-post-sigue-al-fader", source.Data.Sends.Any(s => s.Target == bus2Id && !s.PreFader) && post < 1e-4f, post);
        source.SendPreFader = true;
        float pre = await Peak(bus2);
        Check("envio-pre-ignora-el-fader", source.Data.Sends.Single(s => s.Target == bus2Id).PreFader && pre > 0.05f, pre);
        vm.SetSendLevel(source, bus2Id, -12);
        float lower = await Peak(bus2);
        Check("nivel-de-envio-en-vivo", lower > 0 && lower < pre * 0.45f, new { pre, lower });
        source.VolumeDb = 0;

        // Grupo con la pista seleccionada.
        vm.SelectedTrack = source;
        var group = vm.AddBus(TrackKind.Group)!;
        string groupId = group.Id;
        Check("grupo-con-la-pista-seleccionada", source.Data.Output == groupId && group.IsGroup && group.RoutingInfo.Contains("1 pista"), group.RoutingInfo);

        vm.SelectedTrack = source;
        vm.TrackTab = 2;
        window.ZoomFit();
        await Task.Delay(500);
        await Capture("18-buses-envios.png");
        vm.TrackTab = 0;
        await Task.Delay(300);
        await Capture("19-buses-out.png");
        window.ScrollTracks(true);
        await Task.Delay(400);
        await Capture("20-buses-cabeceras.png");
        window.ScrollTracks(false);

        // Eliminar un bus desconecta lo que le llegaba; deshacer lo recupera todo.
        vm.DeleteTrack(Find(bus2Id));
        Check("eliminar-bus-desconecta", Find(sourceId).Data.Sends.Count == 0 && Find(busId).Data.Output is null);
        vm.Undo();
        Check("deshacer-recupera-el-ruteo", Find(sourceId).Data.Sends.Any(s => s.Target == bus2Id && s.PreFader) && Find(busId).Data.Output == bus2Id
            && Find(sourceId).Data.Output == groupId);

        // La exportación sigue el mismo ruteo: con el grupo en solo suena lo que entra a él; si se silencia, nada.
        var clipped = vm.Tracks.First(t => t.IsAudio && t.Clips.Any(c => !c.Data.Muted));
        long end = Math.Max(rate, clipped.Clips.Max(c => c.Data.End));
        vm.SetOutput(clipped, groupId);
        Find(groupId).Solo = true;
        string exportA = Path.Combine(folder, "buses-grupo.wav"), exportB = Path.Combine(folder, "buses-grupo-mute.wav");
        double soloPeak = await Task.Run(() => AudioFiles.RenderMix(vm.Project, vm.ProjectPath!, exportA, 0, end));
        Find(groupId).Mute = true;
        double mutedPeak = await Task.Run(() => AudioFiles.RenderMix(vm.Project, vm.ProjectPath!, exportB, 0, end));
        Check("exportacion-sigue-el-ruteo", soloPeak > 0.01 && mutedPeak == 0, new { soloPeak, mutedPeak });
        Find(groupId).Mute = false;
        Find(groupId).Solo = false;

        // Persistencia (formato 5).
        vm.SaveNow();
        await vm.LoadProjectAsync(vm.ProjectPath!);
        Check("persistencia-v5", vm.Project.FormatVersion == 5 && Find(busId).Data.Output == bus2Id && Find(sourceId).Data.Output == groupId
            && Find(sourceId).Data.Sends.Single().Target == bus2Id && Find(clipped.Id).Data.Output == groupId && Find(groupId).IsGroup);
        await Task.Delay(300);
    }
}
