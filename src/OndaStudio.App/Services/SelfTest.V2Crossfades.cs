using OndaStudio.Core.Project;

namespace OndaStudio.App.Services;

internal static partial class SelfTest
{
    private static async Task V2CrossfadesAsync(MainWindow window, string folder, CheckFn Check)
    {
        var vm = window.ViewModel;
        var source = vm.Tracks.Where(t => t.IsAudio && !t.Locked)
            .SelectMany(t => t.Clips.Select(c => (Track: t, Clip: c)))
            .MaxBy(p => p.Clip.Data.Length);
        vm.SelectClip(source.Track, source.Clip);
        vm.CopyClip();
        vm.AddTrack(source.Track.Channels);
        string trackId = vm.SelectedTrack!.Id;
        vm.Seek(0);
        vm.PasteClip();
        vm.Seek(source.Clip.Data.Length / 2);
        vm.PasteClip();
        CrossfadeSpan Find() => Crossfades.Find(vm.Tracks.First(t => t.Id == trackId).Data).Single();

        var initial = Find();
        Check("crossfade-automatico-al-pegar", initial.Enabled && initial.Overlap == (source.Clip.Data.Length + 1) / 2);
        vm.SetCrossfade(trackId, initial, true, FadeCurve.SCurve, initial.Overlap / 2);
        var edited = Find();
        Check("crossfade-curva-y-duracion", edited.Curve == FadeCurve.SCurve && edited.Length == initial.Overlap / 2);
        vm.SetCrossfade(trackId, edited, false, edited.Curve, edited.Length);
        Check("crossfade-desactivado", !Find().Enabled);
        vm.Undo();
        Check("crossfade-deshacer", Find().Enabled && Find().Length == edited.Length);
        vm.SaveNow();
        await vm.LoadProjectAsync(vm.ProjectPath!);
        Check("crossfade-persiste-formato-5", vm.Project.FormatVersion == 5 && Find().Settings == edited.Settings);
        window.ScrollTracks(true);
        window.ZoomFit();
        await Task.Delay(500);
        await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "22-crossfades.png"));
    }
}
