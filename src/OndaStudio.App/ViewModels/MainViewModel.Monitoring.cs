using Microsoft.UI.Xaml.Media;
using OndaStudio.Audio;
using Windows.UI;

namespace OndaStudio.App.ViewModels;

/// <summary>Monitoreo de entrada, búfer automático y latencia en la barra de estado (Onda Studio 2.0, fase 2).</summary>
public sealed partial class MainViewModel
{
    private readonly SolidColorBrush _latencyIdleBrush = new(Color.FromArgb(0xFF, 0x8B, 0x93, 0xA1));
    private readonly SolidColorBrush _latencyMonitorBrush = new(Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8));

    /// <summary>El búfer lo elige la app: el mínimo que el equipo sostiene sin cortes.</summary>
    public bool IsAutoBuffer => Buffers[BufferIndex] == 0;

    /// <summary>Hace falta la entrada abierta: hay pistas de audio armadas o monitoreando.</summary>
    private bool NeedsInput => Tracks.Any(t => t.IsAudio && (t.Armed || t.Monitoring));

    public string BufferHint => IsAsio
        ? "En ASIO el búfer lo fija el driver: cuanto más chico, menos latencia al monitorear."
        : IsAutoBuffer
            ? $"Empieza en el mínimo del dispositivo y sube solo si hay cortes. Ahora: {BufferLabel(_bufferTuner.CurrentMs)}."
            : "Cuanto más chico, menos latencia al monitorear; si se oyen cortes, súbelo o usa «Automático».";

    private static string BufferLabel(double ms) => ms <= 0 ? "el mínimo del dispositivo" : $"{ms:0.#} ms";

    /// <summary>Otro dispositivo u otro sistema de audio: el búfer automático vuelve a buscar desde el mínimo.</summary>
    private void ResetAutoBuffer()
    {
        _bufferTuner.Reset();
        _bufferRaisePending = false;
        _settings.AutoBufferMs = 0;
        OnPropertyChanged(nameof(BufferHint));
    }

    /// <summary>
    /// Dos veces por segundo: actualiza la latencia de la barra de estado y, con búfer automático,
    /// lo sube un escalón si hubo varios cortes seguidos (se aplica cuando no se está reproduciendo ni grabando).
    /// </summary>
    private void CheckAudioHealth(double dt)
    {
        _healthClock += dt;
        if (_healthClock - _lastHealthCheck < 0.5) return;
        _lastHealthCheck = _healthClock;
        UpdateLatencyStatus();

        var backend = Engine.IsOpen ? Engine.Settings.Backend : AudioBackend.Simulated;
        if (!IsAutoBuffer || IsRecording || backend is not (AudioBackend.WasapiShared or AudioBackend.WasapiExclusive)) return;
        if (!_bufferRaisePending && _bufferTuner.Observe(Engine.OutputGlitches, (long)(_healthClock * 1000)))
        {
            _bufferRaisePending = true;
            _settings.AutoBufferMs = _bufferTuner.CurrentMs;
            SaveSettings();
            OnPropertyChanged(nameof(BufferHint));
        }
        if (_bufferRaisePending && !IsPlaying)
        {
            _bufferRaisePending = false;
            OpenEngine();
            StatusText = $"Hubo cortes de audio: el búfer automático subió a {BufferLabel(_bufferTuner.CurrentMs)}.";
        }
    }

    private string _latencyStatus = "";
    public string LatencyStatus
    {
        get => _latencyStatus;
        private set => SetProperty(ref _latencyStatus, value);
    }

    private string _latencyStatusDetail = "";
    public string LatencyStatusDetail
    {
        get => _latencyStatusDetail;
        private set => SetProperty(ref _latencyStatusDetail, value);
    }

    private SolidColorBrush? _latencyStatusBrush;
    public SolidColorBrush LatencyStatusBrush
    {
        get => _latencyStatusBrush ?? _latencyIdleBrush;
        private set => SetProperty(ref _latencyStatusBrush, value);
    }

    /// <summary>Hay pistas monitoreando y la entrada está abierta: se oye el micrófono.</summary>
    public bool IsMonitoring => Engine.InputEnabled && Tracks.Any(t => t.IsAudio && t.Monitoring);

    private void UpdateLatencyStatus()
    {
        if (!Engine.IsOpen)
        {
            LatencyStatus = "";
            LatencyStatusDetail = "";
            return;
        }
        double output = Engine.OutputLatencyMs, input = Engine.InputLatencyMs;
        string buffer = Engine.Settings.Backend switch
        {
            AudioBackend.Asio => "búfer del driver ASIO",
            AudioBackend.Simulated => "dispositivo simulado",
            _ when IsAutoBuffer => $"búfer automático ({BufferLabel(Engine.Settings.BufferMs)})",
            _ => $"búfer {Engine.Settings.BufferMs:0.#} ms",
        };
        bool monitoring = IsMonitoring;
        if (monitoring)
        {
            LatencyStatus = $"Monitoreo {Engine.MonitorLatencyMs:0.0} ms";
            LatencyStatusDetail = $"Lo que entra por el micrófono se oye {Engine.MonitorLatencyMs:0.0} ms después "
                                  + $"(entrada {input:0.0} + salida {output:0.0} + espera {Math.Max(0, Engine.MonitorLatencyMs - input - output):0.0} ms) · {buffer}";
        }
        else if (Engine.InputEnabled)
        {
            LatencyStatus = $"E/S {input + output:0.0} ms";
            LatencyStatusDetail = $"Entrada {input:0.0} ms + salida {output:0.0} ms · {buffer}. Al grabar se compensa sola.";
        }
        else
        {
            LatencyStatus = $"Salida {output:0.0} ms";
            LatencyStatusDetail = $"Latencia de salida · {buffer}";
        }
        LatencyStatusBrush = monitoring ? _latencyMonitorBrush : _latencyIdleBrush;
    }
}
