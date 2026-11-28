using System.Collections.Concurrent;
using System.Diagnostics;
using OndaStudio.Audio.Devices;
using OndaStudio.Audio.Input;
using OndaStudio.Audio.Midi;
using OndaStudio.Audio.Output;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Midi;
using OndaStudio.Core.Mixing;

namespace OndaStudio.Audio.Engine;

/// <summary>
/// Motor multipista.
/// <list type="bullet">
/// <item>La salida es el reloj maestro: en cada bloque se mezclan las pistas (leídas de antemano desde disco
/// por otro hilo), se suma el metrónomo y se anota qué posición de la línea de tiempo sonará y cuándo.</item>
/// <item>Cada bloque grabado trae el instante en que se captó; con esa correspondencia se calcula qué estaba
/// escuchando el músico y la toma se coloca exactamente ahí (compensación automática de latencia).</item>
/// <item>El hilo de audio nunca espera: ni al disco, ni a la interfaz, ni a los bloqueos.</item>
/// <item>La mezcla la hace <see cref="MixGraph"/> (pistas → buses → Master), el mismo que usa la exportación.</item>
/// </list>
/// </summary>
public sealed class AudioEngine : IDisposable, IMixSource
{
    private const int RingSeconds = 2;
    private const int FillChunk = 4096;

    private readonly object _gate = new();
    private readonly object _streamLock = new();
    private readonly ClockMap _clock = new();
    private readonly AutoResetEvent _streamerWake = new(false);
    private IAudioOutput? _output;
    private IAudioInput? _input;
    private bool _inputIsDevice;
    private volatile bool _inputEnabled;
    private TrackSetup[] _setups = [];
    private volatile TrackPlayback[] _tracks = [];
    private volatile MixGraph _graph = new([]);
    private volatile bool _playing;
    private int _inRender;
    private long _position;
    private Thread? _streamer;
    private volatile bool _streamerRunning;
    private readonly float[] _fillBuffer = new float[FillChunk * 2];
    private volatile Recording? _recording;
    private volatile bool _metronomeEnabled = true;
    private volatile float _metronomeVolume = 0.6f;
    private int _underruns;
    private int _corrections;
    private readonly Dictionary<string, ISynth> _synths = [];
    private readonly ConcurrentQueue<LiveMidi> _live = new();
    private SynthFactory _synthFactory = SynthFactory.BuiltIn;
    private volatile string? _monitorTrackId;
    private readonly float[] _synthLeft = new float[MixGraph.MaxChunk];
    private readonly float[] _synthRight = new float[MixGraph.MaxChunk];
    private bool _wasPlaying;
    private LoudnessMeter _loudness = new(48000, 2);
    private int _meterTransport, _meterLastTransport;
    private long _lastMidiActivity;
    private readonly record struct LiveMidi(string? TrackId, int Status, int Data1, int Data2);
    private sealed record LoopRange(long Start, long End);
    private volatile LoopRange? _loop;
    private volatile InputMonitor? _monitor;
    private bool _sameCycleInput;
    private float[] _monitorBlock = new float[16384];
    private bool _monitorLive;
    private int _monitorChannels;

    // Tramo que está mezclando el grafo (solo los usa el hilo de audio, en IMixSource.Fill).
    private bool _chunkPlaying;
    private long _chunkPosition;
    private int _chunkOffset;
    private Recording? _chunkRecording;
    public bool LoopEnabled => _loop is not null;

    public void SetLoop(long start, long end, bool enabled)
    {
        lock (_gate)
        {
            if (_recording is not null) return;
            bool playing = _playing;
            long position = Position;
            StopTransportInternal();
            _loop = enabled && start >= 0 && end > start ? new LoopRange(start, end) : null;
            if (playing) PlayInternal(position);
        }
    }

    private sealed class Recording
    {
        public required long PunchIn { get; init; }
        public required TakeWriter[] Writers { get; init; }
        public required int DeviceChannels { get; init; }
        public required long OffsetFrames { get; init; }
        public required long LimitFrames { get; init; }
        public required long ToleranceFrames { get; init; }
        public MidiRecorder[] Midi { get; init; } = [];

        /// <summary>Pistas que se están grabando: lo que tenían se deja de oír desde el punto de grabación.</summary>
        public HashSet<string> TrackIds { get; init; } = [];
        public long First = long.MinValue;
        public long Expected;
        public volatile bool Stopping;
        public bool StopSignaled;
        public bool Started => First != long.MinValue;
    }

    public EngineSettings Settings { get; private set; } = new();
    public int SampleRate => Settings.SampleRate;
    public bool IsOpen => _output is not null;
    public Metronome Metronome { get; private set; } = new(48000);

