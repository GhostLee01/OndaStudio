namespace OndaStudio.Core.Project;

/// <summary>Video silenciado en una pista propia. La copia de reproducción se guarda junto al proyecto.</summary>
public sealed record ReferenceVideo(string File, string Source, string Name, long Start, double DurationSeconds)
{
    public long Length(int rate) => Math.Max(1, (long)Math.Ceiling(DurationSeconds * rate));
    public long End(int rate) => Start + Math.Min(long.MaxValue - Start, Length(rate));

    public TimeSpan? OffsetAt(long frame, int rate) => frame >= Start && frame < End(rate)
        ? TimeSpan.FromSeconds(Math.Min(DurationSeconds, (frame - Start) / (double)rate)) : null;

    internal ReferenceVideo? Sanitize() => string.IsNullOrWhiteSpace(File) || !double.IsFinite(DurationSeconds)
        || DurationSeconds <= 0 || DurationSeconds >= TimeSpan.MaxValue.TotalSeconds
        ? null : this with { Start = Math.Max(0, Start), Name = string.IsNullOrWhiteSpace(Name) ? "Video de referencia" : Name };
}
