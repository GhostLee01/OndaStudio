using System.Text.Json;
using OndaStudio.Core.Project;

namespace OndaStudio.Core.Editing;

/// <summary>Historial de metadatos: nunca duplica las muestras de audio en RAM.</summary>
public sealed class EditHistory(int capacity = 50)
{
    private sealed record Entry(string Name, string Before, string After, string? MergeKey = null, long Time = 0);
    private readonly List<Entry> _undo = [];

    /// <summary>Ediciones repetidas con la misma clave dentro de este tiempo se deshacen de una vez (p. ej. mover con las flechas).</summary>
    public static TimeSpan MergeWindow { get; set; } = TimeSpan.FromSeconds(1.5);
    private readonly Stack<Entry> _redo = [];
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string UndoName => CanUndo ? _undo[^1].Name : "";
    public string RedoName => CanRedo ? _redo.Peek().Name : "";
    public int Count => _undo.Count;
    public static string Snapshot(ProjectData data) => JsonSerializer.Serialize(data);
    public static ProjectData Restore(string json) => JsonSerializer.Deserialize<ProjectData>(json)!;
    public void Record(string name, string before, ProjectData after, string? mergeKey = null)
    {
        string next = Snapshot(after);
        if (before == next) return;
        long now = Environment.TickCount64;
        if (mergeKey is not null && _redo.Count == 0 && _undo.Count > 0 && _undo[^1] is { } last
            && last.MergeKey == mergeKey && now - last.Time <= MergeWindow.TotalMilliseconds && last.After == before)
        {
            if (next == last.Before) _undo.RemoveAt(_undo.Count - 1); // volvió al punto de partida
            else _undo[^1] = last with { After = next, Time = now };
            return;
        }
        _undo.Add(new Entry(name, before, next, mergeKey, now));
        while (_undo.Count > Math.Max(1, capacity)) _undo.RemoveAt(0);
        _redo.Clear();
    }
    public ProjectData? Undo()
    {
        if (!CanUndo) return null;
        var entry = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Push(entry);
        return Restore(entry.Before);
    }
    public ProjectData? Redo()
    {
        if (!CanRedo) return null;
        var entry = _redo.Pop();
        _undo.Add(entry);
        return Restore(entry.After);
    }
    public void Clear() { _undo.Clear(); _redo.Clear(); }
}

public static class ClipEdits
{
    public static ClipData Copy(ClipData clip)
    {
        var copy = JsonSerializer.Deserialize<ClipData>(JsonSerializer.Serialize(clip))!;
        copy.Id = Guid.NewGuid().ToString("N");
        return copy;
    }

    /// <summary>Extrae un tramo conservando la envolvente del archivo original.</summary>
    public static ClipData Slice(ClipData source, long from, long to)
    {
        if (from < source.Start || to > source.End || from >= to) throw new ArgumentOutOfRangeException(nameof(from));
        var copy = Copy(source);
        copy.Start = from;
        copy.Offset += from - source.Start;
        copy.Length = to - from;
        copy.EnvelopeOffset += from - source.Start;
        copy.EnvelopeLength = source.EnvelopeLength > 0 ? source.EnvelopeLength : source.Length;
        PruneNotes(copy);
        return copy;
    }

    public static ClipData Split(ClipData clip, long at, TrackData? track = null)
    {
        if (at <= clip.Start || at >= clip.End) throw new ArgumentOutOfRangeException(nameof(at));
        var right = Slice(clip, at, clip.End);
        clip.EnvelopeLength = clip.EnvelopeLength > 0 ? clip.EnvelopeLength : clip.Length;
        clip.Length = at - clip.Start;
        PruneNotes(clip);
        if (track is not null) Crossfades.RelinkSplitTail(track, clip, right);
        return right;
    }

    public static void Trim(ClipData clip, long from, long to)
    {
        var trimmed = Slice(clip, from, to);
        clip.Start = trimmed.Start;
        clip.Offset = trimmed.Offset;
        clip.Length = trimmed.Length;
        clip.EnvelopeOffset = trimmed.EnvelopeOffset;
        clip.EnvelopeLength = trimmed.EnvelopeLength;
        if (clip.Notes is not null) clip.Notes = trimmed.Notes;
    }