    public bool MetronomeEnabled
    {
        get => _metronomeEnabled;
        set => _metronomeEnabled = value;
    }

    public float MetronomeVolume
    {
        get => _metronomeVolume;
        set => _metronomeVolume = Math.Clamp(value, 0f, 1.5f);
    }

    public PeakMeter MasterMeter { get; } = new(2);
    public LoudnessReading ReadLoudness() => Volatile.Read(ref _loudness).Read();
    public void ResetLoudness() => Volatile.Write(ref _loudness, new LoudnessMeter(SampleRate, 2));
    public PeakMeter? InputMeter { get; private set; }
    public bool InputEnabled => _inputEnabled;
    public int InputChannels => _input?.Channels ?? 0;
    public string OutputDescription => _output?.Description ?? "Salida apagada";
    public string InputDescription => _inputEnabled && _input is not null ? _input.Description : "Entrada apagada";
    public double OutputLatencyMs => _output?.LatencyMs ?? 0;
    public double InputLatencyMs => _input?.LatencyMs ?? 0;
    public bool IsPlaying => _playing;
    public long Position => Interlocked.Read(ref _position);
    public long AudiblePosition
    {
        get
        {
            if (!_playing || !_clock.TryMap(Stopwatch.GetTimestamp(), SampleRate, out double frame)) return Position;
            if (_loop is not { } loop) return (long)frame;
            if (frame >= loop.End) return loop.Start + (long)((frame - loop.Start) % (loop.End - loop.Start));
            return Math.Max(loop.Start, (long)frame);
        }
    }
    public bool IsRecording => _recording is not null;
    public int Underruns => Volatile.Read(ref _underruns);
    public int Corrections => Volatile.Read(ref _corrections);
    public int InputDiscontinuities => _input?.Discontinuities ?? 0;
    public int RecordingOverruns => _recording?.Writers.Sum(w => w.Overruns) ?? 0;

    /// <summary>Cortes de la salida (el equipo no llegó a tiempo con el búfer actual).</summary>
    public int OutputGlitches => _output?.Glitches ?? 0;

    /// <summary>Monitoreo de entrada: huecos (la entrada no llegó a tiempo) y recortes (se tiró lo sobrante).</summary>
    public int MonitorDropouts => _monitor?.Dropouts ?? 0;

    public int MonitorTrims => _monitor?.Trims ?? 0;

    /// <summary>
    /// Lo que tarda la voz en llegar a los audífonos al monitorear: entrada + salida + lo que espera en el anillo.
    /// 0 si la entrada está apagada.
    /// </summary>
    public double MonitorLatencyMs => _inputEnabled && _monitor is { } m
        ? InputLatencyMs + OutputLatencyMs + m.ExtraFrames * 1000.0 / SampleRate
        : 0;

    /// <summary>Tomas en curso (para dibujarlas mientras se graba).</summary>
    public IReadOnlyList<TakeWriter> ActiveTakes => _recording?.Writers ?? [];

    /// <summary>Posición en la línea de tiempo de la primera muestra grabada (null hasta que empieza).</summary>
    public long? RecordingFirstFrame => _recording is { Started: true } r ? r.First : null;

    public long RecordingPunchIn => _recording?.PunchIn ?? 0;

    // ---------- MIDI ----------

    /// <summary>Sintetizadores de las pistas MIDI (SoundFont o integrado).</summary>
    public SynthFactory Synths => _synthFactory;

    /// <summary>Pista MIDI que suena con lo que se toca en el teclado (la armada o la seleccionada).</summary>
    public string? MonitorTrackId
    {
        get => _monitorTrackId;
        set => _monitorTrackId = value;
    }

    /// <summary>Momento (Environment.TickCount64) del último mensaje MIDI recibido.</summary>
    public long LastMidiActivity => Interlocked.Read(ref _lastMidiActivity);

    /// <summary>Tomas MIDI de la última grabación (las deja <see cref="StopRecordingAsync"/>).</summary>
    public IReadOnlyList<RecordedMidiTake> LastMidiTakes { get; private set; } = [];

    /// <summary>Cambia el sintetizador de todas las pistas MIDI.</summary>
    public void SetSynthFactory(SynthFactory factory)
    {
        lock (_gate)
        {
            bool playing = _playing;
            long position = Position;
            if (_recording is null) StopTransportInternal();
            _synthFactory = factory;
            _synths.Clear();
            RebuildTracks();
            if (playing && _recording is null && _output is not null) PlayInternal(position);
        }
    }

