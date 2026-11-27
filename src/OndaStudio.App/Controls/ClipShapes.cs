using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls;
using OndaStudio.App.ViewModels;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;
using Windows.Foundation;
using Windows.UI;

namespace OndaStudio.App.Controls;

/// <summary>Piezas comunes de la línea de tiempo y del editor de onda: fundidos, línea de ganancia y avisos.</summary>
internal static class ClipShapes
{
    public const float HandleSize = 8;
    public const float HandleReach = 8;
    public const double GainMin = -60, GainMax = 24;

    public static readonly Color GainColor = Color.FromArgb(230, 250, 204, 21);
    public static readonly Color ClipColor = Color.FromArgb(255, 248, 113, 113);
    public static readonly Color FadeColor = Color.FromArgb(235, 255, 255, 255);

    private static readonly CanvasTextFormat Label = new() { FontSize = 11, FontFamily = "Segoe UI", WordWrapping = CanvasWordWrapping.NoWrap };

    public static readonly (FadeCurve Curve, string Name)[] Curves =
    [
        (FadeCurve.Linear, "Lineal"),
        (FadeCurve.Logarithmic, "Logarítmica"),
        (FadeCurve.Exponential, "Exponencial"),
        (FadeCurve.SCurve, "Curva en S"),
    ];

    /// <summary>Altura de la línea de ganancia: −60 dB abajo y +24 dB arriba.</summary>
    public static float GainY(double db, float top, float bottom) =>
        bottom - (float)((Math.Clamp(db, GainMin, GainMax) - GainMin) / (GainMax - GainMin)) * (bottom - top);

    /// <summary>Nueva ganancia al arrastrar la línea (Mayús: ajuste fino); se pega a 0 dB.</summary>
    public static double GainFromDrag(double startDb, double dy, bool fine)
    {
        double db = startDb - dy * (fine ? 0.05 : 0.25);
        if (!fine && Math.Abs(db) < 0.4) db = 0;
        return Math.Clamp(db, GainMin, GainMax);
    }

    public static string FormatDb(double db) => $"{db:+0.0;−0.0;0.0} dB";

    /// <summary>
    /// Curva de un fundido que va de <paramref name="from"/> a <paramref name="to"/> (frames), dibujada solo
    /// entre <paramref name="visibleFrom"/> y <paramref name="visibleTo"/>.
    /// </summary>
    public static void DrawFade(CanvasDrawingSession ds, Func<double, float> x, FadeCurve curve, bool rising,
        long from, long to, long visibleFrom, long visibleTo, float top, float bottom, Color color)
    {
        long a = Math.Max(from, visibleFrom), b = Math.Min(to, visibleTo);
        if (b <= a || to <= from) return;
        const int steps = 32;
        Vector2 previous = default;
        for (int i = 0; i <= steps; i++)
        {
            double frame = a + (b - a) * (i / (double)steps);
            double t = (frame - from) / (to - from);
            double gain = ClipEdits.Shape(curve, rising ? t : 1 - t);
            var point = new Vector2(x(frame), bottom - (float)gain * (bottom - top));
            if (i > 0) ds.DrawLine(previous, point, color, 1.4f);
            previous = point;
        }
    }

    public static void DrawHandle(CanvasDrawingSession ds, float x, float y, bool active)
    {
        var rect = new Rect(x - HandleSize / 2, y, HandleSize, HandleSize);
        ds.FillRectangle(rect, active ? GainColor : FadeColor);
        ds.DrawRectangle(rect, Colors.Black, 1);
    }

    public static void DrawTag(CanvasDrawingSession ds, string text, float x, float y, Color color, float maxRight)
    {
        float width = text.Length * 6.4f + 12;
        x = Math.Max(2, Math.Min(x, maxRight - width - 2));
        ds.FillRoundedRectangle(x, y, width, 17, 4, 4, Color.FromArgb(235, 15, 17, 23));
        ds.DrawText(text, new Rect(x + 6, y + 1, width, 15), color, Label);
    }

    /// <summary>Pico del clip antes de la ganancia (aproximado, a partir del resumen de picos).</summary>
    public static float RawPeak(ClipView clip)
    {
        if (clip.Peaks is not { } peaks || clip.Data.Length <= 0) return 0;
        Span<float> min = stackalloc float[1], max = stackalloc float[1];
        float peak = 0;
        for (int c = 0; c < peaks.Channels; c++)
            if (peaks.Fill(c, clip.Data.Offset, clip.Data.Length, min, max) > 0)
                peak = Math.Max(peak, Math.Max(-min[0], max[0]));
        return peak;
    }

    public static bool Saturates(ClipView clip) => RawPeak(clip) * Math.Pow(10, clip.Data.GainDb / 20) > 1.0001;

    /// <summary>Menú para elegir la forma de un fundido, o escribir su duración.</summary>
    public static void ShowFadeMenu(MainViewModel vm, ClipView clip, bool fadeIn, Microsoft.UI.Xaml.FrameworkElement anchor, Point at)
    {
        var menu = new MenuFlyout();
        var current = fadeIn ? clip.Data.FadeInCurve : clip.Data.FadeOutCurve;
        string side = fadeIn ? "entrada" : "salida";
        foreach (var (curve, name) in Curves)
        {
            var item = new ToggleMenuFlyoutItem { Text = name, IsChecked = curve == current };
            item.Click += (_, _) => vm.ChangeClip(clip, $"Fundido de {side}: {name.ToLowerInvariant()}", c =>
            {
                if (fadeIn) c.FadeInCurve = curve;
                else c.FadeOutCurve = curve;
            });
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var type = new MenuFlyoutItem { Text = "Escribir la duración…" };
        type.Click += (_, _) => TypeFade(vm, clip, fadeIn, anchor, at);
        menu.Items.Add(type);
        var remove = new MenuFlyoutItem { Text = "Quitar el fundido" };
        remove.Click += (_, _) => vm.ChangeClip(clip, $"Quitar fundido de {side}", c => ClipEdits.SetFade(c, fadeIn, 0));
        menu.Items.Add(remove);
        menu.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = at });
    }

    public static void TypeFade(MainViewModel vm, ClipView clip, bool fadeIn, Microsoft.UI.Xaml.FrameworkElement anchor, Point? at)
    {
        double rate = vm.Project.SampleRate;
        ValueEditor.Show(anchor, fadeIn ? "Fundido de entrada (s)" : "Fundido de salida (s)",
            ClipEdits.VisibleFade(clip.Data, fadeIn) / rate, 0, clip.Data.Length / rate,
            seconds => vm.ChangeClip(clip, fadeIn ? "Fundido de entrada" : "Fundido de salida",
                c => ClipEdits.SetFade(c, fadeIn, (long)Math.Round(seconds * rate))), at);
    }

    public static void TypeGain(MainViewModel vm, ClipView clip, Microsoft.UI.Xaml.FrameworkElement anchor, Point? at) =>
        ValueEditor.Show(anchor, "Ganancia del clip (dB)", clip.Data.GainDb, GainMin, GainMax,
            db => vm.ChangeClip(clip, "Ganancia del clip", c => MainViewModel.SetGain(c, db)), at);
}
