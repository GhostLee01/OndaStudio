using Microsoft.UI.Xaml.Controls;
using OndaStudio.Audio.Files;
using OndaStudio.Audio.Midi;
using OndaStudio.Core;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;

namespace OndaStudio.App.ViewModels;

/// <summary>Una entrada de la pestaña «Archivos».</summary>
public sealed record MediaEntry(string Name, string FullPath, MediaKind Kind);

/// <summary>Onda Studio 2.0: vistas, pestañas de pista, bloqueo, gestos sobre clips y archivos del proyecto.</summary>
public sealed partial class MainViewModel
{
    public void StatusMessage(string text) => StatusText = text;

    // ---------- vistas ----------

    private bool _isEditorView, _editorSolo = true;
    private string? _editorClipId, _editorGroupId;

    public bool IsEditorView => _isEditorView;
    public bool IsMultitrackView => !_isEditorView;

    /// <summary>Clip abierto en la vista de edición de onda (se busca por id: deshacer recrea las vistas).</summary>
    public ClipView? EditorClip => Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Data.Id == _editorClipId)
        ?? (_editorGroupId is { } group
            ? Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Data.WaveGroup == group || c.Data.Id == group)
            : null);
    internal string? EditorRegionId => _editorGroupId ?? _editorClipId;

    public event Action? ViewModeChanged;

    /// <summary>En la vista de edición, reproducir suena solo la pista del clip.</summary>
    public bool EditorSolo
    {
        get => _editorSolo;
        set
        {
            if (SetProperty(ref _editorSolo, value)) ApplyEditorSolo();
        }
    }

    public TrackViewModel? TrackOf(ClipView clip) => Tracks.FirstOrDefault(t => t.Clips.Contains(clip));

    public void ShowEditor(ClipView? clip = null)
    {
        clip ??= SelectedClip is { IsMidi: false } selected ? selected
            : SelectedTrack?.Clips.FirstOrDefault(c => !c.IsMidi) ?? Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => !c.IsMidi);
        if (clip is not { IsMidi: false } || TrackOf(clip) is not { } track)
        {
            StatusText = "La vista de edición necesita un clip de audio: graba o importa uno.";
            NotifyView();
            return;
        }
        SelectClip(track, clip);
        _editorClipId = clip.Data.Id;
        _editorGroupId = clip.Data.WaveGroup;
        _isEditorView = true;
        NotifyView();
    }

    public void ShowMultitrack()
    {
        _isEditorView = false;
        NotifyView();
    }

    public void ToggleView()
    {
        if (IsEditorView) ShowMultitrack();
        else ShowEditor();
    }

    private void NotifyView()
    {
        ApplyEditorSolo();
        OnPropertyChanged(nameof(IsEditorView));
        OnPropertyChanged(nameof(IsMultitrackView));
        OnPropertyChanged(nameof(EditorClip));
        OnPropertyChanged(nameof(CanPaste));
        ViewModeChanged?.Invoke();
    }

    /// <summary>Aislamiento temporal de la pista que se edita: no cambia el proyecto ni afecta a la exportación.</summary>
    private void ApplyEditorSolo()
    {
        var target = IsEditorView && EditorSolo && EditorClip is { } clip ? TrackOf(clip) : null;
        foreach (var track in Tracks)
        {
            // La pista editada va en solo: así se oye por sus buses (el solo los mantiene activos) y nada más.
            track.Mix.Solo = target is null ? track.Data.Solo : track == target;
            track.Mix.Mute = target is null ? track.Data.Mute : track != target && !track.IsBus;
        }
    }

    /// <summary>Después de recrear las vistas: si el clip editado ya no existe, se vuelve a la multipista.</summary>
    private void RefreshViewMode()
    {
        if (!IsEditorView) return;
        if (EditorClip is null) ShowMultitrack();
        else NotifyView();
    }

    // ---------- transporte ----------

    public void Play()
    {
        if (!IsPlaying && !IsRecording) PlayStop();
    }

    /// <summary>Detiene y deja el cursor donde iba sonando.</summary>
    public void Pause()
    {
        if (IsRecording || !Engine.IsPlaying) return;
        long position = Engine.Position;
        StopPlayback();
        CursorFrame = position;
        TimelineChanged?.Invoke();
    }

    public void Stop()
    {
        if (IsRecording) ToggleRecord();
        else
        {
            StopPlayback();
            TimelineChanged?.Invoke();
        }
    }

    // ---------- pestañas de pista ----------

    private int _trackTab;

    /// <summary>0 = Vol, 1 = EQ, 2 = Bus.</summary>
    public int TrackTab
    {
        get => _trackTab;
        set
        {
            if (!SetProperty(ref _trackTab, Math.Clamp(value, 0, 2))) return;
            foreach (var track in Tracks) track.Tab = _trackTab;
        }
    }

    public event Action<TrackViewModel>? TrackFxRequested;
    public event Action<TrackViewModel>? TrackDeleteRequested;

    public void RequestTrackFx(TrackViewModel track) => TrackFxRequested?.Invoke(track);

    public void RequestTrackDelete(TrackViewModel track) => TrackDeleteRequested?.Invoke(track);

    // ---------- bloqueo ----------

    private const string LockedMessage = "La pista está bloqueada: quita el candado para cambiarla.";

    private Dictionary<string, string> LockedClips() =>
        Project.Tracks.Where(t => t.Locked).ToDictionary(t => t.Id, t => System.Text.Json.JsonSerializer.Serialize(t.Clips));

    /// <summary>Si una edición tocó una pista bloqueada, se vuelve al estado anterior.</summary>
    private bool RevertIfLocked(Dictionary<string, string> locked, string before)
    {
        bool violated = locked.Any(pair => Project.Tracks.FirstOrDefault(t => t.Id == pair.Key) is not { } track
            || System.Text.Json.JsonSerializer.Serialize(track.Clips) != pair.Value);
        if (!violated) return false;
        Project = EditHistory.Restore(before);
        RebuildViews();
        TimelineChanged?.Invoke();
        StatusText = LockedMessage;
        return true;
    }

    public bool IsLocked(ClipView clip) => TrackOf(clip)?.Locked == true;

    private void OnLockChanged(TrackViewModel track)
    {
        StatusText = track.Locked ? $"«{track.Name}» bloqueada: no se puede mover, editar ni grabar encima." : $"«{track.Name}» desbloqueada.";
        TimelineChanged?.Invoke();
    }

    // ---------- gestos sobre un clip (fundidos y ganancia) ----------

    private string? _gestureBefore;

    /// <summary>Empieza un arrastre sobre un clip: todo el gesto será un solo paso de deshacer.</summary>
    public bool BeginClipGesture(ClipView clip)
    {
        if (!CanEdit || clip.IsMidi) return false;
        if (IsLocked(clip))
        {
            StatusText = LockedMessage;
            return false;
        }
        _gestureBefore = EditHistory.Snapshot(Project);
        return true;
    }

    public void CommitClipGesture(string name)
    {
        if (_gestureBefore is not { } before) return;
        _gestureBefore = null;
        if (before == EditHistory.Snapshot(Project)) return;
        Project.FormatVersion = ProjectStore.CurrentVersion;
        History.Record(name, before, Project);
        // El motor vuelve a leer: lo que ya tenía adelantado en memoria usaba los valores anteriores.
        SyncEngineTracks();
        ProjectChanged();
        NotifyEditing();
        TimelineChanged?.Invoke();
        StatusText = name + " · Ctrl+Z para deshacer";
    }

    public void CancelClipGesture()
    {
        if (_gestureBefore is not { } before) return;
        _gestureBefore = null;
        if (before == EditHistory.Snapshot(Project)) return;
        Project = EditHistory.Restore(before);
        RebuildViews();
    }

    /// <summary>Un cambio directo de un solo paso (valor tecleado, forma de curva).</summary>
    public void ChangeClip(ClipView clip, string name, Action<ClipData> change)
    {
        if (!BeginClipGesture(clip)) return;
        change(clip.Data);
        CommitClipGesture(name);
    }

    public static void SetGain(ClipData clip, double db) => clip.GainDb = Math.Clamp(Math.Round(db, 1), -60, 24);

    /// <summary>
    /// Fundido de entrada o salida: sobre la selección si toca el clip (partiéndolo en sus bordes) o,
    /// sin selección, de un segundo en el extremo del clip.
    /// </summary>
    public void ApplyFade(ClipView clip, bool fadeIn)
    {
        if (clip.IsMidi || TrackOf(clip) is not { } track) return;
        var data = clip.Data;
        if (HasSelection && SelectionStart < data.End && SelectionEnd > data.Start)
            ApplyFadeRange(clip, SelectionStart, SelectionEnd, fadeIn);
        else
            ChangeClip(clip, fadeIn ? "Fundido de entrada" : "Fundido de salida",
                c => ClipEdits.SetFade(c, fadeIn, Math.Min(c.Length, Project.SampleRate)));
    }

    /// <summary>Fundido sobre un tramo de un clip; si el tramo no llega a un extremo, el clip se parte ahí.</summary>
    public void ApplyFadeRange(ClipView clip, long from, long to, bool fadeIn)
    {
        var data = clip.Data;
        if (!CanEdit || clip.IsMidi || TrackOf(clip) is not { } track || Math.Min(to, data.End) <= Math.Max(from, data.Start)) return;
        string? targetId = null;
        Edit(fadeIn ? "Fundido de entrada en la selección" : "Fundido de salida en la selección",
            () => targetId = ClipEdits.FadeRange(track.Data.Clips, data, from, to, fadeIn, track.Data).Id);
        if (targetId is null || Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Data.Id == targetId) is not { } target) return;
        SelectClip(TrackOf(target)!, target);
        if (IsEditorView) ShowEditor(target);
    }

    /// <summary>El clip y sus trozos contiguos (mismo archivo, uno a continuación del otro): lo que muestra el editor.</summary>
    public IReadOnlyList<ClipView> ContiguousRun(ClipView clip)
    {
        if (TrackOf(clip) is not { } track) return [];
        var groupId = clip.Data.WaveGroup;
        var sorted = track.Clips.Where(c => !c.IsMidi && (groupId is null || c.Data.WaveGroup == groupId))
            .OrderBy(c => c.Data.Start).ToList();
        static bool Follows(ClipView a, ClipView b) =>
            a.Data.End == b.Data.Start && (a.Data.WaveGroup is { } group
                ? b.Data.WaveGroup == group
                : b.Data.WaveGroup is null && a.Data.Offset + a.Data.Length == b.Data.Offset
                    && string.Equals(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase));
        int index = sorted.IndexOf(clip), first = index, last = index;
        if (index < 0) return [];
        while (first > 0 && Follows(sorted[first - 1], sorted[first])) first--;
        while (last < sorted.Count - 1 && Follows(sorted[last], sorted[last + 1])) last++;
        return sorted.GetRange(first, last - first + 1);
    }

    public void ToggleInvert()
    {
        if (IsEditorView && WaveSelection() is not null)
        {
            ProcessWaveSelection("Invertir polaridad de la selección", (clip, _, _) => clip.Invert = !clip.Invert);
            return;
        }
        var clips = SelectedClips.Where(c => !c.IsMidi).ToList();
        if (clips.Count == 0)
        {
            StatusText = "Selecciona un clip de audio.";
            return;
        }
        Edit("Invertir polaridad", () => clips.ForEach(c => c.Data.Invert = !c.Data.Invert));
    }

    // ---------- archivos del proyecto ----------

    public event Action? MediaChanged;

    public IReadOnlyList<MediaEntry> MediaEntries()
    {
        if (ProjectPath is null) return [];
        var entries = new Dictionary<string, MediaEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Project.Media)
        {
            string full = ProjectStore.Resolve(ProjectPath, item.File);
            entries[full] = new MediaEntry(item.Name, full, item.Kind);
        }
        // También lo que está colocado en pistas (por ejemplo, las tomas grabadas).
        foreach (var track in Project.Tracks)
        {
            foreach (var clip in track.Clips.Where(c => c.Notes is null && c.File.Length > 0))
            {
                string full = ProjectStore.Resolve(ProjectPath, clip.File);
                if (!entries.ContainsKey(full)) entries[full] = new MediaEntry(clip.Name ?? Path.GetFileNameWithoutExtension(full), full, MediaKind.Audio);
            }
        }
        return entries.Values.ToList();
    }

    private void RegisterMedia(string fullPath, string name, MediaKind kind)
    {
        if (ProjectPath is null) return;
        string stored = kind == MediaKind.Video ? fullPath : ProjectStore.MakeRelative(ProjectPath, fullPath);
        if (Project.Media.Any(m => string.Equals(m.File, stored, StringComparison.OrdinalIgnoreCase))) return;
        Project.Media.Add(new MediaItem { File = stored, Name = name, Kind = kind });
    }

    /// <summary>Copia un .mid a la carpeta del proyecto (para tenerlo en la lista) y devuelve su ruta.</summary>
    private string KeepMidiCopy(string source)
    {
        string folder = Path.Combine(ProjectStore.FolderOf(ProjectPath!), "Midi");
        if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(source)), folder, StringComparison.OrdinalIgnoreCase)) return source;
        Directory.CreateDirectory(folder);
        string name = Path.GetFileNameWithoutExtension(source), extension = Path.GetExtension(source);
        string target = Path.Combine(folder, name + extension);
        for (int i = 2; File.Exists(target); i++) target = Path.Combine(folder, $"{name} ({i}){extension}");
        File.Copy(source, target);
        return target;
    }

    /// <summary>Incorpora un archivo al proyecto sin colocarlo en ninguna pista.</summary>
    public async Task AddMediaAsync(string source)
    {
        if (!CanEdit || ProjectPath is null) return;
        string extension = Path.GetExtension(source).ToLowerInvariant();
        string name = Path.GetFileNameWithoutExtension(source);
        string before = EditHistory.Snapshot(Project);
        try
        {
            if (MidiFiles.Extensions.Contains(extension)) RegisterMedia(KeepMidiCopy(source), name, MediaKind.Midi);
            else
            {
                IsBusy = true;
                _operation = new();
                StatusText = "Importando «" + name + "»…";
                var inspection = await Files.InspectAsync(source, _operation.Token);
                if (inspection.HasVideo) RegisterMedia(source, name, MediaKind.Video);
                else
                {
                    string folder = ProjectStore.AudioFolder(ProjectPath);
                    Directory.CreateDirectory(folder);
                    string target = Path.Combine(folder, name + "-" + Guid.NewGuid().ToString("N")[..8] + ".wav");
                    await Files.ImportAsync(source, target, Project.SampleRate, cancellation: _operation.Token, inspection: inspection);
                    RegisterMedia(target, name, MediaKind.Audio);
                }
            }
            FinishMediaAddition(name, before);
        }
        catch (OperationCanceledException) { StatusText = "Importación cancelada"; }
        catch (Exception ex) { ShowError(ex, "No se pudo agregar el archivo"); }
        finally
        {
            if (IsBusy) { IsBusy = false; _operation?.Dispose(); _operation = null; }
        }
    }

    private void FinishMediaAddition(string name, string before)
    {
        Project.FormatVersion = ProjectStore.CurrentVersion;
        History.Record("Agregar archivo", before, Project);
        SaveNow();
        NotifyEditing();
        OnPropertyChanged(nameof(CanChangeRate));
        StatusText = "«" + name + "» agregado a los archivos del proyecto";
    }

    /// <summary>Coloca un archivo de la lista en una pista (o en una nueva).</summary>
    public async Task PlaceMediaAsync(MediaEntry entry, TrackViewModel? track = null, long? at = null)
    {
        if (!CanEdit || ProjectPath is null) return;
        if (entry.Kind == MediaKind.Video)
        {
            await ImportReferenceVideoAsync(entry.FullPath, at);
            return;
        }
        if (entry.Kind == MediaKind.Midi)
        {
            await ImportMidiAsync(entry.FullPath);
            return;
        }
        if (track is { IsAudio: true, Locked: true })
        {
            StatusText = LockedMessage;
            return;
        }
        long frames;
        int channels;
        try
        {
            var info = WavFile.ReadInfo(entry.FullPath);
            if (info.SampleRate != Project.SampleRate) throw new InvalidDataException("El archivo tiene otra frecuencia que el proyecto.");
            frames = info.Frames;
            channels = Math.Min(2, info.Channels);
        }
        catch (Exception ex)
        {
            ShowError(ex, "No se pudo colocar el archivo");
            return;
        }
        var clip = new ClipData { Name = entry.Name, File = ProjectStore.MakeRelative(ProjectPath, entry.FullPath), Start = at ?? CursorFrame, Length = frames };
        var target = track is { IsAudio: true } ? track.Data : null;
        Edit("Colocar archivo", () =>
        {
            if (target is null)
            {
                target = new TrackData { Name = entry.Name, Channels = channels, Color = TrackViewModel.Palette[Project.Tracks.Count % TrackViewModel.Palette.Length] };
                Project.Tracks.Add(target);
            }
            target.Clips.Add(clip);
        }, clip.Id, autoCrossfades: true);
    }

    // ---------- guardar como ----------

    public async Task SaveAsAsync(string parentFolder, string name)
    {
        if (!CanEdit || ProjectPath is null) return;
        StopPlayback();
        string path;
        try
        {
            IsBusy = true;
            await CaptureCurrentVstStatesAsync();
            SaveNow();
            StatusText = "Copiando el proyecto…";
            var project = EditHistory.Restore(EditHistory.Snapshot(Project));
            string source = ProjectPath;
            path = await Task.Run(() => ProjectStore.SaveAs(project, source, parentFolder, name));
        }
        catch (Exception ex)
        {
            ShowError(ex, "No se pudo guardar el proyecto con otro nombre");
            return;
        }
        finally { IsBusy = false; }
        await LoadProjectAsync(path);
    }
}