    /// <summary>
    /// Deja libre el tramo [<paramref name="from"/>, <paramref name="to"/>) de una pista: lo que había debajo
    /// se recorta, se parte en dos o se quita (así una toma nueva reemplaza a la anterior en vez de
    /// sumarse encima). Los archivos no se tocan. Devuelve cuántos frames de clips se reemplazaron.
    /// </summary>
    public static long ClearRange(List<ClipData> clips, long from, long to, ClipData? except = null, TrackData? track = null)
    {
        if (to <= from) return 0;
        long replaced = 0;
        foreach (var clip in clips.ToList())
        {
            if (ReferenceEquals(clip, except) || clip.End <= from || clip.Start >= to) continue;
            replaced += Math.Min(clip.End, to) - Math.Max(clip.Start, from);
            if (clip.Start < from && clip.End > to)
            {
                var right = Slice(clip, to, clip.End);
                Trim(clip, clip.Start, from);
                if (track is not null) Crossfades.RelinkSplitTail(track, clip, right);
                clips.Insert(clips.IndexOf(clip) + 1, right);
            }
            else if (clip.Start < from) Trim(clip, clip.Start, from);
            else if (clip.End > to) Trim(clip, to, clip.End);
            else clips.Remove(clip);
        }
        return replaced;
    }

    /// <summary>En un clip MIDI, cada nota queda en el trozo donde empieza (las que cruzan el corte se acortan al sonar).</summary>
    private static void PruneNotes(ClipData clip) =>
        clip.Notes?.RemoveAll(n => n.Start < clip.Offset || n.Start >= clip.Offset + clip.Length);

    public static float Envelope(ClipData clip, long localFrame)
    {
        long total = clip.EnvelopeLength > 0 ? clip.EnvelopeLength : clip.Length;
        long frame = localFrame + clip.EnvelopeOffset;
        double gain = 1;
        if (clip.FadeIn > 0) gain = Math.Min(gain, Shape(clip.FadeInCurve, (double)frame / clip.FadeIn));
        if (clip.FadeOut > 0) gain = Math.Min(gain, Shape(clip.FadeOutCurve, (double)(total - 1 - frame) / clip.FadeOut));
        return (float)gain;
    }

    /// <summary>Ganancia (0..1) de un fundido cuando se ha recorrido la fracción <paramref name="t"/> desde el silencio.</summary>
    public static double Shape(FadeCurve curve, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return curve switch
        {
            FadeCurve.Logarithmic => Math.Log10(1 + 9 * t),
            FadeCurve.Exponential => (Math.Pow(10, t) - 1) / 9,
            FadeCurve.SCurve => (1 - Math.Cos(Math.PI * t)) / 2,
            _ => t,
        };
    }

    /// <summary>Parte del fundido que se oye dentro del clip (en un clip partido, la envolvente puede empezar fuera).</summary>
    public static long VisibleFade(ClipData clip, bool fadeIn)
    {
        long total = clip.EnvelopeLength > 0 ? clip.EnvelopeLength : clip.Length;
        long length = fadeIn ? clip.FadeIn - clip.EnvelopeOffset : clip.FadeOut - (total - (clip.EnvelopeOffset + clip.Length));
        return Math.Clamp(length, 0, clip.Length);
    }

    /// <summary>Hace que la envolvente coincida con el clip (necesario antes de editar sus fundidos).</summary>
    public static void RebaseEnvelope(ClipData clip)
    {
        long fadeIn = VisibleFade(clip, true), fadeOut = VisibleFade(clip, false);
        clip.FadeIn = fadeIn;
        clip.FadeOut = fadeOut;
        clip.EnvelopeOffset = 0;
        clip.EnvelopeLength = clip.Length;
    }

    public static void SetFade(ClipData clip, bool fadeIn, long frames)
    {
        RebaseEnvelope(clip);
        if (fadeIn) clip.FadeIn = Math.Clamp(frames, 0, clip.Length);
        else clip.FadeOut = Math.Clamp(frames, 0, clip.Length);
    }

    /// <summary>
    /// Fundido sobre un tramo del clip (selección del editor): el clip se parte en los bordes del tramo y el trozo
    /// central recibe el fundido completo. Devuelve ese trozo.
    /// </summary>
    public static ClipData FadeRange(List<ClipData> clips, ClipData clip, long from, long to, bool fadeIn, TrackData? track = null)
    {
        from = Math.Max(from, clip.Start);
        to = Math.Min(to, clip.End);
        if (to <= from) throw new ArgumentOutOfRangeException(nameof(from));
        var target = clip;
        if (from > target.Start)
        {
            var right = Split(target, from, track);
            clips.Insert(clips.IndexOf(target) + 1, right);
            RebaseEnvelope(target);
            target = right;
        }
        if (to < target.End)
        {
            var right = Split(target, to, track);
            clips.Insert(clips.IndexOf(target) + 1, right);
            RebaseEnvelope(right);
        }
        SetFade(target, fadeIn, target.Length);
        return target;
    }
}

