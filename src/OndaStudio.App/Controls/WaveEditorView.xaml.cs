using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using NAudio.Wave;
using OndaStudio.App.ViewModels;
using OndaStudio.Core;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Editing;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace OndaStudio.App.Controls;

/// <summary>
/// Vista de edición de onda: el clip en grande (con sus trozos contiguos), zoom hasta las muestras,
/// selección con bordes arrastrables, fundidos y línea de ganancia.
/// </summary>
public sealed partial class WaveEditorView : UserControl
{
    private static readonly Color WaveColor = Color.FromArgb(235, 56, 189, 248);
    private static readonly Color MidLine = Color.FromArgb(60, 148, 163, 184);
    private static readonly Color PieceLine = Color.FromArgb(120, 148, 163, 184);
    private static readonly Color SelectionFill = Color.FromArgb(55, 148, 197, 255);
    private static readonly Color SelectionEdge = Color.FromArgb(220, 186, 230, 253);
    private static readonly Color CursorColor = Color.FromArgb(255, 250, 204, 21);
    private static readonly Color RulerText = Color.FromArgb(255, 200, 206, 218);
    private static readonly Color RulerTick = Color.FromArgb(255, 57, 65, 85);

    private const double MinFramesPerDip = 1.0 / 16;
    private const float SelectionHandleY = 18;

    private enum Mode { None, Select, FadeIn, FadeOut, Gain, SelectionFadeIn, SelectionFadeOut }

    private readonly CanvasTextFormat _rulerFormat = new() { FontSize = 10, FontFamily = "Segoe UI" };
    private MainViewModel? _vm;
    private IReadOnlyList<ClipView> _pieces = [];
    private string _regionKey = "";
    private double _viewStart, _framesPerDip = 100;
    private float _amplitude = 1;
    private bool _fitPending = true, _updatingScroll;

    private Mode _mode;
    private ClipView? _piece;
    private bool _started;
    private long _anchor, _fadeEdge;
    private double _pressX, _pressY, _startGain;
    private string? _tag;
    private Point _tagPoint;
    private long _lastPressTime;
    private Point _lastPressPoint;

    // Muestras leídas del archivo cuando el zoom pide más detalle que el resumen de picos.
    private string _cachePath = "";
    private long _cacheFrom, _cacheFrames;
    private int _cacheChannels = 1;
    private float[] _cache = [];

    public WaveEditorView()
    {
        InitializeComponent();
        Ruler.Draw += DrawRuler;
        Wave.Draw += DrawWave;
        Overlay.Draw += DrawOverlay;
        Overlay.PointerPressed += OnPressed;
        Overlay.PointerMoved += OnMoved;
        Overlay.PointerReleased += OnReleased;
        Overlay.PointerCaptureLost += (_, _) => Cancel();
        Overlay.PointerWheelChanged += OnWheel;
        Ruler.PointerWheelChanged += OnWheel;
        Ruler.PointerPressed += (_, e) => _vm?.Seek(FrameAt(e.GetCurrentPoint(Ruler).Position.X));
        Wave.SizeChanged += (_, _) => ViewChanged();
        Scroll.ValueChanged += (_, e) =>
        {
            if (_updatingScroll) return;
            _viewStart = e.NewValue;
            RefreshAnalysis();
            InvalidateAll();
        };
    }

    /// <summary>Se pide la vista numérica (diálogo de efectos).</summary>
    public event Action? EffectsRequested;

    public void Attach(MainViewModel vm)
    {
        _vm = vm;
        SoloCheck.IsChecked = vm.EditorSolo;
        vm.TimelineChanged += Reload;
        vm.ViewModeChanged += Reload;
        vm.PropertyChanged += (_, e) =>
        {
            if (!vm.IsEditorView) return;
            if (e.PropertyName is nameof(MainViewModel.CursorFrame))
            {
                UpdateSpectrumPosition();
                InvalidateAll();
            }
            if (e.PropertyName is nameof(MainViewModel.CanPaste) or nameof(MainViewModel.CanEdit)) UpdateEditButtons();
        };
    }

    public void FocusWave() => Overlay.Focus(FocusState.Programmatic);

    private double WaveWidth => Math.Max(1, Wave.ActualWidth);
    private long RegionStart => _pieces.Count == 0 ? 0 : _pieces[0].Data.Start;
    private long RegionEnd => _pieces.Count == 0 ? 1 : _pieces[^1].Data.End;
    private double MaxFramesPerDip => Math.Max(MinFramesPerDip, (RegionEnd - RegionStart) / WaveWidth);
    private int Rate => _vm!.Project.SampleRate;
    private float X(double frame) => (float)((frame - _viewStart) / _framesPerDip);
    private long FrameAt(double x) => (long)Math.Clamp(Math.Round(_viewStart + x * _framesPerDip), RegionStart, RegionEnd);

