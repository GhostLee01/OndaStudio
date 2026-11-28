using OndaStudio.Core.Project;

namespace OndaStudio.App.ViewModels;

public sealed partial class MainViewModel
{
    internal void ShowAutomationHint() =>
        StatusText = "Clic para añadir un nodo · arrastra para moverlo · clic derecho para editar el valor o salir";

    internal void SetAutomation(string trackId, string? clipId, AutomationParameter parameter, IEnumerable<AutomationPoint> points)
    {
        var track = Tracks.FirstOrDefault(t => t.Id == trackId);
        if (track is null || track.Locked) return;
        var clip = clipId is null ? null : track.Clips.FirstOrDefault(c => c.Data.Id == clipId);
        if (clipId is not null && clip is not { IsMidi: false }) return;
        var before = clip is null ? track.Data.Automation : clip.Data.Automation;
        var after = (before ?? new AutomationData()).WithPoints(parameter, points, clip is not null);
        var previousPoints = before?.Points(parameter) ?? [];
        if (previousPoints.AsSpan().SequenceEqual(after?.Points(parameter) ?? [])) return;
        Edit(clip is null ? "Automatización de pista" : "Automatización de clip", () =>
        {
            if (clip is null) track.Data.Automation = after;
            else clip.Data.Automation = after;
        }, clipId);
    }
}
