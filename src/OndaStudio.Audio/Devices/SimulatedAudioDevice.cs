using System.Diagnostics;
using OndaStudio.Audio.Input;
using OndaStudio.Audio.Output;

namespace OndaStudio.Audio.Devices;

/// <summary>
/// Dispositivo de audio simulado con latencias conocidas. En modo «lazo» lo que sale por el
/// altavoz vuelve por el micrófono, como en la vida real: sirve para comprobar automáticamente
/// que una pista grabada encima de otra queda alineada.
/// </summary>
public sealed class SimulatedAudioDevice : IAudioOutput, IAudioInput
{
    private const int Block = 480;
    private const int HistoryFrames = 1 << 17;

    private readonly int _outputLatency;
    private readonly int _inputLatency;
    private readonly SimulatedInput _mode;
    private readonly double _speed;
    private long _baseTicks = Stopwatch.GetTimestamp();
    private readonly float[] _history = new float[HistoryFrames * 2];
    private readonly float[] _out = new float[Block * 2];
    private readonly float[] _in = new float[Block * 2];
    private RenderHandler? _render;
    private Thread? _thread;
    private volatile bool _running;
    private long _deviceFrame;

    public SimulatedAudioDevice(EngineSettings settings)
    {
        SampleRate = settings.SampleRate;
        _outputLatency = settings.SimulatedOutputLatencyFrames;
        _inputLatency = settings.SimulatedInputLatencyFrames;
        _mode = settings.SimulatedInput;
        _speed = settings.SimulatedRealTime ? 1 : 8;
        string what = _mode == SimulatedInput.Loopback ? "salida → entrada" : "tono de prueba";
        Description = $"Dispositivo simulado ({what}) · salida {OutputLatencyMs:0.#} ms + entrada {InputLatencyMs:0.#} ms";
    }

    public string Description { get; }
    public string DeviceName => "Dispositivo simulado";
    public int SampleRate { get; }
    public int Channels => 2;
    public int Discontinuities => 0;
    public int Glitches => 0;
    public double OutputLatencyMs => _outputLatency * 1000.0 / SampleRate;
    public double InputLatencyMs => _inputLatency * 1000.0 / SampleRate;
    double IAudioOutput.LatencyMs => OutputLatencyMs;
    double IAudioInput.LatencyMs => InputLatencyMs;

    public event AudioDataHandler? Data;
    public event Action<Exception?>? Stopped;

    public void Start(RenderHandler render)
    {
        _render = render;
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "Onda dispositivo simulado" };
        _thread.Start();
    }

    void IAudioInput.Start()
    {
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(2000);
        _thread = null;
    }

    /// <summary>Reloj virtual por muestras: coherente aunque la simulación vaya más rápida que el tiempo real.</summary>
    private long Ticks(long deviceFrame) => _baseTicks + AudioClock.FramesToTicks(deviceFrame, SampleRate);

    private void Run()
    {
        // El reloj virtual arranca junto con el hilo: así coincide con el tiempo real (y con las marcas de un teclado MIDI).
        var clock = Stopwatch.StartNew();
        _baseTicks = Stopwatch.GetTimestamp();
        while (_running)
        {
            long due = (long)(clock.Elapsed.TotalSeconds * SampleRate * _speed);
            if (_deviceFrame + Block > due)
            {
                Thread.Sleep(1);
                continue;
            }
            long t = _deviceFrame;

            // Salida: lo que se calcula ahora suena dentro de _outputLatency frames.
            Array.Clear(_out);
            _render?.Invoke(_out, Ticks(t + _outputLatency));
            for (int f = 0; f < Block; f++)
            {
                int h = (int)((t + f) & (HistoryFrames - 1)) * 2;
                _history[h] = _out[2 * f];
                _history[h + 1] = _out[2 * f + 1];
            }

            // Entrada: el bloque que llega ahora se captó hace (_inputLatency + Block) frames.
            if (Data is { } data)
            {
                long captured = t - _inputLatency - Block;
                for (int f = 0; f < Block; f++)
                {
                    float v = _mode == SimulatedInput.Loopback ? Heard(captured + f) : Tone(captured + f);
                    _in[2 * f] = v;
                    _in[2 * f + 1] = v * 0.9f;
                }
                data(_in, Ticks(captured));
            }
            _deviceFrame += Block;
        }
        Stopped?.Invoke(null);
    }

    /// <summary>Lo que el micrófono capta en el instante (frame de dispositivo) dado: la salida de hace _outputLatency.</summary>
    private float Heard(long deviceFrame)
    {
        long outputFrame = deviceFrame - _outputLatency;
        if (outputFrame < 0 || outputFrame <= _deviceFrame - HistoryFrames + Block) return 0;
        int h = (int)(outputFrame & (HistoryFrames - 1)) * 2;
        return 0.5f * (_history[h] + _history[h + 1]);
    }

    private float Tone(long deviceFrame)
    {
        double t = (double)Math.Max(0, deviceFrame) / SampleRate;
        double envelope = 0.15 + 0.6 * Math.Pow(Math.Max(0, Math.Sin(Math.PI * 1.5 * t)), 8);
        return (float)(envelope * Math.Sin(2 * Math.PI * 220 * t));
    }

    public void Dispose() => Stop();
}