    private void Reload()
    {
        if (_vm is null || !_vm.IsEditorView || _vm.EditorClip is not { } clip)
        {
            _pieces = [];
            CloseAnalysis();
            return;
        }
        _pieces = _vm.ContiguousRun(clip);
        if (_pieces.Count == 0) return;
        // Se conserva el zoom mientras se mire el mismo tramo (partirlo en trozos no lo cambia).
        string key = $"{_vm.ProjectPath}|{_vm.EditorRegionId}";
        if (key != _regionKey)
        {
            _regionKey = key;
            _fitPending = true;
            _keyboardAnchor = null;
        }
        TitleText.Text = $"{clip.Title}  ·  {_vm.TrackOf(clip)?.Name}  ·  {TimeFormat.Short((double)(RegionEnd - RegionStart) / Rate)}"
            + (_vm.IsLocked(clip) ? "  ·  pista bloqueada" : "");
        UpdateReadouts();
        ViewChanged();
    }

    private void UpdateReadouts()
    {
        if (_vm?.EditorClip is not { } clip) return;
        var data = clip.Data;
        GainText.Text = "Ganancia " + ClipShapes.FormatDb(data.GainDb) + (ClipShapes.Saturates(clip) ? "  ⚠ satura" : "");
        GainText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(ClipShapes.Saturates(clip) ? ClipShapes.ClipColor : Colors.White);
        FadeInText.Text = $"Entrada {(double)ClipEdits.VisibleFade(data, true) / Rate:0.000} s";
        FadeOutText.Text = $"Salida {(double)ClipEdits.VisibleFade(data, false) / Rate:0.000} s";
        var selection = Selection();
        FromText.Text = "Desde " + (selection is { } s ? $"{s.From:N0}" : "—");
        ToText.Text = "Hasta " + (selection is { } e ? $"{e.To:N0}" : "—");
        LengthText.Text = selection is { } range ? $"{range.To - range.From:N0} muestras" : $"Muestra {_vm.CursorFrame:N0}";
        UpdateEditButtons();
    }

    // ---------- zoom ----------

    public void Fit()
    {
        _framesPerDip = MaxFramesPerDip;
        _viewStart = RegionStart;
        ViewChanged();
    }

    public void ZoomIn() => ZoomAt(0.5, WaveWidth / 2);

    public void ZoomOut() => ZoomAt(2, WaveWidth / 2);

    public void ZoomVertical(bool closer)
    {
        _amplitude = Math.Clamp(_amplitude * (closer ? 1.5f : 1 / 1.5f), 1, 64);
        InvalidateAll();
    }

    public void ZoomToSelection()
    {
        if (_vm is not { HasSelection: true }) return;
        long from = Math.Max(RegionStart, _vm.SelectionStart), to = Math.Min(RegionEnd, _vm.SelectionEnd);
        if (to <= from) return;
        _framesPerDip = Math.Clamp((to - from) * 1.05 / WaveWidth, MinFramesPerDip, MaxFramesPerDip);
        _viewStart = from - (to - from) * 0.025;
        ViewChanged();
    }

    private void ZoomAt(double factor, double x)
    {
        double anchor = _viewStart + x * _framesPerDip;
        _framesPerDip = Math.Clamp(_framesPerDip * factor, MinFramesPerDip, MaxFramesPerDip);
        _viewStart = anchor - x * _framesPerDip;
        ViewChanged();
    }

    private void ViewChanged()
    {
        if (_vm is null || _pieces.Count == 0 || Wave.ActualWidth <= 0) return;
        if (_fitPending)
        {
            _fitPending = false;
            _amplitude = 1;
            _framesPerDip = MaxFramesPerDip;
            _viewStart = RegionStart;
        }
        _framesPerDip = Math.Clamp(_framesPerDip, MinFramesPerDip, MaxFramesPerDip);
        double visible = WaveWidth * _framesPerDip;
        double max = Math.Max(RegionStart, RegionEnd - visible);
        _viewStart = Math.Clamp(_viewStart, RegionStart, max);
        _updatingScroll = true;
        Scroll.Maximum = max;
        Scroll.Minimum = RegionStart;
        Scroll.ViewportSize = visible;
        Scroll.LargeChange = visible * 0.9;
        Scroll.SmallChange = visible * 0.1;
        Scroll.Value = _viewStart;
        _updatingScroll = false;
        RefreshAnalysis();
        InvalidateAll();
    }

    private void InvalidateAll()
    {
        Ruler.Invalidate();
        Wave.Invalidate();
        Overlay.Invalidate();
        UpdateReadouts();
    }

    /// <summary>Llamado en cada fotograma mientras se reproduce.</summary>
    public void OnFrame()
    {
        UpdateSpectrumPosition();
        if (_vm?.PlayheadFrame is { } playhead && playhead >= RegionStart && playhead < RegionEnd)
        {
            double visible = WaveWidth * _framesPerDip;
            if (playhead > _viewStart + visible * 0.97 || playhead < _viewStart)
            {
                _viewStart = playhead - visible * 0.05;
                ViewChanged();
                return;
            }
        }
        Overlay.Invalidate();
    }

