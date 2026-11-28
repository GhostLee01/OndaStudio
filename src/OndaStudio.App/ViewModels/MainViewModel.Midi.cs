using System.Collections.ObjectModel;
using Microsoft.UI.Xaml.Controls;
using OndaStudio.App.Services;
using OndaStudio.Audio.Midi;
using OndaStudio.Core;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Midi;
using OndaStudio.Core.Project;

namespace OndaStudio.App.ViewModels;

/// <summary>Fase 4: teclado MIDI, sonido (SoundFont o integrado), pistas y clips MIDI y editor de notas.</summary>
public sealed partial class MainViewModel
{
    private static readonly MidiInputInfo NoMidiInput = new(-1, "Ninguno");
    private MidiInputPort? _midiPort;
    private bool _midiDisabled;
    private MidiInputInfo? _selectedMidiInput;
    private string _soundFontName = SynthFactory.BuiltIn.Name;
    private ClipView? _pianoRollClip;

    // ---------- teclado MIDI ----------

    public ObservableCollection<MidiInputInfo> MidiInputs { get; } = [];

    public MidiInputInfo? SelectedMidiInput
    {
        get => _selectedMidiInput;
        set
        {
            if (value is null || !SetProperty(ref _selectedMidiInput, value)) return;
            OnPropertyChanged(nameof(MidiInputSummary));
            if (_suppress) return;
            _settings.MidiInputName = value.Index < 0 ? "" : value.Name;
            SaveSettings();
            OpenMidiInput();
        }
    }

    public string MidiInputSummary => _selectedMidiInput is { Index: >= 0 } input ? input.Name : "Sin teclado MIDI";

    public string MidiHint => MidiInputs.Count <= 1
        ? "No se encontró ningún teclado MIDI. Conéctalo por USB y pulsa ⟳ para buscarlo."
        : "Lo que toques suena en la pista MIDI armada o, si no hay ninguna, en la seleccionada.";

    public void RefreshMidiDevices()
    {
        bool previous = _suppress;
        _suppress = true;
        try
        {
            MidiInputs.Clear();
            MidiInputs.Add(NoMidiInput);
            if (!_midiDisabled) foreach (var input in MidiDevices.Inputs()) MidiInputs.Add(input);
            string? wanted = _settings.MidiInputName;
            SelectedMidiInput = wanted == "" ? NoMidiInput
                : MidiInputs.FirstOrDefault(i => i.Index >= 0 && i.Name == wanted) ?? MidiInputs.FirstOrDefault(i => i.Index >= 0) ?? NoMidiInput;
        }
        finally
        {
            _suppress = previous;
        }
        OnPropertyChanged(nameof(MidiHint));
        OpenMidiInput();
    }

    private void OpenMidiInput()
    {
        CloseMidiInput();
        if (_midiDisabled || _selectedMidiInput is not { Index: >= 0 } device) return;
        try
        {
            _midiPort = new MidiInputPort(device);
            _midiPort.Received += Engine.ReceiveMidi;
            StatusText = $"Teclado MIDI: {device.Name}";
        }
        catch (Exception ex)
        {
            ShowError(ex, "No se pudo abrir el teclado MIDI");
        }
    }

    private void CloseMidiInput()
    {
        if (_midiPort is null) return;
        _midiPort.Received -= Engine.ReceiveMidi;
        _midiPort.Dispose();
        _midiPort = null;
    }

    /// <summary>La pista que suena con el teclado: la MIDI armada o, si no hay, la seleccionada si es MIDI.</summary>
    private void UpdateMonitor()
    {
        var target = Tracks.FirstOrDefault(t => t.IsMidi && t.Armed) ?? (SelectedTrack is { IsMidi: true } selected ? selected : null);
        Engine.MonitorTrackId = target?.Id;
    }

    public bool SelectedTrackIsMidi => SelectedTrack?.IsMidi == true;

    /// <summary>Simula un mensaje de teclado (autoprueba) con el instante actual.</summary>
    public void SimulateMidi(int status, int data1, int data2) => Engine.ReceiveMidi(status, data1, data2, System.Diagnostics.Stopwatch.GetTimestamp());

