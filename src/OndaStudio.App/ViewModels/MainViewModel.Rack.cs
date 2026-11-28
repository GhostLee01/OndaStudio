using OndaStudio.Audio.Engine;
using OndaStudio.Audio.Files;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;

namespace OndaStudio.App.ViewModels;

internal sealed record RackSelection(string ProjectPath, string TrackId, string ClipId, long From, long To, bool UseWaveRegion);

public sealed partial class MainViewModel
{
    private sealed record RackPreview(TrackMix Mix, long From, long To, bool Loop, long Cursor, long PreviewFrom, long PreviewTo);

    private RackPreview? _rackPreview;
    private long _rackTailFrames;
    private long RackPlaybackEnd => ProjectEnd + Math.Min(long.MaxValue - ProjectEnd, _rackTailFrames);
    internal IReadOnlyList<RackFavorite> RackFavorites => _settings.RackFavorites ??= [];

    private void SyncRackProcessors()
    {
        foreach (var track in Tracks) ConfigureRack(track);
        PruneVst();
        _rackTailFrames = AudioFiles.RackTailFrames(Project);
    }

    private void ConfigureRack(TrackViewModel track)
    {
        var previous = track.Mix.Rack;
        if (track.Data.Rack is not { Effects.Length: > 0 } rack)
        {
            track.Mix.Rack = null;
            return;
        }
        int channels = AudioFiles.RackChannels(track.Data);
        if (previous?.Matches(rack, Project.SampleRate, channels, Project.Bpm) != true)
            track.Mix.Rack = new RackProcessor(rack, Project.SampleRate, channels, Project.Bpm, previous, slot => LiveVst(track, slot));
    }

    internal TrackViewModel? FindRackTrack(string? path, string trackId) => ProjectPath == path
        ? Tracks.FirstOrDefault(t => t.Id == trackId) : null;