    // ---------- dibujo ----------

    private void DrawRuler(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        if (_vm is null || _pieces.Count == 0) return;
        float h = (float)sender.ActualHeight;
        if (_framesPerDip <= 1)
        {
            long stepFrames = Math.Max(1, (long)Math.Ceiling(80 * _framesPerDip));
            long first = (long)Math.Floor(_viewStart / stepFrames) * stepFrames;
            for (long frame = first; frame <= Math.Min(RegionEnd, _viewStart + WaveWidth * _framesPerDip); frame += stepFrames)
            {
                float x = X(frame);
                ds.DrawLine(x, h * 0.6f, x, h, RulerTick);
                ds.DrawText($"{frame:N0}", x + 3, 3, RulerText, _rulerFormat);
            }
            return;
        }
        double secondsPerDip = _framesPerDip / Rate;
        // Paso «redondo» (1, 2 o 5) que deja al menos 90 px entre marcas.
        double minimum = Math.Max(1e-9, secondsPerDip * 90);
        double power = Math.Pow(10, Math.Floor(Math.Log10(minimum)));
        double step = power * (minimum <= power ? 1 : minimum <= 2 * power ? 2 : minimum <= 5 * power ? 5 : 10);
        int decimals = step >= 1 ? 1 : Math.Min(6, (int)Math.Ceiling(-Math.Log10(step)) + 1);
        for (double t = Math.Floor(_viewStart / Rate / step) * step; t * Rate < _viewStart + WaveWidth * _framesPerDip; t += step)
        {
            float x = X(t * Rate);
            ds.DrawLine(x, h * 0.6f, x, h, RulerTick);
            ds.DrawText(t.ToString("F" + decimals) + " s", x + 3, 3, RulerText, _rulerFormat);
        }
    }

    private void DrawWave(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        if (_vm is null || _pieces.Count == 0) return;
        float w = (float)sender.ActualWidth, h = WaveHeight((float)sender.ActualHeight);
        if (h > 0)
        {
            foreach (var piece in _pieces) DrawPiece(sender, ds, piece, w, h);
            for (int i = 1; i < _pieces.Count; i++)
            {
                float x = X(_pieces[i].Data.Start);
                ds.DrawLine(x, 0, x, h, PieceLine);
            }
            foreach (var piece in _pieces) DrawControls(ds, piece, w, h);
        }
        DrawSpectrogram(sender, ds, w, h, (float)sender.ActualHeight - h);
    }

    private void DrawPiece(ICanvasResourceCreator creator, CanvasDrawingSession ds, ClipView piece, float w, float h)
    {
        var data = piece.Data;
        int colStart = (int)Math.Ceiling(Math.Max(X(data.Start), 0));
        int colEnd = (int)Math.Floor(Math.Min(X(data.End), w));
        if (colEnd - colStart < 1) return;
        if (data.Muted)
        {
            ds.DrawLine(colStart, h / 2, colEnd, h / 2, MidLine);
            return;
        }
        float linear = (float)Math.Pow(10, data.GainDb / 20);
        float Gain(double timelineFrame) =>
            linear * ClipEdits.Envelope(data, (long)Math.Clamp(timelineFrame - data.Start, 0, data.Length - 1)) * (data.Invert ? -1 : 1);

        if (_framesPerDip < PeakStore.BlockSize && ReadSamples(piece))
        {
            DrawSamples(creator, ds, data.Start, data.Offset, data.Length, colStart, colEnd, h, Gain);
            return;
        }
        if (piece.Peaks is not { } peaks) return;
        int columns = colEnd - colStart + 1;
        var mins = new float[columns];
        var maxs = new float[columns];
        double fileStart = data.Offset + (_viewStart + colStart * _framesPerDip - data.Start);
        float laneHeight = h / peaks.Channels;
        for (int c = 0; c < peaks.Channels; c++)
        {
            int filled = peaks.Fill(c, fileStart, _framesPerDip, mins, maxs);
            DrawEnvelope(creator, ds, mins, maxs, filled, colStart, laneHeight * (c + 0.5f), laneHeight / 2 * 0.92f, Gain);
        }
    }