    /// <summary>
    /// Mensaje de un teclado MIDI (desde su hilo). Suena en la pista monitorizada y, si se está grabando,
    /// se anota en la posición que se escuchaba en el instante <paramref name="ticks"/>.
    /// </summary>
    public void ReceiveMidi(int status, int data1, int data2, long ticks)
    {
        Interlocked.Exchange(ref _lastMidiActivity, Environment.TickCount64);
        _live.Enqueue(new LiveMidi(null, status, data1, data2));
        if (_recording is { Stopping: false, Midi.Length: > 0 } rec && _clock.TryMap(ticks, SampleRate, out double position))
        {
            long frame = (long)Math.Round(position);
            foreach (var recorder in rec.Midi) recorder.Add(status, data1, data2, frame);
        }
    }

    /// <summary>Hace sonar una nota en una pista (teclado del editor de notas). No se graba.</summary>
    public void PreviewNote(string trackId, int key, int velocity)
    {
        _live.Enqueue(new LiveMidi(trackId, velocity > 0 ? 0x90 : 0x80, Math.Clamp(key, 0, 127), Math.Clamp(velocity, 0, 127)));
    }

    /// <summary>Tomas MIDI en curso, con las notas pulsadas hasta ahora.</summary>
    public IReadOnlyList<LiveMidiTake> ActiveMidiTakes()
    {
        var rec = _recording;
        if (rec is null || rec.Midi.Length == 0) return [];
        long now = _clock.TryMap(Stopwatch.GetTimestamp(), SampleRate, out double heard) ? (long)heard : Position;
        return rec.Midi.Select(m => new LiveMidiTake(m.TrackId, m.PunchIn, m.Snapshot(now))).ToArray();
    }

    /// <summary>Instante (ticks) en que sonó o sonará una posición mientras se reproduce (pruebas).</summary>
    internal bool TryTicksAt(long position, out long ticks) => _clock.TryUnmap(position, SampleRate, out ticks);

    /// <summary>Un dispositivo falló (desconexión). Llega desde un hilo de audio.</summary>
    public event Action<Exception>? DeviceFailed;

    /// <summary>La grabación debe terminar sola (límite de tiempo o error de disco). Llega desde un hilo de fondo.</summary>
    public event Action<string>? AutoStopRequested;

    // ---------- dispositivos ----------

    public void Open(EngineSettings settings, bool withInput) => OpenInternal(settings, withInput, null);

    /// <summary>Abre el motor con una salida dada (pruebas: la salida se «tira» a mano, sin hilo propio).</summary>
    internal void OpenWith(IAudioOutput output, EngineSettings settings) => OpenInternal(settings, false, output);

    private void OpenInternal(EngineSettings settings, bool withInput, IAudioOutput? custom)
    {
        lock (_gate)
        {
            CloseInternal();
            Settings = settings;
            ResetLoudness();
            var tempo = Metronome.Tempo;
            Metronome = new Metronome(settings.SampleRate) { Tempo = tempo };
            try
            {
                if (custom is not null)
                {
                    _output = custom;
                }
                else
                {
                    switch (settings.Backend)
                    {
                        case AudioBackend.Asio:
                        {
                            var duplex = new AsioDuplexDevice(settings);
                            _output = duplex;
                            AttachInput(duplex, isDevice: true);
                            break;
                        }
                        case AudioBackend.Simulated:
                        {
                            var simulated = new SimulatedAudioDevice(settings);
                            _output = simulated;
                            AttachInput(simulated, isDevice: true);
                            break;
                        }
                        default:
                            _output = WasapiOutput.Open(settings);
                            break;
                    }
                }
                _output.Stopped += OnDeviceStopped;
                RebuildTracks();
                StartStreamer();
                _output.Start(Render);
                if (withInput) EnableInputInternal(true);
            }
            catch
            {
                CloseInternal();
                throw;
            }
        }
    }

    public void Close()
    {
        lock (_gate) CloseInternal();
    }

    /// <summary>Activa o apaga la entrada (micrófono). En ASIO y simulado la entrada va con la salida.</summary>
    public void EnableInput(bool enabled)
    {
        lock (_gate) EnableInputInternal(enabled);
    }

    private void EnableInputInternal(bool enabled)
    {
        if (_output is null) return;
        if (!enabled && _recording is not null) throw new InvalidOperationException("No se puede apagar la entrada mientras se graba.");
        if (_inputIsDevice)
        {
            _inputEnabled = enabled;
            return;
        }
        if (enabled == _inputEnabled) return;
        if (enabled)
        {
            var input = WasapiInput.Open(Settings);
            AttachInput(input, isDevice: false);
            _inputEnabled = true;
            input.Start();
        }
        else
        {
            _inputEnabled = false;
            DetachInput();
        }
    }

