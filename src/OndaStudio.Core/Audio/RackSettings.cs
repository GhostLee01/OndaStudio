using System.Text.Json.Serialization;

namespace OndaStudio.Core.Audio;

public enum RackKind
{
    Gain, Compressor, Gate, DeEsser, Declick, NoiseReduction, ParametricEq, GraphicEq10, GraphicEq30,
    FftFilter, Reverb, Delay, Chorus, Flanger, PitchShift, TimeStretch, MatchTempo, Vst3,
}

public sealed record RackParameter(string Name, string Unit, double Minimum, double Maximum, double Default, double Step);

public sealed record RackDefinition(RackKind Kind, string Category, string Name, RackParameter[] Parameters, bool SelectionOnly = false);

public sealed record RackEffect(RackKind Kind, double[] Values, bool Bypassed = false, double[]? NoiseProfile = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VstSlot? Vst { get; init; }
    public RackEffect WithValue(int index, double value)
    {
        var values = (double[])Values.Clone();
        var parameter = RackCatalog.Get(Kind).Parameters[index];
        values[index] = double.IsFinite(value) ? Math.Clamp(value, parameter.Minimum, parameter.Maximum) : parameter.Default;
        return this with { Values = values };
    }
}

public sealed record EffectRack(RackEffect[] Effects, bool Bypassed = false)
{
    public const int MaximumEffects = 16;
    public static EffectRack Empty { get; } = new([]);

    public EffectRack Sanitize(bool selection = false)
    {
        var effects = new List<RackEffect>();
        foreach (var effect in Effects ?? [])
        {
            if (effect is null || !RackCatalog.TryGet(effect.Kind, out var definition) || (definition.SelectionOnly && !selection)) continue;
            var clean = RackCatalog.Create(effect.Kind) with { Bypassed = effect.Bypassed };
            if (effect.Kind == RackKind.Vst3)
            {
                if (effect.Vst?.Sanitize() is not { } vst) continue;
                clean = clean with { Vst = vst };
            }
            var source = effect.Values ?? [];
            for (int i = 0; i < Math.Min(source.Length, definition.Parameters.Length); i++)
            {
                var parameter = definition.Parameters[i];
                if (double.IsFinite(source[i])) clean.Values[i] = Math.Clamp(source[i], parameter.Minimum, parameter.Maximum);
            }
            if (effect.Kind == RackKind.NoiseReduction && effect.NoiseProfile is { } profile)
                clean = clean with { NoiseProfile = profile.Take(RackCatalog.ProfileBands).Select(db =>
                    double.IsFinite(db) ? Math.Clamp(db, -120, 0) : -120).ToArray() };
            effects.Add(clean);
            if (effects.Count == MaximumEffects) break;
        }
        return new EffectRack(effects.ToArray(), Bypassed);
    }
}

public sealed record RackFavorite(string Name, EffectRack Rack);

public static class RackCatalog
{
    public const int ProfileBands = 24;
    public static readonly double[] Eq10Frequencies = [31.5, 63, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
    public static readonly double[] Eq30Frequencies =
    [
        25, 31.5, 40, 50, 63, 80, 100, 125, 160, 200, 250, 315, 400, 500, 630,
        800, 1000, 1250, 1600, 2000, 2500, 3150, 4000, 5000, 6300, 8000, 10000, 12500, 16000, 20000,
    ];

    private static RackParameter P(string name, string unit, double min, double max, double value, double step = 1) =>
        new(name, unit, min, max, value, step);

    private static RackParameter[] EqBands(double[] frequencies) =>
        frequencies.Select(f => P(f.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture), "Hz · dB", -24, 24, 0, 0.5)).ToArray();

