using NAudio.CoreAudioApi;
using NAudio.Wave;
using OndaStudio.Core.Audio;

namespace OndaStudio.Audio.Input;

/// <summary>
/// Captura WASAPI propia: modo compartido o exclusivo, modo RAW (sin efectos de Windows),
/// hilo "Pro Audio" y marca de tiempo QPC de cada paquete para compensar la latencia.
/// Entrega todos los canales del dispositivo; cada pista elige los suyos.
/// </summary>
public sealed class WasapiInput : IAudioInput
{
    private readonly EngineSettings _settings;
    private readonly bool _exclusive;
    private readonly List<MMDevice> _devices = [];
    private string _deviceId = "";
    private AudioClient? _client;
    private AudioCaptureClient? _capture;
    private EventWaitHandle? _event;
    private Thread? _thread;
    private volatile bool _running;
    private int _blockAlign;
    private PcmEncoding _encoding;
    private float[] _decoded = new float[8192];
    private int _discontinuities;

    private WasapiInput(EngineSettings settings)
    {
        _settings = settings;
        _exclusive = settings.Backend == AudioBackend.WasapiExclusive;
    }

    public string Description { get; private set; } = "";
    public string DeviceName { get; private set; } = "";
    public int SampleRate { get; private set; }
    public int Channels { get; private set; }
    public double LatencyMs { get; private set; }
    public int Discontinuities => Volatile.Read(ref _discontinuities);

    /// <summary>La señal llega sin procesar por los efectos de Windows (si el dispositivo lo permite).</summary>
    public bool RawMode { get; private set; }

    public event AudioDataHandler? Data;
    public event Action<Exception?>? Stopped;

    public static WasapiInput Open(EngineSettings settings)
    {
        var input = new WasapiInput(settings);
        try
        {
            input.Initialize();
            return input;
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    private void Initialize()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = string.IsNullOrEmpty(_settings.InputDeviceId)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)
                : enumerator.GetDevice(_settings.InputDeviceId);
            _devices.Add(device);
            _deviceId = device.ID;
            DeviceName = device.FriendlyName;
        }
        catch (Exception ex)
        {
            throw new AudioDeviceException("No se encontró el dispositivo de entrada. Conéctalo o elige otro.", ex);
        }

        int rate = _settings.SampleRate;
        if (_exclusive)
        {
            int mixChannels;
            using (var probe = NewClient()) mixChannels = probe.MixFormat.Channels;
            var chosen = WasapiFormats.FindExclusive(NewClient, rate, [mixChannels, 2, 1])
                ?? throw new AudioDeviceException($"«{DeviceName}» no acepta {rate / 1000.0:0.#} kHz en modo exclusivo. Prueba otra frecuencia o el modo compartido.");
            _client = WasapiFormats.InitializeExclusive(NewClient, chosen.Format, _settings.BufferMs, DeviceName);
            _encoding = chosen.Encoding;
            _blockAlign = chosen.Format.BlockAlign;
            Channels = chosen.Format.Channels;
            SampleRate = rate;
            LatencyMs = _client.BufferSize * 1000.0 / rate;
            string bits = chosen.Encoding == PcmEncoding.Float32 ? "32 bits flotante" : $"{chosen.ValidBits} bits";
            Description = $"Entrada WASAPI exclusiva · {DeviceName} · {bits} · {LatencyMs:0.##} ms{RawSuffix}";
        }
        else
        {
            _client = NewClient();
            var mix = _client.MixFormat;
            long buffer = (long)(Math.Max(_settings.BufferMs, 3) * WasapiFormats.TicksPerMs);
            var wanted = WaveFormat.CreateIeeeFloatWaveFormat(rate, mix.Channels);
            WaveFormat used;
            try
            {
                _client.Initialize(AudioClientShareMode.Shared,
                    AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                    buffer, 0, wanted, Guid.Empty);
                used = wanted;
            }
            catch
            {
                if (mix.SampleRate != rate)
                    throw new AudioDeviceException($"«{DeviceName}» no puede entregar {rate / 1000.0:0.#} kHz. Cambia la frecuencia del proyecto o la del dispositivo en Windows.");
                _client.Dispose();
                _client = NewClient();
                _client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, buffer, 0, mix, Guid.Empty);
                used = mix;
            }
            _encoding = WasapiFormats.SharedEncoding(used);
            _blockAlign = used.BlockAlign;
            Channels = used.Channels;
            SampleRate = used.SampleRate;
            LatencyMs = _client.BufferSize * 1000.0 / SampleRate;
            string converted = mix.SampleRate != rate ? $" (Windows convierte desde {mix.SampleRate / 1000.0:0.#} kHz)" : "";
            Description = $"Entrada WASAPI compartida · {DeviceName}{converted} · {LatencyMs:0.#} ms{RawSuffix}";
        }

        _event = new EventWaitHandle(false, EventResetMode.AutoReset);
        _client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle());
        _capture = _client.AudioCaptureClient;
    }

    private string RawSuffix => RawMode ? " · sin efectos (RAW)" : "";

    /// <summary>Cliente nuevo (cada intento de inicialización necesita uno sin usar), con modo RAW si se puede.</summary>
    private AudioClient NewClient()
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDevice(_deviceId);
        _devices.Add(device);
        var client = device.CreateAudioClient();
        if (client.SupportsAudioClient2)
        {
            try
            {
                client.SetClientProperties(AudioStreamCategory.Other, AudioClientStreamOptions.Raw);
                RawMode = true;
            }
            catch
            {
                RawMode = false;
            }
        }
        return client;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "Onda captura WASAPI" };
        _thread.Start();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _event?.Set();
        _thread?.Join(2000);
        _thread = null;
    }

    private unsafe void CaptureLoop()
    {
        Exception? error = null;
        using (Mmcss.Enter())
        {
            try
            {
                _client!.Start();
                while (_running)
                {
                    if (!_event!.WaitOne(1000)) continue;
                    int packet = _capture!.GetNextPacketSize();
                    while (packet > 0 && _running)
                    {
                        IntPtr ptr = _capture.GetBuffer(out int frames, out AudioClientBufferFlags flags, out long _, out long qpc);
                        int samples = frames * Channels;
                        if (_decoded.Length < samples) _decoded = new float[samples * 2];
                        var decoded = _decoded.AsSpan(0, samples);
                        if ((flags & AudioClientBufferFlags.Silent) != 0) decoded.Clear();
                        else SampleConversion.Decode(new ReadOnlySpan<byte>((void*)ptr, frames * _blockAlign), decoded, _encoding);
                        if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0) Interlocked.Increment(ref _discontinuities);
                        _capture.ReleaseBuffer(frames);

                        bool timestampOk = (flags & AudioClientBufferFlags.TimestampError) == 0 && qpc > 0;
                        Data?.Invoke(decoded, timestampOk ? AudioClock.FromHundredNanoseconds(qpc) : 0);
                        packet = _capture.GetNextPacketSize();
                    }
                }
                _client.Stop();
            }
            catch (Exception ex)
            {
                error = new AudioDeviceException("Se perdió la conexión con el dispositivo de entrada (¿se desconectó?).", ex);
                _running = false;
            }
        }
        Stopped?.Invoke(error);
    }

    public void Dispose()
    {
        Stop();
        _capture?.Dispose();
        _client?.Dispose();
        _event?.Dispose();
        _capture = null;
        _client = null;
        foreach (var d in _devices) d.Dispose();
        _devices.Clear();
    }
}
