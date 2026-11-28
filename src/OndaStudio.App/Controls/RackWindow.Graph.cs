using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using OndaStudio.Core.Audio;
using Windows.Foundation;
using Windows.UI;

namespace OndaStudio.App.Controls;

internal sealed partial class RackWindow
{
    private static readonly Color PlotBackground = Color.FromArgb(255, 15, 20, 29);
    private static readonly Color GridColor = Color.FromArgb(255, 43, 54, 71);
    private static readonly Color LabelColor = Color.FromArgb(255, 169, 183, 204);
    private static readonly Color CurveColor = Color.FromArgb(255, 94, 234, 212);
    private static readonly Color SpectrumColor = Color.FromArgb(200, 70, 126, 197);
    private static readonly double[] TicksHz = [20, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 20000];
    private readonly CanvasTextFormat _graphText = new() { FontSize = 11 };
    private readonly SpectrumAnalyzer _analyzer = new(RackProcessor.SpectrumSize);
    private readonly float[] _spectrumSamples = new float[RackProcessor.SpectrumSize];
    private readonly float[] _spectrumBins = new float[RackProcessor.SpectrumSize / 2 + 1];
    private bool _hasSpectrum, _editingGraph;
    internal bool HasLiveSpectrum => _hasSpectrum;

    private static bool HasFrequencyGraph(RackKind kind) => kind is RackKind.ParametricEq or RackKind.GraphicEq10
        or RackKind.GraphicEq30 or RackKind.FftFilter or RackKind.NoiseReduction;

    private static bool HasGraph(RackKind kind) => HasFrequencyGraph(kind) || kind is RackKind.Compressor or RackKind.Reverb or RackKind.Delay;

    private void UpdateGraphVisibility()
    {
        _graph.Visibility = _viewBox.SelectedIndex == 0 && Active is { } effect && HasGraph(effect.Kind) ? Visibility.Visible : Visibility.Collapsed;
        if (_graph.Visibility == Visibility.Visible) _graph.Invalidate();
    }

    private Rect Plot => new(48, 22, Math.Max(1, _graph.ActualWidth - 67), Math.Max(1, _graph.ActualHeight - 49));

    private static double FrequencyAt(double fraction) => 20 * Math.Pow(1000, Math.Clamp(fraction, 0, 1));
    private static float FrequencyX(Rect plot, double frequency) =>
        (float)(plot.X + plot.Width * Math.Clamp(Math.Log(Math.Max(20, frequency) / 20, 1000), 0, 1));
    private static float ValueY(Rect plot, double value, double min, double max) =>
        (float)(plot.Bottom - plot.Height * Math.Clamp((value - min) / (max - min), 0, 1));

    private void DrawGraph(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (Active is not { } effect || sender.ActualWidth < 140) return;
        var drawing = args.DrawingSession;
        drawing.Clear(PlotBackground);
        var plot = Plot;
        if (HasFrequencyGraph(effect.Kind)) DrawFrequency(drawing, plot, effect);
        else if (effect.Kind == RackKind.Compressor) DrawCompressor(drawing, plot, effect);
        else DrawDecay(drawing, plot, effect);
    }

    private void DrawFrequency(CanvasDrawingSession drawing, Rect plot, RackEffect effect)
    {
        bool noise = effect.Kind == RackKind.NoiseReduction;
        bool filter = effect.Kind == RackKind.FftFilter;
        double min = noise ? -120 : filter ? -96 : -24, max = noise || filter ? 0 : 24;
        double division = noise ? 20 : filter ? 24 : 12;
        for (double db = min; db <= max; db += division) Horizontal(drawing, plot, db, min, max);
        foreach (double frequency in TicksHz)
        {
            float x = FrequencyX(plot, frequency);
            string text = frequency >= 1000 ? $"{frequency / 1000:0}k" : $"{frequency:0}";
            Vertical(drawing, plot, x, text);
        }
        drawing.DrawText(noise ? "Perfil · dBFS" : "Respuesta · dB", 9, 4, LabelColor, _graphText);
        if (_hasSpectrum) DrawInputSpectrum(drawing, plot);

        var eq = noise || filter ? [] : RackResponse.Equalizer(effect, _vm.Project.SampleRate);
        float lastX = 0, lastY = 0;
        for (int i = 0; i <= 300; i++)
        {
            double frequency = FrequencyAt(i / 300.0);
            if (frequency >= _vm.Project.SampleRate / 2.0) break;
            double db = noise ? RackCatalog.ProfileLevel(effect.NoiseProfile, frequency, effect.Values[2])
                : filter ? RackResponse.FilterDb(effect.Values, frequency) : 0;
            foreach (var band in eq) db += band.Decibels(frequency, _vm.Project.SampleRate);
            float x = FrequencyX(plot, frequency), y = ValueY(plot, db, min, max);
            if (i != 0) drawing.DrawLine(lastX, lastY, x, y, CurveColor, 1.7f);
            (lastX, lastY) = (x, y);
        }
        if (effect.Kind == RackKind.ParametricEq)
        {
            drawing.FillCircle(FrequencyX(plot, effect.Values[0]), ValueY(plot, effect.Values[1], min, max), 5, CurveColor);
            drawing.DrawText($"Q {effect.Values[2]:0.##}", (float)plot.Right - 47, 4, LabelColor, _graphText);
        }
        else if (effect.Kind is RackKind.GraphicEq10 or RackKind.GraphicEq30)
        {
            var bands = effect.Kind == RackKind.GraphicEq10 ? RackCatalog.Eq10Frequencies : RackCatalog.Eq30Frequencies;
            for (int i = 0; i < bands.Length; i++)
                drawing.FillCircle(FrequencyX(plot, bands[i]), ValueY(plot, effect.Values[i], min, max), 2.8f, CurveColor);
        }
        else if (noise)
        {
            for (int i = 0; i < RackCatalog.ProfileBands; i++)
            {
                double frequency = RackCatalog.ProfileFrequency(i);
                double level = RackCatalog.ProfileLevel(effect.NoiseProfile, frequency, effect.Values[2]);
                drawing.FillCircle(FrequencyX(plot, frequency), ValueY(plot, level, min, max), 2.6f, CurveColor);
            }
        }
    }

