using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using OndaStudio.App.ViewModels;
using OndaStudio.Core;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace OndaStudio.App.Controls;

/// <summary>
/// Línea de tiempo multipista con Win2D: regla de compases, carriles, clips con su onda,
/// tomas en vivo, cursor y cabezal. La onda se dibuja como un polígono por clip y canal,
/// así se mantiene fluida aunque haya muchas pistas.
/// </summary>
internal sealed partial class TimelineRenderer
{
    private static readonly Color LaneA = Color.FromArgb(255, 14, 17, 23);
    private static readonly Color LaneB = Color.FromArgb(255, 17, 20, 27);
    private static readonly Color LaneSelected = Color.FromArgb(255, 22, 28, 39);
    private static readonly Color LaneLine = Color.FromArgb(255, 37, 43, 56);
    private static readonly Color BarLine = Color.FromArgb(34, 148, 163, 184);
    private static readonly Color BeatLine = Color.FromArgb(14, 148, 163, 184);
    private static readonly Color RulerBg = Color.FromArgb(255, 18, 21, 28);
    private static readonly Color RulerText = Color.FromArgb(255, 200, 206, 218);
    private static readonly Color RulerMuted = Color.FromArgb(255, 110, 119, 138);
    private static readonly Color RulerTick = Color.FromArgb(255, 57, 65, 85);
    private static readonly Color Cursor = Color.FromArgb(255, 250, 204, 21);
    private static readonly Color Playhead = Colors.White;
    private static readonly Color Recording = Color.FromArgb(255, 248, 113, 113);

