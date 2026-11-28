using OndaStudio.Core.Project;

namespace OndaStudio.App.Services;

internal static partial class SelfTest
{
    private static async Task V2AutomationAsync(MainWindow window, string folder, CheckFn Check)
    {
        var vm = window.ViewModel;
        var track = vm.Tracks.First(t => t.IsAudio && !t.Locked && t.Clips.Count > 0);
        var clip = track.Clips[0];
        string trackId = track.Id, clipId = clip.Data.Id;
        var pan = new AutomationPoint[] { new(clip.Data.Offset, -0.8), new(clip.Data.Offset + clip.Data.Length / 2, 0.8) };
        var volume = new AutomationPoint[] { new(clip.Data.Start, -10), new(clip.Data.End, -1) };
        ClipData Clip() => vm.Tracks.First(t => t.Id == trackId).Clips.First(c => c.Data.Id == clipId).Data;
        TrackData Track() => vm.Tracks.First(t => t.Id == trackId).Data;

        vm.SetAutomation(trackId, null, AutomationParameter.Volume, volume);
        vm.SetAutomation(trackId, clipId, AutomationParameter.Pan, pan);
        Check("automatizacion-pista-y-clip", Track().Automation?.Volume?.SequenceEqual(volume) == true
            && Clip().Automation?.Pan?.SequenceEqual(pan) == true);
        vm.Undo();
        Check("automatizacion-deshacer", Clip().Automation is null && Track().Automation?.Volume?.SequenceEqual(volume) == true);
        vm.Redo();
        Check("automatizacion-rehacer", Clip().Automation?.Pan?.SequenceEqual(pan) == true);

        var current = vm.Tracks.First(t => t.Id == trackId);
        var currentClip = current.Clips.First(c => c.Data.Id == clipId);
        window.ShowAutomation(current, currentClip, AutomationParameter.Pan);
        window.ZoomFit();
        await Task.Delay(500);
        await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "21-automatizacion.png"));
        vm.SaveNow();
        await vm.LoadProjectAsync(vm.ProjectPath!);
        Check("automatizacion-persiste-formato-5", vm.Project.FormatVersion == 5
            && Track().Automation?.Volume?.SequenceEqual(volume) == true && Clip().Automation?.Pan?.SequenceEqual(pan) == true);
    }
}
