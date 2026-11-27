using OndaStudio.App.ViewModels;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;

namespace OndaStudio.App.Services;

internal static partial class SelfTest
{
    /// <summary>Onda Studio 2.0, fase 1: vistas, pistas compactas, bloqueo, fundidos, ganancia, archivos y .onda.</summary>
    private static async Task V2Async(MainWindow window, string folder, CheckFn Check)
    {
        var vm = window.ViewModel;
        int rate = vm.Project.SampleRate;
        Task Capture(string name) => WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, name));
        vm.ClosePianoRoll();
        vm.InfoOpen = false;
        foreach (var t in vm.Tracks) { t.Armed = false; t.Solo = false; }

        Check("proyecto-onda", vm.ProjectPath!.EndsWith(ProjectStore.Extension), vm.ProjectPath);
        while (vm.Tracks.Count < 7) vm.AddTrack(1);
        vm.TrackTab = 1;
        var first = vm.Tracks[0];
        first.LowDb = 4;
        first.HighDb = -3;
        window.ZoomFit();
        await Task.Delay(500);
        await Capture("10-pistas-eq.png");
        Check("eq-de-pista", first.Mix.LowDb == 4 && first.Data.HighDb == -3 && vm.Tracks.All(t => t.ShowEq));
        vm.TrackTab = 0;
        first.LowDb = 0;
        first.HighDb = 0;

        // Fundidos y ganancia: un gesto = un paso de deshacer.
        var clip = first.Clips.Where(c => !c.IsMidi).OrderBy(c => c.Data.Start).First();
        string id = clip.Data.Id;
        double gain = clip.Data.GainDb;
        long fadeIn = ClipEdits.VisibleFade(clip.Data, true);
        vm.SelectClip(first, clip);
        Check("empieza-gesto", vm.BeginClipGesture(clip));
        for (int i = 1; i <= 5; i++)
        {
            ClipEdits.SetFade(clip.Data, true, rate / 20 * i);
            MainViewModel.SetGain(clip.Data, -i);
        }
        vm.CommitClipGesture("Fundido y ganancia");
        Check("gesto-aplicado", clip.Data.FadeIn == rate / 4 && clip.Data.GainDb == -5);
        vm.Undo();
        clip = vm.Tracks[0].Clips.First(c => c.Data.Id == id);
        Check("gesto-un-solo-deshacer", clip.Data.GainDb == gain && ClipEdits.VisibleFade(clip.Data, true) == fadeIn);
        vm.Redo();
        clip = vm.Tracks[0].Clips.First(c => c.Data.Id == id);
        vm.ChangeClip(clip, "Curva en S", c => c.FadeInCurve = FadeCurve.SCurve);
        Check("curva-de-fundido", clip.Data.FadeInCurve == FadeCurve.SCurve);

        // Bloqueo: nada cambia en una pista bloqueada.
        first = vm.Tracks[0];
        first.Locked = true;
        vm.SelectClip(first, first.Clips.First(c => c.Data.Id == id));
        long start = vm.SelectedClip!.Data.Start;
        int count = first.Clips.Count;
        vm.DeleteClip();
        vm.Nudge(1, MainViewModel.NudgeSize.Bar);
        vm.ToggleClipMute();
        first = vm.Tracks[0];
        var locked = first.Clips.First(c => c.Data.Id == id);
        first.Armed = true;
        Check("pista-bloqueada", first.Clips.Count == count && locked.Data.Start == start && !locked.Data.Muted && !first.Armed && !vm.BeginClipGesture(locked));
        first.Locked = false;

        // Vista de edición de onda.
        vm.SelectClip(first, locked);
        vm.ShowEditor();
        await Task.Delay(600);
        Check("vista-de-edicion", vm.IsEditorView && vm.EditorClip?.Data.Id == id);
        vm.SetSelection(locked.Data.Start + locked.Data.Length / 3, locked.Data.Start + locked.Data.Length * 2 / 3);
        await Task.Delay(300);
        await Capture("11-editor-de-onda.png");
        for (int i = 0; i < 14; i++) window.Editor.ZoomIn();
        await Task.Delay(400);
        await Capture("12-editor-muestras.png");
        window.Editor.Fit();
        long middle = locked.Data.Start + locked.Data.Length / 3;
        int before = vm.Tracks[0].Clips.Count;
        vm.ApplyFade(locked, fadeIn: true);
        var piece = vm.EditorClip;
        Check("fundido-en-la-seleccion", vm.IsEditorView && vm.Tracks[0].Clips.Count == before + 2 && piece is not null
            && piece.Data.Start == middle && piece.Data.FadeIn == piece.Data.Length && vm.ContiguousRun(piece).Count >= 3,
            new { antes = before, despues = vm.Tracks[0].Clips.Count });
        await Task.Delay(300);
        await Capture("13-fundido-en-seleccion.png");
        vm.Undo();
        Check("deshacer-fundido-en-seleccion", vm.Tracks[0].Clips.Count == before);
        vm.ShowMultitrack();
        vm.SetSelection(0, 0);
        await Task.Delay(300);
        Check("volver-a-multipista", !vm.IsEditorView && vm.Tracks.All(t => t.Mix.Mute == t.Data.Mute && t.Mix.Solo == t.Data.Solo));

        // Transporte: pausa conserva la posición; detener vuelve al punto de partida.
        vm.Seek(0);
        vm.Play();
        await WaitPosition(vm, rate / 2);
        vm.Pause();
        long paused = vm.CursorFrame;
        vm.Play();
        await Task.Delay(300);
        vm.Stop();
        Check("pausa-y-detener", paused >= rate / 2 && vm.CursorFrame == paused && !vm.IsPlaying, paused);

        // Panel lateral y archivos del proyecto.
        window.SidePanel.SelectTab(1);
        await Task.Delay(300);
        await Capture("14-panel-efectos.png");
        window.SidePanel.SelectTab(2);
        await Task.Delay(200);
        await Capture("15-panel-favoritos.png");
        window.SidePanel.SelectTab(0);
        await vm.AddMediaAsync(Path.Combine(folder, "notas.mid"));
        var entries = vm.MediaEntries();
        Check("archivos-del-proyecto", entries.Any(m => m.Kind == MediaKind.Audio) && entries.Any(m => m.Kind == MediaKind.Midi) && entries.All(m => File.Exists(m.FullPath)),
            entries.Select(m => new { m.Name, tipo = m.Kind.ToString() }).ToArray());
        var audio = entries.First(m => m.Kind == MediaKind.Audio);
        var target = vm.Tracks[^1];
        string targetId = target.Id;
        await vm.PlaceMediaAsync(audio, target, rate * 8);
        Check("colocar-desde-archivos", vm.Tracks.First(t => t.Id == targetId).Clips.Any(c => c.Data.Start == rate * 8));

        // Guardar como y abrir un proyecto de la versión anterior.
        vm.SaveNow();
        string original = vm.ProjectPath!;
        string copies = Path.Combine(folder, "copias");
        await vm.SaveAsAsync(copies, "copia");
        Check("guardar-como", vm.ProjectPath != original && File.Exists(vm.ProjectPath) && vm.Tracks.SelectMany(t => t.Clips).All(c => c.IsMidi || File.Exists(c.FullPath)), vm.ProjectPath);
        string legacy = Path.ChangeExtension(vm.ProjectPath!, ProjectStore.LegacyExtension);
        int tracks = vm.Tracks.Count;
        await vm.NewProjectAsync();
        string saved = Path.ChangeExtension(legacy, ProjectStore.Extension);
        File.Move(saved, legacy);
        await vm.LoadProjectAsync(legacy);
        Check("convertir-ondaproj", vm.ProjectPath == saved && File.Exists(saved) && File.Exists(legacy) && vm.Tracks.Count == tracks, vm.ProjectPath);

        await vm.LoadProjectAsync(original);
        var reloaded = vm.Tracks[0].Clips.FirstOrDefault(c => c.Data.Id == id);
        Check("persistencia-v2", reloaded is not null && reloaded.Data.FadeInCurve == FadeCurve.SCurve && reloaded.Data.GainDb == -5 && vm.Project.FormatVersion == 4);
        window.ZoomFit();
    }
}