    private void DrawEnvelope(ICanvasResourceCreator creator, CanvasDrawingSession ds, float[] mins, float[] maxs, int filled, int colStart,
        float mid, float amp, Func<double, float> gain)
    {
        ds.DrawLine(colStart, mid, colStart + filled, mid, MidLine);
        if (filled < 2) return;
        var points = new Vector2[filled * 2];
        for (int x = 0; x < filled; x++)
        {
            float g = gain(_viewStart + (colStart + x) * _framesPerDip);
            float a = maxs[x] * g, b = mins[x] * g;
            float hi = mid - Math.Clamp(Math.Max(a, b) * _amplitude, -1f, 1f) * amp;
            float lo = mid - Math.Clamp(Math.Min(a, b) * _amplitude, -1f, 1f) * amp;
            if (lo - hi < 1) lo = hi + 1;
            points[x] = new Vector2(colStart + x, hi);
            points[filled * 2 - 1 - x] = new Vector2(colStart + x, lo);
            if (Math.Max(Math.Abs(a), Math.Abs(b)) > 1)
            {
                ds.DrawLine(colStart + x, mid - amp, colStart + x, mid - amp + 4, ClipShapes.ClipColor);
                ds.DrawLine(colStart + x, mid + amp - 4, colStart + x, mid + amp, ClipShapes.ClipColor);
            }
        }
        using var geometry = CanvasGeometry.CreatePolygon(creator, points);
        ds.FillGeometry(geometry, WaveColor);
    }

    /// <summary>Detalle fino: columnas calculadas de las muestras o, muy de cerca, la señal muestra a muestra.</summary>
    private void DrawSamples(ICanvasResourceCreator creator, CanvasDrawingSession ds, long start, long offset, long length,
        int colStart, int colEnd, float h, Func<double, float> gain)
    {
        float laneHeight = h / _cacheChannels;
        for (int c = 0; c < _cacheChannels; c++)
        {
            float mid = laneHeight * (c + 0.5f), amp = laneHeight / 2 * 0.92f;
            if (_framesPerDip >= 2)
            {
                int columns = colEnd - colStart + 1;
                var mins = new float[columns];
                var maxs = new float[columns];
                int filled = 0;
                for (int x = 0; x < columns; x++)
                {
                    long first = offset + (long)(_viewStart + (colStart + x) * _framesPerDip) - start;
                    long last = first + (long)Math.Ceiling(_framesPerDip);
                    first = Math.Max(first, Math.Max(offset, _cacheFrom));
                    last = Math.Min(last, Math.Min(offset + length, _cacheFrom + _cacheFrames));
                    if (last <= first) break;
                    float lo = float.MaxValue, hi = float.MinValue;
                    for (long f = first; f < last; f++)
                    {
                        float v = _cache[(f - _cacheFrom) * _cacheChannels + c];
                        lo = Math.Min(lo, v);
                        hi = Math.Max(hi, v);
                    }
                    mins[x] = lo;
                    maxs[x] = hi;
                    filled = x + 1;
                }
                DrawEnvelope(creator, ds, mins, maxs, filled, colStart, mid, amp, gain);
                continue;
            }

            ds.DrawLine(colStart, mid, colEnd, mid, MidLine);
            long from = Math.Max(start, (long)_viewStart - 1), to = Math.Min(start + length, (long)(_viewStart + WaveWidth * _framesPerDip) + 2);
            Vector2? previous = null;
            for (long t = from; t < to; t++)
            {
                long f = offset + (t - start) - _cacheFrom;
                if (f < 0 || f >= _cacheFrames) continue;
                float value = _cache[f * _cacheChannels + c] * gain(t) * _amplitude;
                var point = new Vector2(X(t), mid - Math.Clamp(value, -1f, 1f) * amp);
                if (previous is { } p) ds.DrawLine(p, point, WaveColor, 1.2f);
                if (_framesPerDip <= 0.2) ds.FillCircle(point, 2.5f, Math.Abs(value) > 1 ? ClipShapes.ClipColor : WaveColor);
                previous = point;
            }
        }
    }

    /// <summary>Deja en memoria las muestras del archivo que se ven (como mucho unos cientos de miles).</summary>
    private bool ReadSamples(ClipView piece)
    {
        string path = piece.FullPath;
        var data = piece.Data;
        long from = data.Offset + Math.Max(0, (long)_viewStart - data.Start - 2);
        long to = data.Offset + Math.Min(data.Length, (long)(_viewStart + WaveWidth * _framesPerDip) - data.Start + 4);
        if (path == _cachePath && from >= _cacheFrom && to <= _cacheFrom + _cacheFrames) return true;
        try
        {
            using var reader = new WaveFileReader(path);
            long margin = (to - from) / 2;
            from = Math.Max(0, from - margin);
            long total = reader.SampleCount;
            long frames = Math.Max(0, Math.Min(total, to + margin) - from);
            int channels = reader.WaveFormat.Channels;
            var buffer = new float[frames * channels];
            reader.Position = from * reader.WaveFormat.BlockAlign;
            var samples = reader.ToSampleProvider();
            int read = 0;
            while (read < buffer.Length)
            {
                int n = samples.Read(buffer.AsSpan(read));
                if (n <= 0) break;
                read += n;
            }
            (_cachePath, _cacheFrom, _cacheFrames, _cacheChannels, _cache) = (path, from, read / channels, channels, buffer);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidDataException)
        {
            Services.Log.Write($"No se pudieron leer las muestras de {path}: {ex.Message}");
            return false;
        }
    }

