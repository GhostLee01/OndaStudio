using OndaStudio.Core.Project;

namespace OndaStudio.App.ViewModels;

public sealed partial class MainViewModel
{
    internal void SetCrossfade(string trackId, CrossfadeSpan selected, bool enabled, FadeCurve curve, long? duration)
    {
        if (!CanEdit || Tracks.FirstOrDefault(t => t.Id == trackId) is not { Locked: false } track) return;
        var pair = Crossfades.Pair(selected.Outgoing, selected.Incoming);
        foreach (var span in Crossfades.Find(track.Data))
        {
            if (Crossfades.Pair(span.Outgoing, span.Incoming) != pair) continue;
            var settings = new CrossfadeData(pair.A, pair.B)
            {
                Enabled = enabled,
                Curve = curve,
                Duration = duration is { } frames ? Math.Clamp(frames, 1, span.Overlap) : null,
            };
            if (settings == span.Settings) return;
            Edit(enabled ? "Editar fundido cruzado" : "Desactivar fundido cruzado", () =>
            {
                var fades = track.Data.Crossfades ??= [];
                fades.RemoveAll(fade => Crossfades.Pair(fade.ClipA, fade.ClipB) == pair);
                fades.Add(settings);
            });
            return;
        }
    }
}
