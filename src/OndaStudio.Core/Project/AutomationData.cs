using System.Text.Json.Serialization;

namespace OndaStudio.Core.Project;

public enum AutomationParameter { Volume, Pan, WetDry }

public readonly record struct AutomationPoint(long Frame, double Value);

/// <summary>Nodos en frames del proyecto (pista) o del archivo fuente (clip).</summary>
public sealed record AutomationData
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomationPoint[]? Volume { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomationPoint[]? Pan { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomationPoint[]? WetDry { get; init; }

    public AutomationPoint[]? Points(AutomationParameter parameter) => parameter switch
    {
        AutomationParameter.Volume => Volume,
        AutomationParameter.Pan => Pan,
        _ => WetDry,
    };

    public AutomationData? WithPoints(AutomationParameter parameter, IEnumerable<AutomationPoint> points, bool clip)
    {
        var (min, max) = Range(parameter, clip);
        var sorted = points.Where(p => p.Frame >= 0 && double.IsFinite(p.Value))
            .GroupBy(p => p.Frame, p => Math.Clamp(p.Value, min, max))
            .Select(g => new AutomationPoint(g.Key, g.Last()))
            .OrderBy(p => p.Frame).ToArray();
        var curve = sorted.Length == 0 ? null : sorted;
        var result = parameter switch
        {
            AutomationParameter.Volume => this with { Volume = curve },
            AutomationParameter.Pan => this with { Pan = curve },
            _ => this with { WetDry = curve },
        };
        return result.Volume is null && result.Pan is null && result.WetDry is null ? null : result;
    }

    internal AutomationData? Sanitize(bool clip) =>
        WithPoints(AutomationParameter.Volume, Volume ?? [], clip)?
            .WithPoints(AutomationParameter.Pan, Pan ?? [], clip)?
            .WithPoints(AutomationParameter.WetDry, WetDry ?? [], clip);

    public static (double Min, double Max) Range(AutomationParameter parameter, bool clip) => parameter switch
    {
        AutomationParameter.Volume => (-60, clip ? 24 : 6),
        AutomationParameter.Pan => (-1, 1),
        _ => (0, 1),
    };

    /// <summary>Interpolación lineal en la unidad del control. Los extremos se mantienen fuera del tramo.</summary>
    public static double ValueAt(AutomationPoint[] points, long frame)
    {
        if (frame <= points[0].Frame) return points[0].Value;
        if (frame >= points[^1].Frame) return points[^1].Value;
        int left = 0, right = points.Length - 1;
        while (right - left > 1)
        {
            int middle = left + (right - left) / 2;
            if (points[middle].Frame <= frame) left = middle;
            else right = middle;
        }
        var a = points[left];
        var b = points[right];
        return a.Value + (b.Value - a.Value) * ((double)(frame - a.Frame) / (b.Frame - a.Frame));
    }
}