    private (float In, float Out) HandleX(ClipView piece) =>
        (X(piece.Data.Start + ClipEdits.VisibleFade(piece.Data, true)), X(piece.Data.End - ClipEdits.VisibleFade(piece.Data, false)));

    /// <summary>Los extremos de la selección (para sus tiradores), si toca el tramo que se ve.</summary>
    private (long From, long To)? Selection()
    {
        if (_vm is not { HasSelection: true }) return null;
        long from = Math.Max(RegionStart, _vm.SelectionStart), to = Math.Min(RegionEnd, _vm.SelectionEnd);
        return to > from ? (from, to) : null;
    }

    private void DrawControls(CanvasDrawingSession ds, ClipView piece, float w, float h)
    {
        var data = piece.Data;
        float x0 = X(data.Start), x1 = X(data.End);
        if (x1 < 0 || x0 > w) return;
        long envelopeStart = data.Start - data.EnvelopeOffset;
        long envelopeEnd = envelopeStart + (data.EnvelopeLength > 0 ? data.EnvelopeLength : data.Length);
        if (data.FadeIn > 0)
            ClipShapes.DrawFade(ds, f => X(f), data.FadeInCurve, true, envelopeStart, envelopeStart + data.FadeIn, data.Start, data.End, 0, h, ClipShapes.FadeColor);
        if (data.FadeOut > 0)
            ClipShapes.DrawFade(ds, f => X(f), data.FadeOutCurve, false, envelopeEnd - data.FadeOut, envelopeEnd, data.Start, data.End, 0, h, ClipShapes.FadeColor);

        float from = Math.Max(0, x0), to = Math.Min(w, x1);
        float y = ClipShapes.GainY(data.GainDb, 0, h);
        bool saturates = ClipShapes.Saturates(piece);
        var color = saturates ? ClipShapes.ClipColor : ClipShapes.GainColor;
        ds.DrawLine(from, y, to, y, color, 1);
        if (to - from > 90) ClipShapes.DrawTag(ds, ClipShapes.FormatDb(data.GainDb), to - 70, Math.Max(2, y - 20), color, to);

        if (_vm!.IsLocked(piece)) return;
        var (inX, outX) = HandleX(piece);
        ClipShapes.DrawHandle(ds, Math.Clamp(inX, x0 + 4, Math.Max(x0 + 4, x1 - 4)), 2, _piece == piece && _mode == Mode.FadeIn);
        ClipShapes.DrawHandle(ds, Math.Clamp(outX, x0 + 4, Math.Max(x0 + 4, x1 - 4)), 2, _piece == piece && _mode == Mode.FadeOut);
    }

    private void DrawOverlay(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        if (_vm is null || _pieces.Count == 0) return;
        float w = (float)sender.ActualWidth, h = (float)sender.ActualHeight;
        if (Selection() is { } s)
        {
            float a = X(s.From), b = X(s.To);
            ds.FillRectangle(a, 0, Math.Max(1, b - a), h, SelectionFill);
            ds.DrawLine(a, 0, a, h, SelectionEdge, 1.5f);
            ds.DrawLine(b, 0, b, h, SelectionEdge, 1.5f);
            if (b - a > 30)
            {
                ClipShapes.DrawHandle(ds, a + 5, SelectionHandleY, _mode == Mode.SelectionFadeIn);
                ClipShapes.DrawHandle(ds, b - 5, SelectionHandleY, _mode == Mode.SelectionFadeOut);
            }
            // Curva en vivo mientras se arrastra un tirador de la selección.
            if (_mode == Mode.SelectionFadeIn && _fadeEdge > s.From)
                ClipShapes.DrawFade(ds, f => X(f), Core.Project.FadeCurve.Linear, true, s.From, _fadeEdge, s.From, _fadeEdge, 0, h, ClipShapes.GainColor);
            if (_mode == Mode.SelectionFadeOut && _fadeEdge < s.To)
                ClipShapes.DrawFade(ds, f => X(f), Core.Project.FadeCurve.Linear, false, _fadeEdge, s.To, _fadeEdge, s.To, 0, h, ClipShapes.GainColor);
        }
        float cx = X(_vm.CursorFrame);
        ds.DrawLine(cx, 0, cx, h, CursorColor, 1.5f);
        if (_vm.PlayheadFrame is { } playhead)
        {
            float x = X(playhead);
            ds.DrawLine(x, 0, x, h, Colors.White, 2);
        }
        if (_tag is not null) ClipShapes.DrawTag(ds, _tag, (float)_tagPoint.X + 14, (float)Math.Max(2, _tagPoint.Y - 24), Colors.White, w);
    }