    private void DrawInputSpectrum(CanvasDrawingSession drawing, Rect plot)
    {
        float lastX = 0, lastY = 0;
        bool first = true;
        for (int i = 1; i < _spectrumBins.Length; i++)
        {
            double frequency = i * (double)_vm.Project.SampleRate / RackProcessor.SpectrumSize;
            if (frequency < 20) continue;
            if (frequency > 20000) break;
            float x = FrequencyX(plot, frequency), y = ValueY(plot, _spectrumBins[i], -96, 0);
            if (!first) drawing.DrawLine(lastX, lastY, x, y, SpectrumColor);
            (lastX, lastY, first) = (x, y, false);
        }
        drawing.DrawText("Espectro de entrada", (float)plot.X + 85, 4, SpectrumColor, _graphText);
    }

    private void DrawCompressor(CanvasDrawingSession drawing, Rect plot, RackEffect effect)
    {
        const int min = -60, max = 6;
        float X(double db) => (float)(plot.X + plot.Width * (db - min) / (max - min));
        for (int db = min; db <= 0; db += 12)
        {
            Horizontal(drawing, plot, db, min, max);
            Vertical(drawing, plot, X(db), $"{db}");
        }
        drawing.DrawText("Salida · dBFS", 9, 4, LabelColor, _graphText);
        drawing.DrawText("Entrada", (float)plot.Right - 48, (float)plot.Bottom + 12, LabelColor, _graphText);
        drawing.DrawLine(X(min), ValueY(plot, min, min, max), X(max), ValueY(plot, max, min, max), SpectrumColor);
        double threshold = effect.Values[0], ratio = effect.Values[1], makeup = effect.Values[4];
        float Point(double db) => ValueY(plot, RackResponse.CompressedDb(db, threshold, ratio) + makeup, min, max);
        drawing.DrawLine(X(min), Point(min), X(threshold), Point(threshold), CurveColor, 2);
        drawing.DrawLine(X(threshold), Point(threshold), X(max), Point(max), CurveColor, 2);
        drawing.FillCircle(X(threshold), Point(threshold), 5, CurveColor);
        if (_meter is not { } meter || meter.InputPeak <= 0) return;
        double input = Math.Clamp(MeterDb(meter.InputPeak), min, max);
        drawing.FillCircle(X(input), ValueY(plot, input - meter.ReductionDb + makeup, min, max), 4, LabelColor);
    }

    private void DrawDecay(CanvasDrawingSession drawing, Rect plot, RackEffect effect)
    {
        const int min = -60, max = 0;
        for (int db = min; db <= max; db += 12) Horizontal(drawing, plot, db, min, max);
        bool delay = effect.Kind == RackKind.Delay;
        double time = delay ? RackCatalog.DelayMilliseconds(effect.Values, _vm.Project.Bpm) / 1000 : effect.Values[0];
        double horizon = delay ? time * 6 : time;
        drawing.DrawText(delay ? "Repeticiones · dB" : "Envolvente RT60 · dB", 9, 4, LabelColor, _graphText);
        for (int tick = 1; tick <= 6; tick++)
        {
            float x = (float)(plot.X + plot.Width * tick / 6);
            Vertical(drawing, plot, x, $"{horizon * tick / 6:0.##} s");
        }
        if (!delay)
        {
            drawing.DrawLine((float)plot.X, ValueY(plot, max, min, max), (float)plot.Right, ValueY(plot, min, min, max), CurveColor, 2);
            return;
        }
        double wet = effect.Values[3] / 100, feedback = effect.Values[2] / 100;
        for (int tick = 0; tick <= 6; tick++)
        {
            float x = (float)(plot.X + plot.Width * tick / 6);
            double amplitude = tick == 0 ? 1 - wet : wet * Math.Pow(feedback, tick - 1);
            double db = 20 * Math.Log10(Math.Max(1e-12, amplitude));
            drawing.DrawLine(x, ValueY(plot, min, min, max), x, ValueY(plot, db, min, max), CurveColor, 2);
        }
    }