    private void AttachInput(IAudioInput input, bool isDevice)
    {
        _input = input;
        _inputIsDevice = isDevice;
        InputMeter = new PeakMeter(Math.Max(1, input.Channels));
        // Con entrada y salida en el mismo dispositivo los relojes coinciden: no hace falta colchón.
        // Con dos dispositivos WASAPI se guarda un búfer de entrada de margen.
        int cushion = isDevice ? 0 : (int)Math.Ceiling(Math.Max(1, input.LatencyMs) * SampleRate / 1000);
        _monitor = new InputMonitor(input.Channels, cushion, SampleRate / 2);
        _sameCycleInput = input is ISameCycleInput;
        if (input is ISameCycleInput early) early.EarlyData += OnEarlyInput;
        input.Data += OnInputData;
        input.Stopped += OnDeviceStopped;
    }

    private void DetachInput()
    {
        var input = _input;
        if (input is null) return;
        input.Data -= OnInputData;
        input.Stopped -= OnDeviceStopped;
        if (input is ISameCycleInput early) early.EarlyData -= OnEarlyInput;
        if (!_inputIsDevice) input.Dispose();
        _input = null;
        _monitor = null;
        InputMeter = null;
    }

    private void CloseInternal()
    {
        if (_recording is { } rec)
        {
            rec.Stopping = true;
            _recording = null;
            foreach (var w in rec.Writers) w.CompleteAsync().GetAwaiter().GetResult();
        }
        StopTransportInternal();
        _output?.Stop();
        if (!_inputIsDevice) _input?.Stop();
        _inputEnabled = false;
        DetachInput();
        if (_output is not null)
        {
            _output.Stopped -= OnDeviceStopped;
            _output.Dispose();
            _output = null;
        }
        StopStreamer();
        lock (_streamLock)
        {
            foreach (var t in _tracks) t.Dispose();
            _graph = new MixGraph([]);
            _tracks = [];
        }
        _synths.Clear(); // la frecuencia puede cambiar al reabrir
    }

    /// <summary>Abre el panel del driver ASIO (con el motor abierto se usa la misma instancia).</summary>
    public void ShowAsioControlPanel(string driver)
    {
        if (_output is AsioDuplexDevice duplex) duplex.ShowControlPanel();
        else DeviceCatalog.ShowAsioControlPanel(driver);
    }

    private void OnDeviceStopped(Exception? error)
    {
        if (error is not null) DeviceFailed?.Invoke(error);
    }

    // ---------- pistas ----------

    /// <summary>Define las pistas y sus clips. Si está sonando, sigue desde la misma posición.</summary>
    public void SetTracks(IReadOnlyList<TrackSetup> setups)
    {
        lock (_gate)
        {
            _setups = setups.ToArray();
            bool wasPlaying = _playing;
            long position = Position;
            StopTransportInternal();
            RebuildTracks();
            if (wasPlaying && _output is not null) PlayInternal(position);
        }
    }

    /// <summary>
    /// Cambia solo el ruteo (salidas, envíos, buses o grupos agregados o quitados) sin detener el transporte:
    /// las pistas con audio o MIDI siguen leyendo donde iban y solo se arma un grafo nuevo.
    /// Quien llama garantiza que lo demás (clips, instrumentos) no cambió. Devuelve false si cambió la lista de
    /// pistas con audio o MIDI (o su tipo o canales): entonces hay que usar <see cref="SetTracks"/>.
    /// </summary>
    public bool TryUpdateRouting(IReadOnlyList<TrackSetup> setups)
    {
        lock (_gate)
        {
            if (_output is null || _recording is not null) return false;
            var current = _tracks;
            var byId = new Dictionary<string, TrackPlayback>();
            foreach (var t in current) byId.TryAdd(t.Setup.Id, t);
            if (setups.Count(s => !s.IsBus) != current.Count(t => !t.IsBus)) return false;
            var next = new TrackPlayback[setups.Count];
            for (int i = 0; i < setups.Count; i++)
            {
                var setup = setups[i];
                if (byId.Remove(setup.Id, out var existing) && existing.IsBus == setup.IsBus
                    && (existing.Setup.Midi is null) == (setup.Midi is null) && existing.Setup.Channels == setup.Channels)
                {
                    next[i] = existing;
                }
                else if (setup.IsBus)
                {
                    next[i] = new TrackPlayback(setup, 1, SampleRate); // un bus no lee del disco: armarlo aquí es barato
                }
                else
                {
                    foreach (var created in next.Where(t => t is not null && !current.Contains(t))) created.Dispose();
                    return false;
                }
            }

            lock (_streamLock)
            {
                for (int i = 0; i < next.Length; i++) next[i].Setup = setups[i];
                // El hilo de audio toma el grafo nuevo en su próximo bloque; el anterior no se toca más.
                _graph = new MixGraph(next, SampleRate);
                _tracks = next;
                // Solo pueden sobrar buses (sin archivos abiertos): liberarlos aunque el bloque en curso aún los use es inocuo.
                foreach (var gone in byId.Values) gone.Dispose();
            }
            _setups = setups.ToArray();
            return true;
        }
    }