    // ---------- sonido ----------

    public string SoundFontName
    {
        get => _soundFontName;
        private set => SetProperty(ref _soundFontName, value);
    }

    public bool HasSoundFont => Engine.Synths.HasSoundFont;

    private async Task RestoreSoundFontAsync()
    {
        if (_settings.SoundFontPath is { Length: > 0 } path && File.Exists(path)) await LoadSoundFontAsync(path, quiet: true);
    }

    public async Task LoadSoundFontAsync(string path, bool quiet = false)
    {
        StatusText = "Cargando el SoundFont…";
        try
        {
            var factory = await Task.Run(() => SynthFactory.Load(path));
            Engine.SetSynthFactory(factory);
            SoundFontName = factory.Name;
            OnPropertyChanged(nameof(HasSoundFont));
            _settings.SoundFontPath = path;
            SaveSettings();
            StatusText = $"Las pistas MIDI suenan con «{factory.Name}»";
        }
        catch (Exception ex)
        {
            if (quiet) Log.Write($"SoundFont {path}: {ex.Message}");
            else ShowError(ex, "No se pudo cargar el SoundFont");
            StatusText = "Se usa el sintetizador integrado";
        }
    }

    public void UseBuiltInSynth()
    {
        Engine.SetSynthFactory(SynthFactory.BuiltIn);
        SoundFontName = SynthFactory.BuiltIn.Name;
        OnPropertyChanged(nameof(HasSoundFont));
        _settings.SoundFontPath = null;
        SaveSettings();
        StatusText = "Las pistas MIDI suenan con el sintetizador integrado";
    }

    // ---------- pistas y clips MIDI ----------

    public void AddMidiTrack(bool drums = false)
    {
        if (!CanEdit) return;
        string before = EditHistory.Snapshot(Project);
        int n = Tracks.Count;
        var data = new TrackData
        {
            Name = drums ? "Batería" : $"MIDI {Tracks.Count(t => t.IsMidi) + 1}",
            Channels = 2,
            IsMidi = true,
            Drums = drums,
            Program = 0,
            Color = TrackViewModel.Palette[n % TrackViewModel.Palette.Length],
        };
        Project.Tracks.Add(data);
        Project.FormatVersion = ProjectStore.CurrentVersion;
        var vm = CreateTrackViewModel(data);
        Tracks.Add(vm);
        SelectedTrack = vm;
        SelectedClip = null;
        SyncEngineTracks();
        TracksStructureChanged();
        History.Record(drums ? "Agregar batería MIDI" : "Agregar pista MIDI", before, Project);
        NotifyEditing();
        StatusText = "Pista MIDI lista: toca tu teclado, graba con R o haz doble clic en la pista para escribir notas.";
    }

    /// <summary>Crea un clip MIDI vacío de 4 compases (al inicio del compás) y abre el editor de notas.</summary>
    public void CreateMidiClip(TrackViewModel? track = null, long? at = null)
    {
        if (!CanEdit) return;
        track ??= SelectedTrack;
        if (track is not { IsMidi: true })
        {
            StatusText = "Selecciona una pista MIDI (o agrega una en Pistas › Agregar pista MIDI).";
            return;
        }
        if (track.Locked)
        {
            StatusText = LockedMessage;
            return;
        }
        double bar = Tempo.FramesPerBar(Project.SampleRate);
        long start = (long)Math.Round(Math.Floor((at ?? CursorFrame) / bar) * bar);
        var clip = new ClipData { Name = "Clip MIDI", Start = start, Length = (long)Math.Round(bar * 4), Notes = [] };
        var view = new ClipView(clip, "");
        EditInPlace("Nuevo clip MIDI", () =>
        {
            track.Data.Clips.Add(clip);
            track.Clips.Add(view);
        });
        SelectClip(track, view);
        OpenPianoRoll(view);
    }