    private void Horizontal(CanvasDrawingSession drawing, Rect plot, double db, double min, double max)
    {
        float y = ValueY(plot, db, min, max);
        drawing.DrawLine((float)plot.X, y, (float)plot.Right, y, GridColor);
        drawing.DrawText($"{db:0}", 12, y - 6, LabelColor, _graphText);
    }

    private void Vertical(CanvasDrawingSession drawing, Rect plot, float x, string text)
    {
        drawing.DrawLine(x, (float)plot.Y, x, (float)plot.Bottom, GridColor);
        drawing.DrawText(text, x - 9, (float)plot.Bottom + 5, LabelColor, _graphText);
    }

    private void GraphPressed(object sender, PointerRoutedEventArgs e)
    {
        if (Active is not { } effect || !_vm.CanEdit || _vm.FindRackTrack(_path, _trackId) is not { Locked: false }) return;
        var point = e.GetCurrentPoint(_graph);
        if (!point.Properties.IsLeftButtonPressed || !Plot.Contains(point.Position)
            || !(HasFrequencyGraph(effect.Kind) || effect.Kind == RackKind.Compressor)) return;
        _editingGraph = _graph.CapturePointer(e.Pointer);
        EditGraph(effect, point.Position);
        e.Handled = true;
    }

    private void GraphMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_editingGraph && Active is { } effect) EditGraph(effect, e.GetCurrentPoint(_graph).Position);
    }

    private void GraphReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_editingGraph) return;
        _editingGraph = false;
        _graph.ReleasePointerCapture(e.Pointer);
    }

    private void EditGraph(RackEffect effect, Point pointer)
    {
        var plot = Plot;
        double x = Math.Clamp((pointer.X - plot.X) / plot.Width, 0, 1);
        double y = Math.Clamp((plot.Bottom - pointer.Y) / plot.Height, 0, 1);
        double frequency = FrequencyAt(x), gain = Math.Round((-24 + y * 48) * 2) / 2;
        RackEffect changed;
        switch (effect.Kind)
        {
            case RackKind.ParametricEq:
                changed = effect.WithValue(0, Math.Round(frequency)).WithValue(1, gain);
                break;
            case RackKind.GraphicEq10:
            case RackKind.GraphicEq30:
                var bands = effect.Kind == RackKind.GraphicEq10 ? RackCatalog.Eq10Frequencies : RackCatalog.Eq30Frequencies;
                int band = Enumerable.Range(0, bands.Length).MinBy(i => Math.Abs(Math.Log(frequency / bands[i])));
                changed = effect.WithValue(band, gain);
                break;
            case RackKind.FftFilter:
                int nearest = Math.Abs(Math.Log(frequency / effect.Values[0])) <= Math.Abs(Math.Log(frequency / effect.Values[1])) ? 0 : 1;
                changed = effect.WithValue(nearest, Math.Round(frequency));
                break;
            case RackKind.NoiseReduction:
                int selected = (int)Math.Round(x * (RackCatalog.ProfileBands - 1));
                var profile = Enumerable.Range(0, RackCatalog.ProfileBands).Select(i =>
                    RackCatalog.ProfileLevel(effect.NoiseProfile, RackCatalog.ProfileFrequency(i), effect.Values[2])).ToArray();
                profile[selected] = Math.Round(-120 + 120 * y);
                changed = effect with { NoiseProfile = profile };
                break;
            case RackKind.Compressor:
                changed = effect.WithValue(0, Math.Round(-60 + 66 * x));
                break;
            default: return;
        }
        if (changed.Values.AsSpan().SequenceEqual(effect.Values) && changed.NoiseProfile.AsSpan().SequenceEqual(effect.NoiseProfile)) return;
        ChangeEffect(changed, "Ajustar efecto", $"slot{_index}-graph", refresh: false);
        _refreshing = true;
        for (int i = 0; i < _numbers.Count; i++) _numbers[i].Value = changed.Values[i];
        _refreshing = false;
    }
}
