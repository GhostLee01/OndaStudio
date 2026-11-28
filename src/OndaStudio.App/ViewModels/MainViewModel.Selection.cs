using OndaStudio.App.Services;
using OndaStudio.Core;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;

namespace OndaStudio.App.ViewModels;

/// <summary>Selección de varios clips, mover con las flechas, ordenar pistas y presets de edición.</summary>
public sealed partial class MainViewModel
{
    private readonly HashSet<string> _selectedClipIds = [];

    /// <summary>Paso de las flechas: tiempo (con «Ajustar»), 10 ms (libre), 1 ms (Mayús) o un compás (Ctrl).</summary>
    public enum NudgeSize { Normal, Fine, Bar }

    // ---------- selección ----------

    public bool IsClipSelected(string id) => _selectedClipIds.Contains(id);

    public bool HasClipSelection => _selectedClipIds.Count > 0;

    /// <summary>Clips seleccionados, en orden de pista y de tiempo.</summary>
    public List<ClipView> SelectedClips => Tracks.SelectMany(t => t.Clips).Where(c => _selectedClipIds.Contains(c.Data.Id)).ToList();

    /// <summary>Ctrl+clic: agrega o quita un clip de la selección.</summary>
    public void ToggleClipSelection(TrackViewModel track, ClipView clip)
    {
        if (_selectedClipIds.Remove(clip.Data.Id))
        {
            var next = SelectedClips.FirstOrDefault();
            SelectedTrack = next is null ? track : Tracks.First(t => t.Clips.Contains(next));
            SelectedClip = next;
        }
        else
        {
            _selectedClipIds.Add(clip.Data.Id);
            SelectedTrack = track;
            SelectedClip = clip;
        }
        NotifyEditing();
        TimelineChanged?.Invoke();
    }

    public void SelectAllClips()
    {
        if (IsEditorView) { SelectWaveRegion(); return; }
        var all = Tracks.SelectMany(t => t.Clips).ToList();
        if (all.Count == 0) return;
        foreach (var clip in all) _selectedClipIds.Add(clip.Data.Id);
        var primary = SelectedClip is { } current && all.Contains(current) ? current : all[0];
        SelectedTrack = Tracks.First(t => t.Clips.Contains(primary));
        SelectedClip = primary;
        NotifyEditing();
        TimelineChanged?.Invoke();
    }

    public void ClearClipSelection()
    {
        SelectedClip = null;
        NotifyEditing();
    }

    // ---------- ediciones sin reconstruir la vista ----------

    /// <summary>
    /// Edición que cambia los datos y las vistas en el mismo lugar (sin recrear las pistas, así no se
    /// pierde el foco ni se corta la reproducción). Ediciones seguidas con la misma clave se deshacen juntas.
    /// </summary>
    private void EditInPlace(string name, Action edit, string? mergeKey = null, bool autoCrossfades = false)
    {
        if (!CanEdit || ProjectPath is null) return;
        string before = EditHistory.Snapshot(Project);
        var clipLocations = autoCrossfades ? Crossfades.Capture(Project) : null;
        var locked = LockedClips();
        edit();
        if (RevertIfLocked(locked, before)) return;
        Crossfades.Update(Project, clipLocations);
        Project.FormatVersion = ProjectStore.CurrentVersion;
        History.Record(name, before, Project, mergeKey);
        SyncEngineTracks();
        ProjectChanged();
        NotifyEditing();
        OnPropertyChanged(nameof(CanChangeRate));
        OnPropertyChanged(nameof(ShowGettingStarted));
        TimelineChanged?.Invoke();
        StatusText = name + " · Ctrl+Z para deshacer";
    }

    /// <summary>Al deshacer se conserva lo que no forma parte del historial: volumen, paneo, mute, solo, armado, entrada e instrumento.</summary>
    private void KeepLiveState(ProjectData restored)
    {
        foreach (var track in restored.Tracks)
        {
            var current = Project.Tracks.FirstOrDefault(t => t.Id == track.Id);
            if (current is null) continue;
            track.VolumeDb = current.VolumeDb;
            track.Pan = current.Pan;
            track.Mute = current.Mute;
            track.Solo = current.Solo;
            track.Armed = current.Armed;
            track.Monitor = current.Monitor;
            track.Input = current.Input;
            track.Locked = current.Locked;
            track.LowDb = current.LowDb;
            // El nivel de los envíos es en vivo, como el volumen (salida, envíos y pre/post sí van al historial).
            foreach (var send in track.Sends)
                if (current.Sends.FirstOrDefault(s => s.Target == send.Target) is { } live) send.LevelDb = live.LevelDb;
            track.MidDb = current.MidDb;
            track.HighDb = current.HighDb;
            track.Program = current.Program;
            track.Drums = current.Drums;
            track.Name = current.Name;
        }
        restored.Bpm = Project.Bpm;
        restored.BeatsPerBar = Project.BeatsPerBar;
        restored.BeatUnit = Project.BeatUnit;
        restored.MetronomeOn = Project.MetronomeOn;
        restored.MetronomeVolume = Project.MetronomeVolume;
        restored.CountInBars = Project.CountInBars;
    }