    private readonly CanvasControl _ruler;
    private readonly CanvasControl _lanes;
    private readonly CanvasControl _overlay;
    private readonly ScrollBar _scroll;
    private readonly MainViewModel _vm;
    private readonly CanvasTextFormat _barFormat = new() { FontSize = 11, FontFamily = "Segoe UI", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly CanvasTextFormat _timeFormat = new() { FontSize = 10, FontFamily = "Segoe UI" };
    private readonly CanvasTextFormat _clipFormat = new()
    {
        FontSize = 11,
        FontFamily = "Segoe UI",
        WordWrapping = CanvasWordWrapping.NoWrap,
        TrimmingGranularity = CanvasTextTrimmingGranularity.Character,
    };
    private float[] _mins = new float[4096];
    private float[] _maxs = new float[4096];
    private double _viewStart;
    private double _framesPerDip = 1600;
    private bool _updatingScroll;
    private bool _fitted;
    private ClipView? _dragClip;
    private long _pressFrame, _previewStart, _previewEnd;
    private double _pressX;
    private int _dragLane, _pressLane, _trimEdge;
    private bool _dragMoved, _rangeDragging, _groupDrag, _selectOnRelease;
    private long _rangeAnchor;
    private long _lastPressTime;
    private Point _lastPressPoint;
    public event Action? EffectsRequested;
    public event Action? RackSelectionRequested;
    public event Action? PianoRollRequested;

    // Manipulación directa sobre el clip: tiradores de fundido y línea de ganancia.
    private enum Direct { None, FadeIn, FadeOut, Gain }
    private Direct _direct;
    private bool _directStarted;
    private double _pressY, _startGain;
    private Point _tagPoint;
    private string? _tag;

    public TimelineRenderer(CanvasControl ruler, CanvasControl lanes, CanvasControl overlay, ScrollBar scroll, MainViewModel vm)
    {
        _ruler = ruler;
        _lanes = lanes;
        _overlay = overlay;
        _scroll = scroll;
        _vm = vm;
        ruler.Draw += DrawRuler;
        lanes.Draw += DrawLanes;
        overlay.Draw += DrawOverlay;
        overlay.PointerPressed += OnLanePressed;
        overlay.PointerMoved += OnLaneMoved;
        overlay.PointerReleased += OnLaneReleased;
        overlay.PointerCaptureLost += (_, _) => CancelDrag();
        overlay.PointerWheelChanged += OnWheel;
        ruler.PointerPressed += OnRulerPressed;
        ruler.PointerMoved += OnRulerMoved;
        ruler.PointerReleased += OnRulerReleased;
        ruler.PointerCaptureLost += (_, _) => _rangeDragging = false;
        ruler.PointerWheelChanged += OnWheel;
        scroll.ValueChanged += (_, e) =>
        {
            if (_updatingScroll) return;
            _viewStart = e.NewValue;
            InvalidateAll();
        };
        lanes.SizeChanged += (_, _) => ViewChanged();
        vm.TimelineChanged += () =>
        {
            _crossfades.Clear();
            if (!_fitted && _lanes.ActualWidth > 0)
            {
                _fitted = true;
                Fit();
            }
            ViewChanged();
        };
    }

    private double Width => Math.Max(1, _lanes.ActualWidth);
    private int Rate => _vm.Project.SampleRate;
    private double VisibleFrames => Width * _framesPerDip;
    private double MinFramesPerDip => 2;
    private double MaxFramesPerDip => Rate * 2.0;

    /// <summary>Largo total desplazable: hasta el final del material más 30 s (mínimo 2 minutos).</summary>
    private double TimelineLength => Math.Max(Rate * 120.0, Math.Max(_vm.TimelineEnd, _vm.CursorFrame) + Rate * 30.0);

    private float X(double frame) => (float)((frame - _viewStart) / _framesPerDip);

    public void InvalidateAll()
    {
        _ruler.Invalidate();
        _lanes.Invalidate();
        _overlay.Invalidate();
        _videoLane?.Invalidate();
    }

    /// <summary>Llamado en cada fotograma mientras algo se mueve.</summary>
    public void OnFrame(bool redrawLanes)
    {
        if (_vm.PlayheadFrame is { } playhead && playhead >= 0)
        {
            double end = _viewStart + VisibleFrames;
            if (playhead > end - VisibleFrames * 0.03 || playhead < _viewStart)
            {
                _viewStart = Math.Max(0, playhead - VisibleFrames * 0.05);
                ViewChanged();
                return;
            }
        }
        _overlay.Invalidate();
        _videoLane?.Invalidate();
        if (redrawLanes) _lanes.Invalidate();
    }

    // ---------- zoom ----------

    public void ZoomIn() => ZoomAt(0.5, Width / 2);

    public void ZoomOut() => ZoomAt(2, Width / 2);

    /// <summary>Encuadra la selección temporal (o los clips seleccionados).</summary>
    public void ZoomToSelection()
    {
        long from = _vm.SelectionStart, to = _vm.SelectionEnd;
        if (!_vm.HasSelection)
        {
            var clips = _vm.SelectedClips;
            if (clips.Count == 0) return;
            from = clips.Min(c => c.Data.Start);
            to = clips.Max(c => c.Data.End);
        }
        _framesPerDip = Math.Clamp((to - from) * 1.05 / Width, MinFramesPerDip, MaxFramesPerDip);
        _viewStart = Math.Max(0, from - (to - from) * 0.025);
        ViewChanged();
    }

    /// <summary>Pista y clip bajo un punto de los carriles (para soltar efectos y presets).</summary>
    public (TrackViewModel? Track, ClipView? Clip) HitClip(Point point)
    {
        int lane = (int)(point.Y / _vm.LaneHeight);
        if (point.Y < 0 || lane >= _vm.Tracks.Count || point.X > Width) return (null, null);
        var track = _vm.Tracks[lane];
        if (point.X < 0) return (track, null);
        long frame = FrameAt(point.X);
        return (track, track.Clips.LastOrDefault(c => frame >= c.Data.Start && frame < c.Data.End));
    }

    /// <summary>Muestra todo el material con un margen (o 30 s si el proyecto está vacío).</summary>
    public void Fit()
    {
        long end = _vm.TimelineEnd;
        double length = end == 0 ? Rate * 30.0 : Math.Max(end * 1.15, Rate * 8.0);
        _framesPerDip = Math.Clamp(length / Width, MinFramesPerDip, MaxFramesPerDip);
        _viewStart = 0;
        ViewChanged();
    }

    private void ZoomAt(double factor, double x)
    {
        double anchor = _viewStart + x * _framesPerDip;
        _framesPerDip = Math.Clamp(_framesPerDip * factor, MinFramesPerDip, MaxFramesPerDip);
        _viewStart = Math.Max(0, anchor - x * _framesPerDip);
        ViewChanged();
    }

    private void ViewChanged()
    {
        _viewStart = Math.Clamp(_viewStart, 0, Math.Max(0, TimelineLength - VisibleFrames));
        _updatingScroll = true;
        _scroll.Minimum = 0;
        _scroll.Maximum = Math.Max(0, TimelineLength - VisibleFrames);
        _scroll.ViewportSize = VisibleFrames;
        _scroll.LargeChange = VisibleFrames * 0.9;
        _scroll.SmallChange = VisibleFrames * 0.1;
        _scroll.Value = _viewStart;
        _updatingScroll = false;
        InvalidateAll();
    }

    // ---------- regla ----------

    private void DrawRuler(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float w = (float)sender.ActualWidth, h = (float)sender.ActualHeight;
        ds.Clear(RulerBg);
        ds.DrawLine(0, h - 0.5f, w, h - 0.5f, RulerTick);

        var tempo = _vm.Tempo;
        double fpBeat = tempo.FramesPerBeat(Rate);
        double fpBar = fpBeat * tempo.BeatsPerBar;
        double pxBar = fpBar / _framesPerDip;
        int step = 1;
        while (pxBar * step < 56) step *= 2;
        bool beats = fpBeat / _framesPerDip >= 10;

        long firstBar = (long)Math.Floor(_viewStart / fpBar);
        long lastBar = (long)Math.Ceiling((_viewStart + VisibleFrames) / fpBar);
        for (long bar = firstBar; bar <= lastBar; bar++)
        {
            float x = X(bar * fpBar);
            if (bar % step == 0)
            {
                ds.DrawLine(x, h * 0.35f, x, h, RulerTick);
                ds.DrawText((bar + 1).ToString(), x + 4, 2, RulerText, _barFormat);
                ds.DrawText(TimeFormat.Ruler(bar * fpBar / Rate, 1), x + 4, 16, RulerMuted, _timeFormat);
            }
            if (beats)
            {
                for (int b = 1; b < tempo.BeatsPerBar; b++)
                {
                    float bx = X(bar * fpBar + b * fpBeat);
                    ds.DrawLine(bx, h * 0.75f, bx, h, RulerTick);
                }
            }
        }

        float cx = X(_vm.CursorFrame);
        if (_vm.HasSelection)
        {
            float sx = X(_vm.SelectionStart), ex = X(_vm.SelectionEnd);
            ds.FillRectangle(sx, 0, Math.Max(1, ex - sx), h, Color.FromArgb(45, 56, 189, 248));
            ds.DrawLine(sx, 0, sx, h, Playhead);
            ds.DrawLine(ex, 0, ex, h, Playhead);
        }
        using var cursorGeometry = CanvasGeometry.CreatePolygon(sender, [new(cx - 5, h - 7), new(cx + 5, h - 7), new(cx, h)]);
        ds.FillGeometry(cursorGeometry, Cursor);
    }

    // ---------- carriles y clips ----------

    private void DrawLanes(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float w = (float)sender.ActualWidth;
        float th = (float)_vm.LaneHeight;
        var tracks = _vm.Tracks;
        ds.Clear(LaneA);
        for (int i = 0; i < tracks.Count; i++)
        {
            float y = i * th;
            ds.FillRectangle(0, y, w, th, tracks[i].IsSelected ? LaneSelected : i % 2 == 0 ? LaneA : LaneB);
            ds.DrawLine(0, y + th - 0.5f, w, y + th - 0.5f, LaneLine);
        }
        DrawGrid(ds, w, Math.Max(th * tracks.Count, (float)sender.ActualHeight));

        for (int i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            foreach (var clip in track.Clips)
            {
                var color = clip.Data.Muted ? RulerMuted : track.Color;
                string title = clip.Title + (clip.Data.Muted ? " · silencio" : "");
                if (track.Locked) title = "\U0001F512 " + title;
                if (clip.IsMidi) DrawMidiClip(sender, ds, color, title, clip.Data, clip.Data.Notes!, clip.Data.Start, clip.Data.Offset, clip.Data.Length, i * th, th, false);
                else
                {
                    DrawClip(sender, ds, color, title, clip.Peaks, clip.Data.Start, clip.Data.End, clip.Data.Offset, i * th, th, false, clip.Data);
                    DrawClipControls(ds, clip, i * th, th, track.Locked);
                }
            }
            DrawCrossfades(ds, track, (i + 1) * th);
            if (track.IsMidi && track.Clips.Count == 0 && !_vm.IsRecording && w > 260)
                ds.DrawText("Pista MIDI · doble clic para crear un clip y escribir notas, o graba con tu teclado (R)",
                    new Rect(16, i * th + th / 2 - 9, w - 32, 18), RulerMuted, _clipFormat);
            else if (track.IsBus && w > 260)
                ds.DrawText(track.BusLaneHint, new Rect(16, i * th + th / 2 - 9, w - 32, 18), RulerMuted, _clipFormat);
        }

        // Tomas MIDI en curso: las notas aparecen mientras se tocan.
        if (_vm.IsRecording)
        {
            foreach (var take in _vm.Engine.ActiveMidiTakes())
            {
                int index = IndexOf(take.TrackId);
                if (index < 0) continue;
                long end = Math.Max(take.Start + 1, _vm.Engine.Position);
                if (_vm.Engine.Position > take.Start) CoverLane(ds, index, take.Start, end, th);
                DrawMidiClip(sender, ds, Recording, "Grabando MIDI…", null, take.Notes, take.Start, 0, end - take.Start, index * th, th, true);
            }
        }

        // Tomas en curso: se dibujan mientras crecen.
        if (_vm.IsRecording && _vm.Engine.RecordingFirstFrame is { } first)
        {
            long punchIn = _vm.Engine.RecordingPunchIn;
            foreach (var take in _vm.Engine.ActiveTakes)
            {
                int index = IndexOf(take.Track.TrackId);
                if (index < 0) continue;
                long start = Math.Max(first, punchIn);
                long end = first + take.Peaks.Frames;
                if (end <= start) continue;
                CoverLane(ds, index, start, end, th); // la toma nueva va reemplazando lo que había
                DrawClip(sender, ds, Recording, "Grabando…", take.Peaks, start, end, start - first, index * th, th, true);
            }
        }
    }

    /// <summary>Pinta el fondo del carril sobre un tramo: oculta lo que la toma en curso está reemplazando.</summary>
    private void CoverLane(CanvasDrawingSession ds, int lane, long from, long to, float th)
    {
        float x0 = Math.Max(0, X(from)), x1 = Math.Min((float)Width, X(to));
        if (x1 <= x0) return;
        var color = _vm.Tracks[lane].IsSelected ? LaneSelected : lane % 2 == 0 ? LaneA : LaneB;
        ds.FillRectangle(x0, lane * th + 1, x1 - x0, th - 2, color);
    }

    private int IndexOf(string trackId)
    {
        for (int i = 0; i < _vm.Tracks.Count; i++)
            if (_vm.Tracks[i].Id == trackId) return i;
        return -1;
    }

    private void DrawGrid(CanvasDrawingSession ds, float w, float h)
    {
        var tempo = _vm.Tempo;
        double fpBeat = tempo.FramesPerBeat(Rate);
        double fpBar = fpBeat * tempo.BeatsPerBar;
        int step = 1;
        while (fpBar * step / _framesPerDip < 14) step *= 2;
        bool beats = fpBeat / _framesPerDip >= 14;
        long firstBar = (long)Math.Floor(_viewStart / fpBar);
        long lastBar = (long)Math.Ceiling((_viewStart + VisibleFrames) / fpBar);
        for (long bar = firstBar; bar <= lastBar; bar++)
        {
            if (bar % step == 0)
            {
                float x = X(bar * fpBar);
                ds.DrawLine(x, 0, x, h, BarLine);
            }
            if (!beats) continue;
            for (int b = 1; b < tempo.BeatsPerBar; b++)
            {
                float bx = X(bar * fpBar + b * fpBeat);
                ds.DrawLine(bx, 0, bx, h, BeatLine);
            }
        }
    }

    private void DrawClip(ICanvasResourceCreator creator, CanvasDrawingSession ds, Color color, string title, PeakStore? peaks,
        long clipStart, long clipEnd, long fileFrameAtStart, float top, float height, bool recording, ClipData? edits = null)
    {
        float x0 = X(clipStart), x1 = X(clipEnd);
        float w = (float)Width;
        if (x1 < 0 || x0 > w) return;

        var rect = new Rect(x0, top + 3, Math.Max(2, x1 - x0), height - 6);
        ds.FillRoundedRectangle(rect, 6, 6, Color.FromArgb(recording ? (byte)60 : (byte)38, color.R, color.G, color.B));
        ds.DrawRoundedRectangle(rect, 6, 6, Color.FromArgb(170, color.R, color.G, color.B), 1);
        if (edits is not null && _vm.IsClipSelected(edits.Id))
        {
            ds.DrawRoundedRectangle(rect, 6, 6, Colors.White, 2);
            if (_vm.SelectedClip?.Data.Id == edits.Id)
            {
                ds.FillRoundedRectangle(x0 + 2, top + height / 2 - 14, 4, 28, 2, 2, Colors.White);
                ds.FillRoundedRectangle(x1 - 6, top + height / 2 - 14, 4, 28, 2, 2, Colors.White);
            }
        }
        if (edits is { IsMidi: true }) return;
        if (x1 - x0 > 30)
        {
            float tx = Math.Max(x0, 0) + 10;
            ds.DrawText(title, new Rect(tx, top + 4, Math.Max(1, x1 - tx - 6), 15), Color.FromArgb(230, color.R, color.G, color.B), _clipFormat);
        }
        if (peaks is null) return;

        float waveTop = WaveTop(top);
        float waveHeight = WaveBottom(top, height) - waveTop;
        int channels = peaks.Channels;
        float laneHeight = waveHeight / channels;
        int colStart = (int)Math.Ceiling(Math.Max(x0, 0));
        int colEnd = (int)Math.Floor(Math.Min(x1, w));
        int columns = colEnd - colStart;
        if (columns <= 1) return;
        if (_mins.Length < columns)
        {
            _mins = new float[columns * 2];
            _maxs = new float[columns * 2];
        }
        double fileStart = fileFrameAtStart + (_viewStart + colStart * _framesPerDip - clipStart);
        var waveColor = Color.FromArgb(235, color.R, color.G, color.B);
        for (int c = 0; c < channels; c++)
        {
            int filled = peaks.Fill(c, fileStart, _framesPerDip, _mins.AsSpan(0, columns), _maxs.AsSpan(0, columns));
            if (filled < 2) continue;
            float mid = waveTop + laneHeight * (c + 0.5f);
            float amp = laneHeight / 2 * 0.92f;
            var points = new Vector2[filled * 2];
            for (int x = 0; x < filled; x++)
            {
                float gain = edits is null ? 1 : ClipEdits.Envelope(edits, (long)(_viewStart + (colStart + x) * _framesPerDip - clipStart)) * (float)Math.Pow(10, edits.GainDb / 20);
                float hi = mid - Math.Clamp(_maxs[x] * gain, -1f, 1f) * amp;
                float lo = mid - Math.Clamp(_mins[x] * gain, -1f, 1f) * amp;
                if (lo - hi < 1) lo = hi + 1;
                points[x] = new Vector2(colStart + x, hi);
                points[filled * 2 - 1 - x] = new Vector2(colStart + x, lo);
            }
            using var geometry = CanvasGeometry.CreatePolygon(creator, points);
            ds.FillGeometry(geometry, waveColor);
            // Aviso de saturación: marcas rojas donde la ganancia del clip pasa de 0 dBFS.
            if (edits is not null && edits.GainDb > 0)
            {
                float linear = (float)Math.Pow(10, edits.GainDb / 20);
                for (int x = 0; x < filled; x++)
                {
                    if (Math.Max(_maxs[x], -_mins[x]) * linear <= 1f) continue;
                    ds.DrawLine(colStart + x, mid - amp, colStart + x, mid - amp + 3, ClipShapes.ClipColor);
                    ds.DrawLine(colStart + x, mid + amp - 3, colStart + x, mid + amp, ClipShapes.ClipColor);
                }
            }
        }
    }

    private static float WaveTop(float laneTop) => laneTop + 18;
    private static float WaveBottom(float laneTop, float height) => laneTop + height - 5;

    private (float In, float Out) HandleX(ClipData data) =>
        (X(data.Start + ClipEdits.VisibleFade(data, true)), X(data.End - ClipEdits.VisibleFade(data, false)));

    /// <summary>Curvas de fundido, tiradores en las esquinas, línea de ganancia y aviso de saturación.</summary>
    private void DrawClipControls(CanvasDrawingSession ds, ClipView clip, float top, float height, bool locked)
    {
        var data = clip.Data;
        float x0 = X(data.Start), x1 = X(data.End), w = (float)Width;
        if (x1 < 0 || x0 > w) return;
        float waveTop = WaveTop(top), waveBottom = WaveBottom(top, height);

        // Los fundidos se miden sobre la envolvente original; en un clip recortado o partido pueden
        // quedar total o parcialmente fuera: se dibuja solo la parte que cae dentro del clip.
        long envelopeStart = data.Start - data.EnvelopeOffset;
        long envelopeEnd = envelopeStart + (data.EnvelopeLength > 0 ? data.EnvelopeLength : data.Length);
        if (data.FadeIn > 0)
            ClipShapes.DrawFade(ds, f => X(f), data.FadeInCurve, true, envelopeStart, envelopeStart + data.FadeIn, data.Start, data.End, waveTop, waveBottom, ClipShapes.FadeColor);
        if (data.FadeOut > 0)
            ClipShapes.DrawFade(ds, f => X(f), data.FadeOutCurve, false, envelopeEnd - data.FadeOut, envelopeEnd, data.Start, data.End, waveTop, waveBottom, ClipShapes.FadeColor);

        if (x1 - x0 <= 30) return;
        bool dragged = _dragClip?.Data.Id == data.Id;
        float y = ClipShapes.GainY(data.GainDb, waveTop, waveBottom);
        float from = Math.Max(0, x0), to = Math.Min(w, x1);
        bool saturates = ClipShapes.Saturates(clip);
        var line = saturates ? ClipShapes.ClipColor : ClipShapes.GainColor;
        ds.DrawLine(from, y, to, y, Color.FromArgb(dragged && _direct == Direct.Gain ? (byte)255 : (byte)120, line.R, line.G, line.B), dragged && _direct == Direct.Gain ? 2 : 1);
        if ((data.GainDb != 0 || saturates) && to - from > 90)
            ClipShapes.DrawTag(ds, saturates ? $"⚠ satura · {ClipShapes.FormatDb(data.GainDb)}" : ClipShapes.FormatDb(data.GainDb),
                to - 120, Math.Max(waveTop, Math.Min(waveBottom - 17, y - 8)), line, to);

        if (locked) return;
        var (inX, outX) = HandleX(data);
        ClipShapes.DrawHandle(ds, Math.Clamp(inX, x0 + 4, x1 - 4), top + 4, dragged && _direct == Direct.FadeIn);
        ClipShapes.DrawHandle(ds, Math.Clamp(outX, x0 + 4, x1 - 4), top + 4, dragged && _direct == Direct.FadeOut);
    }

    /// <summary>Qué control directo hay bajo el ratón en un clip de audio.</summary>
    private Direct HitDirect(ClipData data, int lane, Point p)
    {
        float x0 = X(data.Start), x1 = X(data.End);
        if (x1 - x0 <= 30) return Direct.None;
        float top = (float)(lane * _vm.LaneHeight);
        if (p.Y <= top + 15)
        {
            var (inX, outX) = HandleX(data);
            double toIn = Math.Abs(p.X - Math.Clamp(inX, x0 + 4, x1 - 4)), toOut = Math.Abs(p.X - Math.Clamp(outX, x0 + 4, x1 - 4));
            if (Math.Min(toIn, toOut) <= ClipShapes.HandleReach) return toIn <= toOut ? Direct.FadeIn : Direct.FadeOut;
        }
        // Los bordes siguen sirviendo para recortar.
        if (p.X - x0 < 8 || x1 - p.X < 8) return Direct.None;
        float y = ClipShapes.GainY(data.GainDb, WaveTop(top), WaveBottom(top, (float)_vm.LaneHeight));
        return Math.Abs(p.Y - y) <= 4 ? Direct.Gain : Direct.None;
    }

    private void DragDirect(Point p, bool fine)
    {
        if (_dragClip is not { } clip) return;
        if (!_directStarted)
        {
            if (Math.Abs(p.X - _pressX) < 2 && Math.Abs(p.Y - _pressY) < 2) return;
            if (!_vm.BeginClipGesture(clip)) { _direct = Direct.None; _dragClip = null; return; }
            _directStarted = true;
        }
        var data = clip.Data;
        long frame = FrameAt(p.X);
        if (_direct == Direct.Gain)
        {
            MainViewModel.SetGain(data, ClipShapes.GainFromDrag(_startGain, p.Y - _pressY, fine));
            _tag = ClipShapes.FormatDb(data.GainDb) + (ClipShapes.Saturates(clip) ? "  ⚠ satura" : "");
        }
        else
        {
            bool fadeIn = _direct == Direct.FadeIn;
            ClipEdits.SetFade(data, fadeIn, fadeIn ? frame - data.Start : data.End - frame);
            long length = fadeIn ? data.FadeIn : data.FadeOut;
            _tag = $"Fundido {(fadeIn ? "de entrada" : "de salida")}: {(double)length / Rate:0.000} s";
        }
        _tagPoint = p;
        _lanes.Invalidate();
        _overlay.Invalidate();
    }

    /// <summary>Clip MIDI: rectángulo como los de audio y, dentro, sus notas como pequeñas barras.</summary>
    private void DrawMidiClip(ICanvasResourceCreator creator, CanvasDrawingSession ds, Color color, string title, ClipData? edits,
        IReadOnlyList<MidiNote> notes, long clipStart, long offset, long length, float top, float height, bool recording)
    {
        DrawClip(creator, ds, color, title, null, clipStart, clipStart + length, offset, top, height, recording, edits);
        float x0 = X(clipStart), x1 = X(clipStart + length);
        float w = (float)Width;
        if (x1 < 0 || x0 > w || notes.Count == 0) return;
        long windowEnd = offset + length;
        int low = 127, high = 0;
        foreach (var n in notes)
        {
            if (n.Start < offset || n.Start >= windowEnd) continue;
            low = Math.Min(low, n.Key);
            high = Math.Max(high, n.Key);
        }
        if (high < low) return;
        // Al menos una octava de alto, centrada, para que una melodía no ocupe todo el clip.
        int span = Math.Max(12, high - low + 1);
        int bottom = low - (span - (high - low + 1)) / 2;
        float areaTop = top + 19, areaHeight = height - 24;
        float row = Math.Clamp(areaHeight / span, 1.5f, 7f);
        float used = row * span;
        float baseY = areaTop + (areaHeight - used) / 2 + used;
        var fill = Color.FromArgb(235, color.R, color.G, color.B);
        foreach (var n in notes)
        {
            if (n.Start < offset || n.Start >= windowEnd) continue;
            float nx0 = X(clipStart + n.Start - offset);
            float nx1 = X(clipStart + Math.Min(n.End, windowEnd) - offset);
            if (nx1 < 0 || nx0 > w) continue;
            float y = baseY - (n.Key - bottom + 1) * row;
            ds.FillRectangle(nx0, y, Math.Max(1.5f, nx1 - nx0 - 0.5f), Math.Max(1.2f, row - 0.6f), fill);
        }
    }

    // ---------- cursor y cabezal ----------

    private void DrawOverlay(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float h = (float)sender.ActualHeight;
        if (_vm.HasSelection)
            ds.FillRectangle(X(_vm.SelectionStart), 0, Math.Max(1, X(_vm.SelectionEnd) - X(_vm.SelectionStart)), h, Color.FromArgb(22, 56, 189, 248));
        DrawAutomation(ds);
        if (_dragClip is not null && _dragMoved)
        {
            if (_groupDrag)
            {
                // Varios clips: todos se desplazan lo mismo.
                long delta = _previewStart - _dragClip.Data.Start;
                int laneDelta = _dragLane - _pressLane;
                foreach (var clip in _vm.SelectedClips)
                {
                    int lane = Math.Clamp(IndexOfClip(clip) + laneDelta, 0, _vm.Tracks.Count - 1);
                    var g = new Rect(X(clip.Data.Start + delta), lane * _vm.LaneHeight + 4, Math.Max(2, X(clip.Data.End + delta) - X(clip.Data.Start + delta)), _vm.LaneHeight - 8);
                    ds.FillRoundedRectangle(g, 5, 5, Color.FromArgb(65, 255, 255, 255));
                    ds.DrawRoundedRectangle(g, 5, 5, Colors.White, 2);
                }
            }
            else
            {
                var ghost = new Rect(X(_previewStart), _dragLane * _vm.LaneHeight + 4, Math.Max(2, X(_previewEnd) - X(_previewStart)), _vm.LaneHeight - 8);
                ds.FillRoundedRectangle(ghost, 5, 5, Color.FromArgb(65, 255, 255, 255));
                ds.DrawRoundedRectangle(ghost, 5, 5, Colors.White, 2);
            }
        }
        float cx = X(_vm.CursorFrame);
        ds.DrawLine(cx, 0, cx, h, Cursor, 1.5f);
        if (_tag is not null)
            ClipShapes.DrawTag(ds, _tag, (float)_tagPoint.X + 14, (float)Math.Max(2, _tagPoint.Y - 24), Colors.White, (float)Width);
        if (_vm.IsRecording)
        {
            float px = X(_vm.Engine.RecordingPunchIn);
            ds.DrawLine(px, 0, px, h, Recording, 1.5f);
        }
        if (_vm.PlayheadFrame is { } playhead)
        {
            float x = X(playhead);
            ds.DrawLine(x, 0, x, h, Playhead, 2f);
        }
    }

    // ---------- ratón ----------

    private void OnLanePressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_vm.CanEdit) return;
        var point = e.GetCurrentPoint(_overlay);
        var p = point.Position;
        int lane = (int)(p.Y / _vm.LaneHeight);
        if (lane < 0 || lane >= _vm.Tracks.Count) return;
        var track = _vm.Tracks[lane];
        long frame = FrameAt(p.X);
        var clip = track.Clips.LastOrDefault(c => frame >= c.Data.Start && frame < c.Data.End);
        bool ctrl = (e.KeyModifiers & VirtualKeyModifiers.Control) != 0;
        _overlay.IsTabStop = true;
        _overlay.Focus(FocusState.Programmatic);
        if (ActiveAutomation() is { } automation && PressAutomation(automation, p, e))
        {
            e.Handled = true;
            return;
        }
        if (!ctrl && PressCrossfade(track, lane, frame, p, e))
        {
            e.Handled = true;
            return;
        }

