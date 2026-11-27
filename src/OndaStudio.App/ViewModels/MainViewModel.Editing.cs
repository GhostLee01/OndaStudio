using Microsoft.UI.Xaml.Controls;
using OndaStudio.Audio.Engine;
using OndaStudio.Audio.Files;
using OndaStudio.Core;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;

namespace OndaStudio.App.ViewModels;

public sealed partial class MainViewModel
{
    public EditHistory History { get; } = new(50);
    public AudioFiles Files { get; } = new(Path.Combine(AppContext.BaseDirectory, "tools"));
    private ClipView? _selectedClip;
    private ClipData? _clipboard;
    private bool _busy, _loopEnabled, _snap;
    private long _selectionStart, _selectionEnd;
    private double _laneHeight = TrackHeight;
    private CancellationTokenSource? _operation;
    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (!SetProperty(ref _busy, value)) return;
            NotifyEditing();
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanTransport));
            OnPropertyChanged(nameof(CanChangeRate));
        }
    }
    public bool CanTransport => !IsBusy;
    public bool CanUndo => CanEdit && History.CanUndo;
    public bool CanRedo => CanEdit && History.CanRedo;
    public string UndoLabel => History.CanUndo ? "Deshacer " + History.UndoName : "Deshacer";
    public string RedoLabel => History.CanRedo ? "Rehacer " + History.RedoName : "Rehacer";
    public bool CanEditClip => CanEdit && SelectedClip is not null;
    public bool CanEditAudioClip => CanEdit && SelectedClip is { IsMidi: false };
    public bool CanEditNotes => CanEdit && SelectedClip is { IsMidi: true };
    public bool CanPaste => CanEdit && _clipboard is not null;
    public bool CanExport => CanEdit && ProjectEnd > 0;
    public bool SnapToBeat { get => _snap; set => SetProperty(ref _snap, value); }
    public double LaneHeight
    {
        get => _laneHeight;
        set
        {
            if (!SetProperty(ref _laneHeight, Math.Clamp(value, 78, 240))) return;
            foreach (var track in Tracks) track.LaneHeight = _laneHeight;
            OnPropertyChanged(nameof(TracksHeight));
            TimelineChanged?.Invoke();
        }
    }
    public ClipView? SelectedClip
    {
        get => _selectedClip;
        set
        {
            // La selección múltiple se conserva si el clip ya formaba parte de ella (Ctrl+clic).
            if (value is null) _selectedClipIds.Clear();
            else if (!_selectedClipIds.Contains(value.Data.Id))
            {
                _selectedClipIds.Clear();
                _selectedClipIds.Add(value.Data.Id);
            }
            SetProperty(ref _selectedClip, value);
            NotifyEditing();
            TimelineChanged?.Invoke();
        }
    }
    public string SelectedClipText => _selectedClipIds.Count > 1
        ? $"{_selectedClipIds.Count} clips seleccionados · ← → mover · ↑ ↓ cambiar de pista"
        : SelectedClip is { } clip
            ? clip.Title + (clip.IsMidi ? $" · MIDI · {clip.Data.Notes!.Count} notas" : "") + (clip.Data.Muted ? " · silenciado" : "")
            : "Selecciona un clip para editar (Ctrl+clic para varios)";
    public long SelectionStart => _selectionStart;
    public long SelectionEnd => _selectionEnd;
    public bool HasSelection => SelectionEnd > SelectionStart;
    public string SelectionText => HasSelection
        ? "Selección " + TimeFormat.Short((double)SelectionStart / Project.SampleRate) + " — " + TimeFormat.Short((double)SelectionEnd / Project.SampleRate)
        : "Mayús + arrastrar en la regla: selección";
    public double SelectionStartSeconds
    {
        get => (double)SelectionStart / Project.SampleRate;
        set { if (double.IsFinite(value)) SetSelection((long)(Math.Max(0, value) * Project.SampleRate), Math.Max(_selectionEnd, (long)(Math.Max(0, value) * Project.SampleRate))); }
    }
    public double SelectionEndSeconds
    {
        get => (double)SelectionEnd / Project.SampleRate;
        set { if (double.IsFinite(value)) SetSelection(Math.Min(_selectionStart, (long)(Math.Max(0, value) * Project.SampleRate)), (long)(Math.Max(0, value) * Project.SampleRate)); }
    }
    public bool LoopEnabled
    {
        get => _loopEnabled;
        set
        {
            if (!CanEdit) return;
            if (value && !HasSelection)
            {
                if (SelectedClip is { } clip) SetSelection(clip.Data.Start, clip.Data.End);
                else if (ProjectEnd > 0) SetSelection(0, ProjectEnd);
                else { ShowMessage("Selecciona un intervalo", "Arrastra sobre la regla con Mayús para elegir qué repetir.", InfoBarSeverity.Informational); OnPropertyChanged(); return; }
            }
            if (!SetProperty(ref _loopEnabled, value)) return;
            Engine.SetLoop(SelectionStart, SelectionEnd, value);
            TimelineChanged?.Invoke();
        }
    }
    public void SetSelection(long first, long last)
    {
        if (!CanEdit) return;
        _selectionStart = Math.Max(0, Math.Min(first, last));
        _selectionEnd = Math.Max(0, Math.Max(first, last));
        if (_selectionEnd == _selectionStart) _loopEnabled = false;
        Engine.SetLoop(SelectionStart, SelectionEnd, LoopEnabled);
        foreach (string name in new[] { nameof(SelectionText), nameof(SelectionStartSeconds), nameof(SelectionEndSeconds), nameof(HasSelection), nameof(LoopEnabled) }) OnPropertyChanged(name);
        TimelineChanged?.Invoke();
    }
    public void SelectClip(TrackViewModel track, ClipView? clip) { SelectedTrack = track; SelectedClip = clip; }
    public long SnapFrame(long frame, bool bypass = false)
    {
        double beat = Tempo.FramesPerBeat(Project.SampleRate);
        return Math.Max(0, SnapToBeat && !bypass ? (long)Math.Round(Math.Round(frame / beat) * beat) : frame);
    }

    private void NotifyEditing()
    {
        foreach (string name in new[] { nameof(CanUndo), nameof(CanRedo), nameof(UndoLabel), nameof(RedoLabel), nameof(CanEditClip), nameof(CanEditAudioClip),
                     nameof(CanEditNotes), nameof(CanExport), nameof(SelectedClipText), nameof(HasClipSelection) }) OnPropertyChanged(name);
        MediaChanged?.Invoke();
    }

    private void RebuildViews(string? clipId = null, string? trackId = null)
    {
        trackId ??= SelectedTrack?.Id;
        clipId ??= SelectedClip?.Data.Id;
        var keepSelection = _selectedClipIds.ToHashSet();
        string? pianoRollId = _pianoRollClip?.Data.Id;
        _suppress = true;
        try
        {
            Tracks.Clear();
            _selectedTrack = null;
            _selectedClip = null;
            foreach (var data in Project.Tracks)
            {
                var track = CreateTrackViewModel(data);
                track.LaneHeight = LaneHeight;
                track.RefreshInputOptions(InputChannelCount);
                foreach (var clip in data.Clips)
                {
                    var view = ClipViewFor(clip, ProjectPath!);
                    if (!view.IsMidi && _peaks.TryGetValue(view.FullPath, out var peaks)) view.Peaks = peaks;
                    track.Clips.Add(view);
                }
                Tracks.Add(track);
            }
            SelectedTrack = Tracks.FirstOrDefault(t => t.Id == trackId) ?? Tracks.FirstOrDefault();
            var all = Tracks.SelectMany(t => t.Clips).ToList();
            SelectedClip = all.FirstOrDefault(c => c.Data.Id == clipId);
            if (SelectedClip is not null)
            {
                SelectedTrack = Tracks.First(t => t.Clips.Contains(SelectedClip));
                foreach (var c in all) if (keepSelection.Contains(c.Data.Id)) _selectedClipIds.Add(c.Data.Id);
            }
            _pianoRollClip = pianoRollId is null ? null : all.FirstOrDefault(c => c.Data.Id == pianoRollId && c.IsMidi);
        }
        finally { _suppress = false; }
        NotifyPianoRoll();
        SyncEngineTracks();
        ApplyTempo();
        if (SelectedTrack is { } selected) OnArmChanged(selected);
        else if (Engine.IsOpen) Engine.EnableInput(false);
        TracksStructureChanged();
        NotifyEditing();
        RefreshViewMode();
        _ = LoadAllPeaksAsync();
    }

    private void Edit(string name, Action edit, string? selectId = null)
    {
        if (!CanEdit || ProjectPath is null) return;
        StopPlayback();
        string before = EditHistory.Snapshot(Project);
        var locked = LockedClips();
        edit();
        if (RevertIfLocked(locked, before)) return;
        Project.FormatVersion = ProjectStore.CurrentVersion;
        History.Record(name, before, Project);
        RebuildViews(selectId);
        SaveNow();
        StatusText = name + " · Ctrl+Z para deshacer";
    }
    public void Undo()
    {
        if (!CanUndo) return;
        StopPlayback();
        if (History.Undo() is { } data) { KeepLiveState(data); Project = data; _cursorFrame = Math.Max(0, data.Cursor); RebuildViews(); SaveNow(); TimelineChanged?.Invoke(); StatusText = "Edición deshecha"; }
    }
    public void Redo()
    {
        if (!CanRedo) return;
        StopPlayback();
        if (History.Redo() is { } data) { KeepLiveState(data); Project = data; _cursorFrame = Math.Max(0, data.Cursor); RebuildViews(); SaveNow(); TimelineChanged?.Invoke(); StatusText = "Edición rehecha"; }
    }
    public void SplitSelected()
    {
        if (!CanEditClip) return;
        var targets = SelectedClips.Where(c => CursorFrame > c.Data.Start && CursorFrame < c.Data.End).ToList();
        if (targets.Count == 0) { StatusText = "Sitúa el cursor dentro del clip para dividirlo."; return; }
        Edit(targets.Count == 1 ? "Dividir clip" : $"Dividir {targets.Count} clips", () =>
        {
            foreach (var view in targets)
            {
                var track = Project.Tracks.First(t => t.Clips.Contains(view.Data));
                track.Clips.Add(ClipEdits.Split(view.Data, CursorFrame));
            }
        });
    }
    public void DeleteClip()
    {
        var targets = SelectedClips;
        if (targets.Count == 0) return;
        if (PianoRollClip is { } open && targets.Contains(open)) ClosePianoRoll();
        Edit(targets.Count == 1 ? "Eliminar clip" : $"Eliminar {targets.Count} clips", () =>
        {
            foreach (var view in targets) Project.Tracks.ForEach(t => t.Clips.Remove(view.Data));
        });
    }
    public void CopyClip()
    {
        if (SelectedClip is not { } view) return;
        _clipboard = ClipEdits.Copy(view.Data);
        StatusText = "Clip copiado · Ctrl+V lo pega en el cursor";
    }
    public void CutClip() { if (!CanEditClip) return; CopyClip(); DeleteClip(); }
    public void PasteClip()
    {
        if (!CanEdit || _clipboard is null || SelectedTrack is null) return;
        if (_clipboard.IsMidi != SelectedTrack.IsMidi)
        {
            StatusText = _clipboard.IsMidi ? "Un clip MIDI solo se puede pegar en una pista MIDI." : "Un clip de audio solo se puede pegar en una pista de audio.";
            return;
        }
        var copy = ClipEdits.Copy(_clipboard);
        copy.Start = CursorFrame;
        var track = SelectedTrack.Data;
        Edit("Pegar clip", () => track.Clips.Add(copy), copy.Id);
    }
    public void DuplicateClip()
    {
        if (SelectedClip is not { } view) return;
        var copy = ClipEdits.Copy(view.Data);
        copy.Start = view.Data.End;
        var track = Project.Tracks.First(t => t.Clips.Contains(view.Data));
        Edit("Duplicar clip", () => track.Clips.Add(copy), copy.Id);
    }
    public void ToggleClipMute()
    {
        var targets = SelectedClips;
        if (targets.Count == 0) return;
        bool mute = targets.Any(c => !c.Data.Muted);
        Edit(mute ? "Silenciar clip" : "Activar clip", () => targets.ForEach(c => c.Data.Muted = mute));
    }
    public void MoveClip(string id, int trackIndex, long start)
    {
        if (trackIndex < 0 || trackIndex >= Project.Tracks.Count) return;
        var source = Project.Tracks.FirstOrDefault(t => t.Clips.Any(c => c.Id == id));
        var clip = source?.Clips.First(c => c.Id == id);
        if (clip is null) return;
        if (Project.Tracks[trackIndex].IsMidi != clip.IsMidi)
        {
            StatusText = clip.IsMidi ? "Los clips MIDI van en pistas MIDI." : "Los clips de audio van en pistas de audio.";
            return;
        }
        Edit("Mover clip", () =>
        {
            source!.Clips.Remove(clip);
            clip.Start = Math.Max(0, start);
            Project.Tracks[trackIndex].Clips.Add(clip);
        }, id);
    }
    public void TrimClip(string id, long from, long to)
    {
        var clip = Project.Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Id == id);
        if (clip is null || from < clip.Start || to > clip.End || from >= to) return;
        Edit("Recortar clip", () => ClipEdits.Trim(clip, from, to), id);
    }
    public void TrimToSelection()
    {
        if (SelectedClip is not { } view || !HasSelection) return;
        TrimClip(view.Data.Id, Math.Max(view.Data.Start, SelectionStart), Math.Min(view.Data.End, SelectionEnd));
    }
    public void SelectClipRange()
    {
        if (SelectedClip is { } clip) SetSelection(clip.Data.Start, clip.Data.End);
    }
    public void ApplyEffects(ClipData settings, double fadeInSeconds, double fadeOutSeconds, bool allSelected = false)
    {
        if (SelectedClip is not { IsMidi: false } view) return;
        var targets = allSelected ? SelectedClips.Where(v => !v.IsMidi).ToList() : [view];
        Edit("Aplicar efectos", () =>
        {
            foreach (var c in targets.Select(t => t.Data))
            {
                c.GainDb = Math.Clamp(settings.GainDb, -60, 24);
                c.Invert = settings.Invert;
                c.LowDb = Math.Clamp(settings.LowDb, -18, 18); c.MidDb = Math.Clamp(settings.MidDb, -18, 18); c.HighDb = Math.Clamp(settings.HighDb, -18, 18);
                c.Compressor = settings.Compressor; c.ThresholdDb = Math.Clamp(settings.ThresholdDb, -60, 0); c.Ratio = Math.Clamp(settings.Ratio, 1, 20);
                c.FadeIn = Math.Clamp((long)Math.Round(fadeInSeconds * Project.SampleRate), 0, c.Length);
                c.FadeOut = Math.Clamp((long)Math.Round(fadeOutSeconds * Project.SampleRate), 0, c.Length);
                c.FadeInCurve = settings.FadeInCurve; c.FadeOutCurve = settings.FadeOutCurve;
                c.EnvelopeOffset = 0; c.EnvelopeLength = c.Length;
            }
        });
    }
    public async Task NormalizeAsync()
    {
        if (!CanEditAudioClip || SelectedClip is not { } view) return;
        StopPlayback();
        IsBusy = true;
        _operation = new();
        StatusText = "Midiendo el pico del clip…";
        try
        {
            var data = ClipEdits.Copy(view.Data); data.Muted = false;
            var source = new ClipSource(view.FullPath, data.Start, data.Offset, data.Length, data);
            int channels = Tracks.First(t => t.Clips.Contains(view)).Channels;
            float peak = await Task.Run(() => AudioFiles.MeasurePeak(source, channels, _operation.Token), _operation.Token);
            IsBusy = false;
            if (peak < 1e-9) { StatusText = "El clip está en silencio; no se cambió la ganancia."; return; }
            double db = Math.Clamp(view.Data.GainDb + 20 * Math.Log10(0.89125094 / peak), -60, 24);
            Edit("Normalizar a −1 dBFS", () => view.Data.GainDb = db);
        }
        catch (OperationCanceledException) { StatusText = "Operación cancelada"; }
        catch (Exception ex) { ShowError(ex, "No se pudo normalizar"); }
        finally { IsBusy = false; _operation.Dispose(); _operation = null; }
    }

    public async Task ImportAudioAsync(string source, TrackViewModel? targetTrack = null, long? at = null)
    {
        if (!CanEdit || ProjectPath is null) return;
        if (targetTrack is { IsMidi: false, Locked: true })
        {
            StatusText = LockedMessage;
            return;
        }
        StopPlayback();
        string before = EditHistory.Snapshot(Project);
        string folder = ProjectStore.AudioFolder(ProjectPath);
        Directory.CreateDirectory(folder);
        string name = Path.GetFileNameWithoutExtension(source);
        string target = Path.Combine(folder, name + "-" + Guid.NewGuid().ToString("N")[..8] + ".wav");
        IsBusy = true;
        _operation = new();
        StatusText = "Importando «" + name + "»…";
        try
        {
            var info = await Files.ImportAsync(source, target, Project.SampleRate, targetTrack is { IsMidi: false } ? targetTrack.Channels : null, _operation.Token);
            var clip = new ClipData { Name = name, File = ProjectStore.MakeRelative(ProjectPath, target), Start = at ?? CursorFrame, Length = info.Frames };
            var track = targetTrack is { IsMidi: false } ? targetTrack.Data : null;
            if (track is null)
            {
                track = new TrackData { Name = name, Channels = info.Channels, Color = TrackViewModel.Palette[Tracks.Count % TrackViewModel.Palette.Length] };
                Project.Tracks.Add(track);
            }
            track.Clips.Add(clip);
            RegisterMedia(target, name, MediaKind.Audio);
            Project.FormatVersion = ProjectStore.CurrentVersion;
            History.Record("Importar audio", before, Project);
            RebuildViews(clip.Id, track.Id);
            SaveNow();
            StatusText = "Importado «" + name + "» · " + TimeFormat.Short(info.Seconds);
        }
        catch (OperationCanceledException) { StatusText = "Importación cancelada"; }
        catch (Exception ex) { ShowError(ex, "No se pudo importar el audio"); }
        finally { IsBusy = false; _operation.Dispose(); _operation = null; }
    }
    public void CancelOperation() => _operation?.Cancel();

    public async Task ExportAsync(string path, bool selectionOnly, ExportOptions options)
    {
        if (!CanExport || ProjectPath is null) return;
        long from = selectionOnly ? SelectionStart : 0, to = selectionOnly ? SelectionEnd : ProjectEnd;
        if (to <= from) { StatusText = "Selecciona un intervalo antes de exportar."; return; }
        StopPlayback();
        var project = EditHistory.Restore(EditHistory.Snapshot(Project));
        IsBusy = true;
        _operation = new();
        StatusText = "Preparando la mezcla…";
        var progress = new Progress<double>(p => StatusText = p >= 1 ? "Codificando el archivo…" : $"Mezclando… {p:P0}");
        try
        {
            var result = await Files.ExportAsync(project, ProjectPath, path, from, to, options, progress, _operation.Token, Engine.Synths);
            StatusText = "Exportado: " + Path.GetFileName(path);
            ShowMessage("Exportación terminada", path + (result.AttenuationDb < 0 ? $"\nNivel reducido {result.AttenuationDb:0.0} dB para dejar margen y evitar saturación." : ""), InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) { StatusText = "Exportación cancelada; el archivo anterior se conservó."; }
        catch (Exception ex) { ShowError(ex, "No se pudo exportar"); }
        finally { IsBusy = false; _operation.Dispose(); _operation = null; }
    }
}