    // ---------- flechas ----------

    private long NudgeFrames(NudgeSize size) => size switch
    {
        NudgeSize.Bar => (long)Math.Round(Tempo.FramesPerBar(Project.SampleRate)),
        NudgeSize.Fine => Math.Max(1, Project.SampleRate / 1000),
        _ => SnapToBeat ? (long)Math.Round(Tempo.FramesPerBeat(Project.SampleRate)) : Project.SampleRate / 100,
    };

    /// <summary>← →: mueve los clips seleccionados (o el cursor si no hay ninguno).</summary>
    public void Nudge(int direction, NudgeSize size)
    {
        if (!CanEdit) return;
        long step = NudgeFrames(size) * Math.Sign(direction);
        var clips = SelectedClips;
        if (clips.Count == 0)
        {
            Seek(Math.Max(0, CursorFrame + step));
            return;
        }
        long earliest = clips.Min(c => c.Data.Start);
        if (earliest + step < 0) step = -earliest;
        if (step == 0) return;
        EditInPlace(clips.Count == 1 ? "Mover clip" : $"Mover {clips.Count} clips", () =>
        {
            foreach (var clip in clips) clip.Data.Start += step;
        }, "nudge-time", autoCrossfades: true);
        double ms = Math.Abs(step) * 1000.0 / Project.SampleRate;
        string amount = ms < 1000 ? $"{ms:0.#} ms" : TimeFormat.Short(ms / 1000);
        StatusText = $"Movido {(step > 0 ? "→" : "←")} {amount} · flechas: tiempo (Ctrl = compás, Mayús = 1 ms) · Ctrl+Z deshace";
    }

    /// <summary>↑ ↓: lleva los clips seleccionados a la pista de arriba o de abajo (del mismo tipo).</summary>
    public void MoveSelectionToTrack(int delta)
    {
        if (!CanEdit) return;
        var clips = SelectedClips;
        if (clips.Count == 0)
        {
            int index = SelectedTrack is null ? -1 : Tracks.IndexOf(SelectedTrack);
            SelectTrackAt(Math.Clamp(index + delta, 0, Tracks.Count - 1));
            return;
        }
        var moves = new List<(ClipView Clip, TrackViewModel From, TrackViewModel To)>();
        foreach (var clip in clips)
        {
            var from = Tracks.First(t => t.Clips.Contains(clip));
            int target = Tracks.IndexOf(from) + delta;
            if (target < 0 || target >= Tracks.Count)
            {
                StatusText = "No hay más pistas en esa dirección.";
                return;
            }
            var to = Tracks[target];
            if (!to.Data.Accepts(clip.Data))
            {
                StatusText = to.IsBus ? "Los buses y grupos no llevan clips." : clip.IsMidi ? "Los clips MIDI solo pueden ir a pistas MIDI." : "Los clips de audio solo pueden ir a pistas de audio.";
                return;
            }
            moves.Add((clip, from, to));
        }
        EditInPlace(clips.Count == 1 ? "Cambiar clip de pista" : $"Cambiar {clips.Count} clips de pista", () =>
        {
            foreach (var (clip, from, to) in moves)
            {
                from.Data.Clips.Remove(clip.Data);
                from.Clips.Remove(clip);
                to.Data.Clips.Add(clip.Data);
                to.Clips.Add(clip);
            }
        }, "nudge-track", autoCrossfades: true);
        if (SelectedClip is { } primary) SelectedTrack = Tracks.First(t => t.Clips.Contains(primary));
    }

