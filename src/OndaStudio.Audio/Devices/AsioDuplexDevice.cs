using System.Diagnostics;
using NAudio.Wave;
using OndaStudio.Audio.Input;
using OndaStudio.Audio.Output;

namespace OndaStudio.Audio.Devices;

/// <summary>
/// ASIO en modo dúplex: en cada ciclo del driver se reciben las entradas y se entrega la salida,
/// así grabación y reproducción están sincronizadas a la muestra. La compensación usa las latencias
/// que informa el driver (entrada + salida).
/// </summary>
public sealed class AsioDuplexDevice : IAudioOutput, IAudioInput, ISameCycleInput
{
    private readonly AsioDevice _device;
    private readonly int _inputs;
    private readonly int _outputs;
    private readonly int _inputLatency;
    private readonly int _outputLatency;
    private RenderHandler? _render;
    private float[] _stereo = new float[8192];
    private float[] _input = new float[32768];
    private readonly CallbackWatch _watch = new();

    public AsioDuplexDevice(EngineSettings settings)
    {
        string driver = string.IsNullOrEmpty(settings.InputDeviceId)
            ? throw new AudioDeviceException("Elige un driver ASIO en el panel Audio.")
            : settings.InputDeviceId;
        try
        {
            _device = AsioDevice.Open(driver);
        }
        catch (Exception ex)
        {
            throw new AudioDeviceException($"No se pudo abrir el driver ASIO «{driver}». ¿Está conectada la interfaz o la usa otro programa?", ex);
        }

        try
        {
            if (!_device.IsSampleRateSupported(settings.SampleRate))
                throw new AudioDeviceException($"El driver «{driver}» no admite {settings.SampleRate / 1000.0:0.#} kHz.");
            var caps = _device.Capabilities;
            _inputs = Math.Min(caps.NbInputChannels, 32);
            _outputs = Math.Min(caps.NbOutputChannels, 2);
            if (_outputs < 1) throw new AudioDeviceException($"El driver «{driver}» no tiene salidas.");

            _device.InitDuplex(new AsioDuplexOptions
            {
                InputChannels = Enumerable.Range(0, _inputs).ToArray(),
                OutputChannels = Enumerable.Range(0, _outputs).ToArray(),
                SampleRate = settings.SampleRate,
                Processor = Process,
            });
            _device.Stopped += (_, _) => Stopped?.Invoke(null);

            SampleRate = settings.SampleRate;
            DeviceName = driver;
            _inputLatency = _device.InputLatencySamples > 0 ? _device.InputLatencySamples : _device.FramesPerBuffer;
            _outputLatency = _device.OutputLatencySamples > 0 ? _device.OutputLatencySamples : _device.FramesPerBuffer;
            Description = $"ASIO · {driver} · búfer {_device.FramesPerBuffer} muestras · entrada {InputLatencyMs:0.#} ms + salida {OutputLatencyMs:0.#} ms";
        }
        catch
        {
            _device.Dispose();
            throw;
        }
    }

    public string Description { get; }
    public string DeviceName { get; }
    public int SampleRate { get; }
    public int Channels => _inputs;
    public int Discontinuities => 0;
    public int Glitches => _watch.Glitches;
    public double InputLatencyMs => _inputLatency * 1000.0 / SampleRate;
    public double OutputLatencyMs => _outputLatency * 1000.0 / SampleRate;
    double IAudioOutput.LatencyMs => OutputLatencyMs;
    double IAudioInput.LatencyMs => InputLatencyMs;

    public event AudioDataHandler? Data;
    public event AudioDataHandler? EarlyData;
    public event Action<Exception?>? Stopped;

    private void Process(in AsioProcessBuffers buffers)
    {
        int frames = buffers.Frames;
        _watch.Tick(frames, SampleRate);
        long now = Stopwatch.GetTimestamp();
        long captured = now - AudioClock.FramesToTicks(_inputLatency, SampleRate);

        // La entrada se copia primero: así el monitoreo oye este mismo ciclo.
        int samples = frames * _inputs;
        bool hasInput = _inputs > 0 && (Data is not null || EarlyData is not null);
        if (hasInput)
        {
            if (_input.Length < samples) _input = new float[samples * 2];
            for (int c = 0; c < _inputs; c++)
            {
                var input = buffers.GetInput(c);
                for (int f = 0, i = c; f < frames; f++, i += _inputs) _input[i] = input[f];
            }
            EarlyData?.Invoke(_input.AsSpan(0, samples), captured);
        }

        if (_stereo.Length < frames * 2) _stereo = new float[frames * 4];
        var stereo = _stereo.AsSpan(0, frames * 2);
        stereo.Clear();
        _render?.Invoke(stereo, now + AudioClock.FramesToTicks(_outputLatency, SampleRate));
        for (int c = 0; c < _outputs; c++)
        {
            var output = buffers.GetOutput(c);
            for (int f = 0; f < frames; f++)
                output[f] = _outputs == 1 ? 0.5f * (stereo[2 * f] + stereo[2 * f + 1]) : stereo[2 * f + c];
        }

        // Para grabar, después de la salida: el reloj ya sabe qué posición suena en este ciclo.
        if (hasInput) Data?.Invoke(_input.AsSpan(0, samples), captured);
    }

    public void Start(RenderHandler render)
    {
        _render = render;
        _watch.Reset();
        _device.Start();
    }

    /// <summary>La entrada va con la salida: no hay nada que arrancar aparte.</summary>
    void IAudioInput.Start()
    {
    }

    public void Stop()
    {
        try
        {
            _device.Stop();
        }
        catch
        {
        }
    }

    public void ShowControlPanel() => _device.ShowControlPanel();

    public void Dispose()
    {
        Stop();
        _device.Dispose();
    }
}
