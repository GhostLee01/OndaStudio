using OndaStudio.Core.Audio;

namespace OndaStudio.Audio.Vst3;

/// <summary>Un plugin activo en el rack. La señal seca tiene el mismo retardo que la ruta del puente.</summary>
public sealed class VstLiveEffect : IExternalRackEffect, IDisposable
{
    private const int DelayBlocks = 4;
    public const int BridgeFrames = DelayBlocks * VstTransport.Frames;
    private const int HistoryBlocks = 8;
    private readonly int _blockSamples;
    private readonly float[][] _dry = new float[HistoryBlocks][];
    private readonly float[] _wet, _skipped;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Timer _watchdog;
    private VstSession? _session;
    private string? _failure;
    private int _disposed, _restart, _observedRestart, _sample, _sequence, _warm, _heard;
    private float[]? _read;
    private long _lastOutput, _lastRequest;
    private byte[]? _state;

    public VstLiveEffect(VstSlot slot, int rate, int channels)
    {
        Plugin = slot.Plugin;
        (_state, Rate, Channels) = (slot.State, rate, channels);
        _blockSamples = VstTransport.Frames * channels;
        _wet = new float[_blockSamples];
        _skipped = new float[_blockSamples];
        for (int i = 0; i < _dry.Length; i++) _dry[i] = new float[_blockSamples];
        _watchdog = new Timer(_ => CheckWorker(), null, 400, 400);
        Initialization = Task.Run(() => StartAsync(slot, _lifetime.Token));
    }

    public VstPlugin Plugin { get; }
    public int Rate { get; }
    public int Channels { get; }
    public int Latency => BridgeFrames;
    public Task Initialization { get; }
    public bool HasEditor => Volatile.Read(ref _session)?.HasEditor == true;
    public bool IsReady => Volatile.Read(ref _session)?.Running == true;
    public bool HasProcessedAudio => Volatile.Read(ref _heard) != 0;
    internal int? WorkerProcessId => Volatile.Read(ref _session)?.ProcessId;
    public string? Error => Volatile.Read(ref _failure)
        ?? (Volatile.Read(ref _session) is { Running: false } ? "El plugin terminó. La señal original sigue pasando." : null);
    public bool Matches(VstSlot slot, int rate, int channels) => slot.Plugin.Path.Equals(Plugin.Path, StringComparison.OrdinalIgnoreCase)
        && rate == Rate && channels == Channels && _state.AsSpan().SequenceEqual(slot.State);
    public void AcceptState(byte[]? state) => _state = state;

    public async Task<VstReply> CommandAsync(VstCommand command, CancellationToken cancellation = default)
    {
        await Initialization.WaitAsync(cancellation).ConfigureAwait(false);
        return Volatile.Read(ref _session) is { Running: true } session
            ? await session.SendAsync(command, cancellation).ConfigureAwait(false)
            : throw new InvalidOperationException(Error ?? "El plugin VST3 no está listo.");
    }

    private async Task StartAsync(VstSlot slot, CancellationToken token)
    {
        try
        {
            var session = await VstSession.OpenAsync(slot, Rate, Channels, token).ConfigureAwait(false);
            Volatile.Write(ref _watchStart, Environment.TickCount64);
            Interlocked.Exchange(ref _session, session)?.Dispose();
            if (Volatile.Read(ref _disposed) != 0) session.Dispose();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Volatile.Write(ref _failure, ex is OperationCanceledException ? "El plugin tardó demasiado en inicializar." : ex.GetBaseException().Message);
        }
    }

    public void Restart() => Interlocked.Increment(ref _restart);