    // ---------- ratón ----------

    private ClipView? PieceAt(long frame) => _pieces.FirstOrDefault(p => frame >= p.Data.Start && frame < p.Data.End) ?? _pieces.LastOrDefault();

    private (Mode Mode, ClipView? Piece) Hit(Point p)
    {
        float h = WaveHeight((float)Overlay.ActualHeight);
        if (p.Y >= h) return (Mode.Select, PieceAt(FrameAt(p.X)));
        if (p.Y <= 14)
        {
            // El tirador más cercano entre todos los trozos.
            var best = (Mode: Mode.None, Piece: (ClipView?)null, Distance: (double)ClipShapes.HandleReach + 1);
            foreach (var piece in _pieces)
            {
                float x0 = X(piece.Data.Start), x1 = X(piece.Data.End);
                var (inX, outX) = HandleX(piece);
                double toIn = Math.Abs(p.X - Math.Clamp(inX, x0 + 4, Math.Max(x0 + 4, x1 - 4)));
                double toOut = Math.Abs(p.X - Math.Clamp(outX, x0 + 4, Math.Max(x0 + 4, x1 - 4)));
                if (toIn < best.Distance) best = (Mode.FadeIn, piece, toIn);
                if (toOut < best.Distance) best = (Mode.FadeOut, piece, toOut);
            }
            if (best.Mode != Mode.None) return (best.Mode, best.Piece);
        }
        if (Selection() is { } s)
        {
            float a = X(s.From), b = X(s.To);
            if (b - a > 30 && p.Y >= SelectionHandleY - 3 && p.Y <= SelectionHandleY + 12)
            {
                if (Math.Abs(p.X - (a + 5)) <= ClipShapes.HandleReach) return (Mode.SelectionFadeIn, PieceAt(s.From));
                if (Math.Abs(p.X - (b - 5)) <= ClipShapes.HandleReach) return (Mode.SelectionFadeOut, PieceAt(s.To - 1));
            }
            // Los bordes de la selección tienen preferencia sobre la línea de ganancia.
            if (Math.Abs(p.X - a) <= 6 || Math.Abs(p.X - b) <= 6) return (Mode.Select, null);
        }
        var under = PieceAt(FrameAt(p.X));
        if (under is not null && Math.Abs(p.Y - ClipShapes.GainY(under.Data.GainDb, 0, h)) <= 5) return (Mode.Gain, under);
        return (Mode.Select, under);
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_vm is null || !_vm.CanEdit || _pieces.Count == 0) return;
        _keyboardAnchor = null;
        var point = e.GetCurrentPoint(Overlay);
        var p = point.Position;
        long frame = FrameAt(p.X);
        var (mode, piece) = Hit(p);
        Overlay.Focus(FocusState.Programmatic);

