using OndaStudio.App.Controls;
using OndaStudio.App.ViewModels;
using OndaStudio.Core.Audio;

namespace OndaStudio.App;

public sealed partial class MainWindow
{
    private RackWindow? _rackWindow;

    internal RackWindow OpenTrackRack(TrackViewModel track) => OpenRack(track, null);

    internal RackWindow? OpenSelectionRack()
    {
        if (ViewModel.CaptureRackSelection() is not { } selection
            || ViewModel.FindRackTrack(selection.ProjectPath, selection.TrackId) is not { } track)
        {
            ViewModel.StatusMessage("Selecciona el tramo de un clip de audio para abrir su rack.");
            return null;
        }
        return OpenRack(track, selection);
    }

    private RackWindow OpenRack(TrackViewModel track, RackSelection? selection)
    {
        if (_rackWindow is { } current && current.Shows(ViewModel.ProjectPath, track.Id, selection))
        {
            current.Activate();
            return current;
        }
        _rackWindow?.Close();
        var rack = new RackWindow(ViewModel, track, selection);
        _rackWindow = rack;
        rack.Closed += (_, _) => { if (ReferenceEquals(_rackWindow, rack)) _rackWindow = null; };
        rack.Activate();
        return rack;
    }

    private RackWindow? RackTarget(TrackViewModel? target, bool selectionOnly = false)
    {
        bool hasClipSelection = ViewModel.HasSelection && ViewModel.SelectedClip is { } clip
            && ViewModel.TrackOf(clip) == ViewModel.SelectedTrack;
        if (target is null && (selectionOnly || ViewModel.IsEditorView || hasClipSelection))
            return OpenSelectionRack();
        if (selectionOnly)
        {
            ViewModel.StatusMessage("Este efecto cambia la duración. Ábrelo desde una selección de audio.");
            return null;
        }
        if ((target ?? ViewModel.SelectedTrack) is { } track) return OpenTrackRack(track);
        ViewModel.StatusMessage("Selecciona una pista o un bus para abrir el rack.");
        return null;
    }

    private void AddRackEffect(RackKind kind, TrackViewModel? target = null)
    {
        if (kind == RackKind.Vst3)
        {
            if ((target ?? ViewModel.SelectedTrack) is { } track) OpenTrackRack(track).Add(kind);
            else ViewModel.StatusMessage("Selecciona una pista o un bus para añadir el VST3.");
            return;
        }
        RackTarget(target, RackCatalog.Get(kind).SelectionOnly)?.Add(kind);
    }

    private void LoadRackFavorite(RackFavorite favorite, TrackViewModel? target = null) => RackTarget(target,
        favorite.Rack.Effects.Any(e => RackCatalog.Get(e.Kind).SelectionOnly))?.LoadFavorite(favorite.Rack);
}