        var direct = clip is { IsMidi: false } && !track.Locked ? HitDirect(clip.Data, lane, p) : Direct.None;

        // Doble clic: abre el editor de notas (MIDI) o la vista de onda (audio), o crea un clip en una pista MIDI vacía.
        // Sobre un tirador o la línea de ganancia, deja teclear el valor.
        long now = Environment.TickCount64;
        bool doubleClick = point.Properties.IsLeftButtonPressed && now - _lastPressTime < 450
            && Math.Abs(p.X - _lastPressPoint.X) < 5 && Math.Abs(p.Y - _lastPressPoint.Y) < 5;
        _lastPressTime = doubleClick ? 0 : now;
        _lastPressPoint = p;
        if (doubleClick && !ctrl)
        {
            CancelDrag();
            if (clip is { IsMidi: true }) { _vm.SelectClip(track, clip); _vm.OpenPianoRoll(clip); PianoRollRequested?.Invoke(); }
            else if (clip is not null && direct == Direct.Gain) ClipShapes.TypeGain(_vm, clip, _overlay, p);
            else if (clip is not null && direct != Direct.None) ClipShapes.TypeFade(_vm, clip, direct == Direct.FadeIn, _overlay, p);
            else if (clip is not null) _vm.ShowEditor(clip);
            else if (track.IsMidi) { _vm.CreateMidiClip(track, frame); PianoRollRequested?.Invoke(); }
            e.Handled = true;
            return;
        }

