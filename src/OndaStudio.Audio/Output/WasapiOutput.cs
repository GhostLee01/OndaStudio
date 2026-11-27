using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using OndaStudio.Audio.Input;
using OndaStudio.Core.Audio;

namespace OndaStudio.Audio.Output;

/// <summary>
/// Salida WASAPI propia (compartida o exclusiva) con hilo "Pro Audio". En cada bloque informa
/// al motor cuándo sonará, para poder alinear lo que se graba con lo que se escuchaba.
/// </summary>
public sealed class WasapiOutput : IAudioOutput
{
    private readonly EngineSettings _settings;
    private readonly bool _exclusive;
    private readonly List<MMDevice> _devices = [];
    private string _deviceId = "";
    private AudioClient? _client;
    private AudioRenderClient? _renderClient;
    private EventWaitHandle? _event;
    private Thread? _thread;
    private volatile bool _running;
    private RenderHandler? _render;
    private PcmEncoding _encoding;
    private int _deviceChannels;
    private int _bufferFrames;
    private long _streamLatencyTicks;
    private float[] _stereo = new float[8192];
    private float[] _device = new float[8192];
    private readonly CallbackWatch _watch = new();

    private WasapiOutput(EngineSettings settings)
    {
        _settings = settings;
        _exclusive = settings.Backend == AudioBackend.WasapiExclusive;
    }

    public string Description { get; private set; } = "";
    public string DeviceName { get; private set; } = "";
    public int SampleRate { get; private set; }
    public double LatencyMs { get; private set; }
    public int Glitches => _watch.Glitches;

    public event Action<Exception?>? Stopped;

    public static WasapiOutput Open(EngineSettings settings)
    {
        var output = new WasapiOutput(settings);
        try
        {
            output.Initialize();
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private void Initialize()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = string.IsNullOrEmpty(_settings.OutputDeviceId)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : enumerator.GetDevice(_settings.OutputDeviceId);
            _devices.Add(device);
            _deviceId = device.ID;
            DeviceName = device.FriendlyName;
        }
        catch (Exception ex)
        {
            throw new AudioDeviceException("No se encontró el dispositivo de salida. Conéctalo o elige otro.", ex);
        }

        int rate = _settings.SampleRate;
        if (_exclusive)
        {
            int mixChannels;
            using (var probe = NewClient()) mixChannels = probe.MixFormat.Channels;
            var chosen = WasapiFormats.FindExclusive(NewClient, rate, [2, mixChannels, 1])
                ?? throw new AudioDeviceException($"«{DeviceName}» no acepta {rate / 1000.0:0.#} kHz en modo exclusivo. Prueba otra frecuencia o el modo compartido.");
            _client = WasapiFormats.InitializeExclusive(NewClient, chosen.Format, _settings.BufferMs, DeviceName);
            _encoding = chosen.Encoding;
            _deviceChannels = chosen.Format.Channels;
        }
        else
        {
            _client = NewClient();
            var mix = _client.MixFormat;
            long buffer = (long)(Math.Max(_settings.BufferMs, 3) * WasapiFormats.TicksPerMs);
            var wanted = WaveFormat.CreateIeeeFloatWaveFormat(rate, mix.Channels);
            try
            {
                _client.Initialize(AudioClientShareMode.Shared,
                    AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                    buffer, 0, wanted, Guid.Empty);
                _encoding = PcmEncoding.Float32;
            }
            catch
            {
                if (mix.SampleRate != rate)
                    throw new AudioDeviceException($"«{DeviceName}» no puede reproducir a {rate / 1000.0:0.#} kHz. Cambia la frecuencia del proyecto o la del dispositivo en Windows.");
                _client.Dispose();
                _client = NewClient();
                _client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, buffer, 0, mix, Guid.Empty);
                _encoding = WasapiFormats.SharedEncoding(mix);
            }
            _deviceChannels = mix.Channels;
        }

        SampleRate = rate;
        _bufferFrames = _client.BufferSize;
        _streamLatencyTicks = AudioClock.FromHundredNanoseconds(_client.StreamLatency);
        LatencyMs = _bufferFrames * 1000.0 / rate + _client.StreamLatency / 10_000.0;
        Description = $"Salida WASAPI {(_exclusive ? "exclusiva" : "compartida")} · {DeviceName} · {LatencyMs:0.#} ms";

