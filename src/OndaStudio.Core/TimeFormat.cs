namespace OndaStudio.Core;

public static class TimeFormat
{
    /// <summary>Reloj del transporte: 00:01:23.456</summary>
    public static string Clock(double seconds)
    {
        var (h, m, s, ms) = Split(seconds);
        return $"{h:00}:{m:00}:{s:00}.{ms:000}";
    }

    /// <summary>Duración compacta: 1:23.456 o 1:02:03.500</summary>
    public static string Short(double seconds)
    {
        var (h, m, s, ms) = Split(seconds);
        return h > 0 ? $"{h}:{m:00}:{s:00}.{ms:000}" : $"{m}:{s:00}.{ms:000}";
    }

    /// <summary>Etiqueta de la regla con tantos decimales como pida el paso entre marcas.</summary>
    public static string Ruler(double seconds, double step)
    {
        int decimals = step >= 1 ? 0 : step >= 0.1 ? 1 : step >= 0.01 ? 2 : 3;
        long scale = (long)Math.Pow(10, decimals);
        long units = (long)Math.Round(seconds * scale);
        long whole = units / scale;
        long frac = units % scale;
        long h = whole / 3600, m = whole / 60 % 60, s = whole % 60;
        string text = h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m}:{s:00}";
        return decimals > 0 ? $"{text}.{frac.ToString().PadLeft(decimals, '0')}" : text;
    }

    private static (long h, long m, long s, long ms) Split(double seconds)
    {
        long total = (long)Math.Round(Math.Max(0, double.IsFinite(seconds) ? seconds : 0) * 1000);
        return (total / 3_600_000, total / 60_000 % 60, total / 1000 % 60, total % 1000);
    }
}
