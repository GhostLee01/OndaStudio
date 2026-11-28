using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;
using OndaStudio.Audio.Engine;
using OndaStudio.Audio.Files;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Midi;
using OndaStudio.Core.Project;
using Windows.UI;

namespace OndaStudio.App.ViewModels;

/// <summary>Un clip en pantalla: sus datos, la ruta completa (vacía en MIDI) y los picos para dibujarlo.</summary>
public sealed class ClipView(ClipData data, string fullPath)
{
    public ClipData Data { get; } = data;
    public string FullPath { get; } = fullPath;
    public bool IsMidi => Data.IsMidi;
    public string Title => Data.Name ?? (IsMidi ? "Clip MIDI" : Path.GetFileNameWithoutExtension(FullPath));
    public PeakStore? Peaks { get; set; }
}

/// <summary>Una pista: nombre, controles de mezcla, armado para grabar, entrada y sus clips.</summary>
public sealed class TrackViewModel : ObservableObject
{
    public static readonly string[] Palette = ["#38BDF8", "#A78BFA", "#F472B6", "#34D399", "#FBBF24", "#FB923C", "#60A5FA", "#F87171"];
    private const double MeterWidth = 282;

    private readonly Action _changed;
    private readonly Action<TrackViewModel> _armChanged;

    public TrackViewModel(TrackData data, Action changed, Action<TrackViewModel> armChanged)
    {
        Data = data;
        _changed = changed;
        _armChanged = armChanged;
        Mix = new TrackMix
        {
            Gain = GainOf(data.VolumeDb),
            Pan = (float)data.Pan,
            Mute = data.Mute,
            Solo = data.Solo,
            LowDb = (float)data.LowDb,
            MidDb = (float)data.MidDb,
            HighDb = (float)data.HighDb,
            Monitor = data.Monitor && !data.IsMidi,
            Input = data.Input,
        };
        Color = ParseColor(data.Color);
        ColorBrush = new SolidColorBrush(Color);
    }

    public TrackData Data { get; }
    public TrackMix Mix { get; }
    public List<ClipView> Clips { get; } = [];
    public string Id => Data.Id;
    public int Channels => Data.Channels;
    public bool IsMidi => Data.IsMidi;

    /// <summary>Pista de audio normal (graba y lleva clips de audio). Los buses no lo son.</summary>
    public bool IsAudio => !Data.IsMidi && !Data.IsBus;

    /// <summary>Bus auxiliar o grupo: suma lo que recibe, es estéreo y no lleva clips.</summary>
    public bool IsBus => Data.IsBus;

    public bool IsGroup => Data.Kind == TrackKind.Group;

    public string ChannelsLabel => Data.Kind switch
    {
        TrackKind.Bus => "Bus auxiliar · estéreo (recibe envíos)",
        TrackKind.Group => "Grupo · estéreo (recibe la salida de sus pistas)",
        _ => IsMidi ? "Pista MIDI · " + GeneralMidi.NameOf(Data.Program, Data.Drums) : Channels == 1 ? "Pista mono" : "Pista estéreo",
    };

    public string ArmToolTip => IsMidi ? "Armar para grabar desde el teclado MIDI" : "Armar para grabar (muestra el nivel de su entrada)";

    /// <summary>Texto en el carril vacío de un bus o grupo.</summary>
    public string BusLaneHint => IsGroup
        ? "Grupo · suma las pistas cuyo «Out» es este grupo (no lleva clips)"
        : "Bus auxiliar · recibe los envíos de la pestaña Bus (no lleva clips)";

    // ---------- instrumento (pistas MIDI) ----------

    private static readonly string[] Names = GeneralMidi.Instruments.Select(i => i.Name).ToArray();

    public IReadOnlyList<string> InstrumentNames => Names;

    /// <summary>Se avisa al cambiar de instrumento (el motor reconstruye la pista).</summary>
    public Action<TrackViewModel>? InstrumentChanged { get; set; }