        if (point.Properties.IsRightButtonPressed)
        {
            if (clip is null || !_vm.IsClipSelected(clip.Data.Id)) _vm.SelectClip(track, clip);
            // Clic derecho sobre un fundido (su curva o su tirador): se elige la forma.
            if (clip is { IsMidi: false } && !track.Locked && FadeAt(clip.Data, direct, frame) is { } fadeIn)
                ClipShapes.ShowFadeMenu(_vm, clip, fadeIn, _overlay, p);
            else ShowContextMenu(track, clip, frame, p);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        if (ctrl && clip is not null)
        {
            _vm.ToggleClipSelection(track, clip);
            e.Handled = true;
            InvalidateAll();
            return;
        }
        // Clic en un clip que ya está en una selección de varios: se conserva para poder arrastrarlos juntos.
        bool inGroup = clip is not null && _vm.IsClipSelected(clip.Data.Id) && _vm.SelectedClips.Count > 1;
        _vm.SelectClip(track, clip); // si el clip ya estaba en la selección, esta se conserva
        if (clip is not null && direct != Direct.None && !inGroup)
        {
            _dragClip = clip; _direct = direct; _directStarted = false; _startGain = clip.Data.GainDb;
            _pressX = p.X; _pressY = p.Y; _dragMoved = false;
            _overlay.CapturePointer(e.Pointer);
            e.Handled = true;
            InvalidateAll();
            return;
        }
        _vm.Seek(frame);
        if (clip is not null && !track.Locked)
        {
            _dragClip = clip; _pressX = p.X; _pressFrame = frame; _dragLane = lane; _pressLane = lane; _dragMoved = false;
            _previewStart = clip.Data.Start; _previewEnd = clip.Data.End;
            _trimEdge = inGroup ? 0 : Math.Abs(p.X - X(clip.Data.Start)) < 8 ? -1 : Math.Abs(p.X - X(clip.Data.End)) < 8 ? 1 : 0;
            _groupDrag = inGroup;
            _selectOnRelease = inGroup;
            _overlay.CapturePointer(e.Pointer);
        }
        e.Handled = true;
        InvalidateAll();
    }