    public static IReadOnlyList<RackDefinition> All { get; } =
    [
        new(RackKind.Gain, "Dinámica", "Ganancia", [P("Ganancia", "dB", -60, 24, 0, 0.5)]),
        new(RackKind.Compressor, "Dinámica", "Compresor", [P("Umbral", "dBFS", -60, 0, -18), P("Relación", ":1", 1, 20, 3, 0.1),
            P("Ataque", "ms", 0.1, 100, 10, 0.1), P("Relajación", "ms", 10, 1000, 100), P("Compensación", "dB", 0, 24, 0, 0.5)]),
        new(RackKind.Gate, "Restauración", "Puerta de ruido", [P("Umbral", "dBFS", -90, -6, -42), P("Atenuación", "dB", 0, 90, 60),
            P("Ataque", "ms", 0.1, 60, 2, 0.1), P("Relajación", "ms", 5, 1000, 120)]),
        new(RackKind.DeEsser, "Restauración", "De-Esser", [P("Frecuencia", "Hz", 2000, 12000, 5800, 50),
            P("Umbral", "dBFS", -60, 0, -24), P("Relación", ":1", 1, 20, 5, 0.1)]),
        new(RackKind.Declick, "Restauración", "Eliminar clics y pops", [P("Umbral de impulso", "%", 1, 100, 16)]),
        new(RackKind.NoiseReduction, "Restauración", "Reducción de ruido por perfil", [P("Reducción máxima", "dB", 0, 48, 18),
            P("Sensibilidad", "dB", -12, 24, 6), P("Perfil inicial", "dBFS", -100, -15, -58)]),
        new(RackKind.ParametricEq, "Filtros y EQ", "EQ paramétrico", [P("Frecuencia", "Hz", 20, 20000, 1000, 1),
            P("Ganancia", "dB", -24, 24, 0, 0.5), P("Q", "", 0.1, 18, 1, 0.1)]),
        new(RackKind.GraphicEq10, "Filtros y EQ", "EQ gráfico de 10 bandas", EqBands(Eq10Frequencies)),
        new(RackKind.GraphicEq30, "Filtros y EQ", "EQ gráfico de 30 bandas", EqBands(Eq30Frequencies)),
        new(RackKind.FftFilter, "Filtros y EQ", "Filtro FFT", [P("Límite inferior", "Hz", 20, 20000, 80, 1),
            P("Límite superior", "Hz", 20, 20000, 12000, 1), P("Pendiente", "dB/oct", 6, 96, 48, 6)]),
        new(RackKind.Reverb, "Espacio y modulación", "Reverb", [P("Decaimiento", "s", 0.1, 8, 1.5, 0.1),
            P("Amortiguación", "%", 0, 95, 45), P("Mezcla", "%", 0, 100, 28)]),
        new(RackKind.Delay, "Espacio y modulación", "Delay al BPM", [P("Tiempo libre", "ms", 1, 3000, 360),
            P("Duración en pulsos (0 = libre)", "", 0, 4, 0.5, 0.125), P("Realimentación", "%", 0, 90, 35), P("Mezcla", "%", 0, 100, 30)]),
        new(RackKind.Chorus, "Espacio y modulación", "Chorus", [P("Velocidad", "Hz", 0.05, 8, 0.7, 0.05),
            P("Profundidad", "ms", 0.1, 12, 4, 0.1), P("Mezcla", "%", 0, 100, 38)]),
        new(RackKind.Flanger, "Espacio y modulación", "Flanger", [P("Velocidad", "Hz", 0.05, 8, 0.35, 0.05),
            P("Profundidad", "ms", 0.1, 6, 2.2, 0.1), P("Realimentación", "%", -85, 85, 50), P("Mezcla", "%", 0, 100, 45)]),
        new(RackKind.PitchShift, "Tiempo y tono", "Pitch Shift", [P("Tono", "semitonos", -12, 12, 0, 0.1)]),
        new(RackKind.TimeStretch, "Tiempo y tono", "Time Stretch", [P("Duración", "%", 50, 200, 100)], SelectionOnly: true),
        new(RackKind.MatchTempo, "Tiempo y tono", "Ajustar loop al BPM", [P("Pulsos en el loop", "", 1, 64, 4)], SelectionOnly: true),
        new(RackKind.Vst3, "VST3", "VST3", []),
    ];

    private static readonly Dictionary<RackKind, RackDefinition> Definitions = All.ToDictionary(d => d.Kind);
    public static bool TryGet(RackKind kind, out RackDefinition definition) => Definitions.TryGetValue(kind, out definition!);
    public static RackDefinition Get(RackKind kind) => Definitions[kind];
    public static RackEffect Create(RackKind kind) => new(kind, Get(kind).Parameters.Select(p => p.Default).ToArray());
    public static double DelayMilliseconds(double[] values, double bpm) => values[1] == 0 ? values[0] : 60000 * values[1] / Math.Clamp(bpm, 20, 300);

    public static double ProfileFrequency(int band) => 20 * Math.Pow(1000, (double)band / (ProfileBands - 1));

    public static double ProfileLevel(double[]? profile, double frequency, double fallback)
    {
        if (profile is not { Length: > 0 }) return fallback;
        double band = Math.Clamp(Math.Log(Math.Max(20, frequency) / 20, 1000) * (ProfileBands - 1), 0, profile.Length - 1);
        int first = (int)band;
        return profile[first] + (profile[Math.Min(first + 1, profile.Length - 1)] - profile[first]) * (band - first);
    }
}