    public int InstrumentIndex
    {
        get => GeneralMidi.IndexOf(Data.Program, Data.Drums);
        set
        {
            if (value < 0 || value >= GeneralMidi.Instruments.Count || value == InstrumentIndex) return;
            var instrument = GeneralMidi.Instruments[value];
            Data.Program = instrument.Program;
            Data.Drums = instrument.Drums;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ChannelsLabel));
            InstrumentChanged?.Invoke(this);
            _changed();
        }
    }
    private double _laneHeight = MainViewModel.TrackHeight;
    public double LaneHeight { get => _laneHeight; set => SetProperty(ref _laneHeight, value); }
    public Color Color { get; }
    public SolidColorBrush ColorBrush { get; }
    public long EndFrame => Clips.Count == 0 ? 0 : Clips.Max(c => c.Data.End);

    public string Name
    {
        get => Data.Name;
        set
        {
            string v = string.IsNullOrWhiteSpace(value) ? Data.Name : value.Trim();
            if (v == Data.Name) return;
            Data.Name = v;
            OnPropertyChanged();
            Renamed?.Invoke(this);
            _changed();
        }
    }

    public double VolumeDb
    {
        get => Data.VolumeDb;
        set
        {
            double v = Math.Round(Math.Clamp(value, -60, 6), 1);
            if (v == Data.VolumeDb) return;
            Data.VolumeDb = v;
            Mix.Gain = GainOf(v);
            OnPropertyChanged();
            OnPropertyChanged(nameof(VolumeText));
            _changed();
        }
    }

    public string VolumeText => Data.VolumeDb <= -60 ? "−∞ dB" : $"{Data.VolumeDb:+0.0;−0.0;0.0} dB";

    /// <summary>Paneo en la interfaz: −100 (izquierda) a 100 (derecha).</summary>
    public double PanPercent
    {
        get => Math.Round(Data.Pan * 100);
        set
        {
            double v = Math.Clamp(Math.Round(value), -100, 100) / 100;
            if (v == Data.Pan) return;
            Data.Pan = v;
            Mix.Pan = (float)v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PanText));
            _changed();
        }
    }

    public string PanText => Data.Pan == 0 ? "C" : Data.Pan < 0 ? $"I {-Data.Pan * 100:0}" : $"D {Data.Pan * 100:0}";

    public bool Mute
    {
        get => Data.Mute;
        set
        {
            if (value == Data.Mute) return;
            Data.Mute = value;
            Mix.Mute = value;
            OnPropertyChanged();
            _changed();
        }
    }

    public bool Solo
    {
        get => Data.Solo;
        set
        {
            if (value == Data.Solo) return;
            Data.Solo = value;
            Mix.Solo = value;
            OnPropertyChanged();
            _changed();
        }
    }

    public bool Armed
    {
        get => Data.Armed;
        set
        {
            if (value == Data.Armed) return;
            if (value && (Data.Locked || IsBus))
            {
                OnPropertyChanged();
                return;
            }
            Data.Armed = value;
            OnPropertyChanged();
            _armChanged(this);
            _changed();
        }
    }

    /// <summary>Desarma sin avisar (por ejemplo si la entrada no se pudo abrir).</summary>
    public void SetArmedSilently(bool armed)
    {
        Data.Armed = armed;
        OnPropertyChanged(nameof(Armed));
    }

    /// <summary>
    /// Monitoreo de entrada: se escucha el micrófono a través de la pista, con su EQ, volumen y paneo.
    /// Solo en pistas de audio (las MIDI ya suenan al tocar el teclado). Se permite con la pista bloqueada:
    /// escuchar no cambia nada.
    /// </summary>
    public bool Monitoring
    {
        get => Data.Monitor;
        set
        {
            if (value == Data.Monitor || !IsAudio) return;
            Data.Monitor = value;
            Mix.Monitor = value;
            OnPropertyChanged();
            _armChanged(this);
        }
    }

    /// <summary>Apaga el monitoreo sin avisar (la entrada no se pudo abrir).</summary>
    public void SetMonitoringSilently(bool monitoring)
    {
        Data.Monitor = monitoring && IsAudio;
        Mix.Monitor = Data.Monitor;
        OnPropertyChanged(nameof(Monitoring));
    }

    public string MonitorToolTip => IsBus
        ? "Los buses no tienen entrada: monitorea en la pista que los alimenta"
        : IsMidi
        ? "Las pistas MIDI suenan solas al tocar el teclado"
        : "Escuchar la entrada a través de la pista (con su EQ, volumen y paneo). Usa audífonos para evitar el acople.";

    public ObservableCollection<string> InputOptions { get; } = [];

    public int InputIndex
    {
        get => Math.Min(Data.Input, Math.Max(0, InputOptions.Count - 1));
        set
        {
            if (value < 0 || value == Data.Input) return;
            Data.Input = value;
            Mix.Input = value;
            OnPropertyChanged();
            _changed();
        }
    }

    /// <summary>Opciones de entrada según los canales del dispositivo (mono: 1..N; estéreo: pares).</summary>
    public void RefreshInputOptions(int deviceChannels)
    {
        int saved = Data.Input;
        InputOptions.Clear();
        int n = Math.Max(1, deviceChannels);
        if (Channels == 1)
        {
            for (int i = 0; i < n; i++) InputOptions.Add($"Entrada {i + 1}");
        }
        else if (n == 1)
        {
            InputOptions.Add("Entrada 1 (en ambos lados)");
        }
        else
        {
            for (int i = 0; i + 1 < n; i++) InputOptions.Add($"Entradas {i + 1} y {i + 2}");
        }
        Data.Input = Math.Clamp(saved, 0, InputOptions.Count - 1);
        Mix.Input = Data.Input;
        OnPropertyChanged(nameof(InputIndex));
    }

    // ---------- bloqueo, ecualizador y pestañas ----------

    public Action<TrackViewModel>? LockChanged { get; set; }

    public bool Locked
    {
        get => Data.Locked;
        set
        {
            if (value == Data.Locked) return;
            if (value) Armed = false;
            Data.Locked = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LockGlyph));
            LockChanged?.Invoke(this);
            _changed();
        }
    }

    public string LockGlyph => Data.Locked ? "" : "";

    public double LowDb
    {
        get => Data.LowDb;
        set
        {
            double v = Math.Round(Math.Clamp(value, -18, 18), 1);
            if (v == Data.LowDb) return;
            Data.LowDb = v;
            Mix.LowDb = (float)v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LowText));
            _changed();
        }
    }

    public double MidDb
    {
        get => Data.MidDb;
        set
        {
            double v = Math.Round(Math.Clamp(value, -18, 18), 1);
            if (v == Data.MidDb) return;
            Data.MidDb = v;
            Mix.MidDb = (float)v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MidText));
            _changed();
        }
    }

    public double HighDb
    {
        get => Data.HighDb;
        set
        {
            double v = Math.Round(Math.Clamp(value, -18, 18), 1);
            if (v == Data.HighDb) return;
            Data.HighDb = v;
            Mix.HighDb = (float)v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HighText));
            _changed();
        }
    }

    public string LowText => $"L {Data.LowDb:+0.#;−0.#;0}";
    public string MidText => $"M {Data.MidDb:+0.#;−0.#;0}";
    public string HighText => $"H {Data.HighDb:+0.#;−0.#;0}";

    private int _tab;

    /// <summary>Pestaña de la columna de pistas: 0 = Vol, 1 = EQ, 2 = Bus.</summary>
    public int Tab
    {
        get => _tab;
        set
        {
            if (!SetProperty(ref _tab, value)) return;
            OnPropertyChanged(nameof(ShowVol));
            OnPropertyChanged(nameof(ShowEq));
            OnPropertyChanged(nameof(ShowBus));
        }
    }

    public bool ShowVol => Tab == 0;
    public bool ShowEq => Tab == 1;
    public bool ShowBus => Tab == 2;

    // ---------- ruteo: salida y envíos ----------

    /// <summary>Se avisa al renombrar (las listas de salida y envíos de las demás pistas muestran el nombre).</summary>
    public Action<TrackViewModel>? Renamed { get; set; }

    /// <summary>Pide cambiar la salida (null = Master). La valida quien la recibe (sin ciclos) y la deja en el historial.</summary>
    public Action<TrackViewModel, string?>? OutputRequested { get; set; }

    /// <summary>Pide activar o quitar el envío a un bus.</summary>
    public Action<TrackViewModel, string, bool>? SendToggled { get; set; }

    /// <summary>Pide pasar un envío a pre-fader (true) o post-fader (false).</summary>
    public Action<TrackViewModel, string, bool>? SendPreToggled { get; set; }

    private readonly Dictionary<string, SendMix> _sendMixes = [];
    private readonly List<string?> _outputIds = [];
    private readonly List<string> _sendIds = [];
    private bool _refreshingRouting;

    /// <summary>Opciones del «Out»: Master y los buses o grupos a los que puede salir sin formar un ciclo.</summary>
    public ObservableCollection<string> OutputOptions { get; } = [];

    /// <summary>Buses a los que envía o puede enviar sin formar un ciclo (● = envío activo).</summary>
    public ObservableCollection<string> SendOptions { get; } = [];

    public int OutputIndex
    {
        get => Math.Max(0, _outputIds.IndexOf(Data.Output));
        set
        {
            if (_refreshingRouting || value < 0 || value >= _outputIds.Count) return;
            string? id = _outputIds[value];
            if (id == Data.Output) return;
            OutputRequested?.Invoke(this, id);
            OnPropertyChanged();
        }
    }

    private int _sendIndex;

    /// <summary>Bus que se está viendo en la pestaña Bus.</summary>
    public int SendIndex
    {
        get => _sendIds.Count == 0 ? -1 : Math.Clamp(_sendIndex, 0, _sendIds.Count - 1);
        set
        {
            if (_refreshingRouting || value < 0 || value >= _sendIds.Count || value == _sendIndex) return;
            _sendIndex = value;
            NotifySend();
        }
    }

    public bool HasSendTargets => _sendIds.Count > 0;

    private string? SendTarget => SendIndex >= 0 ? _sendIds[SendIndex] : null;

    private SendData? CurrentSend => SendTarget is { } id ? Data.Sends.FirstOrDefault(s => s.Target == id) : null;

    /// <summary>Selecciona el bus que se ve en la pestaña Bus.</summary>
    public void ShowSendTo(string busId)
    {
        int i = _sendIds.IndexOf(busId);
        if (i < 0) return;
        _sendIndex = i;
        NotifySend();
    }

    public bool SendEnabled
    {
        get => CurrentSend is not null;
        set
        {
            if (_refreshingRouting || SendTarget is not { } id || value == SendEnabled) return;
            SendToggled?.Invoke(this, id, value);
            NotifySend();
        }
    }

    public bool SendPreFader
    {
        get => CurrentSend?.PreFader == true;
        set
        {
            if (_refreshingRouting || SendTarget is not { } id || CurrentSend is not { } send || value == send.PreFader) return;
            SendPreToggled?.Invoke(this, id, value);
            NotifySend();
        }
    }

    /// <summary>Nivel del envío que se ve (en vivo, como el volumen: no pasa por el historial).</summary>
    public double SendLevelDb
    {
        get => CurrentSend?.LevelDb ?? 0;
        set
        {
            if (_refreshingRouting || CurrentSend is not { } send) return;
            double v = Math.Round(Math.Clamp(value, Routing.MinSendDb, Routing.MaxSendDb), 1);
            if (v == send.LevelDb) return;
            send.LevelDb = v;
            if (_sendMixes.TryGetValue(send.Target, out var mix)) mix.Level = GainOf(v);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SendLevelText));
            _changed();
        }
    }

    public string SendLevelText => CurrentSend is not { } send ? "—" : send.LevelDb <= Routing.MinSendDb ? "−∞ dB" : $"{send.LevelDb:+0.0;−0.0;0.0} dB";

    private string _routingInfo = "";

    /// <summary>Resumen del ruteo: en un bus o grupo, qué le llega; en una pista, a cuántos buses envía.</summary>
    public string RoutingInfo
    {
        get => _routingInfo;
        private set => SetProperty(ref _routingInfo, value);
    }

    /// <summary>Ruteo para el motor. Cada envío conserva su objeto de nivel en vivo entre reconstrucciones.</summary>
    public TrackRouting BuildRouting()
    {
        // Un envío quitado se olvida: si se vuelve a activar, entra en rampa desde cero.
        foreach (string gone in _sendMixes.Keys.Where(id => Data.Sends.All(s => s.Target != id)).ToList()) _sendMixes.Remove(gone);
        return AudioFiles.RoutingOf(Data, send =>
        {
            if (!_sendMixes.TryGetValue(send.Target, out var mix)) _sendMixes[send.Target] = mix = AudioFiles.NewSendMix(send);
            mix.Level = GainOf(send.LevelDb);
            mix.PreFader = send.PreFader;
            return mix;
        });
    }

    /// <summary>Actualiza las listas de salida y envíos (las arma quien conoce todo el proyecto).</summary>
    public void RefreshRouting(IReadOnlyList<(string? Id, string Name)> outputs, IReadOnlyList<(string Id, string Name)> sends, string info)
    {
        RoutingInfo = info;
        _refreshingRouting = true;
        try
        {
            if (!_outputIds.SequenceEqual(outputs.Select(o => o.Id)) || !OutputOptions.SequenceEqual(outputs.Select(o => o.Name)))
            {
                _outputIds.Clear();
                _outputIds.AddRange(outputs.Select(o => o.Id));
                OutputOptions.Clear();
                foreach (var o in outputs) OutputOptions.Add(o.Name);
            }
            string? keep = _sendIds.Count > 0 ? _sendIds[Math.Clamp(_sendIndex, 0, _sendIds.Count - 1)] : null;
            var names = sends.Select(s => (Data.Sends.Any(d => d.Target == s.Id) ? "● " : "") + s.Name).ToList();
            if (!_sendIds.SequenceEqual(sends.Select(s => s.Id)) || !SendOptions.SequenceEqual(names))
            {
                _sendIds.Clear();
                _sendIds.AddRange(sends.Select(s => s.Id));
                SendOptions.Clear();
                foreach (string name in names) SendOptions.Add(name);
            }
            _sendIndex = keep is not null && _sendIds.IndexOf(keep) is >= 0 and var i ? i : 0;
        }
        finally
        {
            _refreshingRouting = false;
        }
        OnPropertyChanged(nameof(OutputIndex));
        OnPropertyChanged(nameof(HasSendTargets));
        NotifySend();
    }

    private void NotifySend()
    {
        OnPropertyChanged(nameof(SendIndex));
        OnPropertyChanged(nameof(SendEnabled));
        OnPropertyChanged(nameof(SendPreFader));
        OnPropertyChanged(nameof(SendLevelDb));
        OnPropertyChanged(nameof(SendLevelText));
    }

    // ---------- medidor ----------

    private double _meterLeft;
    private double _meterRight;

    public double MeterLeftWidth => _meterLeft * MeterWidth;
    public double MeterRightWidth => _meterRight * MeterWidth;

    /// <summary>Actualiza el medidor (valores 0..1 en escala de −60 a 0 dB) con caída suave.</summary>
    public void UpdateMeter(float peakLeft, float peakRight, double dt)
    {
        double l = Scale(peakLeft), r = Scale(peakRight);
        double fall = dt * 0.6;
        double nl = Math.Max(l, _meterLeft - fall), nr = Math.Max(r, _meterRight - fall);
        if (Math.Abs(nl - _meterLeft) < 0.002 && Math.Abs(nr - _meterRight) < 0.002) return;
        _meterLeft = nl;
        _meterRight = nr;
        OnPropertyChanged(nameof(MeterLeftWidth));
        OnPropertyChanged(nameof(MeterRightWidth));
    }

    private static double Scale(float peak) => peak <= 0 ? 0 : Math.Clamp((Decibels.FromGain(peak) + 60) / 60, 0, 1);

    // ---------- selección ----------

    private bool _isSelected;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value)) OnPropertyChanged(nameof(HeaderBackground));
        }
    }

    private static readonly SolidColorBrush Normal = new(Microsoft.UI.ColorHelper.FromArgb(255, 18, 21, 28));
    private static readonly SolidColorBrush Selected = new(Microsoft.UI.ColorHelper.FromArgb(255, 28, 34, 46));

    public SolidColorBrush HeaderBackground => IsSelected ? Selected : Normal;

    private static float GainOf(double db) => db <= -60 ? 0f : (float)Decibels.ToGain(db);

    private static Color ParseColor(string hex)
    {
        try
        {
            hex = hex.TrimStart('#');
            return Microsoft.UI.ColorHelper.FromArgb(255,
                Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16));
        }
        catch
        {
            return Microsoft.UI.ColorHelper.FromArgb(255, 56, 189, 248);
        }
    }
}