        _event = new EventWaitHandle(false, EventResetMode.AutoReset);
        _client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle());
        _renderClient = _client.AudioRenderClient;
    }

    private AudioClient NewClient()
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDevice(_deviceId);
        _devices.Add(device);
        return device.CreateAudioClient();
    }

    public void Start(RenderHandler render)
    {
        if (_running) return;
        _render = render;
        _running = true;
        _thread = new Thread(RenderLoop) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "Onda salida WASAPI" };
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

    private unsafe void RenderLoop()
    {
        Exception? error = null;
        int bytesPerSample = _encoding switch { PcmEncoding.Int16 => 2, PcmEncoding.Int24 => 3, _ => 4 };
        using (Mmcss.Enter())
        {
            try
            {
                // Se llena el búfer con silencio antes de arrancar para evitar un chasquido inicial.
                IntPtr first = _renderClient!.GetBuffer(_bufferFrames);
                new Span<byte>((void*)first, _bufferFrames * _deviceChannels * bytesPerSample).Clear();
                _renderClient.ReleaseBuffer(_bufferFrames, AudioClientBufferFlags.Silent);
                _client!.Start();
                _watch.Reset();
                int cycles = 0;

                while (_running)
                {
                    if (!_event!.WaitOne(1000)) continue;
                    int padding = _exclusive ? _bufferFrames : _client.CurrentPadding;
                    int frames = _exclusive ? _bufferFrames : _bufferFrames - padding;
                    // Exclusivo: un evento por búfer, a ritmo fijo; si se atrasa, se perdió uno.
                    // Compartido: si al despertar ya no quedaba nada por sonar, Windows tuvo que callar.
                    if (_exclusive) _watch.Tick(_bufferFrames, SampleRate);
                    else if (cycles < 4) cycles++; // los primeros ciclos se llenan desde cero
                    else if (padding == 0) _watch.Count();
                    if (frames <= 0) continue;

                    long audible = Stopwatch.GetTimestamp() + AudioClock.FramesToTicks(padding, SampleRate) + _streamLatencyTicks;
                    if (_stereo.Length < frames * 2) _stereo = new float[frames * 4];
                    var stereo = _stereo.AsSpan(0, frames * 2);
                    _render!(stereo, audible);

                    int samples = frames * _deviceChannels;
                    if (_device.Length < samples) _device = new float[samples * 2];
                    var device = _device.AsSpan(0, samples);
                    MapToDevice(stereo, device, _deviceChannels);

                    IntPtr ptr = _renderClient.GetBuffer(frames);
                    SampleConversion.EncodeDevice(device, new Span<byte>((void*)ptr, samples * bytesPerSample), _encoding);
                    _renderClient.ReleaseBuffer(frames, AudioClientBufferFlags.None);
                }
                _client.Stop();
            }
            catch (Exception ex)
            {
                error = new AudioDeviceException("Se perdió la conexión con el dispositivo de salida (¿se desconectó?).", ex);
                _running = false;
            }
        }
        Stopped?.Invoke(error);
    }

    /// <summary>Estéreo → canales del dispositivo (mono: promedio; más de 2: el resto en silencio).</summary>
    private static void MapToDevice(ReadOnlySpan<float> stereo, Span<float> device, int channels)
    {
        int frames = stereo.Length / 2;
        if (channels == 2)
        {
            stereo.CopyTo(device);
            return;
        }
        device.Clear();
        for (int f = 0; f < frames; f++)
        {
            if (channels == 1) device[f] = 0.5f * (stereo[2 * f] + stereo[2 * f + 1]);
            else
            {
                device[f * channels] = stereo[2 * f];
                device[f * channels + 1] = stereo[2 * f + 1];
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _renderClient?.Dispose();
        _client?.Dispose();
        _event?.Dispose();
        _renderClient = null;
        _client = null;
        foreach (var d in _devices) d.Dispose();
        _devices.Clear();
    }
}
