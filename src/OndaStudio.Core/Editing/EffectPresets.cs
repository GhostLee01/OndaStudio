using OndaStudio.Core.Project;

namespace OndaStudio.Core.Editing;

/// <summary>
/// Un preset de edición: una combinación de ganancia, ecualizador y compresor (y, si se indica,
/// fundidos). Los fundidos nulos no cambian los del clip, así un preset de tono no borra los fundidos.
/// </summary>
public sealed record EffectPreset(
    string Name,
    string Description,
    double GainDb,
    double LowDb,
    double MidDb,
    double HighDb,
    bool Compressor,
    double ThresholdDb = -18,
    double Ratio = 4,
    bool? Invert = null,
    double? FadeInSeconds = null,
    double? FadeOutSeconds = null,
    bool BuiltIn = false)
{
    /// <summary>Toma los ajustes actuales de un clip para guardarlos como preset propio.</summary>
    public static EffectPreset From(string name, ClipData clip, int sampleRate, bool includeFades) => new(
        name.Trim(), "Preset propio", clip.GainDb, clip.LowDb, clip.MidDb, clip.HighDb, clip.Compressor, clip.ThresholdDb, clip.Ratio, clip.Invert,
        includeFades ? (double)clip.FadeIn / sampleRate : null, includeFades ? (double)clip.FadeOut / sampleRate : null);

    /// <summary>Aplica el preset sobre un clip de audio (no toca su posición ni sus muestras).</summary>
    public void ApplyTo(ClipData clip, int sampleRate)
    {
        clip.GainDb = Math.Clamp(GainDb, -60, 24);
        clip.LowDb = Math.Clamp(LowDb, -18, 18);
        clip.MidDb = Math.Clamp(MidDb, -18, 18);
        clip.HighDb = Math.Clamp(HighDb, -18, 18);
        clip.Compressor = Compressor;
        clip.ThresholdDb = Math.Clamp(ThresholdDb, -60, 0);
        clip.Ratio = Math.Clamp(Ratio, 1, 20);
        if (Invert is { } invert) clip.Invert = invert;
        if (FadeInSeconds is null && FadeOutSeconds is null) return;
        if (FadeInSeconds is { } fadeIn) clip.FadeIn = Math.Clamp((long)Math.Round(fadeIn * sampleRate), 0, clip.Length);
        if (FadeOutSeconds is { } fadeOut) clip.FadeOut = Math.Clamp((long)Math.Round(fadeOut * sampleRate), 0, clip.Length);
        clip.EnvelopeOffset = 0;
        clip.EnvelopeLength = clip.Length;
    }
}

public static class EffectPresets
{
    /// <summary>Presets incluidos: puntos de partida razonables que luego se pueden retocar.</summary>
    public static IReadOnlyList<EffectPreset> BuiltIn { get; } =
    [
        new("Sin efectos", "Quita ganancia, ecualizador y compresor (los fundidos se conservan).", 0, 0, 0, 0, false, BuiltIn: true),
        new("Voz clara", "Menos graves, presencia y un compresor suave para que la voz se entienda.", 1, -4, 2, 3, true, -20, 3, BuiltIn: true),
        new("Podcast / locución", "Voz hablada pareja y cercana: compresión firme y brillo.", 3, -3, 2, 2, true, -24, 4, BuiltIn: true),
        new("Voz cálida", "Cuerpo en los graves y agudos suavizados.", 0, 2, 0, -2, true, -18, 2.5, BuiltIn: true),
        new("Guitarra acústica", "Menos retumbe y más brillo de cuerdas.", 0, -3, -1, 3, true, -20, 2, BuiltIn: true),
        new("Bajo con cuerpo", "Graves firmes y nivel constante.", 0, 4, -1, -2, true, -22, 4, BuiltIn: true),
        new("Batería con pegada", "Golpe en los graves, brillo en platillos y compresión rápida.", 0, 3, -2, 2, true, -16, 5, BuiltIn: true),
        new("Quitar retumbe", "Recorta los graves (ruido de manipulación, aire acondicionado, mesa).", 0, -12, 0, 0, false, BuiltIn: true),
        new("Teléfono / radio vieja", "Efecto de banda estrecha: sin graves ni agudos.", 4, -18, 8, -18, true, -20, 4, BuiltIn: true),
        new("Fundido suave", "Entrada de 0,5 s y salida de 1,5 s; el tono no cambia.", 0, 0, 0, 0, false, FadeInSeconds: 0.5, FadeOutSeconds: 1.5, BuiltIn: true),
    ];

    /// <summary>Presets propios + incluidos, con los propios primero (los nombres repetidos se ocultan).</summary>
    public static List<EffectPreset> Merge(IEnumerable<EffectPreset>? user)
    {
        var list = new List<EffectPreset>();
        var names = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var preset in (user ?? []).Concat(BuiltIn))
            if (!string.IsNullOrWhiteSpace(preset.Name) && names.Add(preset.Name.Trim())) list.Add(preset);
        return list;
    }
}
