using OndaStudio.Audio.Files;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;

namespace OndaStudio.App.ViewModels;

public sealed partial class MainViewModel
{
    public bool HasReferenceVideo => Project.Video is not null;
    public string ReferenceVideoName => Project.Video?.Name ?? "";
    public long TimelineEnd => Math.Max(ProjectEnd, Project.Video?.End(Project.SampleRate) ?? 0);
    private long TransportEnd => Math.Max(RackPlaybackEnd + Math.Min(long.MaxValue - RackPlaybackEnd, _vstTransportTail), TimelineEnd);
    internal event Action? ReferenceVideoPlaced;
    internal event Action? ReferenceVideoChanged;

    public async Task ImportReferenceVideoAsync(string source, long? at = null)
    {
        if (!CanEdit || ProjectPath is null) return;
        StopPlayback();
        string before = EditHistory.Snapshot(Project);
        _operation = new CancellationTokenSource();
        IsBusy = true;
        try
        {
            await PlaceReferenceVideoAsync(source, at ?? CursorFrame, before, _operation.Token);
        }
        catch (OperationCanceledException) { StatusText = "Importación de video cancelada"; }
        catch (Exception ex) { ShowError(ex, "No se pudo importar el video de referencia"); }
        finally
        {
            IsBusy = false;
            _operation.Dispose();
            _operation = null;
        }
    }

    private async Task PlaceReferenceVideoAsync(string source, long start, string before, CancellationToken cancellation,
        MediaSourceInfo? inspection = null)
    {
        string project = ProjectPath!;
        string full = Path.GetFullPath(source);
        string name = Path.GetFileNameWithoutExtension(full);
        StatusText = $"Preparando video de referencia «{name}»…";
        string directory = Path.Combine(ProjectStore.FolderOf(project), "Video");
        Directory.CreateDirectory(directory);
        string proxy = Path.Combine(directory, $"referencia-{Guid.NewGuid():N}.mp4");
        bool committed = false;
        try
        {
            double seconds = await Files.PrepareReferenceVideoAsync(full, proxy, cancellation, inspection);
            cancellation.ThrowIfCancellationRequested();
            RegisterMedia(full, name, MediaKind.Video);
            var video = new ReferenceVideo(ProjectStore.MakeRelative(project, proxy), full, name, Math.Max(0, start), seconds);
            SetReferenceVideo(video, before, "Colocar video de referencia");
            committed = true;
            ReferenceVideoPlaced?.Invoke();
        }
        finally
        {
            if (!committed && File.Exists(proxy)) File.Delete(proxy);
        }
    }

    internal void MoveReferenceVideo(long start)
    {
        if (!CanEdit || Project.Video is not { } video || video.Start == start) return;
        SetReferenceVideo(video with { Start = Math.Max(0, start) }, EditHistory.Snapshot(Project), "Mover video de referencia");
    }

    internal void RemoveReferenceVideo()
    {
        if (!CanEdit || Project.Video is null) return;
        SetReferenceVideo(null, EditHistory.Snapshot(Project), "Quitar video de referencia");
    }

    private void SetReferenceVideo(ReferenceVideo? video, string before, string action)
    {
        Project.Video = video;
        Project.FormatVersion = ProjectStore.CurrentVersion;
        History.Record(action, before, Project);
        SaveNow();
        NotifyEditing();
        NotifyReferenceVideo();
        StatusText = action;
    }

    private void NotifyReferenceVideo()
    {
        OnPropertyChanged(nameof(HasReferenceVideo));
        OnPropertyChanged(nameof(ReferenceVideoName));
        OnPropertyChanged(nameof(CanChangeRate));
        OnPropertyChanged(nameof(HasNoTracks));
        OnPropertyChanged(nameof(ShowGettingStarted));
        ReferenceVideoChanged?.Invoke();
        TimelineChanged?.Invoke();
    }
}
