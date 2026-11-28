using System.IO.MemoryMappedFiles;
using OndaStudio.Core.Audio;

namespace OndaStudio.Audio.Vst3;

public sealed record VstParameter(uint Id, string Name, double Value, int Steps);
public sealed record VstCommand(string Action, byte[]? State = null, uint Parameter = 0, double Value = 0);
public sealed record VstReply(bool Ok, string? Error = null, VstPlugin? Plugin = null, bool HasEditor = false,
    byte[]? State = null, VstParameter[]? Parameters = null, long EditorHandle = 0);

/// <summary>Dos colas SPSC en memoria compartida. Cada lado publica índices después de copiar sus muestras.</summary>
public sealed unsafe class VstTransport : IDisposable
{
    public const int Frames = 256;
    public const int MaxSamples = Frames * 2;
    public const int QueueLength = 16;
    public const string ReplyPrefix = "ONDA-VST ";
    private const int SlotSize = 2 * sizeof(int) + MaxSamples * sizeof(float);
    private const int HeaderSize = 64;
    private const int MapSize = HeaderSize + 2 * QueueLength * SlotSize;
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private byte* _address;
    private readonly EventWaitHandle _audioReady;
    private readonly EventWaitHandle _resultReady;
    private readonly EventWaitHandle _stop;

    public VstTransport(string key, bool create)
    {
        string name = "Local\\OndaVst-" + key;
        _map = create ? MemoryMappedFile.CreateNew(name, MapSize) : MemoryMappedFile.OpenExisting(name);
        _view = _map.CreateViewAccessor(0, MapSize);
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _address);
        _audioReady = Open(".input", EventResetMode.AutoReset);
        _resultReady = Open(".output", EventResetMode.AutoReset);
        _stop = Open(".stop", EventResetMode.ManualReset);

        EventWaitHandle Open(string suffix, EventResetMode mode) => create
            ? new EventWaitHandle(false, mode, name + suffix) : EventWaitHandle.OpenExisting(name + suffix);
    }

    public WaitHandle InputReady => _audioReady;
    public WaitHandle OutputReady => _resultReady;
    public WaitHandle Stopped => _stop;
    public void Stop() => _stop.Set();
    public bool Submit(int sequence, ReadOnlySpan<float> samples) => Put(0, sequence, samples, _audioReady);
    public bool Respond(int sequence, ReadOnlySpan<float> samples) => Put(1, sequence, samples, _resultReady);
    public bool ReadInput(Span<float> samples, out int sequence, out int length) => Take(0, samples, out sequence, out length);
    public bool ReadOutput(Span<float> samples, out int sequence, out int length) => Take(1, samples, out sequence, out length);

    public int? NextResult()
    {
        int* cursor = (int*)_address + 2;
        int read = cursor[1];
        return read == Volatile.Read(ref cursor[0]) ? null : *(int*)Slot(1, read);
    }

    private bool Put(int queue, int sequence, ReadOnlySpan<float> samples, EventWaitHandle signal)
    {
        if (samples.Length > MaxSamples) throw new ArgumentOutOfRangeException(nameof(samples));
        int* cursor = (int*)_address + queue * 2;
        int write = cursor[0];
        if (unchecked(write - Volatile.Read(ref cursor[1])) >= QueueLength) return false;
        byte* slot = Slot(queue, write);
        *(int*)slot = sequence;
        ((int*)slot)[1] = samples.Length;
        samples.CopyTo(new Span<float>(slot + 8, samples.Length));
        Volatile.Write(ref cursor[0], unchecked(write + 1));
        signal.Set();
        return true;
    }

    private bool Take(int queue, Span<float> samples, out int sequence, out int length)
    {
        int* cursor = (int*)_address + queue * 2;
        int read = cursor[1];
        if (read == Volatile.Read(ref cursor[0]))
        {
            sequence = length = 0;
            return false;
        }
        byte* slot = Slot(queue, read);
        sequence = *(int*)slot;
        length = Math.Clamp(((int*)slot)[1], 0, Math.Min(samples.Length, MaxSamples));
        new ReadOnlySpan<float>(slot + 8, length).CopyTo(samples);
        Volatile.Write(ref cursor[1], unchecked(read + 1));
        return true;
    }

    private byte* Slot(int queue, int index) => _address + HeaderSize + (queue * QueueLength + (index & (QueueLength - 1))) * SlotSize;

    public void Dispose()
    {
        _stop.Dispose();
        _audioReady.Dispose();
        _resultReady.Dispose();
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _map.Dispose();
        GC.SuppressFinalize(this);
    }
}