    /// <summary>true = fundido de entrada, false = de salida, null = ninguno bajo el ratón.</summary>
    private static bool? FadeAt(ClipData data, Direct direct, long frame)
    {
        if (direct is Direct.FadeIn or Direct.FadeOut) return direct == Direct.FadeIn;
        if (frame < data.Start + ClipEdits.VisibleFade(data, true)) return true;
        if (frame >= data.End - ClipEdits.VisibleFade(data, false) && ClipEdits.VisibleFade(data, false) > 0) return false;
        return null;
    }

    private int IndexOfClip(ClipView clip)
    {
        for (int i = 0; i < _vm.Tracks.Count; i++)
            if (_vm.Tracks[i].Clips.Contains(clip)) return i;
        return -1;
    }

    private void ShowContextMenu(TrackViewModel track, ClipView? clip, long frame, Point p)
    {
        var menu = new MenuFlyout();
        void Item(string label, Action action, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = label, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        int count = _vm.SelectedClips.Count;
        if (clip is { IsMidi: true })
        {
            Item("Editar notas… (doble clic)", () => { _vm.OpenPianoRoll(clip); PianoRollRequested?.Invoke(); });
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        if (clip is { IsMidi: false })
        {
            Item("Editar la onda (doble clic o F12)", () => _vm.ShowEditor(clip));
            Item("Ganancia del clip…", () => ClipShapes.TypeGain(_vm, clip, _overlay, p), !track.Locked);
            var clipAutomation = AutomationMenu("Automatización de clip", () => track, () => clip);
            clipAutomation.IsEnabled = !track.Locked;
            menu.Items.Add(clipAutomation);
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        var trackAutomation = AutomationMenu("Automatización de pista", () => track);
        trackAutomation.IsEnabled = !track.Locked;
        menu.Items.Add(trackAutomation);
        if (!track.Locked)
        {
            foreach (var span in CrossfadesFor(track))
            {
                if (frame < span.Start || frame >= span.End) continue;
                var crossfade = new MenuFlyoutSubItem { Text = "Fundido cruzado" };
                AddCrossfadeCommands(crossfade.Items, track, span, p);
                menu.Items.Add(crossfade);
                break;
            }
        }
        Item("Dividir en el cursor (S)", _vm.SplitSelected, clip is not null);
        Item("Duplicar (Ctrl+D)", _vm.DuplicateClip, clip is not null);
        Item("Copiar (Ctrl+C)", _vm.CopyClip, clip is not null);
        Item(count > 1 ? $"Silenciar / activar {count} clips (M)" : "Silenciar / activar (M)", _vm.ToggleClipMute, clip is not null);
        if (clip is not { IsMidi: true })
        {
            Item("Efectos y fundidos…", () => EffectsRequested?.Invoke(), clip is not null);
            Item("Rack de la selección…", () => RackSelectionRequested?.Invoke(), clip is { IsMidi: false });
            var presets = new MenuFlyoutSubItem { Text = count > 1 ? $"Aplicar preset a {count} clips" : "Aplicar preset de edición", IsEnabled = clip is not null };
            foreach (var preset in _vm.Presets)
            {
                var item = new MenuFlyoutItem { Text = preset.Name };
                ToolTipService.SetToolTip(item, preset.Description);
                item.Click += (_, _) => _vm.ApplyPreset(preset);
                presets.Items.Add(item);
            }
            menu.Items.Add(presets);
        }
        Item("Seleccionar duración", _vm.SelectClipRange, clip is not null);
        Item(count > 1 ? $"Eliminar {count} clips (Supr)" : "Eliminar (Supr)", _vm.DeleteClip, clip is not null);
        if (clip is null && track.IsMidi)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Item("Nuevo clip MIDI aquí", () => { _vm.CreateMidiClip(track, frame); PianoRollRequested?.Invoke(); });
        }
        if (_vm.CanPaste)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Item("Pegar en el cursor (Ctrl+V)", _vm.PasteClip);
        }
        menu.ShowAt(_overlay, new FlyoutShowOptions { Position = p });
    }

    private void OnRulerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_vm.CanEdit) return;
        var p = e.GetCurrentPoint(_ruler).Position;
        long frame = _vm.SnapFrame(FrameAt(p.X));
        if ((e.KeyModifiers & VirtualKeyModifiers.Shift) != 0)
        {
            _rangeDragging = true; _rangeAnchor = frame;
            _vm.SetSelection(frame, frame);
            _ruler.CapturePointer(e.Pointer);
        }
        else _vm.Seek(frame);
        e.Handled = true;
        InvalidateAll();
    }

    private long FrameAt(double x) => (long)Math.Max(0, _viewStart + x * _framesPerDip);
    public (TrackViewModel? Track, long? Frame) DropTarget(Point point)
    {
        int lane = (int)(point.Y / _vm.LaneHeight);
        return point.X >= 0 && point.X <= Width && point.Y >= 0 && lane < _vm.Tracks.Count
            ? (_vm.Tracks[lane], _vm.SnapFrame(FrameAt(point.X))) : (null, null);
    }
    private void OnLaneMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_crossfadeDrag is not null)
        {
            DragCrossfade(e.GetCurrentPoint(_overlay).Position);
            e.Handled = true;
            return;
        }
        if (_automationPreview is not null)
        {
            MoveAutomation(e.GetCurrentPoint(_overlay).Position);
            e.Handled = true;
            return;
        }
        if (_dragClip is null) return;
        var p = e.GetCurrentPoint(_overlay).Position;
        if (_direct != Direct.None)
        {
            DragDirect(p, (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0);
            e.Handled = true;
            return;
        }
        if (!_dragMoved && Math.Abs(p.X - _pressX) < 4 && (int)(p.Y / _vm.LaneHeight) == _dragLane) return;
        if (!_dragMoved) _vm.StopPlayback();
        _dragMoved = true;
        if (p.X < 16) _viewStart = Math.Max(0, _viewStart - VisibleFrames * .01);
        if (p.X > Width - 16) _viewStart += VisibleFrames * .01;
        _selectOnRelease = false;
        long frame = _vm.SnapFrame(FrameAt(p.X), (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0);
        var data = _dragClip.Data;
        if (_trimEdge < 0) _previewStart = Math.Clamp(frame, data.Start, data.End - 1);
        else if (_trimEdge > 0) _previewEnd = Math.Clamp(frame, data.Start + 1, data.End);
        else
        {
            _previewStart = _vm.SnapFrame(Math.Max(0, data.Start + FrameAt(p.X) - _pressFrame), (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0);
            _previewEnd = _previewStart + data.Length;
            _dragLane = Math.Clamp((int)(p.Y / _vm.LaneHeight), 0, _vm.Tracks.Count - 1);
        }
        e.Handled = true;
        ViewChanged();
    }
    private void OnLaneReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_crossfadeDrag is not null)
        {
            ReleaseCrossfade();
            e.Handled = true;
            return;
        }
        if (_automationPreview is not null)
        {
            ReleaseAutomation();
            e.Handled = true;
            return;
        }
        var clip = _dragClip;
        bool commit = _dragMoved;
        bool group = _groupDrag;
        bool selectOnRelease = _selectOnRelease;
        var direct = _direct;
        bool directStarted = _directStarted;
        _dragClip = null; _dragMoved = false; _groupDrag = false; _selectOnRelease = false;
        _direct = Direct.None; _directStarted = false; _tag = null;
        _overlay.ReleasePointerCaptures();
        if (direct != Direct.None && directStarted)
            _vm.CommitClipGesture(direct == Direct.Gain ? "Ganancia del clip" : direct == Direct.FadeIn ? "Fundido de entrada" : "Fundido de salida");
        if (clip is not null && commit)
        {
            if (group)
            {
                var ids = _vm.SelectedClips.Select(c => c.Data.Id).ToList();
                _vm.MoveClips(ids, _previewStart - clip.Data.Start, _dragLane - _pressLane);
            }
            else if (_trimEdge == 0) _vm.MoveClip(clip.Data.Id, _dragLane, _previewStart);
            else _vm.TrimClip(clip.Data.Id, _previewStart, _previewEnd);
        }
        else if (clip is not null && selectOnRelease)
        {
            // Clic sin arrastrar sobre un clip de una selección múltiple: queda seleccionado solo ese.
            var track = _vm.Tracks.FirstOrDefault(t => t.Clips.Contains(clip));
            if (track is not null)
            {
                _vm.ClearClipSelection();
                _vm.SelectClip(track, clip);
            }
        }
        InvalidateAll();
    }
    public void CancelDrag()
    {
        _crossfadeDrag = null;
        _automationPreview = null;
        _automationOriginal = null;
        _automationNode = -1;
        bool cancelGesture = _direct != Direct.None && _directStarted;
        _dragClip = null; _dragMoved = false; _rangeDragging = false; _groupDrag = false; _selectOnRelease = false;
        _direct = Direct.None; _directStarted = false; _tag = null;
        if (cancelGesture) _vm.CancelClipGesture();
        _overlay.ReleasePointerCaptures(); _ruler.ReleasePointerCaptures();
        InvalidateAll();
    }
    private void OnRulerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_rangeDragging) return;
        _vm.SetSelection(_rangeAnchor, _vm.SnapFrame(FrameAt(e.GetCurrentPoint(_ruler).Position.X)));
        e.Handled = true;
    }
    private void OnRulerReleased(object sender, PointerRoutedEventArgs e)
    {
        _rangeDragging = false;
        _ruler.ReleasePointerCaptures();
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint((Microsoft.UI.Xaml.UIElement)sender);
        int delta = point.Properties.MouseWheelDelta;
        if ((e.KeyModifiers & VirtualKeyModifiers.Menu) != 0)
        {
            _vm.LaneHeight += delta > 0 ? 12 : -12;
            e.Handled = true;
        }
        else if ((e.KeyModifiers & VirtualKeyModifiers.Control) != 0)
        {
            ZoomAt(delta > 0 ? 0.8 : 1.25, point.Position.X);
            e.Handled = true;
        }
        else if ((e.KeyModifiers & VirtualKeyModifiers.Shift) != 0 || point.Properties.IsHorizontalMouseWheel || ReferenceEquals(sender, _ruler))
        {
            int sign = point.Properties.IsHorizontalMouseWheel ? Math.Sign(delta) : -Math.Sign(delta);
            _viewStart += sign * VisibleFrames * 0.1;
            ViewChanged();
            e.Handled = true;
        }
        // Rueda sola sobre las pistas: la recibe el ScrollViewer (desplazamiento vertical).
    }
}
