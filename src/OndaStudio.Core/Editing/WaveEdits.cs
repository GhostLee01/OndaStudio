using OndaStudio.Core.Project;

namespace OndaStudio.Core.Editing;

/// <summary>Edición de un tramo de onda en frames del proyecto, sin escribir en sus archivos.</summary>
public static class WaveEdits
{
    /// <summary>Copia la intersección con [from, to), con posiciones relativas a from.</summary>
    public static List<ClipData> Extract(IReadOnlyList<ClipData> region, long from, long to)
    {
        var result = new List<ClipData>();
        foreach (var clip in region)
        {
            long start = Math.Max(from, clip.Start), end = Math.Min(to, clip.End);
            if (start >= end) continue;
            var slice = ClipEdits.Slice(clip, start, end);
            slice.Start -= from;
            result.Add(slice);
        }
        return result;
    }

    /// <summary>Reemplaza [from, to) y desplaza el resto del tramo. Los fragmentos insertados son relativos a from.</summary>
    public static List<ClipData> Replace(IReadOnlyList<ClipData> region, long from, long to,
        IReadOnlyList<ClipData> inserted, string group)
    {
        if (region.Count == 0 || from < region[0].Start || to < from || to > region[^1].End)
            throw new ArgumentOutOfRangeException(nameof(from));
        long duration = inserted.Count == 0 ? 0 : inserted[^1].End;
        long delta = duration - (to - from);
        var result = new List<ClipData>();
        foreach (var clip in region)
        {
            long end = Math.Min(clip.End, from);
            if (end <= clip.Start) continue;
            var prefix = ClipEdits.Slice(clip, clip.Start, end);
            prefix.Id = clip.Id;
            result.Add(prefix);
        }
        foreach (var clip in inserted)
        {
            var copy = ClipEdits.Copy(clip);
            copy.Start = checked(from + clip.Start);
            result.Add(copy);
        }
        foreach (var clip in region)
        {
            long start = Math.Max(clip.Start, to);
            if (start >= clip.End) continue;
            var suffix = ClipEdits.Slice(clip, start, clip.End);
            if (clip.Start >= from) suffix.Id = clip.Id;
            suffix.Start = checked(start + delta);
            result.Add(suffix);
        }
        foreach (var clip in result) clip.WaveGroup = group;
        return result;
    }
}