    public void Process(Span<float> samples)
    {
        int restart = Volatile.Read(ref _restart);
        if (restart != _observedRestart)
        {
            _observedRestart = restart;
            _sequence = unchecked(_sequence + VstTransport.QueueLength);
            _warm = _sample = 0;
        }
        var session = Volatile.Read(ref _session);
        bool connected = session is { Running: true } && session.EnterAudio();
        try
        {
            for (int offset = 0; offset < samples.Length;)
            {
                if (_sample == 0)
                    _read = _warm < DelayBlocks ? null
                        : connected && TakeResult(session!.Audio, unchecked(_sequence - DelayBlocks)) ? _wet
                        : _dry[(_sequence - DelayBlocks) & (HistoryBlocks - 1)];
                var write = _dry[_sequence & (HistoryBlocks - 1)];
                int amount = Math.Min(_blockSamples - _sample, samples.Length - offset);
                var chunk = samples.Slice(offset, amount);
                chunk.CopyTo(write.AsSpan(_sample, amount));
                if (_read is null) chunk.Clear();
                else _read.AsSpan(_sample, amount).CopyTo(chunk);
                _sample += amount;
                offset += amount;
                if (_sample < _blockSamples) continue;
                if (connected)
                {
                    session!.Audio.Submit(_sequence, write);
                    Volatile.Write(ref _lastRequest, Environment.TickCount64);
                }
                _sequence = unchecked(_sequence + 1);
                _warm = Math.Min(DelayBlocks, _warm + 1);
                _sample = 0;
            }
        }
        finally { if (connected) session!.LeaveAudio(); }
    }

    private bool TakeResult(VstTransport transport, int wanted)
    {
        while (transport.NextResult() is int sequence && unchecked(sequence - wanted) <= 0)
        {
            bool match = sequence == wanted;
            transport.ReadOutput(match ? _wet : _skipped, out _, out int length);
            Volatile.Write(ref _lastOutput, Environment.TickCount64);
            if (!match) continue;
            if (length != _blockSamples) return false;
            Volatile.Write(ref _heard, 1);
            return true;
        }
        return false;
    }

    private void CheckWorker()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _session) is not { Running: true } session) return;
        long now = Environment.TickCount64, requested = Volatile.Read(ref _lastRequest), received = Volatile.Read(ref _lastOutput);
        long started = Volatile.Read(ref _watchStart);
        if (requested != 0 && now - requested < 400 && now - Math.Max(started, received) > 2000)
        {
            Volatile.Write(ref _failure, "El plugin dejó de responder. La señal original sigue pasando.");
            session.Dispose();
        }
        if (requested == 0 || now - requested >= 400) Volatile.Write(ref _watchStart, now);
    }

    private long _watchStart = Environment.TickCount64;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _watchdog.Dispose();
        _lifetime.Cancel();
        Volatile.Read(ref _session)?.Dispose();
        _ = Initialization.ContinueWith(_ => _lifetime.Dispose(), TaskScheduler.Default);
    }
}

/// <summary>Fuera del callback la exportación espera cada bloque, con un plazo finito.</summary>
internal sealed class VstOfflineScope(int rate, int channels, CancellationToken cancellation) : IDisposable
{
    private readonly List<VstSession> _sessions = [];

    public IExternalRackEffect Create(VstSlot slot)
    {
        try
        {
            var session = VstSession.OpenAsync(slot, rate, channels, cancellation).GetAwaiter().GetResult();
            _sessions.Add(session);
            return new OfflineEffect(session, channels, cancellation);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellation.IsCancellationRequested)
        {
            throw new InvalidOperationException($"No se pudo preparar «{slot.Plugin.Name}» para renderizar. {ex.GetBaseException().Message}", ex);
        }
    }

    private sealed class OfflineEffect(VstSession session, int channels, CancellationToken cancellation) : IExternalRackEffect
    {
        private int _sequence;
        public int Latency => 0;
        public void Restart() { }

        public void Process(Span<float> samples)
        {
            for (int i = 0; i < samples.Length;)
            {
                cancellation.ThrowIfCancellationRequested();
                int count = Math.Min(VstTransport.Frames * channels, samples.Length - i);
                var chunk = samples.Slice(i, count);
                int sequence = _sequence++;
                if (!session.Running || !session.Audio.Submit(sequence, chunk)) throw new IOException("El VST3 dejó de recibir audio.");
                long start = Environment.TickCount64;
                while (!session.Audio.ReadOutput(chunk, out int result, out int length) || result != sequence || length != count)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!session.Running || Environment.TickCount64 - start > 3000)
                        throw new IOException("El VST3 dejó de responder durante el render.");
                    session.Audio.OutputReady.WaitOne(30);
                }
                i += count;
            }
        }
    }

    public void Dispose()
    {
        foreach (var session in _sessions) session.Dispose();
    }
}