    internal bool CommitRack(TrackViewModel track, EffectRack rack, string name, string? parameter = null)
    {
        if (!CanEdit || ProjectPath is null || !Tracks.Contains(track)) return false;
        if (track.Locked)
        {
            StatusText = LockedMessage;
            return false;
        }
        string before = EditHistory.Snapshot(Project);
        track.Data.Rack = rack.Effects.Length == 0 ? null : rack;
        ConfigureRack(track);
        PruneVst();
        _rackTailFrames = AudioFiles.RackTailFrames(Project);
        History.Record(name, before, Project, parameter is null ? null : $"rack:{track.Id}:{parameter}");
        SaveNow();
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(UndoLabel));
        OnPropertyChanged(nameof(RedoLabel));
        StatusText = name + " · " + track.Name;
        return true;
    }

    internal void SaveRackFavorite(string name, EffectRack rack)
    {
        if (string.IsNullOrWhiteSpace(name) || rack.Effects.Length == 0) return;
        var favorites = _settings.RackFavorites ??= [];
        name = name.Trim();
        favorites.RemoveAll(f => string.Equals(f.Name, name, StringComparison.CurrentCultureIgnoreCase));
        favorites.Insert(0, new RackFavorite(name, rack.Sanitize(selection: true)));
        SaveSettings();
        PresetsChanged?.Invoke();
        StatusText = $"Cadena «{name}» guardada en Favoritos";
    }

    internal void RemoveRackFavorite(string name)
    {
        if ((_settings.RackFavorites ??= []).RemoveAll(f => f.Name == name) == 0) return;
        SaveSettings();
        PresetsChanged?.Invoke();
    }

    internal RackSelection? CaptureRackSelection()
    {
        var clip = IsEditorView ? EditorClip : SelectedClip;
        if (ProjectPath is not { } path || clip is not { IsMidi: false } || TrackOf(clip) is not { } track) return null;
        var region = IsEditorView ? WaveRegion() : null;
        long first = region?.Pieces[0].Start ?? clip.Data.Start, last = region?.Pieces[^1].End ?? clip.Data.End;
        long from = HasSelection ? Math.Max(first, SelectionStart) : first;
        long to = HasSelection ? Math.Min(last, SelectionEnd) : last;
        return from < to ? new RackSelection(path, track.Id, clip.Data.Id, from, to, region is not null) : null;
    }

    private (TrackViewModel Track, ClipData[] Pieces)? ResolveRackSelection(RackSelection selection)
    {
        if (FindRackTrack(selection.ProjectPath, selection.TrackId) is not { IsAudio: true } track
            || track.Clips.FirstOrDefault(c => c.Data.Id == selection.ClipId) is not { } clip) return null;
        var pieces = selection.UseWaveRegion ? ContiguousRun(clip).Select(c => c.Data).ToArray() : [clip.Data];
        return pieces.Length > 0 && selection.From >= pieces[0].Start && selection.To <= pieces[^1].End
            ? (track, pieces) : null;
    }

    internal bool RackSelectionExists(RackSelection selection) => ResolveRackSelection(selection) is not null;

    internal RackProcessor? UpdateRackPreview(TrackViewModel track, RackSelection selection, EffectRack rack)
    {
        if (_rackPreview?.Mix != track.Mix) return null;
        var previous = track.Mix.Audition?.Processor;
        var processor = new RackProcessor(rack, Project.SampleRate, AudioFiles.RackChannels(track.Data), Project.Bpm, previous);
        track.Mix.Audition = new RackAudition(selection.From, selection.To, processor);
        return processor;
    }

    internal bool StartRackPreview(TrackViewModel track, RackSelection? selection, EffectRack rack)
    {
        if (!CanEdit || !Tracks.Contains(track) || ProjectEnd == 0 || !EnsureEngine()) return false;
        StopRackPreview();
        long from = selection?.From ?? (HasSelection ? SelectionStart : 0);
        long to = selection?.To ?? (HasSelection ? SelectionEnd : RackPlaybackEnd);
        if (from >= to) return false;
        _rackPreview = new(track.Mix, SelectionStart, SelectionEnd, LoopEnabled, CursorFrame, from, to);
        StopPlayback();
        SetSelection(from, to);
        LoopEnabled = true;
        Engine.MetronomeEnabled = false;
        Seek(from);
        if (selection is not null) UpdateRackPreview(track, selection, rack);
        PlayStop();
        if (IsPlaying) return true;
        StopRackPreview();
        return false;
    }

    internal void StopRackPreview()
    {
        if (_rackPreview is not { } preview) return;
        _rackPreview = null;
        preview.Mix.Audition = null;
        Engine.MetronomeEnabled = Project.MetronomeOn;
        if (IsPlaying && !IsRecording) StopPlayback();
        if (!CanEdit || SelectionStart != preview.PreviewFrom || SelectionEnd != preview.PreviewTo) return;
        SetSelection(preview.From, preview.To);
        LoopEnabled = preview.Loop;
        Seek(preview.Cursor);
    }

    internal async Task<double[]?> LearnRackProfileAsync(RackSelection selection, CancellationToken cancellation)
    {
        if (ResolveRackSelection(selection) is not { } region) return null;
        var clips = WaveEdits.Extract(region.Pieces, selection.From, selection.To);
        int rate = Project.SampleRate;
        return await Task.Run(() => AudioFiles.LearnNoiseProfile(selection.ProjectPath, clips, region.Track.Channels, rate,
            selection.To - selection.From, cancellation), cancellation);
    }

    internal Task<WavInfo>? RenderRackPreviewAsync(RackSelection selection, EffectRack rack, string file, CancellationToken cancellation)
    {
        if (ResolveRackSelection(selection) is not { } region) return null;
        var clips = WaveEdits.Extract(region.Pieces, selection.From, selection.To);
        return Files.RenderRackSelectionAsync(selection.ProjectPath, clips, region.Track.Channels, Project.SampleRate, Project.Bpm,
            selection.To - selection.From, rack, file, cancellation);
    }

    internal async Task<bool> ApplyRackSelectionAsync(RackSelection selection, EffectRack rack)
    {
        if (ResolveRackSelection(selection) is not { } region)
        {
            StatusText = "La selección cambió. Vuelve a abrir el rack desde el tramo que quieras procesar.";
            return false;
        }
        if (!CanChangeWave(region.Track) || rack.Bypassed || !rack.Effects.Any(e => !e.Bypassed)) return false;
        StopRackPreview();
        StopPlayback();
        string path = selection.ProjectPath;
        var clips = WaveEdits.Extract(region.Pieces, selection.From, selection.To);
        string file = Path.Combine(ProjectStore.AudioFolder(path), $"rack-{Guid.NewGuid():N}.wav");
        string relative = ProjectStore.MakeRelative(path, file);
        int rate = Project.SampleRate, channels = region.Track.Channels;
        double bpm = Project.Bpm;
        IsBusy = true;
        _operation = new();
        var cancellation = _operation.Token;
        StatusText = "Procesando selección con el rack…";
        bool committed = false;
        try
        {
            Directory.CreateDirectory(ProjectStore.AudioFolder(path));
            var info = await Files.RenderRackSelectionAsync(path, clips, channels, rate, bpm, selection.To - selection.From,
                rack, file, cancellation);
            cancellation.ThrowIfCancellationRequested();
            long from = selection.From, end = checked(from + info.Frames);
            string group = region.Pieces[0].WaveGroup ?? (selection.UseWaveRegion ? selection.ClipId : Guid.NewGuid().ToString("N"));
            string name = region.Pieces[0].Name + " · Rack";
            var inserted = new ClipData { Name = name, File = relative, Length = info.Frames };
            if (channels == 1)
                inserted.Automation = RackSelectionPan(clips, selection.To - from, info.Frames);
            var replacement = WaveEdits.Replace(region.Pieces, from, selection.To, [inserted], group);
            string selectId = replacement.First(c => c.File == relative).Id;
            IsBusy = false;
            Edit("Procesar selección con el rack", () =>
            {
                var all = region.Track.Data.Clips;
                int index = all.IndexOf(region.Pieces[0]);
                foreach (var piece in region.Pieces) all.Remove(piece);
                all.InsertRange(index, replacement);
                if (selection.UseWaveRegion)
                {
                    _editorGroupId = group;
                    _editorClipId = selectId;
                }
                Project.Media.Add(new MediaItem { Name = name, File = relative, Kind = MediaKind.Audio });
            }, selectId, autoCrossfades: !selection.UseWaveRegion);
            committed = true;
            SetSelection(from, end);
            Seek(from);
            return true;
        }
        catch (OperationCanceledException) { StatusText = "Procesamiento cancelado"; }
        catch (Exception ex) { ShowError(ex, "No se pudo procesar la selección"); }
        finally
        {
            if (!committed && !Project.Tracks.Any(t => t.Clips.Any(c => c.File == relative)))
            {
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            IsBusy = false;
            _operation.Dispose();
            _operation = null;
        }
        return false;
    }

    private static AutomationData? RackSelectionPan(IReadOnlyList<ClipData> clips, long sourceFrames, long outputFrames)
    {
        if (!clips.Any(c => c.Automation?.Pan is { Length: > 0 })) return null;
        var points = new List<AutomationPoint>();
        foreach (var clip in clips)
        {
            var curve = clip.Automation?.Pan;
            long first = clip.Offset, last = first + clip.Length - 1;
            Add(first, curve is { Length: > 0 } ? AutomationData.ValueAt(curve, first) : 0);
            if (curve is { Length: > 0 })
            {
                foreach (var point in curve)
                    if (point.Frame > first && point.Frame < last) Add(point.Frame, point.Value);
                Add(last, AutomationData.ValueAt(curve, last));
            }
            else Add(last, 0);

            void Add(long frame, double value)
            {
                long offset = clip.Start + (frame - clip.Offset);
                long scaled = Math.Min(outputFrames - 1, (long)Math.Round((double)offset / sourceFrames * outputFrames));
                points.Add(new(scaled, value));
            }
        }
        return new AutomationData().WithPoints(AutomationParameter.Pan, points, clip: true);
    }
}