    /// <summary>Importa un .mid: una pista MIDI por pista y canal. En un proyecto vacío adopta su tempo y compás.</summary>
    public async Task ImportMidiAsync(string path)
    {
        if (!CanEdit || ProjectPath is null) return;
        StopPlayback();
        ImportedMidiFile file;
        try
        {
            int rate = Project.SampleRate;
            file = await Task.Run(() => MidiFiles.Import(path, rate));
        }
        catch (Exception ex)
        {
            ShowError(ex, "No se pudo importar el archivo MIDI");
            return;
        }
        bool empty = Tracks.All(t => t.Clips.Count == 0);
        long at = empty ? 0 : CursorFrame;
        string name = Path.GetFileNameWithoutExtension(path);
        var clips = file.Tracks.Select(t => new ClipData { Name = name, Start = at, Length = Math.Max(1, t.Length), Notes = t.Notes }).ToList();
        string kept = path;
        try { kept = KeepMidiCopy(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Services.Log.Write($"No se copió el .mid al proyecto: {ex.Message}"); }
        Edit("Importar MIDI", () =>
        {
            RegisterMedia(kept, name, MediaKind.Midi);
            if (empty)
            {
                Project.Bpm = file.Bpm;
                Project.BeatsPerBar = file.BeatsPerBar;
                Project.BeatUnit = file.BeatUnit;
                // Las pistas vacías (la «Pista 1» inicial) dejan su lugar a las del archivo.
                Project.Tracks.RemoveAll(t => t.Clips.Count == 0 && !t.IsBus);
            }
            for (int i = 0; i < file.Tracks.Count; i++)
            {
                var imported = file.Tracks[i];
                Project.Tracks.Add(new TrackData
                {
                    Name = imported.Name,
                    IsMidi = true,
                    Channels = 2,
                    Program = imported.Program,
                    Drums = imported.Drums,
                    Color = TrackViewModel.Palette[Project.Tracks.Count % TrackViewModel.Palette.Length],
                    Clips = [clips[i]],
                });
            }
        }, clips[0].Id);
        foreach (string property in new[] { nameof(Bpm), nameof(BpmText), nameof(SignatureIndex), nameof(SignatureText), nameof(TempoText) }) OnPropertyChanged(property);
        TimelineChanged?.Invoke();
        StatusText = $"MIDI importado: {file.Tracks.Count} pista(s), {file.Tracks.Sum(t => t.Notes.Count)} notas";
    }

    /// <summary>Guarda las pistas MIDI como un archivo .mid (con el tempo del proyecto).</summary>
    public void ExportMidi(string path)
    {
        var tracks = Tracks.Where(t => t.IsMidi).Select(t =>
        {
            // Las notas pasan a la línea de tiempo (solo lo que suena dentro de cada clip).
            var notes = t.Data.Clips.Where(c => c.Notes is not null && !c.Muted).SelectMany(c => c.Notes!
                .Where(n => n.Start >= c.Offset && n.Start < c.Offset + c.Length)
                .Select(n => new MidiNote { Start = c.Start + n.Start - c.Offset, Length = Math.Min(n.End, c.Offset + c.Length) - n.Start, Key = n.Key, Velocity = n.Velocity }))
                .OrderBy(n => n.Start).ToList();
            return ((IReadOnlyList<MidiNote>)notes, t.Data.Program, t.Data.Drums, t.Name);
        }).ToList();
        if (tracks.Count == 0)
        {
            StatusText = "No hay pistas MIDI para exportar.";
            return;
        }
        try
        {
            MidiFiles.Export(path, tracks, Project.Bpm, Project.SampleRate);
            ShowMessage("MIDI exportado", path, InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowError(ex, "No se pudo exportar el MIDI");
        }
    }

    // ---------- editor de notas ----------

    public ClipView? PianoRollClip => _pianoRollClip;
    public bool IsPianoRollOpen => _pianoRollClip is not null;
    public TrackViewModel? PianoRollTrack => _pianoRollClip is { } clip ? Tracks.FirstOrDefault(t => t.Clips.Contains(clip)) : null;

    public string PianoRollTitle => _pianoRollClip is { } clip && PianoRollTrack is { } track
        ? $"{clip.Title}  ·  {track.Name}  ·  {GeneralMidi.NameOf(track.Data.Program, track.Data.Drums)}  ·  {SoundFontName}"
        : "";

    /// <summary>El clip del editor cambió por fuera (deshacer, recarga): hay que redibujar.</summary>
    public event Action? PianoRollChanged;

    private double _pianoRollHeight = 300;
    private double _windowHeight = 940;
    private bool _pianoRollLarge;

    public double PianoRollHeight
    {
        get => _pianoRollHeight;
        set => SetProperty(ref _pianoRollHeight, Math.Clamp(value, 200, 640));
    }

    // El editor de notas se adapta al alto de la ventana: en pantallas bajas deja sitio a las pistas.
    private double SmallPianoRoll => Math.Clamp(_windowHeight * 0.36, 200, 300);
    private double LargePianoRoll => Math.Clamp(_windowHeight * 0.58, 260, 480);

    public void SetWindowHeight(double height)
    {
        if (height <= 0 || Math.Abs(height - _windowHeight) < 1) return;
        _windowHeight = height;
        PianoRollHeight = _pianoRollLarge ? LargePianoRoll : SmallPianoRoll;
    }

    public void TogglePianoRollSize()
    {
        _pianoRollLarge = !_pianoRollLarge;
        PianoRollHeight = _pianoRollLarge ? LargePianoRoll : SmallPianoRoll;
    }

    public void OpenPianoRoll(ClipView? clip = null)
    {
        clip ??= SelectedClip;
        if (clip is not { IsMidi: true })
        {
            StatusText = "Selecciona un clip MIDI (o haz doble clic en una pista MIDI para crear uno).";
            return;
        }
        _pianoRollClip = clip;
        NotifyPianoRoll();
        StatusText = "Editor de notas: clic escribe · arrastra para mover · borde derecho: duración · clic derecho borra";
    }

    public void ClosePianoRoll()
    {
        if (_pianoRollClip is null) return;
        _pianoRollClip = null;
        NotifyPianoRoll();
    }

    private void NotifyPianoRoll()
    {
        OnPropertyChanged(nameof(PianoRollClip));
        OnPropertyChanged(nameof(IsPianoRollOpen));
        OnPropertyChanged(nameof(PianoRollTitle));
        PianoRollChanged?.Invoke();
    }

    /// <summary>Estado antes de un gesto del editor (para poder deshacerlo).</summary>
    public string BeginNoteEdit() => EditHistory.Snapshot(Project);

    /// <summary>Termina un gesto del editor: ordena, registra en el historial y actualiza el motor (sin detener la reproducción).</summary>
    public void CommitNoteEdit(string before, string name)
    {
        if (_pianoRollClip is not { } clip || clip.Data.Notes is not { } notes) return;
        notes.Sort(MidiNoteOrder.Instance);
        if (IsLocked(clip))
        {
            Project = EditHistory.Restore(before);
            RebuildViews();
            StatusText = LockedMessage;
            return;
        }
        Project.FormatVersion = ProjectStore.CurrentVersion;
        History.Record(name, before, Project);
        SyncEngineTracks();
        ProjectChanged();
        NotifyEditing();
        OnPropertyChanged(nameof(CanExport));
        TimelineChanged?.Invoke();
        StatusText = name + " · Ctrl+Z para deshacer";
    }

    /// <summary>Hace sonar una nota en la pista del editor (teclado lateral o al escribir una nota).</summary>
    public void PreviewNote(int key, int velocity)
    {
        if (PianoRollTrack is not { } track) return;
        if (!Engine.IsOpen && !EnsureEngine()) return;
        Engine.PreviewNote(track.Id, key, velocity);
    }

    /// <summary>Duración de un compás y de un tiempo en frames (para la cuadrícula del editor).</summary>
    public double FramesPerBar => Tempo.FramesPerBar(Project.SampleRate);
    public double FramesPerWholeNote => Tempo.FramesPerBeat(Project.SampleRate) * Project.BeatUnit;
}
