namespace OndaStudio.Core.Audio;

public sealed record VstPlugin(string Path, string Name, string Vendor);

public sealed record VstSlot(string Id, VstPlugin Plugin, byte[]? State = null)
{
    public const int MaxStateBytes = 8 * 1024 * 1024;

    public static VstSlot Create(VstPlugin plugin) => new(Guid.NewGuid().ToString("N"), plugin);

    internal VstSlot? Sanitize() => !Guid.TryParseExact(Id, "N", out _) || Plugin is null
        || string.IsNullOrWhiteSpace(Plugin.Path) || !Path.IsPathFullyQualified(Plugin.Path)
        || !Plugin.Path.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase)
        ? null : this with { State = State is { Length: > MaxStateBytes } ? null : State };
}

/// <summary>Procesador externo. Las implementaciones en vivo no esperan ni asignan en el callback.</summary>
public interface IExternalRackEffect
{
    int Latency { get; }
    void Process(Span<float> samples);
    void Restart();
}
