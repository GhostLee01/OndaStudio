using System.Text.Json.Serialization;
using OndaStudio.Core.Editing;

namespace OndaStudio.Core.Project;

/// <summary>Ajuste de una pareja de clips. Duración nula usa todo el solape.</summary>
public sealed record CrossfadeData(string ClipA, string ClipB)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Duration { get; init; }
    public FadeCurve Curve { get; init; }
    public bool Enabled { get; init; } = true;
}

/// <summary>Un fundido de salida del primer clip y entrada del segundo sobre un solape parcial.</summary>
public readonly record struct CrossfadeSpan(string Outgoing, string Incoming, long Start, long End, CrossfadeData? Settings)
{
    public long Overlap => End - Start;
    public long Length => Math.Clamp(Settings?.Duration ?? Overlap, 1, Overlap);
    public long FadeStart => Start + (Overlap - Length) / 2;
    public FadeCurve Curve => Settings?.Curve ?? FadeCurve.Linear;
    public bool Enabled => Settings?.Enabled == true;

    public double IncomingGain(double frame) =>
        frame < FadeStart ? 0 : Length == 1 ? (frame < FadeStart + 1 ? 0.5 : 1) :
        ClipEdits.Shape(Curve, (frame - FadeStart) / (Length - 1));
}

public static class Crossfades
{
    public readonly record struct ClipLocation(string Track, long Start, long End);

    public static Dictionary<string, ClipLocation> Capture(ProjectData project)
    {
        var locations = new Dictionary<string, ClipLocation>(StringComparer.Ordinal);
        foreach (var track in project.Tracks)
            if (!track.IsBus && !track.IsMidi)
                foreach (var clip in track.Clips)
                    if (!clip.IsMidi) locations.TryAdd(clip.Id, new(track.Id, clip.Start, clip.End));
        return locations;
    }

    public static (string A, string B) Pair(string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);

    /// <summary>Traslada al trozo derecho los ajustes de los solapes que empiezan después del corte.</summary>
    public static void RelinkSplitTail(TrackData track, ClipData head, ClipData tail)
    {
        if (track.Crossfades is not { } fades) return;
        for (int i = 0; i < fades.Count; i++)
        {
            var fade = fades[i];
            string? other = fade.ClipA == head.Id ? fade.ClipB : fade.ClipB == head.Id ? fade.ClipA : null;
            if (other is null || !track.Clips.Any(c => c.Id == other && c.Start >= tail.Start && c.Start < tail.End)) continue;
            var (a, b) = Pair(tail.Id, other);
            fades[i] = fade with { ClipA = a, ClipB = b };
        }
    }

    /// <summary>Solapes de dos clips con bordes cruzados. Un tercer clip sobre el tramo suspende el fundido.</summary>
    public static IEnumerable<CrossfadeSpan> Find(TrackData track)
    {
        if (track.IsBus || track.IsMidi || track.Clips.Count < 2) yield break;
        var settings = new Dictionary<(string, string), CrossfadeData>();
        foreach (var fade in track.Crossfades ?? [])
            if (fade is not null) settings.TryAdd(Pair(fade.ClipA, fade.ClipB), fade);
        var clips = track.Clips.Where(c => !c.IsMidi).OrderBy(c => c.Start).ToArray();
        ClipData? longest = null, second = null;
        for (int i = 0; i < clips.Length; i++)
        {
            var incoming = clips[i];
            if (longest is { } outgoing && outgoing.Start < incoming.Start && incoming.Start < outgoing.End
                && outgoing.End < incoming.End && (second is null || second.End <= incoming.Start)
                && (i + 1 == clips.Length || clips[i + 1].Start >= outgoing.End))
            {
                settings.TryGetValue(Pair(outgoing.Id, incoming.Id), out var fade);
                yield return new(outgoing.Id, incoming.Id, incoming.Start, outgoing.End, fade);
            }
            if (longest is null || incoming.End > longest.End)
            {
                second = longest;
                longest = incoming;
            }
            else if (second is null || incoming.End > second.End) second = incoming;
        }
    }

    /// <summary>Reubica ajustes de parejas movidas juntas y borra referencias que dejaron de solaparse.
    /// Una captura previa habilita los fundidos de las superposiciones creadas o cambiadas por la edición.</summary>
    public static void Update(ProjectData project, IReadOnlyDictionary<string, ClipLocation>? before = null)
    {
        if (before is null && !project.Tracks.Any(track => track.Crossfades is not null)) return;
        var now = Capture(project);
        var byTrack = new Dictionary<string, List<CrossfadeData>>(StringComparer.Ordinal);
        var seen = new HashSet<(string, string)>();
        foreach (var track in project.Tracks)
        {
            foreach (var fade in track.Crossfades ?? [])
            {
                if (fade is null || string.IsNullOrEmpty(fade.ClipA) || string.IsNullOrEmpty(fade.ClipB)) continue;
                var pair = Pair(fade.ClipA, fade.ClipB);
                if (pair.A == pair.B || !now.TryGetValue(pair.A, out var a) || !now.TryGetValue(pair.B, out var b)
                    || a.Track != b.Track || a.Start >= b.End || b.Start >= a.End || !seen.Add(pair)) continue;
                if (!byTrack.TryGetValue(a.Track, out var list)) byTrack[a.Track] = list = [];
                list.Add(fade with
                {
                    ClipA = pair.A, ClipB = pair.B,
                    Duration = fade.Duration is { } duration ? Math.Max(1, duration) : null,
                    Curve = Enum.IsDefined(fade.Curve) ? fade.Curve : FadeCurve.Linear,
                });
            }
        }

        foreach (var track in project.Tracks)
        {
            track.Crossfades = byTrack.GetValueOrDefault(track.Id);
            if (before is null || track.IsBus || track.IsMidi) continue;
            var added = Find(track).Where(span => span.Settings is null && Changed(span, before)).ToArray();
            foreach (var span in added)
            {
                var (a, b) = Pair(span.Outgoing, span.Incoming);
                (track.Crossfades ??= []).Add(new(a, b));
            }
        }
    }

    private static bool Changed(CrossfadeSpan span, IReadOnlyDictionary<string, ClipLocation> before)
    {
        if (!before.TryGetValue(span.Outgoing, out var a) || !before.TryGetValue(span.Incoming, out var b) || a.Track != b.Track)
            return true;
        return a.Start >= b.Start || a.End >= b.End || a.End - b.Start != span.Overlap;
    }
}