        if (point.Properties.IsRightButtonPressed)
        {
            ShowMenu(mode, piece ?? PieceAt(frame), frame, p);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;

        long now = Environment.TickCount64;
        bool doubleClick = now - _lastPressTime < 450 && Math.Abs(p.X - _lastPressPoint.X) < 5 && Math.Abs(p.Y - _lastPressPoint.Y) < 5;
        _lastPressTime = doubleClick ? 0 : now;
        _lastPressPoint = p;
        if (doubleClick)
        {
            Cancel();
            if (mode == Mode.Gain && piece is not null) ClipShapes.TypeGain(_vm, piece, Overlay, p);
            else if (mode is Mode.FadeIn or Mode.FadeOut && piece is not null) ClipShapes.TypeFade(_vm, piece, mode == Mode.FadeIn, Overlay, p);
            else _vm.SetSelection(RegionStart, RegionEnd);
            e.Handled = true;
            return;
        }

        if (mode is Mode.Gain or Mode.FadeIn or Mode.FadeOut or Mode.SelectionFadeIn or Mode.SelectionFadeOut && piece is not null && _vm.IsLocked(piece))
            mode = Mode.Select;
        _mode = mode;
        _piece = piece;
        _started = false;
        _pressX = p.X;
        _pressY = p.Y;
        _startGain = piece?.Data.GainDb ?? 0;
        if (mode == Mode.Select)
        {
            // Arrastrar un borde (o Mayús+clic) mueve ese lado y deja fijo el otro.
            var selection = Selection();
            bool shift = (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0;
            if (selection is { } s && (Math.Abs(p.X - X(s.From)) <= 6 || Math.Abs(p.X - X(s.To)) <= 6))
            {
                _anchor = Math.Abs(p.X - X(s.From)) <= Math.Abs(p.X - X(s.To)) ? s.To : s.From;
                _started = true;
            }
            else if (shift)
            {
                long other = selection is { } current ? (Math.Abs(frame - current.From) < Math.Abs(frame - current.To) ? current.To : current.From) : _vm.CursorFrame;
                _anchor = other;
                _started = true;
                _vm.SetSelection(_anchor, frame);
            }
            else _anchor = frame;
        }
        else if (mode is Mode.SelectionFadeIn or Mode.SelectionFadeOut && Selection() is { } sel)
        {
            _fadeEdge = mode == Mode.SelectionFadeIn ? sel.From : sel.To;
        }
        Overlay.CapturePointer(e.Pointer);
        InvalidateAll();
        e.Handled = true;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_vm is null || _mode == Mode.None) return;
        var p = e.GetCurrentPoint(Overlay).Position;
        bool fine = (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0;
        if (!_started && Math.Abs(p.X - _pressX) < 2 && Math.Abs(p.Y - _pressY) < 2) return;
        long frame = FrameAt(p.X);
        switch (_mode)
        {
            case Mode.Select:
                _started = true;
                if (p.X < 12) { _viewStart -= WaveWidth * _framesPerDip * 0.02; ViewChanged(); }
                if (p.X > WaveWidth - 12) { _viewStart += WaveWidth * _framesPerDip * 0.02; ViewChanged(); }
                _vm.SetSelection(_anchor, FrameAt(p.X));
                break;
            case Mode.SelectionFadeIn when Selection() is { } s:
                _started = true;
                _fadeEdge = Math.Clamp(frame, s.From, s.To);
                _tag = $"Fundido de entrada: {(double)(_fadeEdge - s.From) / Rate:0.000} s";
                break;
            case Mode.SelectionFadeOut when Selection() is { } s:
                _started = true;
                _fadeEdge = Math.Clamp(frame, s.From, s.To);
                _tag = $"Fundido de salida: {(double)(s.To - _fadeEdge) / Rate:0.000} s";
                break;
            case Mode.Gain or Mode.FadeIn or Mode.FadeOut when _piece is { } piece:
                if (!_started)
                {
                    if (!_vm.BeginClipGesture(piece)) { _mode = Mode.None; return; }
                    _started = true;
                }
                var data = piece.Data;
                if (_mode == Mode.Gain)
                {
                    MainViewModel.SetGain(data, ClipShapes.GainFromDrag(_startGain, p.Y - _pressY, fine));
                    _tag = ClipShapes.FormatDb(data.GainDb) + (ClipShapes.Saturates(piece) ? "  ⚠ satura" : "");
                }
                else
                {
                    bool fadeIn = _mode == Mode.FadeIn;
                    ClipEdits.SetFade(data, fadeIn, fadeIn ? frame - data.Start : data.End - frame);
                    _tag = $"Fundido {(fadeIn ? "de entrada" : "de salida")}: {(double)(fadeIn ? data.FadeIn : data.FadeOut) / Rate:0.000} s";
                }
                break;
        }
        _tagPoint = p;
        Wave.Invalidate();
        Overlay.Invalidate();
        UpdateReadouts();
        e.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_vm is null) return;
        var mode = _mode;
        var piece = _piece;
        bool started = _started;
        var selection = Selection();
        long edge = _fadeEdge, anchor = _anchor;
        _mode = Mode.None;
        _piece = null;
        _tag = null;
        Overlay.ReleasePointerCaptures();
        switch (mode)
        {
            case Mode.Select when !started:
                _vm.SetSelection(anchor, anchor);
                _vm.Seek(anchor);
                break;
            case Mode.Select when selection is { } s:
                _vm.Seek(s.From);
                break;
            case Mode.Gain when started:
                _vm.CommitClipGesture("Ganancia del clip");
                break;
            case Mode.FadeIn or Mode.FadeOut when started:
                _vm.CommitClipGesture(mode == Mode.FadeIn ? "Fundido de entrada" : "Fundido de salida");
                break;
            case Mode.SelectionFadeIn when started && piece is not null && selection is { } s && edge > s.From:
                _vm.ApplyFadeRange(piece, s.From, edge, fadeIn: true);
                break;
            case Mode.SelectionFadeOut when started && piece is not null && selection is { } s && edge < s.To:
                _vm.ApplyFadeRange(piece, edge, s.To, fadeIn: false);
                break;
        }
        InvalidateAll();
    }

    public void Cancel()
    {
        bool gesture = _mode is Mode.Gain or Mode.FadeIn or Mode.FadeOut && _started;
        if (_mode == Mode.None && _tag is null) return;
        _mode = Mode.None;
        _piece = null;
        _tag = null;
        if (gesture) _vm?.CancelClipGesture();
        Overlay.ReleasePointerCaptures();
        InvalidateAll();
    }