    private void RebuildTracks()
    {
        lock (_streamLock)
        {
            var old = _tracks;
            // Cada pista MIDI conserva su sintetizador entre reconstrucciones (solo lo usa el hilo de audio).
            foreach (string gone in _synths.Keys.Where(id => !_setups.Any(s => s.Id == id && s.Midi is not null)).ToList()) _synths.Remove(gone);
            var tracks = _setups.Select(s =>
            {
                ISynth? synth = null;
                if (s.Midi is not null && !s.IsBus && !_synths.TryGetValue(s.Id, out synth)) _synths[s.Id] = synth = _synthFactory.Create(SampleRate);
                return new TrackPlayback(s, s.IsBus ? 1 : SampleRate * RingSeconds, SampleRate, synth);
            }).ToArray();
            // El grafo (con sus búferes) se arma aquí, fuera del hilo de audio, y se publica junto con las pistas.
            _graph = new MixGraph(tracks, SampleRate);
            _tracks = tracks;
            foreach (var t in old) t.Dispose();
        }
    }

    // ---------- transporte ----------

    public void Play(long from)
    {
        lock (_gate)
        {
            if (_output is null) throw new InvalidOperationException("El motor de audio está apagado.");
            PlayInternal(from);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_recording is not null) return;
            StopTransportInternal();
        }
    }

    private void PlayInternal(long from)
    {
        StopTransportInternal();
        if (_loop is { } loop && (from < loop.Start || from >= loop.End)) from = loop.Start;
        lock (_streamLock)
        {
            foreach (var t in _tracks)
            {
                if (t.Mix.Rack is { } rack && rack.LastProcessed != 0) t.Mix.Rack = rack.Restart();
                if (t.Mix.Audition is { } audition && audition.Processor.LastProcessed != 0)
                    t.Mix.Audition = audition with { Processor = audition.Processor.Restart() };
                t.Ring.Reset();
                t.FillPosition = from;
                Fill(t);
            }
            Interlocked.Exchange(ref _position, from);
            _clock.Invalidate();
            Interlocked.Increment(ref _meterTransport);
            _playing = true;
        }
    }

    private void StopTransportInternal()
    {
        if (!_playing) return;
        _playing = false;
        Interlocked.MemoryBarrier();
        // Espera a que el hilo de audio termine el bloque en curso (nunca lo bloquea a él).
        var wait = Stopwatch.StartNew();
        while (Volatile.Read(ref _inRender) != 0 && wait.ElapsedMilliseconds < 250) Thread.Sleep(0);
        _clock.Invalidate();
    }

    // ---------- hilo de salida ----------

    private void Render(Span<float> stereo, long audibleTicks)
    {
        Interlocked.Exchange(ref _inRender, 1);
        try
        {
            stereo.Clear();
            var graph = _graph;
            var tracks = graph.Tracks;
            int frames = stereo.Length / 2;
            var loudness = Volatile.Read(ref _loudness);
            DrainLiveMidi(tracks);
            PrepareMonitor(tracks, frames);
            graph.UpdateAudibility();
            if (!_playing)
            {
                if (_wasPlaying)
                {
                    _wasPlaying = false;
                    loudness.EndSegment();
                    foreach (var t in tracks) t.Midi?.Stop();
                }
                // Parado solo suenan las notas tocadas en vivo, sus colas y la entrada monitoreada, por el mismo grafo.
                _chunkPlaying = false;
                _chunkRecording = null;
                long stoppedAt = Position;
                for (int done = 0; done < frames;)
                {
                    int count = Math.Min(frames - done, MixGraph.MaxChunk);
                    _chunkOffset = done;
                    graph.Process(stereo.Slice(done * 2, count * 2), count, this, stoppedAt, playing: false);
                    done += count;
                }
                MasterMeter.Process(stereo);
                return;
            }
            _wasPlaying = true;
            int generation = Volatile.Read(ref _meterTransport);
            if (_meterLastTransport != generation)
            {
                _meterLastTransport = generation;
                loudness.EndSegment();
            }
            long position = Interlocked.Read(ref _position);
            var rec = _recording;
            var loop = _loop;
            int filled = 0;
            _clock.Update(position, audibleTicks);
            _chunkPlaying = true;
            _chunkRecording = rec;
            while (filled < frames)
            {
                int count = loop is null ? frames - filled : (int)Math.Min(frames - filled, loop.End - position);
                count = Math.Min(count, MixGraph.MaxChunk);
                var segment = stereo.Slice(filled * 2, count * 2);
                _chunkPosition = position;
                _chunkOffset = filled;
                graph.Process(segment, count, this, position);
                loudness.Process(segment);
                if (_metronomeEnabled) Metronome.Render(segment, position, _metronomeVolume);
                else if (rec is not null && position < rec.PunchIn)
                    Metronome.Render(segment[..((int)Math.Min(count, rec.PunchIn - position) * 2)], position, _metronomeVolume);
                filled += count;
                position += count;
                if (loop is not null && position >= loop.End) position = loop.Start;
            }
            _chunkRecording = null;

            MasterMeter.Process(stereo);
            Interlocked.Exchange(ref _position, position);
        }
        finally
        {
            Volatile.Write(ref _inRender, 0);
        }
        _streamerWake.Set();
    }

    /// <summary>
    /// Señal de una pista para el tramo que mezcla el grafo: disco (o sintetizador) mientras suena el transporte,
    /// más la entrada si la pista monitorea. Parado, solo lo que se toca o se monitorea.
    /// </summary>
    bool IMixSource.Fill(TrackPlayback track, Span<float> buffer, int frames, bool audible)
    {
        if (track.Midi is { } midi)
        {
            if (_chunkPlaying)
            {
                long replace = _chunkRecording is { } r && r.TrackIds.Contains(track.Setup.Id) ? r.PunchIn : long.MaxValue;
                RenderSynth(midi, buffer, frames, _chunkPosition, replace);
                return true;
            }
            if (midi.Synth.ActiveVoices == 0) return false;
            RenderSynth(midi, buffer, frames, -1);
            return true;
        }

        int channels = track.Channels;
        bool monitor = _monitorLive && track.Mix.Monitor;
        if (_chunkPlaying)
        {
            int got = track.Ring.Read(buffer);
            if (got < buffer.Length)
            {
                buffer[got..].Clear();
                Interlocked.Increment(ref _underruns);
            }
            // Si se graba en esta pista, la toma nueva reemplaza a la anterior: desde el punto de grabación
            // lo que había ya no suena (antes sí, para entrar a tiempo).
            if (_chunkRecording is { } rec && rec.TrackIds.Contains(track.Setup.Id) && rec.PunchIn < _chunkPosition + frames)
                buffer[((int)Math.Clamp(rec.PunchIn - _chunkPosition, 0, frames) * channels)..].Clear();
        }
        else
        {
            if (!monitor) return false;
            buffer.Clear();
        }
        if (monitor) InputMonitor.AddInput(_monitorBlock, _monitorChannels, _chunkOffset, buffer, channels, frames, track.Mix.Input,
            duplicateMono: channels == 2 && track.Setup.Channels == 1);
        return true;
    }

    /// <summary>Sintetiza un bloque (estéreo intercalado). Con <paramref name="position"/> negativa solo suena lo tocado en vivo.</summary>
    private void RenderSynth(MidiPlayback midi, Span<float> interleaved, int frames, long position, long replaceFrom = long.MaxValue)
    {
        var left = _synthLeft.AsSpan(0, frames);
        var right = _synthRight.AsSpan(0, frames);
        if (position < 0) midi.RenderIdle(left, right);
        else midi.Render(position, left, right, replaceFrom);
        for (int f = 0; f < frames; f++)
        {
            interleaved[2 * f] = left[f];
            interleaved[2 * f + 1] = right[f];
        }
    }

    private void DrainLiveMidi(TrackPlayback[] tracks)
    {
        if (_live.IsEmpty) return;
        string? monitor = _monitorTrackId;
        while (_live.TryDequeue(out var e))
        {
            string? target = e.TrackId ?? monitor;
            if (target is null) continue;
            foreach (var t in tracks)
            {
                if (t.Midi is not null && t.Setup.Id == target)
                {
                    t.Midi.Live(e.Status, e.Data1, e.Data2);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Lee de una vez el bloque de entrada que se escuchará en este ciclo (si alguna pista de audio monitorea).
    /// Cada pista toma después sus canales.
    /// </summary>
    private void PrepareMonitor(TrackPlayback[] tracks, int frames)
    {
        _monitorLive = false;
        var monitor = _monitor;
        if (monitor is null || !_inputEnabled) return;
        bool wanted = false;
        foreach (var t in tracks)
        {
            if (!t.IsMidi && t.Mix.Monitor)
            {
                wanted = true;
                break;
            }
        }
        if (!wanted) return;
        int n = frames * monitor.Channels;
        if (_monitorBlock.Length < n) _monitorBlock = new float[n * 2];
        _monitorChannels = monitor.Channels;
        _monitorLive = monitor.Read(_monitorBlock.AsSpan(0, n));
    }

    // ---------- lectura anticipada desde disco ----------

    private void StartStreamer()
    {
        _streamerRunning = true;
        _streamer = new Thread(StreamLoop) { IsBackground = true, Name = "Onda lectura de disco", Priority = ThreadPriority.AboveNormal };
        _streamer.Start();
    }

    private void StopStreamer()
    {
        _streamerRunning = false;
        _streamerWake.Set();
        _streamer?.Join(2000);
        _streamer = null;
    }

    private void StreamLoop()
    {
        while (_streamerRunning)
        {
            _streamerWake.WaitOne(15);
            if (!_playing) continue;
            lock (_streamLock)
            {
                if (!_playing) continue;
                foreach (var t in _tracks) Fill(t);
            }
        }
    }

    private void Fill(TrackPlayback track)
    {
        if (track.IsMidi || track.IsBus) return; // las pistas MIDI se sintetizan en el hilo de audio; los buses no leen del disco
        int channels = track.Channels;
        int samples = FillChunk * channels;
        try
        {
            while (track.Ring.Free >= samples)
            {
                var chunk = _fillBuffer.AsSpan(0, samples);
                var loop = _loop;
                int done = 0;
                while (done < FillChunk)
                {
                    int count = loop is null ? FillChunk - done : (int)Math.Min(FillChunk - done, loop.End - track.FillPosition);
                    track.Reader.Read(track.FillPosition, chunk.Slice(done * channels, count * channels));
                    done += count;
                    track.FillPosition += count;
                    if (loop is not null && track.FillPosition >= loop.End) track.FillPosition = loop.Start;
                }
                track.Ring.Write(chunk);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Trace.WriteLine($"Lectura de pista: {ex.Message}");
        }
    }

    // ---------- grabación ----------

    /// <summary>
    /// Empieza a grabar en las pistas armadas desde <paramref name="punchIn"/>. Con conteo previo el
    /// transporte arranca <paramref name="countInBars"/> compases antes, con metrónomo.
    /// </summary>
    public void StartRecording(long punchIn, IReadOnlyList<ArmedTrack> armed, int countInBars, SampleFormat format, TimeSpan? limit, double latencyOffsetMs,
        IReadOnlyList<string>? midiTracks = null)
    {
        lock (_gate)
        {
            midiTracks ??= [];
            if (_output is null) throw new InvalidOperationException("El motor de audio está apagado.");
            if (_recording is not null) throw new InvalidOperationException("Ya se está grabando.");
            if (armed.Count == 0 && midiTracks.Count == 0) throw new AudioDeviceException("Arma al menos una pista para grabar (botón ● de la pista).");
            StopTransportInternal();
            _loop = null; // Las tomas son lineales; el bucle se usa para reproducir y editar.
            int deviceChannels = 0;
            if (armed.Count > 0)
            {
                EnableInputInternal(true);
                deviceChannels = _input?.Channels ?? 0;
                if (deviceChannels == 0) throw new AudioDeviceException("La entrada de audio no está disponible.");
            }
            else if (_inputEnabled)
            {
                deviceChannels = _input?.Channels ?? 0;
            }

            var writers = new List<TakeWriter>();
            try
            {
                foreach (var a in armed)
                {
                    int first = Math.Clamp(a.FirstInput, 0, Math.Max(0, deviceChannels - a.Channels));
                    writers.Add(new TakeWriter(a with { FirstInput = first }, SampleRate, format, punchIn));
                }
            }
            catch
            {
                foreach (var w in writers) w.CompleteAsync().GetAwaiter().GetResult();
                throw;
            }

            long preroll = (long)Math.Round(Math.Max(0, countInBars) * Metronome.Tempo.FramesPerBar(SampleRate));
            _recording = new Recording
            {
                PunchIn = punchIn,
                Writers = writers.ToArray(),
                Midi = midiTracks.Select(id => new MidiRecorder(id, punchIn, SampleRate)).ToArray(),
                TrackIds = armed.Select(a => a.TrackId).Concat(midiTracks).ToHashSet(),
                DeviceChannels = Math.Max(1, deviceChannels),
                OffsetFrames = (long)Math.Round(latencyOffsetMs * SampleRate / 1000),
                LimitFrames = limit is { } l ? (long)(l.TotalSeconds * SampleRate) : 0,
                ToleranceFrames = SampleRate / 200,
            };
            PlayInternal(punchIn - preroll);
        }
    }

    /// <summary>Termina la grabación, cierra los archivos y devuelve las tomas ya ubicadas en la línea de tiempo.</summary>
    public async Task<IReadOnlyList<RecordedTake>> StopRecordingAsync()
    {
        Recording? rec;
        long end;
        lock (_gate)
        {
            rec = _recording;
            if (rec is null) return [];
            end = _clock.TryMap(Stopwatch.GetTimestamp(), SampleRate, out double heard) ? (long)heard : Position;
            rec.Stopping = true;
            _recording = null;
            StopTransportInternal();
        }

        var midiTakes = new List<RecordedMidiTake>();
        foreach (var recorder in rec.Midi)
        {
            var notes = recorder.Finish(Math.Max(end, rec.PunchIn + 1));
            if (notes.Count == 0) continue;
            long length = Math.Max(end - rec.PunchIn, notes.Max(n => n.End));
            midiTakes.Add(new RecordedMidiTake(recorder.TrackId, rec.PunchIn, length, notes));
        }
        LastMidiTakes = midiTakes;

        var takes = new List<RecordedTake>();
        foreach (var writer in rec.Writers)
        {
            long frames = await writer.CompleteAsync().ConfigureAwait(false);
            if (!rec.Started || frames <= 0)
            {
                TryDelete(writer.Track.Path);
                continue;
            }
            long start = Math.Max(rec.First, rec.PunchIn);
            long offset = start - rec.First;
            long length = frames - offset;
            if (length > 0) takes.Add(new RecordedTake(writer.Track.TrackId, writer.Track.Path, start, offset, length, writer.Peaks));
            else TryDelete(writer.Track.Path);
        }
        return takes;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    // ---------- hilo de entrada ----------

    /// <summary>ASIO: la entrada de este ciclo, antes de calcular la salida (solo para escucharla).</summary>
    private void OnEarlyInput(ReadOnlySpan<float> data, long captureTicks)
    {
        if (_inputEnabled) _monitor?.Write(data);
    }

    private void OnInputData(ReadOnlySpan<float> data, long captureTicks)
    {
        if (!_inputEnabled) return;
        InputMeter?.Process(data);
        if (!_sameCycleInput) _monitor?.Write(data);
        var rec = _recording;
        if (rec is null || rec.Stopping || rec.StopSignaled) return; // StopSignaled: límite alcanzado o error, no se escribe más

        int channels = rec.DeviceChannels;
        int frames = data.Length / channels;
        long position;
        if (captureTicks != 0 && _clock.TryMap(captureTicks, SampleRate, out double mapped))
        {
            position = (long)Math.Round(mapped) - rec.OffsetFrames;
        }
        else if (rec.Started)
        {
            position = rec.Expected; // sin marca de tiempo: se asume continuidad
        }
        else
        {
            return; // todavía no se sabe dónde colocarlo
        }

        int skip = 0;
        if (!rec.Started)
        {
            if (position + frames <= rec.PunchIn) return; // aún en el conteo previo
            rec.First = position;
            rec.Expected = position;
        }
        else
        {
            long diff = position - rec.Expected;
            if (diff > rec.ToleranceFrames)
            {
                // El dispositivo perdió datos (o los relojes se separaron): se rellena con silencio.
                foreach (var w in rec.Writers) w.PushSilence((int)Math.Min(diff, SampleRate * 10L));
                rec.Expected += diff;
                Interlocked.Increment(ref _corrections);
            }
            else if (diff < -rec.ToleranceFrames)
            {
                // Llegó audio que se solapa con lo ya escrito: se descarta el exceso.
                skip = (int)Math.Min(frames, -diff);
                Interlocked.Increment(ref _corrections);
            }
        }

        int take = frames - skip;
        if (rec.LimitFrames > 0)
        {
            // La toma se corta exactamente en el límite, aunque la interfaz tarde en detener el transporte.
            long room = rec.PunchIn + rec.LimitFrames - rec.Expected;
            take = (int)Math.Clamp(room, 0, take);
        }
        foreach (var w in rec.Writers) w.Push(data, channels, skip, take);
        rec.Expected += take;

        string? reason = null;
        if (rec.LimitFrames > 0 && rec.Expected - rec.PunchIn >= rec.LimitFrames) reason = "Se alcanzó el tiempo límite: la grabación se detuvo sola.";
        else if (rec.Writers.Any(w => w.Overruns > 0)) reason = "El disco no pudo guardar el audio a tiempo. Se detuvo la toma para conservar lo grabado sin desplazar los fragmentos siguientes.";
        else if (rec.Writers.FirstOrDefault(w => w.Error is not null) is { } failed) reason = $"No se pudo escribir en el disco ({failed.Error!.Message}). Se conservó lo grabado hasta ese momento.";
        if (reason is not null)
        {
            rec.StopSignaled = true;
            ThreadPool.QueueUserWorkItem(_ => AutoStopRequested?.Invoke(reason));
        }
    }

    public void Dispose()
    {
        Close();
        _streamerWake.Dispose();
    }
}