    /// <summary>Arrastre de varios clips: mismo desplazamiento en tiempo y en pistas.</summary>
    public void MoveClips(IReadOnlyCollection<string> ids, long deltaFrames, int deltaTracks)
    {
        if (!CanEdit) return;
        var clips = Tracks.SelectMany(t => t.Clips).Where(c => ids.Contains(c.Data.Id)).ToList();
        if (clips.Count == 0) return;
        long earliest = clips.Min(c => c.Data.Start);
        if (earliest + deltaFrames < 0) deltaFrames = -earliest;
        var moves = new List<(ClipView Clip, TrackViewModel From, TrackViewModel To)>();
        foreach (var clip in clips)
        {
            var from = Tracks.First(t => t.Clips.Contains(clip));
            int target = Math.Clamp(Tracks.IndexOf(from) + deltaTracks, 0, Tracks.Count - 1);
            var to = Tracks[target];
            if (!to.Data.Accepts(clip.Data))
            {
                StatusText = to.IsBus ? "Los buses y grupos no llevan clips." : "Algunos clips no pueden ir a esa pista (audio y MIDI van en pistas distintas).";
                return;
            }
            moves.Add((clip, from, to));
        }
        EditInPlace(clips.Count == 1 ? "Mover clip" : $"Mover {clips.Count} clips", () =>
        {
            foreach (var (clip, from, to) in moves)
            {
                clip.Data.Start += deltaFrames;
                if (from == to) continue;
                from.Data.Clips.Remove(clip.Data);
                from.Clips.Remove(clip);
                to.Data.Clips.Add(clip.Data);
                to.Clips.Add(clip);
            }
        }, autoCrossfades: true);
        if (SelectedClip is { } primary) SelectedTrack = Tracks.First(t => t.Clips.Contains(primary));
    }

    /// <summary>Alt+↑ / Alt+↓: cambia el orden de la pista seleccionada.</summary>
    public void MoveSelectedTrack(int delta)
    {
        if (!CanEdit || SelectedTrack is not { } track) return;
        int from = Tracks.IndexOf(track), to = from + delta;
        if (from < 0 || to < 0 || to >= Tracks.Count) return;
        EditInPlace("Mover pista", () =>
        {
            var data = Project.Tracks[from];
            Project.Tracks.RemoveAt(from);
            Project.Tracks.Insert(to, data);
            Tracks.Move(from, to);
        }, "track-order");
        OnPropertyChanged(nameof(TracksHeight));
    }

    public void MoveSelectedTrackUp() => MoveSelectedTrack(-1);

    public void MoveSelectedTrackDown() => MoveSelectedTrack(1);

    // ---------- ventana ----------

    public WindowPlacement? SavedWindow => _settings.Window;

    public void SaveWindow(WindowPlacement placement)
    {
        _settings.Window = placement;
        SaveSettings();
    }

    // ---------- presets de edición ----------

    /// <summary>Presets propios primero y luego los incluidos.</summary>
    public List<EffectPreset> Presets => EffectPresets.Merge(_settings.UserPresets);

    public event Action? PresetsChanged;

    /// <summary>Aplica un preset a todos los clips de audio seleccionados.</summary>
    public void ApplyPreset(EffectPreset preset)
    {
        if (IsEditorView && WaveSelection() is not null)
        {
            ProcessWaveSelection($"Preset «{preset.Name}» en la selección", (clip, offset, length) =>
            {
                preset.ApplyTo(clip, Project.SampleRate);
                if (preset.FadeInSeconds is null && preset.FadeOutSeconds is null) return;
                if (preset.FadeInSeconds is { } fadeIn)
                    clip.FadeIn = Math.Clamp((long)Math.Round(fadeIn * Project.SampleRate), 0, length);
                if (preset.FadeOutSeconds is { } fadeOut)
                    clip.FadeOut = Math.Clamp((long)Math.Round(fadeOut * Project.SampleRate), 0, length);
                clip.EnvelopeOffset = offset;
                clip.EnvelopeLength = length;
            });
            return;
        }
        var clips = SelectedClips.Where(c => !c.IsMidi).ToList();
        if (clips.Count == 0)
        {
            StatusText = "Selecciona uno o más clips de audio para aplicar el preset.";
            return;
        }
        Edit($"Preset «{preset.Name}»", () =>
        {
            foreach (var clip in clips) preset.ApplyTo(clip.Data, Project.SampleRate);
        });
        StatusText = $"Preset «{preset.Name}» aplicado a {clips.Count} clip(s) · Ctrl+Z para deshacer";
    }

    public void SaveUserPreset(EffectPreset preset)
    {
        if (string.IsNullOrWhiteSpace(preset.Name)) return;
        _settings.UserPresets.RemoveAll(p => string.Equals(p.Name, preset.Name, StringComparison.CurrentCultureIgnoreCase));
        _settings.UserPresets.Insert(0, preset with { BuiltIn = false });
        SaveSettings();
        PresetsChanged?.Invoke();
        StatusText = $"Preset «{preset.Name}» guardado";
    }

    public void DeleteUserPreset(string name)
    {
        if (_settings.UserPresets.RemoveAll(p => p.Name == name) == 0) return;
        SaveSettings();
        PresetsChanged?.Invoke();
        StatusText = $"Preset «{name}» eliminado";
    }
}