    private void ShowMenu(Mode mode, ClipView? piece, long frame, Point at)
    {
        if (_vm is null || piece is null) return;
        bool locked = _vm.IsLocked(piece);
        bool? fade = mode == Mode.FadeIn || frame < piece.Data.Start + ClipEdits.VisibleFade(piece.Data, true) ? true
            : mode == Mode.FadeOut || (ClipEdits.VisibleFade(piece.Data, false) > 0 && frame >= piece.Data.End - ClipEdits.VisibleFade(piece.Data, false)) ? false
            : null;
        if (fade is { } fadeIn && !locked)
        {
            ClipShapes.ShowFadeMenu(_vm, piece, fadeIn, Overlay, at);
            return;
        }
        var menu = new MenuFlyout();
        void Item(string label, Action action, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = label, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        var target = Selection() is { } s ? PieceAt(s.From) ?? piece : piece;
        Item("Fundido de entrada en la selección", () => _vm.ApplyFade(target, true), !locked && Selection() is not null);
        Item("Fundido de salida en la selección", () => _vm.ApplyFade(target, false), !locked && Selection() is not null);
        Item("Ganancia del clip…", () => ClipShapes.TypeGain(_vm, piece, Overlay, at), !locked);
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("Cortar selección", _vm.CutClip, !locked && Selection() is not null);
        Item("Copiar selección", _vm.CopyClip, Selection() is not null);
        Item("Pegar", _vm.PasteClip, !locked && _vm.CanPaste);
        Item("Pegar mezcla", () => _ = _vm.MixPasteWaveAsync(), !locked && _vm.CanPaste);
        Item("Silenciar selección", _vm.SilenceWaveSelection, !locked && Selection() is not null);
        Item("Procesar selección…", () => EffectsRequested?.Invoke(), !locked && Selection() is not null);
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("Seleccionar todo", () => _vm.SetSelection(RegionStart, RegionEnd));
        Item("Acercar a la selección", ZoomToSelection, Selection() is not null);
        Item("Quitar la selección", () => _vm.SetSelection(0, 0), Selection() is not null);
        menu.ShowAt(Overlay, new FlyoutShowOptions { Position = at });
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint((UIElement)sender);
        int delta = point.Properties.MouseWheelDelta;
        if ((e.KeyModifiers & VirtualKeyModifiers.Shift) != 0 || point.Properties.IsHorizontalMouseWheel)
        {
            int sign = point.Properties.IsHorizontalMouseWheel ? Math.Sign(delta) : -Math.Sign(delta);
            _viewStart += sign * WaveWidth * _framesPerDip * 0.1;
            ViewChanged();
        }
        else if ((e.KeyModifiers & VirtualKeyModifiers.Menu) != 0) ZoomVertical(delta > 0);
        else ZoomAt(delta > 0 ? 0.8 : 1.25, point.Position.X);
        e.Handled = true;
    }

    // ---------- botones y valores ----------

    private void Solo_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.EditorSolo = SoloCheck.IsChecked == true;
    }

    /// <summary>El trozo al que se aplica una acción: el de la selección o el abierto.</summary>
    private ClipView? ActionTarget() => Selection() is { } s ? PieceAt(s.From) : _vm?.EditorClip;

    private void FadeIn_Click(object sender, RoutedEventArgs e)
    {
        if (ActionTarget() is { } clip) _vm!.ApplyFade(clip, true);
    }

    private void FadeOut_Click(object sender, RoutedEventArgs e)
    {
        var target = Selection() is { } s ? PieceAt(s.To - 1) : _vm?.EditorClip;
        if (target is not null) _vm!.ApplyFade(target, false);
    }

    private async void Normalize_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) await _vm.NormalizeAsync();
    }

    private void Effects_Click(object sender, RoutedEventArgs e) => EffectsRequested?.Invoke();

    private void Fit_Click(object sender, RoutedEventArgs e) => Fit();

    private void Gain_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_vm?.EditorClip is { } clip) ClipShapes.TypeGain(_vm, clip, GainText, null);
    }

    private void FadeIn_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_vm?.EditorClip is { } clip) ClipShapes.TypeFade(_vm, clip, true, FadeInText, null);
    }

    private void FadeOut_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_vm?.EditorClip is { } clip) ClipShapes.TypeFade(_vm, clip, false, FadeOutText, null);
    }

    private void From_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) =>
        ValueEditor.Show(FromText, "Desde la muestra", Selection()?.From ?? Math.Clamp(_vm!.CursorFrame, RegionStart, RegionEnd),
            RegionStart, RegionEnd, v => _vm!.SetSelection((long)Math.Round(v), Math.Clamp(Math.Max((long)Math.Round(v), _vm.SelectionEnd), RegionStart, RegionEnd)));

    private void To_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) =>
        ValueEditor.Show(ToText, "Hasta la muestra (sin incluir)", Selection()?.To ?? Math.Clamp(_vm!.CursorFrame, RegionStart, RegionEnd),
            RegionStart, RegionEnd, v => _vm!.SetSelection(Math.Clamp(Math.Min((long)Math.Round(v), _vm.SelectionStart), RegionStart, RegionEnd), (long)Math.Round(v)));
}
