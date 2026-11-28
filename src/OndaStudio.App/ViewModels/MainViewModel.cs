using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using NAudio.Wave;
using OndaStudio.App.Services;
using OndaStudio.Audio;
using OndaStudio.Audio.Engine;
using OndaStudio.Audio.Files;
using OndaStudio.Core;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Mixing;
using OndaStudio.Core.Project;

namespace OndaStudio.App.ViewModels;

public sealed record DeviceOption(string Id, string Name, int Channels);

/// <summary>Estado y acciones de la ventana principal (Fase 2: multipista y metrónomo).</summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    /// <summary>Alto inicial de cada pista (compacto: caben 6–8 en pantalla).</summary>
    public const double TrackHeight = 80;

    public static readonly int[] Rates = [44100, 48000, 88200, 96000, 176400, 192000];
    /// <summary>Tamaños de búfer en ms; 0 = automático (el mínimo que el equipo sostiene sin cortes).</summary>
    public static readonly double[] Buffers = [0, 2, 3, 5, 10, 20, 50];
    private static readonly AudioBackend[] Backends = [AudioBackend.WasapiShared, AudioBackend.WasapiExclusive, AudioBackend.Asio];
    private static readonly SampleFormat[] Formats = [SampleFormat.Pcm16, SampleFormat.Pcm24, SampleFormat.Float32];
    private static readonly (int Beats, int Unit)[] Signatures = [(2, 4), (3, 4), (4, 4), (5, 4), (6, 8), (7, 8), (12, 8)];

    private readonly DispatcherQueue _ui;
    private readonly AppSettings _settings;
    private readonly DispatcherQueueTimer _saveTimer;
    private readonly Dictionary<string, PeakStore> _peaks = new(StringComparer.OrdinalIgnoreCase);
    private readonly float[] _inputPeaks = new float[64];
    private bool _persist = true;
    private AudioBackend? _backendOverride;
    private SimulatedInput _simulatedInput = SimulatedInput.Tone;
    private bool _suppress;
    private int _loading;
    private readonly BufferTuner _bufferTuner;
    private bool _bufferRaisePending;
    private double _lastHealthCheck;
    private double _healthClock;

    public MainViewModel()
    {
        _ui = DispatcherQueue.GetForCurrentThread();
        _settings = SettingsStore.Load();
        OndaStudio.Audio.Vst3.VstHost.UseCatalog(VstPlugins);
        _backendIndex = Math.Max(0, Array.IndexOf(Backends, _settings.Backend));
        _bufferIndex = Array.IndexOf(Buffers, _settings.BufferMs) is var b && b >= 0 ? b : Array.IndexOf(Buffers, 10.0);
        _bufferTuner = new BufferTuner(_settings.AutoBufferMs);
        _formatIndex = Math.Max(0, Array.IndexOf(Formats, _settings.Format));
        _limitEnabled = _settings.LimitEnabled;
        _limitMinutes = _settings.LimitMinutes;
        _latencyOffsetMs = _settings.LatencyOffsetMs;

        _saveTimer = _ui.CreateTimer();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(400);
        _saveTimer.IsRepeating = false;
        _saveTimer.Tick += (_, _) => SaveNow();

        Engine.DeviceFailed += ex => _ui.TryEnqueue(() => _ = OnDeviceFailedAsync(ex));
        Engine.AutoStopRequested += msg => _ui.TryEnqueue(async () =>
        {
            await StopRecordingAsync();
            ShowMessage("Grabación detenida", msg, InfoBarSeverity.Warning);
        });
        RefreshDevices();
    }

    public AudioEngine Engine { get; } = new();
    public ObservableCollection<TrackViewModel> Tracks { get; } = [];
    public ProjectData Project { get; private set; } = new();
    public string? ProjectPath { get; private set; }

    /// <summary>Cambió algo de la línea de tiempo (pistas, clips, tempo): hay que redibujar.</summary>
    public event Action? TimelineChanged;

    public TempoMap Tempo => new(Project.Bpm, Project.BeatsPerBar, Project.BeatUnit);
    public string ProjectName => Project.Name;
    public bool HasTracks => Tracks.Count > 0;
    public bool HasNoTracks => Tracks.Count == 0 && !HasReferenceVideo;
    public double TracksHeight => Math.Max(1, Tracks.Count * LaneHeight);
    public long ProjectEnd => Tracks.Count == 0 ? 0 : Tracks.Max(t => t.EndFrame);
    public bool IsLoadingPeaks => _loading > 0;

    // ---------- opciones ----------

    public string[] BackendNames { get; } = ["WASAPI compartido", "WASAPI exclusivo", "ASIO"];
    public string[] RateNames { get; } = Rates.Select(r => $"{r / 1000.0:0.#} kHz").ToArray();
    public string[] FormatNames { get; } = ["16 bits (calidad CD)", "24 bits (estudio)", "32 bits flotante"];
    public string[] SignatureNames { get; } = Signatures.Select(s => $"{s.Beats}/{s.Unit}").ToArray();
    public string[] CountInNames { get; } = ["Sin conteo", "1 compás", "2 compases"];
    public string[] BufferNames { get; } = Buffers.Select(b => b switch
    {
        0 => "Automático (el mínimo sin cortes)",
        <= 3 => $"{b:0.#} ms (mínimo; puede cortar en equipos lentos)",
        10 => $"{b:0.#} ms (recomendado)",
        _ => $"{b:0.#} ms",
    }).ToArray();

    public ObservableCollection<DeviceOption> InputDevices { get; } = [];
    public ObservableCollection<DeviceOption> OutputDevices { get; } = [];

    private AudioBackend Backend => Backends[BackendIndex];
    public bool IsAsio => Backend == AudioBackend.Asio;
    public bool IsNotAsio => !IsAsio;

    private int _backendIndex;
    public int BackendIndex
    {
        get => _backendIndex;
        set
        {
            if (value < 0 || !SetProperty(ref _backendIndex, value)) return;
            ResetAutoBuffer();
            _settings.Backend = Backend;
            SaveSettings();
            RefreshDevices();
            OnPropertyChanged(nameof(IsAsio));
            OnPropertyChanged(nameof(IsNotAsio));
            OnPropertyChanged(nameof(BackendHint));
            OnPropertyChanged(nameof(BackendShortName));
            OnPropertyChanged(nameof(InputDeviceSummary));
            ReopenEngine();
        }
    }

    public string BackendHint => Backend switch
    {
        AudioBackend.WasapiShared => "Convive con otras apps. Windows convierte la frecuencia si el dispositivo usa otra.",
        AudioBackend.WasapiExclusive => "Acceso directo: menor latencia y sin conversiones. Otras apps no podrán usar el dispositivo mientras Onda Studio esté abierto.",
        _ => "La menor latencia: entrada y salida en el mismo ciclo del driver. El búfer se cambia en el panel del driver.",
    };

    private DeviceOption? _selectedInputDevice;
    public DeviceOption? SelectedInputDevice
    {
        get => _selectedInputDevice;
        set
        {
            if (!SetProperty(ref _selectedInputDevice, value)) return;
            OnPropertyChanged(nameof(InputDeviceSummary));
            if (value is null) return;
            if (IsAsio) _settings.AsioDriver = value.Id;
            else _settings.InputDeviceId = value.Id;
            SaveSettings();
            ReopenEngine();
        }
    }

    private DeviceOption? _selectedOutputDevice;
    public DeviceOption? SelectedOutputDevice
    {
        get => _selectedOutputDevice;
        set
        {
            if (!SetProperty(ref _selectedOutputDevice, value) || value is null) return;
            if (_settings.OutputDeviceId != value.Id) ResetAutoBuffer();
            _settings.OutputDeviceId = value.Id;
            SaveSettings();
            ReopenEngine();
        }
    }

    private int _bufferIndex;
    public int BufferIndex
    {
        get => _bufferIndex;
        set
        {
            if (value < 0 || !SetProperty(ref _bufferIndex, value)) return;
            _settings.BufferMs = Buffers[value];
            SaveSettings();
            OnPropertyChanged(nameof(BufferHint));
            ReopenEngine();
        }
    }

    private int _formatIndex;
    public int FormatIndex
    {
        get => _formatIndex;
        set
        {
            if (value < 0 || !SetProperty(ref _formatIndex, value)) return;
            _settings.Format = Formats[value];
            SaveSettings();
            OnPropertyChanged(nameof(RecordingSummary));
        }
    }

    private double _latencyOffsetMs;
    public double LatencyOffsetMs
    {
        get => _latencyOffsetMs;
        set
        {
            double v = double.IsFinite(value) ? Math.Clamp(Math.Round(value, 1), -200, 200) : 0;
            if (!SetProperty(ref _latencyOffsetMs, v)) return;
            _settings.LatencyOffsetMs = v;
            SaveSettings();
        }
    }

    private bool _limitEnabled;
    public bool LimitEnabled
    {
        get => _limitEnabled;
        set
        {
            if (!SetProperty(ref _limitEnabled, value)) return;
            _settings.LimitEnabled = value;
            SaveSettings();
        }
    }

    private double _limitMinutes;
    public double LimitMinutes
    {
        get => _limitMinutes;
        set
        {
            double v = double.IsFinite(value) ? Math.Clamp(Math.Round(value), 1, 1440) : 60;
            if (!SetProperty(ref _limitMinutes, v)) return;
            _settings.LimitMinutes = (int)v;
            SaveSettings();
        }
    }

    // ---------- proyecto: frecuencia, tempo y metrónomo ----------

    public int RateIndex
    {
        get => Array.IndexOf(Rates, Project.SampleRate);
        set
        {
            if (value < 0 || Rates[value] == Project.SampleRate) return;
            if (!CanChangeRate)
            {
                OnPropertyChanged();
                return;
            }
            Project.SampleRate = Rates[value];
            _settings.DefaultSampleRate = Rates[value];
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(RecordingSummary));
            ProjectChanged();
            ReopenEngine();
            TimelineChanged?.Invoke();
        }
    }

    public bool CanChangeRate => CanEdit && !HasReferenceVideo && Tracks.All(t => t.Clips.Count == 0);

    public double Bpm
    {
        get => Project.Bpm;
        set
        {
            double v = double.IsFinite(value) ? Math.Clamp(Math.Round(value, 1), 20, 300) : 120;
            if (v == Project.Bpm) return;
            Project.Bpm = v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TempoText));
            OnPropertyChanged(nameof(BpmText));
            ApplyTempo();
            ProjectChanged();
            TimelineChanged?.Invoke();
        }
    }

    public int SignatureIndex
    {
        get => Math.Max(0, Array.IndexOf(Signatures, (Project.BeatsPerBar, Project.BeatUnit)));
        set
        {
            if (value < 0 || Signatures[value] == (Project.BeatsPerBar, Project.BeatUnit)) return;
            (Project.BeatsPerBar, Project.BeatUnit) = Signatures[value];
            OnPropertyChanged();
            OnPropertyChanged(nameof(TempoText));
            OnPropertyChanged(nameof(SignatureText));
            ApplyTempo();
            ProjectChanged();
            TimelineChanged?.Invoke();
        }
    }

    public string TempoText => $"{Project.Bpm:0.#} BPM · {Project.BeatsPerBar}/{Project.BeatUnit}";

    public bool MetronomeOn
    {
        get => Project.MetronomeOn;
        set
        {
            if (value == Project.MetronomeOn) return;
            Project.MetronomeOn = value;
            Engine.MetronomeEnabled = value;
            OnPropertyChanged();
            ProjectChanged();
        }
    }

    public double MetronomeVolume
    {
        get => Math.Round(Project.MetronomeVolume * 100);
        set
        {
            double v = Math.Clamp(value, 0, 100) / 100;
            if (v == Project.MetronomeVolume) return;
            Project.MetronomeVolume = v;
            Engine.MetronomeVolume = (float)v;
            OnPropertyChanged();
            ProjectChanged();
        }
    }

    public int CountInIndex
    {
        get => Math.Clamp(Project.CountInBars, 0, 2);
        set
        {
            if (value < 0 || value == Project.CountInBars) return;
            Project.CountInBars = value;
            OnPropertyChanged();
            ProjectChanged();
        }
    }

    private void ApplyTempo()
    {
        Engine.Metronome.Tempo = Tempo;
        Engine.MetronomeEnabled = Project.MetronomeOn && _rackPreview is null;
        Engine.MetronomeVolume = (float)Project.MetronomeVolume;
        SyncRackProcessors();
    }

    // ---------- estado ----------

    private bool _engineOk;
    public bool EngineOk
    {
        get => _engineOk;
        private set => SetProperty(ref _engineOk, value);
    }

    private string _engineInfo = "";
    public string EngineInfo
    {
        get => _engineInfo;
        private set => SetProperty(ref _engineInfo, value);
    }

    private string _latencyText = "";
    public string LatencyText
    {
        get => _latencyText;
        private set => SetProperty(ref _latencyText, value);
    }

    private bool _isRecording;
    public bool IsRecording
    {
        get => _isRecording;
        private set
        {
            if (!SetProperty(ref _isRecording, value)) return;
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanChangeRate));
            OnPropertyChanged(nameof(RecordButtonText));
            OnPropertyChanged(nameof(ShowGettingStarted));
            NotifyEditing();
        }
    }

    public bool CanEdit => !IsRecording && !IsBusy;

    private bool _isPlaying;
    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (!SetProperty(ref _isPlaying, value)) return;
            OnPropertyChanged(nameof(PlayGlyph));
            OnPropertyChanged(nameof(PlayButtonText));
        }
    }

    public string PlayGlyph => IsPlaying ? "" : "";
    public string PlayButtonText => IsPlaying ? "Detener" : "Reproducir";
    public string RecordButtonText => IsRecording ? "Terminar" : "Grabar";

    /// <summary>Guía de primeros pasos: hay pistas pero todavía nada grabado.</summary>
    public bool ShowGettingStarted => HasTracks && !HasReferenceVideo && !IsRecording && Tracks.All(t => t.Clips.Count == 0);

    // ---------- textos de los botones desplegables ----------

    public string BpmText => $"{Project.Bpm:0.#} BPM";
    public string SignatureText => $"Compás {Project.BeatsPerBar}/{Project.BeatUnit}";
    public string RecordingSummary => $"{Project.SampleRate / 1000.0:0.#} kHz · {Formats[FormatIndex].Label()}";

    public string InputDeviceSummary
    {
        get
        {
            string? name = SelectedInputDevice?.Name.Replace(" (predeterminado)", "");
            if (string.IsNullOrEmpty(name)) return "Sin entrada";
            int paren = name.IndexOf('(');
            if (paren > 0 && name.EndsWith(')')) name = name[(paren + 1)..^1]; // «Micrófono (Yeti Stereo Microphone)» → «Yeti Stereo Microphone»
            return name;
        }
    }

    public string BackendShortName => (_backendOverride ?? Backend) switch
    {
        AudioBackend.WasapiShared => "WASAPI compartido",
        AudioBackend.WasapiExclusive => "WASAPI exclusivo",
        AudioBackend.Asio => "ASIO",
        _ => "Simulado",
    };

    // ---------- límite de grabación ----------

    private static readonly int[] LimitOptions = [0, 15, 30, 60, 120, 240];
    public string[] LimitNames { get; } = ["Sin límite", "15 minutos", "30 minutos", "1 hora", "2 horas", "4 horas"];

    public int LimitIndex
    {
        get
        {
            if (!LimitEnabled) return 0;
            int best = 1;
            for (int i = 1; i < LimitOptions.Length; i++)
                if (Math.Abs(LimitOptions[i] - LimitMinutes) < Math.Abs(LimitOptions[best] - LimitMinutes)) best = i;
            return best;
        }
        set
        {
            if (value < 0) return;
            if (value == 0) LimitEnabled = false;
            else
            {
                LimitMinutes = LimitOptions[value];
                LimitEnabled = true;
            }
            OnPropertyChanged();
        }
    }

    // ---------- marcar el tempo ----------

    private readonly List<long> _taps = [];

    /// <summary>Calcula el tempo a partir de clics seguidos (promedio de los últimos intervalos).</summary>
    public void TapTempo()
    {
        long now = Stopwatch.GetTimestamp();
        if (_taps.Count > 0 && Stopwatch.GetElapsedTime(_taps[^1], now).TotalSeconds > 2) _taps.Clear();
        _taps.Add(now);
        if (_taps.Count > 5) _taps.RemoveAt(0);
        if (_taps.Count < 2) return;
        double seconds = Stopwatch.GetElapsedTime(_taps[0], now).TotalSeconds / (_taps.Count - 1);
        if (seconds > 0) Bpm = Math.Round(60 / seconds);
    }

    private long _cursorFrame;
    public long CursorFrame
    {
        get => _cursorFrame;
        set
        {
            if (!SetProperty(ref _cursorFrame, Math.Max(0, value))) return;
            Project.Cursor = _cursorFrame;
            ProjectChanged();
        }
    }

    /// <summary>Posición que suena (se lee en cada fotograma, sin notificar).</summary>
    public long? PlayheadFrame { get; private set; }

    private string _clockText = TimeFormat.Clock(0);
    public string ClockText
    {
        get => _clockText;
        private set => SetProperty(ref _clockText, value);
    }

    private string _barBeatText = "Compás 1 · 1";
    public string BarBeatText
    {
        get => _barBeatText;
        private set => SetProperty(ref _barBeatText, value);
    }

    private string _clockMode = "idle";
    public string ClockMode
    {
        get => _clockMode;
        private set => SetProperty(ref _clockMode, value);
    }

    private string _statusText = "Listo";
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private string _warningText = "";
    public string WarningText
    {
        get => _warningText;
        private set => SetProperty(ref _warningText, value);
    }

    private TrackViewModel? _selectedTrack;
    public TrackViewModel? SelectedTrack
    {
        get => _selectedTrack;
        set
        {
            if (_selectedTrack is not null) _selectedTrack.IsSelected = false;
            SetProperty(ref _selectedTrack, value);
            if (value is not null) value.IsSelected = true;
            UpdateMonitor();
            OnPropertyChanged(nameof(SelectedTrackIsMidi));
            TimelineChanged?.Invoke();
        }
    }

    // ---------- mensajes ----------

    private bool _infoOpen;
    public bool InfoOpen
    {
        get => _infoOpen;
        set => SetProperty(ref _infoOpen, value);
    }

    private string _infoTitle = "";
    public string InfoTitle
    {
        get => _infoTitle;
        private set => SetProperty(ref _infoTitle, value);
    }

    private string _infoMessage = "";
    public string InfoMessage
    {
        get => _infoMessage;
        private set => SetProperty(ref _infoMessage, value);
    }

    private InfoBarSeverity _infoSeverity;
    public InfoBarSeverity InfoSeverity
    {
        get => _infoSeverity;
        private set => SetProperty(ref _infoSeverity, value);
    }

    public void ShowMessage(string title, string message, InfoBarSeverity severity)
    {
        InfoTitle = title;
        InfoMessage = message;
        InfoSeverity = severity;
        InfoOpen = true;
    }

    private void ShowError(Exception ex, string title)
    {
        Log.Write($"{title}: {ex}");
        ShowMessage(title, ex.Message, InfoBarSeverity.Error);
    }

    // ---------- dispositivos y motor ----------

    public void RefreshDevices()
    {
        bool previous = _suppress;
        _suppress = true;
        try
        {
            InputDevices.Clear();
            if (IsAsio)
            {
                foreach (string driver in DeviceCatalog.AsioDrivers()) InputDevices.Add(new DeviceOption(driver, driver, 0));
            }
            else
            {
                foreach (var d in DeviceCatalog.CaptureDevices())
                    InputDevices.Add(new DeviceOption(d.Id, d.IsDefault ? $"{d.Name} (predeterminado)" : d.Name, d.Channels));
            }
            string? wanted = IsAsio ? _settings.AsioDriver : _settings.InputDeviceId;
            SelectedInputDevice = InputDevices.FirstOrDefault(d => d.Id == wanted) ?? InputDevices.FirstOrDefault();

            OutputDevices.Clear();
            foreach (var d in DeviceCatalog.RenderDevices())
                OutputDevices.Add(new DeviceOption(d.Id, d.IsDefault ? $"{d.Name} (predeterminado)" : d.Name, d.Channels));
            SelectedOutputDevice = OutputDevices.FirstOrDefault(d => d.Id == _settings.OutputDeviceId) ?? OutputDevices.FirstOrDefault();
            OnPropertyChanged(nameof(DeviceHint));
            OnPropertyChanged(nameof(HasDeviceHint));
        }
        finally
        {
            _suppress = previous;
        }
    }

    public bool HasDeviceHint => InputDevices.Count == 0;

    public string DeviceHint => InputDevices.Count > 0 ? "" : IsAsio
        ? "No hay drivers ASIO instalados. Instala el de tu interfaz (o ASIO4ALL / FlexASIO)."
        : "No se encontró ninguna entrada de audio. Conecta un micrófono o revisa Configuración › Privacidad › Micrófono.";

    private EngineSettings BuildEngineSettings() => new()
    {
        Backend = _backendOverride ?? Backend,
        InputDeviceId = SelectedInputDevice?.Id,
        OutputDeviceId = SelectedOutputDevice?.Id,
        SampleRate = Project.SampleRate,
        BufferMs = IsAutoBuffer ? _bufferTuner.CurrentMs : Buffers[BufferIndex],
        SimulatedInput = _simulatedInput,
        SimulatedRealTime = true,
    };

    private void ReopenEngine()
    {
        if (_suppress || IsRecording || ProjectPath is null) return;
        OpenEngine();
    }

    /// <summary>Abre (o reabre) el audio con la configuración actual.</summary>
    public void OpenEngine()
    {
        if (IsRecording) return;
        IsPlaying = false;
        bool needInput = NeedsInput;
        try
        {
            Engine.Open(BuildEngineSettings(), withInput: needInput);
            EngineOk = true;
        }
        catch (Exception ex) when (needInput)
        {
            // Si falla la entrada, al menos se abre la salida para poder escuchar.
            foreach (var t in Tracks.Where(t => t.IsAudio))
            {
                t.SetArmedSilently(false);
                t.SetMonitoringSilently(false);
            }
            ShowError(ex, "No se pudo abrir la entrada de audio");
            try
            {
                Engine.Open(BuildEngineSettings(), withInput: false);
                EngineOk = true;
            }
            catch (Exception ex2)
            {
                EngineOk = false;
                ShowError(ex2, "No se pudo abrir el audio");
            }
        }
        catch (Exception ex)
        {
            EngineOk = false;
            ShowError(ex, "No se pudo abrir el audio");
        }
        ApplyTempo();
        SyncEngineTracks();
        RefreshTrackInputs();
        UpdateEngineTexts();
    }

    public void RestartAudio()
    {
        if (IsRecording) return;
        RefreshDevices();
        OpenEngine();
        if (EngineOk) ShowMessage("Audio reiniciado", Engine.OutputDescription, InfoBarSeverity.Success);
    }

    public void ShowAsioPanel()
    {
        if (SelectedInputDevice is not { } driver) return;
        try
        {
            Engine.ShowAsioControlPanel(driver.Id);
            ShowMessage("Panel del driver ASIO", "Si cambias el tamaño de búfer, pulsa «Reiniciar audio» para aplicarlo.", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            ShowError(ex, "No se pudo abrir el panel del driver ASIO");
        }
    }

    private void UpdateEngineTexts()
    {
        if (!Engine.IsOpen)
        {
            EngineInfo = "Audio apagado. Revisa los dispositivos y pulsa «Reiniciar audio».";
            LatencyText = "";
            return;
        }
        EngineInfo = Engine.InputEnabled ? $"{Engine.OutputDescription}\n{Engine.InputDescription}" : $"{Engine.OutputDescription}\nEntrada: se activa al armar una pista.";
        LatencyText = Engine.InputEnabled
            ? $"Latencia: salida {Engine.OutputLatencyMs:0.#} ms + entrada {Engine.InputLatencyMs:0.#} ms. Se compensa sola al grabar."
            : $"Latencia de salida: {Engine.OutputLatencyMs:0.#} ms.";
        OnPropertyChanged(nameof(BufferHint));
        UpdateLatencyStatus();
    }

    private int InputChannelCount => Engine.InputChannels > 0 ? Engine.InputChannels : SelectedInputDevice?.Channels is > 0 and var c ? c : 2;

    private void RefreshTrackInputs()
    {
        foreach (var t in Tracks) t.RefreshInputOptions(InputChannelCount);
    }

    private void OnArmChanged(TrackViewModel track)
    {
        UpdateMonitor();
        if (_suppress || !Engine.IsOpen) return;
        try
        {
            // El micrófono solo se abre si hay pistas de audio armadas (las MIDI usan el teclado).
            bool input = NeedsInput || (IsRecording && Engine.InputEnabled);
            if (input != Engine.InputEnabled) Engine.EnableInput(input);
            RefreshTrackInputs();
        }
        catch (Exception ex)
        {
            track.SetArmedSilently(false);
            track.SetMonitoringSilently(false);
            ShowError(ex, "No se pudo abrir la entrada de audio");
        }
        UpdateEngineTexts();
    }

    private async Task OnDeviceFailedAsync(Exception ex)
    {
        if (IsRecording) await StopRecordingAsync();
        Engine.Close();
        EngineOk = false;
        IsPlaying = false;
        PlayheadFrame = null;
        UpdateEngineTexts();
        ShowError(ex, "Se perdió el dispositivo de audio");
        RefreshDevices();
    }

    /// <param name="routingOnly">
    /// Solo cambió el ruteo (salidas, envíos, buses o grupos): el motor arma un grafo nuevo sin detener el transporte.
    /// </param>
    private void SyncEngineTracks(bool routingOnly = false)
    {
        UpdateMonitor();
        RefreshRouting();
        SyncRackProcessors();
        if (!Engine.IsOpen) return;
        var setups = Tracks.Select(t => new TrackSetup(t.Id, t.IsMidi || t.IsBus ? 2 : t.Channels,
            t.IsAudio ? t.Clips.Select(c => new ClipSource(c.FullPath, c.Data.Start, c.Data.Offset, c.Data.Length, c.Data)).ToList() : [], t.Mix,
            t.IsMidi ? AudioFiles.MidiSetup(t.Data) : null, t.BuildRouting(), t.Data.Automation, AudioFiles.CrossfadeSpans(t.Data))).ToList();
        if (routingOnly && Engine.TryUpdateRouting(setups)) return;
        Engine.SetTracks(setups);
    }

    // ---------- pistas ----------

    private TrackViewModel CreateTrackViewModel(TrackData data)
    {
        var track = new TrackViewModel(data, ProjectChanged, OnArmChanged) { LaneHeight = LaneHeight, Tab = TrackTab, LockChanged = OnLockChanged, InstrumentChanged = _ => SyncEngineTracks() };
        WireRouting(track);
        return track;
    }

    /// <summary>Vista de un clip: los de audio apuntan a su archivo; los MIDI no tienen archivo.</summary>
    private ClipView ClipViewFor(ClipData clip, string projectPath) =>
        new(clip, clip.IsMidi ? "" : ProjectStore.Resolve(projectPath, clip.File));

    public void AddTrack(int channels)
    {
        if (!CanEdit) return;
        string before = OndaStudio.Core.Editing.EditHistory.Snapshot(Project);
        int n = Tracks.Count;
        var data = new TrackData
        {
            Name = $"Pista {n + 1}",
            Channels = channels,
            Color = TrackViewModel.Palette[n % TrackViewModel.Palette.Length],
        };
        Project.Tracks.Add(data);
        var vm = CreateTrackViewModel(data);
        vm.RefreshInputOptions(InputChannelCount);
        Tracks.Add(vm);
        SelectedTrack = vm;
        SyncEngineTracks();
        TracksStructureChanged();
        History.Record("Agregar pista", before, Project);
        NotifyEditing();
    }

    public void DeleteTrack(TrackViewModel track)
    {
        if (!CanEdit) return;
        if (track.Locked)
        {
            StatusText = LockedMessage;
            return;
        }
        string before = OndaStudio.Core.Editing.EditHistory.Snapshot(Project);
        // Lo que salía a este bus vuelve a Master y sus envíos desaparecen (Ctrl+Z recupera todo).
        int rerouted = track.IsBus ? Routing.Disconnect(Project, track.Id) : 0;
        Project.Tracks.Remove(track.Data);
        Tracks.Remove(track);
        if (PianoRollClip is { } open && track.Clips.Contains(open)) ClosePianoRoll();
        if (SelectedTrack == track) SelectedTrack = Tracks.FirstOrDefault();
        SyncEngineTracks(routingOnly: track.IsBus);
        if (track.Armed || track.Monitoring) OnArmChanged(track);
        TracksStructureChanged();
        SelectedClip = null;
        History.Record("Eliminar pista", before, Project);
        NotifyEditing();
        StatusText = track.IsBus
            ? $"«{track.Name}» eliminado" + (rerouted > 0 ? $": {rerouted} pista(s) vuelven a Master o pierden su envío (Ctrl+Z lo deshace)." : ".")
            : $"Pista «{track.Name}» eliminada (sus archivos siguen en la carpeta Audio del proyecto).";
    }

    public void SelectTrackAt(int index)
    {
        if (index >= 0 && index < Tracks.Count) SelectedTrack = Tracks[index];
    }

    private void TracksStructureChanged()
    {
        OnPropertyChanged(nameof(HasTracks));
        OnPropertyChanged(nameof(HasNoTracks));
        OnPropertyChanged(nameof(TracksHeight));
        OnPropertyChanged(nameof(CanChangeRate));
        OnPropertyChanged(nameof(ShowGettingStarted));
        ProjectChanged();
        TimelineChanged?.Invoke();
    }

    public void DeleteSelectedTrack()
    {
        if (SelectedTrack is { } track) DeleteTrack(track);
    }

    // ---------- transporte ----------

    private bool EnsureEngine()
    {
        if (Engine.IsOpen) return true;
        OpenEngine();
        return Engine.IsOpen;
    }

    public void PlayStop()
    {
        if (IsBusy) return;
        if (IsRecording)
        {
            ToggleRecord();
            return;
        }
        if (Engine.IsPlaying)
        {
            StopPlayback();
            return;
        }
        if (!EnsureEngine()) return;
        try
        {
            Engine.Play(CursorFrame);
            IsPlaying = true;
        }
        catch (Exception ex)
        {
            ShowError(ex, "No se pudo reproducir");
        }
    }

    public void StopPlayback()
    {
        if (Engine.IsPlaying && !IsRecording) Engine.Stop();
        IsPlaying = false;
        PlayheadFrame = null;
    }

    public void Seek(long frame)
    {
        if (IsRecording) return;
        CursorFrame = Math.Max(0, frame);
        if (Engine.IsPlaying)
        {
            try
            {
                Engine.Play(CursorFrame);
            }
            catch (Exception ex)
            {
                ShowError(ex, "No se pudo reproducir");
            }
        }
    }

    public void GoToStart() => Seek(0);

    public void GoToEnd() => Seek(TimelineEnd);

    public void ToggleMetronome() => MetronomeOn = !MetronomeOn;

    // ---------- grabación ----------

    public async void ToggleRecord()
    {
        try
        {
            if (IsRecording) await StopRecordingAsync();
            else StartRecording();
        }
        catch (Exception ex)
        {
            ShowError(ex, "Error al grabar");
        }
    }

    private void StartRecording()
    {
        if (IsBusy || _stopRecordingTask is { IsCompleted: false }) return;
        _stopRecordingTask = null;
        LoopEnabled = false;
        if (ProjectPath is null || !EnsureEngine()) return;
        var armed = Tracks.Where(t => t.Armed).ToList();
        if (armed.Count == 0)
        {
            // Ninguna pista armada: se arma sola la seleccionada (o se crea una) para que «Grabar» simplemente grabe.
            var target = SelectedTrack ?? Tracks.FirstOrDefault(t => !t.IsBus);
            if (target is { IsBus: true })
            {
                StatusText = "Los buses y grupos no graban: elige una pista de audio o MIDI.";
                return;
            }
            if (target is { Locked: true })
            {
                StatusText = LockedMessage;
                return;
            }
            if (target is null)
            {
                AddTrack(1);
                target = SelectedTrack;
            }
            if (target is null) return;
            target.Armed = true;
            if (!target.Armed) return; // la entrada no se pudo abrir (ya se mostró el motivo)
            armed = [target];
        }
        if (Engine.IsPlaying) Engine.Stop();

        string folder = ProjectStore.AudioFolder(ProjectPath);
        var takes = armed.Where(t => t.IsAudio).Select(t => new ArmedTrack(t.Id, t.Channels, t.Data.Input, RecordingFiles.NewTakePath(folder, t.Name))).ToList();
        var midiTracks = armed.Where(t => t.IsMidi).Select(t => t.Id).ToList();
        var limit = LimitEnabled ? TimeSpan.FromMinutes(LimitMinutes) : (TimeSpan?)null;
        try
        {
            Engine.StartRecording(CursorFrame, takes, Project.CountInBars, Formats[FormatIndex], limit, LatencyOffsetMs, midiTracks);
        }
        catch (Exception ex)
        {
            ShowError(ex, "No se pudo empezar a grabar");
            return;
        }
        InfoOpen = false;
        IsRecording = true;
        IsPlaying = true;
        UpdateEngineTexts();
        string where = armed.Count == 1 ? $"en «{armed[0].Name}»" : $"en {armed.Count} pistas";
        StatusText = Project.CountInBars > 0 ? $"Conteo de {Project.CountInBars} compás(es) y a grabar {where}…" : $"Grabando {where}…";
    }

    private Task? _stopRecordingTask;
    public Task StopRecordingAsync() => _stopRecordingTask ??= FinishRecordingAsync();

    private async Task FinishRecordingAsync()
    {
        if (!Engine.IsRecording)
        {
            IsRecording = false;
            return;
        }
        string before = OndaStudio.Core.Editing.EditHistory.Snapshot(Project);
        var takes = await Engine.StopRecordingAsync();
        IsRecording = false;
        IsPlaying = false;
        PlayheadFrame = null;
        // La toma nueva reemplaza lo que había debajo en su pista (no se suma encima).
        long replaced = 0;
        (TrackViewModel Track, ClipData Clip)? last = null;
        var touched = new HashSet<TrackViewModel>();
        foreach (var take in takes)
        {
            var track = Tracks.FirstOrDefault(t => t.Id == take.TrackId);
            if (track is null || ProjectPath is null) continue;
            var clip = new ClipData { Name = TakeName(track.Data), File = ProjectStore.MakeRelative(ProjectPath, take.Path), Start = take.Start, Offset = take.Offset, Length = take.Length };
            replaced += ClipEdits.ClearRange(track.Data.Clips, clip.Start, clip.End, track: track.Data);
            track.Data.Clips.Add(clip);
            _peaks[take.Path] = take.Peaks;
            touched.Add(track);
            last = (track, clip);
        }
        var midiTakes = Engine.LastMidiTakes;
        foreach (var take in midiTakes)
        {
            var track = Tracks.FirstOrDefault(t => t.Id == take.TrackId);
            if (track is null) continue;
            var clip = new ClipData { Name = TakeName(track.Data), Start = take.Start, Length = take.Length, Notes = take.Notes };
            replaced += ClipEdits.ClearRange(track.Data.Clips, clip.Start, clip.End);
            track.Data.Clips.Add(clip);
            touched.Add(track);
            last = (track, clip);
            Project.FormatVersion = ProjectStore.CurrentVersion;
        }
        Crossfades.Update(Project);
        foreach (var track in touched) RefreshClipViews(track);
        if (_pianoRollClip is { } open && !Tracks.Any(t => t.Clips.Contains(open))) ClosePianoRoll();
        if (last is { } newest && newest.Track.Clips.FirstOrDefault(c => c.Data == newest.Clip) is { } view) SelectClip(newest.Track, view);
        SyncEngineTracks();
        History.Record("Grabar toma", before, Project);
        NotifyEditing();
        SaveNow();
        OnPropertyChanged(nameof(CanChangeRate));
        OnPropertyChanged(nameof(ShowGettingStarted));
        TimelineChanged?.Invoke();
        string replacedText = replaced > 0 ? $" · reemplazó {TimeFormat.Short((double)replaced / Project.SampleRate)} de la toma anterior (Ctrl+Z la recupera)" : "";
        StatusText = takes.Count + midiTakes.Count == 0
            ? "No se grabó nada (¿la entrada estaba activa? En pistas MIDI, ¿se tocó el teclado?)."
            : takes.Count > 0
                ? $"Toma guardada en {takes.Count + midiTakes.Count} pista(s) · {TimeFormat.Short((double)takes[0].Length / Project.SampleRate)}{replacedText}"
                : $"Toma MIDI guardada · {midiTakes.Sum(t => t.Notes.Count)} notas{replacedText}";
    }

    /// <summary>
    /// Vuelve a armar la lista de clips de una pista desde sus datos, sin recrear la pista: los clips que
    /// siguen existiendo conservan su vista (y sus picos); los trozos nuevos reciben una.
    /// </summary>
    private void RefreshClipViews(TrackViewModel track)
    {
        if (ProjectPath is null) return;
        var existing = new Dictionary<ClipData, ClipView>(ReferenceEqualityComparer.Instance);
        foreach (var view in track.Clips) existing[view.Data] = view;
        track.Clips.Clear();
        foreach (var data in track.Data.Clips)
        {
            if (!existing.TryGetValue(data, out var view))
            {
                view = ClipViewFor(data, ProjectPath);
                if (!view.IsMidi && _peaks.TryGetValue(view.FullPath, out var peaks)) view.Peaks = peaks;
            }
            track.Clips.Add(view);
        }
    }

    /// <summary>«Voz · toma 3»: el número sigue al de la última toma de la pista.</summary>
    private static string TakeName(TrackData track)
    {
        string prefix = track.Name + " · toma ";
        int last = 0;
        foreach (var clip in track.Clips)
            if (clip.Name is { } name && name.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(name[prefix.Length..], out int n)) last = Math.Max(last, n);
        return prefix + (Math.Max(last, track.Clips.Count) + 1);
    }

    // ---------- proyectos ----------

    public async Task InitializeAsync()
    {
        RefreshMidiDevices();
        _ = RestoreSoundFontAsync();
        string? last = _settings.LastProjectPath;
        if (last is not null && File.Exists(last) && await LoadProjectAsync(last)) return;
        await NewProjectAsync();
    }

    public async Task NewProjectAsync()
    {
        if (!CanEdit) return;
        int rate = Rates.Contains(_settings.DefaultSampleRate) ? _settings.DefaultSampleRate : 48000;
        string path;
        try
        {
            path = ProjectStore.CreateNew(_settings.ProjectsFolder, $"Proyecto {DateTime.Now:yyyy-MM-dd HH.mm}", new ProjectData { SampleRate = rate });
        }
        catch (Exception ex)
        {
            ShowError(ex, "No se pudo crear el proyecto");
            return;
        }
        if (await LoadProjectAsync(path) && Tracks.Count == 0) AddTrack(1);
    }

    public async Task<bool> LoadProjectAsync(string path)
    {
        if (!CanEdit) return false;
        StopPlayback();
        if (HasLiveVst)
        {
            IsBusy = true;
            try { await CaptureCurrentVstStatesAsync(); }
            finally { IsBusy = false; }
        }
        if (ProjectPath is not null) SaveNow();
        ProjectData data;
        List<string> recovered;
        // Un .ondaproj de la versión anterior se pasa a .onda (el original se conserva).
        string? upgradedFrom = null;
        if (path.EndsWith(ProjectStore.LegacyExtension, StringComparison.OrdinalIgnoreCase))
        {
            string modern = Path.ChangeExtension(path, ProjectStore.Extension);
            if (File.Exists(modern)) path = modern;
            else upgradedFrom = path;
        }
        try
        {
            data = ProjectStore.Load(path);
            recovered = RecoverTakes(path, data);
            data.FormatVersion = ProjectStore.CurrentVersion;
            if (upgradedFrom is not null)
            {
                path = Path.ChangeExtension(upgradedFrom, ProjectStore.Extension);
                ProjectStore.Save(data, path);
            }
        }
        catch (Exception ex)
        {
            ShowError(ex, $"No se pudo abrir «{Path.GetFileName(path)}»");
            return false;
        }

        _suppress = true;
        try
        {
            Project = data;
            ProjectPath = path;
            _peaks.Clear();
            History.Clear();
            _clipboard = null;
            _waveClipboard = null;
            SelectedClip = null;
            ClosePianoRoll();
            SetSelection(0, 0);
            Tracks.Clear();
            _selectedTrack = null;
            foreach (var t in data.Tracks)
            {
                var vm = CreateTrackViewModel(t);
                foreach (var c in t.Clips) vm.Clips.Add(ClipViewFor(c, path));
                Tracks.Add(vm);
            }
            _cursorFrame = Math.Max(0, data.Cursor);
        }
        finally
        {
            _suppress = false;
        }

        foreach (string name in new[]
                 {
                     nameof(ProjectName), nameof(RateIndex), nameof(Bpm), nameof(SignatureIndex), nameof(TempoText), nameof(MetronomeOn),
                     nameof(MetronomeVolume), nameof(CountInIndex), nameof(CursorFrame), nameof(HasTracks), nameof(HasNoTracks),
                     nameof(TracksHeight), nameof(CanChangeRate), nameof(ShowGettingStarted), nameof(BpmText), nameof(SignatureText),
                     nameof(RecordingSummary),
                 })
            OnPropertyChanged(name);

        if (_persist)
        {
            _settings.LastProjectPath = path;
            SaveSettings();
        }
        OpenEngine();
        SelectedTrack = Tracks.FirstOrDefault();
        _editorClipId = null;
        _editorGroupId = null;
        if (IsEditorView) ShowMultitrack();
        MediaChanged?.Invoke();
        StatusText = upgradedFrom is null
            ? $"Proyecto «{data.Name}» · {data.SampleRate / 1000.0:0.#} kHz"
            : $"Proyecto «{data.Name}» convertido a {ProjectStore.Extension} (el archivo anterior se conservó)";
        if (recovered.Count > 0)
        {
            SaveNow();
            ShowMessage(recovered.Count == 1 ? "Se recuperó una toma" : $"Se recuperaron {recovered.Count} tomas",
                $"Quedaron abiertas por un cierre inesperado; se repararon y se colocaron en su pista: {string.Join(", ", recovered)}.",
                InfoBarSeverity.Success);
        }
        NotifyReferenceVideo();
        TimelineChanged?.Invoke();
        await LoadAllPeaksAsync();
        NotifyEditing();
        var missing = Tracks.SelectMany(t => t.Clips).Where(c => !c.IsMidi && !File.Exists(c.FullPath)).ToArray();
        if (missing.Length > 0) ShowMessage("Faltan archivos de audio", $"No se encontraron {missing.Length} archivo(s). Restaura la carpeta Audio del proyecto antes de exportar.", InfoBarSeverity.Warning);
        return true;
    }

    /// <summary>Tomas que quedaron a medias: se reparan y se colocan en su pista, en el punto de grabación.</summary>
    private static List<string> RecoverTakes(string projectPath, ProjectData data)
    {
        var names = new List<string>();
        foreach (var take in RecordingFiles.RecoverInterrupted(ProjectStore.AudioFolder(projectPath)))
        {
            string relative = ProjectStore.MakeRelative(projectPath, take.Path);
            if (data.Tracks.Any(t => t.Clips.Any(c => string.Equals(c.File, relative, StringComparison.OrdinalIgnoreCase)))) continue;
            var info = WavFile.ReadInfo(take.Path);
            var track = data.Tracks.FirstOrDefault(t => t.Id == take.TrackId);
            if (track is null)
            {
                track = new TrackData { Name = "Recuperado", Channels = Math.Min(2, info.Channels), Color = TrackViewModel.Palette[data.Tracks.Count % 8] };
                data.Tracks.Add(track);
            }
            var recoveredClip = new ClipData { File = relative, Start = take.PunchIn, Offset = 0, Length = info.Frames };
            ClipEdits.ClearRange(track.Clips, recoveredClip.Start, recoveredClip.End, track: track);
            track.Clips.Add(recoveredClip);
            names.Add(Path.GetFileName(take.Path));
        }
        if (names.Count > 0) Crossfades.Update(data);
        return names;
    }

    public Task ImportWavAsync(string source) => ImportAudioAsync(source);

    public void OpenProjectFolder()
    {
        if (ProjectPath is null) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{ProjectStore.FolderOf(ProjectPath)}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError(ex, "No se pudo abrir la carpeta");
        }
    }

    public string ProjectsFolder => _settings.ProjectsFolder;

    private void ProjectChanged()
    {
        if (_suppress || ProjectPath is null) return;
        _saveTimer.Stop();
        _saveTimer.Start();
        // Los botones M y S cambian la mezcla directamente: se vuelve a aplicar el aislamiento del editor.
        if (IsEditorView) ApplyEditorSolo();
    }

    public void SaveNow()
    {
        const string failure = "⚠ No se pudo guardar el proyecto";
        _saveTimer.Stop();
        if (ProjectPath is null) return;
        try
        {
            ProjectStore.Save(Project, ProjectPath);
            if (WarningText == failure) WarningText = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"No se pudo guardar el proyecto: {ex}");
            WarningText = failure;
        }
    }

    // ---------- picos para dibujar ----------

    private async Task LoadAllPeaksAsync()
    {
        foreach (var clip in Tracks.SelectMany(t => t.Clips).Where(c => c.Peaks is null).ToList()) await LoadPeaksAsync(clip);
    }

    private async Task LoadPeaksAsync(ClipView clip)
    {
        if (clip.IsMidi) return;
        if (_peaks.TryGetValue(clip.FullPath, out var cached))
        {
            clip.Peaks = cached;
            return;
        }
        if (!File.Exists(clip.FullPath)) return;
        WavInfo info;
        try
        {
            info = WavFile.ReadInfo(clip.FullPath);
        }
        catch
        {
            return;
        }
        var store = new PeakStore(info.Channels, info.SampleRate);
        _peaks[clip.FullPath] = store;
        clip.Peaks = store;
        Interlocked.Increment(ref _loading);
        try
        {
            await Task.Run(() =>
            {
                using var reader = new WaveFileReader(clip.FullPath);
                var samples = reader.ToSampleProvider();
                int ch = samples.WaveFormat.Channels;
                var buffer = new float[65536 / ch * ch];
                int n;
                while ((n = samples.Read(buffer)) > 0) store.Append(buffer.AsSpan(0, n - n % ch));
            });
        }
        catch (Exception ex)
        {
            Log.Write($"Picos de {clip.FullPath}: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _loading);
            TimelineChanged?.Invoke();
        }
    }

    // ---------- cada fotograma ----------

    public float LastMasterPeak { get; private set; }

    public void ResetLastMasterPeak() => LastMasterPeak = 0;

    /// <summary>Lee medidores y posición. Devuelve true si hay algo en movimiento.</summary>
    public bool Tick(double dt, Span<float> master, out int clipMask)
    {
        Engine.MasterMeter.Read(master);
        clipMask = Engine.MasterMeter.TakeClips();
        LastMasterPeak = Math.Max(LastMasterPeak, Math.Max(master[0], master[1]));

        int inputChannels = 0;
        if (Engine.InputEnabled && Engine.InputMeter is { } inputMeter)
        {
            inputChannels = Math.Min(inputMeter.Channels, _inputPeaks.Length);
            inputMeter.Read(_inputPeaks);
        }
        Span<float> track = stackalloc float[2];
        bool playing = Engine.IsPlaying;
        if (playing && !IsRecording && !LoopEnabled && TimelineEnd > 0 && Engine.Position >= TransportEnd)
        {
            StopPlayback();
            playing = false;
            TimelineChanged?.Invoke();
        }
        foreach (var t in Tracks)
        {
            t.Mix.Meter.Read(track);
            if (t.Armed && t.IsAudio && inputChannels > 0 && (IsRecording || !playing))
            {
                int first = Math.Min(t.Data.Input, inputChannels - 1);
                float l = _inputPeaks[first];
                float r = t.Channels == 2 ? _inputPeaks[Math.Min(first + 1, inputChannels - 1)] : l;
                t.UpdateMeter(l, r, dt);
            }
            else
            {
                t.UpdateMeter(track[0], track[1], dt);
            }
        }

        if (!IsRecording && IsPlaying != playing) IsPlaying = playing;
        long position = playing ? Engine.Position : CursorFrame;
        // Límite de tiempo en tomas solo MIDI (las de audio las corta el motor en la muestra exacta).
        if (IsRecording && LimitEnabled && Engine.ActiveTakes.Count == 0 && position - Engine.RecordingPunchIn >= LimitMinutes * 60.0 * Project.SampleRate)
            _ = StopRecordingAsync();
        PlayheadFrame = playing ? position : null;
        int rate = Project.SampleRate;
        string mode;
        string barBeat;
        if (IsRecording && position < Engine.RecordingPunchIn)
        {
            mode = "count";
            double beats = (Engine.RecordingPunchIn - position) / Tempo.FramesPerBeat(rate);
            barBeat = $"Conteo · {Math.Ceiling(beats - 1e-6):0}";
        }
        else
        {
            mode = IsRecording ? "rec" : playing ? "play" : "idle";
            var (bar, beat) = Tempo.BarBeat(position, rate);
            barBeat = $"Compás {bar} · {beat}";
        }
        string clock = position < 0 ? "−" + TimeFormat.Clock(-(double)position / rate) : TimeFormat.Clock((double)position / rate);
        if (clock != ClockText) ClockText = clock;
        if (barBeat != BarBeatText) BarBeatText = barBeat;
        if (mode != ClockMode) ClockMode = mode;

        CheckAudioHealth(dt);

        // Con búfer automático los cortes de salida se corrigen solos subiendo el búfer.
        int problems = Engine.Underruns + Engine.InputDiscontinuities + Engine.RecordingOverruns + (IsAutoBuffer ? 0 : Engine.OutputGlitches);
        string warning = problems > 0 ? $"⚠ {problems} cortes de audio (prueba un búfer mayor)" : "";
        if (warning != WarningText && !WarningText.StartsWith("⚠ No se pudo guardar", StringComparison.Ordinal)) WarningText = warning;

        return playing || IsRecording || _loading > 0 || Tracks.Any(t => t.Armed || t.Monitoring || t.IsMidi);
    }

    // ---------- autoprueba ----------

    /// <summary>Modo autoprueba: dispositivo simulado, carpeta temporal y sin tocar las preferencias del usuario.</summary>
    public void EnableSelfTestMode(string folder, SimulatedInput input)
    {
        _persist = false;
        _midiDisabled = true; // no abre teclados MIDI reales
        _settings.SoundFontPath = null;
        _settings.ProjectsFolder = folder;
        _settings.LastProjectPath = null;
        _backendOverride = AudioBackend.Simulated;
        _simulatedInput = input;
    }

    public void UseSimulatedInput(SimulatedInput input)
    {
        _simulatedInput = input;
        OpenEngine();
    }

    private void SaveSettings()
    {
        if (_persist && !_suppress) SettingsStore.Save(_settings);
    }

    public void Dispose()
    {
        _saveTimer.Stop();
        if (ProjectPath is not null) SaveNow();
        CloseMidiInput();
        Engine.Dispose();
        DisposeVst();
    }
}
