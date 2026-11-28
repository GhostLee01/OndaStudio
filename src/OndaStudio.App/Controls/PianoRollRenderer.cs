using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using OndaStudio.App.ViewModels;
using OndaStudio.Core.Midi;
using OndaStudio.Core.Project;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace OndaStudio.App.Controls;

/// <summary>
/// Editor de notas (piano roll) dibujado con Win2D: teclado a la izquierda, cuadrícula de compases,
/// notas y un carril de velocidad abajo.
/// <list type="bullet">
/// <item>Clic en un lugar vacío escribe una nota (arrastrando se elige su duración).</item>
/// <item>Arrastrar una nota la mueve (tiempo y altura); su borde derecho cambia la duración.</item>
/// <item>Clic derecho borra. Ctrl/Mayús + arrastrar selecciona varias. Alt desactiva el ajuste a la cuadrícula.</item>
/// </list>
/// </summary>
internal sealed class PianoRollRenderer
{
    private const float KeyboardWidth = 66;
    private const float VelocityHeight = 64;
    private const float EdgeGrab = 6;

    private static readonly Color Background = Color.FromArgb(255, 14, 17, 23);
    private static readonly Color BlackRow = Color.FromArgb(255, 11, 13, 18);
    private static readonly Color RowLine = Color.FromArgb(255, 24, 28, 37);
    private static readonly Color OctaveLine = Color.FromArgb(255, 44, 51, 66);
    private static readonly Color BarLine = Color.FromArgb(120, 148, 163, 184);
    private static readonly Color BeatLine = Color.FromArgb(45, 148, 163, 184);
    private static readonly Color GridLine = Color.FromArgb(18, 148, 163, 184);
    private static readonly Color Outside = Color.FromArgb(150, 5, 6, 9);
    private static readonly Color Muted = Color.FromArgb(255, 110, 119, 138);
    private static readonly Color Cursor = Color.FromArgb(255, 250, 204, 21);

    private enum DragKind { None, Create, Move, Resize, Velocity, Select, Keyboard }

    private readonly CanvasControl _canvas;
    private readonly MainViewModel _vm;
    private readonly CanvasTextFormat _keyFormat = new() { FontSize = 10, FontFamily = "Segoe UI", VerticalAlignment = CanvasVerticalAlignment.Center };
    private readonly CanvasTextFormat _hintFormat = new() { FontSize = 13, FontFamily = "Segoe UI", HorizontalAlignment = CanvasHorizontalAlignment.Center, WordWrapping = CanvasWordWrapping.Wrap };
    private readonly HashSet<MidiNote> _selected = new(ReferenceEqualityComparer.Instance);
    private readonly List<(MidiNote Note, long Start, long Length, int Key, int Velocity)> _origin = [];
    private List<MidiNote>? _clipboard;

    private double _viewStart;          // frame de la línea de tiempo en el borde izquierdo de la cuadrícula
    private double _framesPerDip = 400;
    private double _keyHeight = 14;
    private double _topKey = 84;        // tecla en la fila superior
    private string? _clipId;

    private DragKind _drag;
    private Point _pressPoint;
    private long _pressFrame;
    private int _pressKey;
    private MidiNote? _dragNote;
    private string? _before;
    private bool _changed, _selectOnRelease;
    private int _soundingKey = -1;
    private Rect _rubber;
    private long _lastLength;

    public PianoRollRenderer(CanvasControl canvas, MainViewModel vm)
    {
        _canvas = canvas;
        _vm = vm;
        canvas.Draw += OnDraw;
        canvas.PointerPressed += OnPressed;
        canvas.PointerMoved += OnMoved;
        canvas.PointerReleased += OnReleased;
        canvas.PointerCaptureLost += (_, _) => FinishDrag(commit: true);
        canvas.PointerWheelChanged += OnWheel;
        canvas.SizeChanged += (_, _) => canvas.Invalidate();
        vm.PianoRollChanged += OnClipChanged;
        vm.TimelineChanged += () => { if (vm.IsPianoRollOpen) canvas.Invalidate(); };
    }

    /// <summary>Divisiones de la cuadrícula (nota entera / n). Los tresillos usan 2/3.</summary>
    public static readonly (string Name, double Division, bool Triplet)[] Grids =
    [
        ("1/4 (negra)", 4, false), ("1/8 (corchea)", 8, false), ("1/16 (semicorchea)", 16, false), ("1/32", 32, false),
        ("1/8 tresillo", 8, true), ("1/16 tresillo", 16, true),
    ];

    public int GridIndex { get; set; } = 2;
    public bool SnapEnabled { get; set; } = true;
    public bool HasFocus => _canvas.FocusState != FocusState.Unfocused;
    public int SelectedCount => _selected.Count;
    internal double VisibleStartFrame => _viewStart;

    private ClipView? Clip => _vm.PianoRollClip;
    private ClipData? Data => Clip?.Data;
    private List<MidiNote> Notes => Data?.Notes ?? [];
    private double Width => Math.Max(1, _canvas.ActualWidth);
    private double Height => Math.Max(1, _canvas.ActualHeight);
    private double GridBottom => Math.Max(20, Height - VelocityHeight);

    private double GridFrames
    {
        get
        {
            var (_, division, triplet) = Grids[Math.Clamp(GridIndex, 0, Grids.Length - 1)];
            return _vm.FramesPerWholeNote / division * (triplet ? 2.0 / 3 : 1);
        }
    }

    // ---------- coordenadas ----------

    private float X(double frame) => (float)(KeyboardWidth + (frame - _viewStart) / _framesPerDip);
    private double FrameAt(double x) => _viewStart + (x - KeyboardWidth) * _framesPerDip;
    private float RowTop(int key) => (float)((_topKey - key) * _keyHeight);
    private int KeyAt(double y) => Math.Clamp((int)Math.Ceiling(_topKey - y / _keyHeight), 0, 127);

    /// <summary>Inicio absoluto (línea de tiempo) de una nota.</summary>
    private long AbsStart(MidiNote note) => Data is { } c ? c.Start + note.Start - c.Offset : note.Start;

    private long Snap(double frame, bool free, bool floor = false)
    {
        if (free || !SnapEnabled) return (long)Math.Round(frame);
        double grid = GridFrames;
        double cells = frame / grid;
        return (long)Math.Round((floor ? Math.Floor(cells) : Math.Round(cells)) * grid);
    }

    // ---------- vista ----------

    private void OnClipChanged()
    {
        string? id = Data?.Id;
        if (id != _clipId)
        {
            _clipId = id;
            _selected.Clear();
            if (Data is not null) Fit();
        }
        else
        {
            // Deshacer/rehacer: las notas son objetos nuevos; se conserva la vista pero no la selección.
            _selected.RemoveWhere(n => !Notes.Contains(n));
        }
        _canvas.Invalidate();
    }

    /// <summary>Muestra el clip entero y centra las notas (o el Do central si está vacío).</summary>
    public void Fit()
    {
        if (Data is not { } clip) return;
        double width = Math.Max(100, Width - KeyboardWidth - 12);
        _framesPerDip = Math.Max(4, clip.Length * 1.04 / width);
        _viewStart = Math.Max(0, clip.Start - clip.Length * 0.01);
        var inWindow = Notes.Where(n => n.Start >= clip.Offset && n.Start < clip.Offset + clip.Length).ToList();
        double center = inWindow.Count > 0 ? (inWindow.Min(n => n.Key) + inWindow.Max(n => n.Key)) / 2.0 : 62;
        double visibleKeys = GridBottom / _keyHeight;
        _topKey = Math.Clamp(Math.Round(center + visibleKeys / 2), visibleKeys - 1, 127);
        _lastLength = (long)Math.Round(GridFrames);
        _canvas.Invalidate();
    }

    public void Invalidate() => _canvas.Invalidate();

    // ---------- dibujo ----------

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float w = (float)Width, h = (float)Height, gridBottom = (float)GridBottom;
        ds.Clear(Background);
        if (Data is not { } clip) return;
        var track = _vm.PianoRollTrack;
        var color = track?.Color ?? Color.FromArgb(255, 56, 189, 248);

        // Filas de teclas
        int top = Math.Min(127, (int)Math.Ceiling(_topKey));
        int bottom = Math.Max(0, KeyAt(gridBottom));
        for (int key = top; key >= bottom; key--)
        {
            float y = RowTop(key);
            if (GeneralMidi.IsBlackKey(key)) ds.FillRectangle(KeyboardWidth, y, w - KeyboardWidth, (float)_keyHeight, BlackRow);
            ds.DrawLine(KeyboardWidth, y + (float)_keyHeight, w, y + (float)_keyHeight, key % 12 == 0 ? OctaveLine : RowLine);
        }

        // Cuadrícula: compases, tiempos y subdivisiones
        double bar = _vm.FramesPerBar, beat = _vm.Tempo.FramesPerBeat(_vm.Project.SampleRate), grid = GridFrames;
        double first = FrameAt(KeyboardWidth), last = FrameAt(w);
        if (grid / _framesPerDip >= 6)
            for (double f = Math.Floor(first / grid) * grid; f <= last; f += grid) ds.DrawLine(X(f), 0, X(f), gridBottom, GridLine);
        if (beat / _framesPerDip >= 6)
            for (double f = Math.Floor(first / beat) * beat; f <= last; f += beat) ds.DrawLine(X(f), 0, X(f), gridBottom, BeatLine);
        for (double f = Math.Floor(first / bar) * bar; f <= last; f += bar)
        {
            float x = X(f);
            ds.DrawLine(x, 0, x, h, BarLine);
            ds.DrawText((Math.Round(f / bar) + 1).ToString(), new Rect(x + 3, 0, 48, 14), Muted, _keyFormat);
        }

        // Fuera del clip: sombreado (esas notas no suenan)
        float cx0 = X(clip.Start), cx1 = X(clip.End);
        if (cx0 > KeyboardWidth) ds.FillRectangle(KeyboardWidth, 0, cx0 - KeyboardWidth, gridBottom, Outside);
        if (cx1 < w) ds.FillRectangle(Math.Max(KeyboardWidth, cx1), 0, w - Math.Max(KeyboardWidth, cx1), gridBottom, Outside);
        ds.DrawLine(cx1, 0, cx1, gridBottom, Color.FromArgb(160, color.R, color.G, color.B), 2);

        // Notas
        long windowEnd = clip.Offset + clip.Length;
        foreach (var note in Notes)
        {
            float x0 = X(AbsStart(note)), x1 = X(AbsStart(note) + note.Length);
            if (x1 < KeyboardWidth || x0 > w || note.Key > top || note.Key < bottom) continue;
            float y = RowTop(note.Key);
            bool inside = note.Start >= clip.Offset && note.Start < windowEnd;
            bool selected = _selected.Contains(note);
            byte alpha = (byte)(inside ? 110 + note.Velocity : 70);
            var fill = selected ? Color.FromArgb(255, Lighten(color.R), Lighten(color.G), Lighten(color.B)) : Color.FromArgb(alpha, color.R, color.G, color.B);
            var rect = new Rect(Math.Max(KeyboardWidth, x0), y + 1, Math.Max(3, x1 - Math.Max(KeyboardWidth, x0) - 1), Math.Max(2, _keyHeight - 2));
            ds.FillRoundedRectangle(rect, 3, 3, fill);
            ds.DrawRoundedRectangle(rect, 3, 3, selected ? Colors.White : Color.FromArgb(200, 10, 12, 16), selected ? 1.5f : 1);
            if (_keyHeight >= 13 && rect.Width > 34)
                ds.DrawText(GeneralMidi.KeyName(note.Key), new Rect(rect.X + 4, rect.Y, rect.Width - 6, rect.Height), Color.FromArgb(220, 8, 10, 14), _keyFormat);
        }

        // Selección por rectángulo
        if (_drag == DragKind.Select && _rubber.Width > 0)
        {
            ds.FillRectangle(_rubber, Color.FromArgb(40, 56, 189, 248));
            ds.DrawRectangle(_rubber, Color.FromArgb(200, 56, 189, 248), 1);
        }

        // Carril de velocidad
        ds.FillRectangle(0, gridBottom, w, h - gridBottom, Color.FromArgb(255, 17, 20, 27));
        ds.DrawLine(0, gridBottom, w, gridBottom, OctaveLine);
        ds.DrawText("Velocidad", new Rect(6, gridBottom, KeyboardWidth - 8, h - gridBottom), Muted, _keyFormat);
        float laneHeight = h - gridBottom - 8;
        foreach (var note in Notes)
        {
            float x = X(AbsStart(note));
            if (x < KeyboardWidth || x > w) continue;
            float stem = laneHeight * note.Velocity / 127f;
            var c = _selected.Contains(note) ? Colors.White : Color.FromArgb(220, color.R, color.G, color.B);
            ds.DrawLine(x, h - 4, x, h - 4 - stem, c, 2);
            ds.FillCircle(x, h - 4 - stem, 3, c);
        }

        // Teclado
        ds.FillRectangle(0, 0, KeyboardWidth, gridBottom, Color.FromArgb(255, 222, 226, 232));
        for (int key = top; key >= bottom; key--)
        {
            float y = RowTop(key);
            bool black = GeneralMidi.IsBlackKey(key);
            bool sounding = key == _soundingKey;
            if (black) ds.FillRectangle(0, y, KeyboardWidth * 0.62f, (float)_keyHeight, sounding ? color : Color.FromArgb(255, 22, 25, 32));
            else
            {
                if (sounding) ds.FillRectangle(0, y, KeyboardWidth, (float)_keyHeight, color);
                if ((key % 12) is 0 or 5) ds.DrawLine(0, y + (float)_keyHeight, KeyboardWidth, y + (float)_keyHeight, Color.FromArgb(255, 160, 166, 178));
            }
            if (key % 12 == 0 && _keyHeight >= 9)
                ds.DrawText(GeneralMidi.KeyName(key), new Rect(KeyboardWidth - 34, y, 32, _keyHeight), Color.FromArgb(255, 60, 66, 80), _keyFormat);
        }
        ds.DrawLine(KeyboardWidth, 0, KeyboardWidth, gridBottom, OctaveLine);

        // Cursor y cabezal
        float cursor = X(_vm.CursorFrame);
        if (cursor > KeyboardWidth) ds.DrawLine(cursor, 0, cursor, h, Cursor, 1.2f);
        if (_vm.PlayheadFrame is { } playhead && X(playhead) > KeyboardWidth) ds.DrawLine(X(playhead), 0, X(playhead), h, Colors.White, 2);

        if (Notes.Count == 0)
            ds.DrawText("Haz clic en la cuadrícula para escribir una nota y arrastra para alargarla.\nClic derecho borra · Ctrl+arrastrar selecciona · Q cuantiza · ↑↓ transponen",
                new Rect(KeyboardWidth + 20, gridBottom / 2 - 24, Math.Max(10, w - KeyboardWidth - 40), 48), Muted, _hintFormat);
    }

    private static byte Lighten(byte v) => (byte)Math.Min(255, v + (255 - v) / 2);

    // ---------- ratón ----------

    private MidiNote? NoteAt(Point p)
    {
        if (p.Y >= GridBottom || p.X < KeyboardWidth) return null;
        int key = KeyAt(p.Y);
        double frame = FrameAt(p.X);
        for (int i = Notes.Count - 1; i >= 0; i--)
        {
            var n = Notes[i];
            long start = AbsStart(n);
            if (n.Key == key && frame >= start && frame < start + Math.Max(n.Length, _framesPerDip * 3)) return n;
        }
        return null;
    }

    private MidiNote? StemAt(Point p)
    {
        MidiNote? best = null;
        double distance = 8;
        foreach (var n in Notes)
        {
            double d = Math.Abs(X(AbsStart(n)) - p.X);
            if (d < distance || (d <= distance + 0.5 && best is not null && _selected.Contains(n) && !_selected.Contains(best)))
            {
                distance = d;
                best = n;
            }
        }
        return best;
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (Data is null || !_vm.CanEdit) return;
        _canvas.Focus(FocusState.Pointer);
        var point = e.GetCurrentPoint(_canvas);
        var p = point.Position;
        bool ctrl = (e.KeyModifiers & VirtualKeyModifiers.Control) != 0;
        bool shift = (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0;
        bool alt = (e.KeyModifiers & VirtualKeyModifiers.Menu) != 0;
        _pressPoint = p;
        _pressFrame = (long)FrameAt(p.X);
        _pressKey = KeyAt(p.Y);
        _changed = false;
        _selectOnRelease = false;
        e.Handled = true;

        // Teclado lateral: escuchar una nota
        if (p.X < KeyboardWidth && p.Y < GridBottom)
        {
            if (!point.Properties.IsLeftButtonPressed) return;
            _drag = DragKind.Keyboard;
            Sound(_pressKey);
            _canvas.CapturePointer(e.Pointer);
            return;
        }

        // Carril de velocidad
        if (p.Y >= GridBottom)
        {
            if (!point.Properties.IsLeftButtonPressed || StemAt(p) is not { } stem) return;
            if (!_selected.Contains(stem))
            {
                _selected.Clear();
                _selected.Add(stem);
            }
            BeginGesture(DragKind.Velocity, stem);
            SetVelocityFromPointer(p);
            _canvas.CapturePointer(e.Pointer);
            return;
        }

        var note = NoteAt(p);
        if (point.Properties.IsRightButtonPressed)
        {
            if (note is null) return;
            var targets = _selected.Contains(note) ? _selected.ToList() : [note];
            string before = _vm.BeginNoteEdit();
            foreach (var n in targets) Notes.Remove(n);
            _selected.ExceptWith(targets);
            _vm.CommitNoteEdit(before, targets.Count == 1 ? "Borrar nota" : $"Borrar {targets.Count} notas");
            _canvas.Invalidate();
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;

        if (note is not null)
        {
            if (ctrl)
            {
                if (!_selected.Remove(note)) _selected.Add(note);
                _canvas.Invalidate();
                return;
            }
            if (!_selected.Contains(note))
            {
                if (!shift) _selected.Clear();
                _selected.Add(note);
            }
            else if (!shift && _selected.Count > 1) _selectOnRelease = true;
            float right = X(AbsStart(note) + note.Length);
            bool resize = Math.Abs(p.X - right) <= EdgeGrab && right - X(AbsStart(note)) > EdgeGrab * 2;
            BeginGesture(resize ? DragKind.Resize : DragKind.Move, note);
            Sound(note.Key);
            _canvas.CapturePointer(e.Pointer);
            _canvas.Invalidate();
            return;
        }

        if (ctrl || shift)
        {
            if (!shift) _selected.Clear();
            _drag = DragKind.Select;
            _origin.Clear();
            foreach (var n in _selected) _origin.Add((n, n.Start, n.Length, n.Key, n.Velocity));
            _rubber = new Rect(p, p);
            _canvas.CapturePointer(e.Pointer);
            return;
        }

        // Escribir una nota nueva (no antes del inicio del clip)
        long start = Snap(FrameAt(p.X), alt, floor: true);
        if (start < Data.Start)
        {
            _selected.Clear();
            _canvas.Invalidate();
            return;
        }
        _before = _vm.BeginNoteEdit();
        long length = Math.Max(1, _lastLength > 0 ? _lastLength : (long)Math.Round(GridFrames));
        var created = new MidiNote { Start = start - Data.Start + Data.Offset, Length = length, Key = _pressKey, Velocity = 100 };
        Notes.Add(created);
        _selected.Clear();
        _selected.Add(created);
        _dragNote = created;
        _drag = DragKind.Create;
        _changed = true;
        _origin.Clear();
        _origin.Add((created, created.Start, created.Length, created.Key, created.Velocity));
        Sound(created.Key);
        _canvas.CapturePointer(e.Pointer);
        _canvas.Invalidate();
    }

    private void BeginGesture(DragKind kind, MidiNote note)
    {
        _drag = kind;
        _dragNote = note;
        _before = _vm.BeginNoteEdit();
        _origin.Clear();
        foreach (var n in _selected) _origin.Add((n, n.Start, n.Length, n.Key, n.Velocity));
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_drag == DragKind.None || Data is not { } clip) return;
        var p = e.GetCurrentPoint(_canvas).Position;
        bool alt = (e.KeyModifiers & VirtualKeyModifiers.Menu) != 0;
        e.Handled = true;
        switch (_drag)
        {
            case DragKind.Keyboard:
                if (KeyAt(p.Y) != _soundingKey) Sound(KeyAt(p.Y));
                break;
            case DragKind.Velocity:
                SetVelocityFromPointer(p);
                break;
            case DragKind.Create when _dragNote is { } note:
            {
                long end = Snap(FrameAt(p.X), alt);
                long length = Math.Max(alt ? 1 : (long)Math.Round(GridFrames / 2), end - AbsStart(note));
                if (length != note.Length)
                {
                    note.Length = length;
                    _lastLength = length;
                }
                break;
            }
            case DragKind.Move when _dragNote is { } anchor:
            {
                if (Math.Abs(p.X - _pressPoint.X) < 3 && Math.Abs(p.Y - _pressPoint.Y) < 3 && !_changed) return;
                _selectOnRelease = false;
                var origin = _origin.First(o => ReferenceEquals(o.Note, anchor));
                long anchorStart = clip.Start + origin.Start - clip.Offset;
                long target = Snap(anchorStart + (FrameAt(p.X) - _pressFrame), alt);
                long delta = target - anchorStart;
                long minStart = _origin.Min(o => o.Start);
                if (minStart + delta < 0) delta = -minStart;
                int keyDelta = KeyAt(p.Y) - _pressKey;
                keyDelta = Math.Clamp(keyDelta, -_origin.Min(o => o.Key), 127 - _origin.Max(o => o.Key));
                foreach (var o in _origin)
                {
                    o.Note.Start = o.Start + delta;
                    o.Note.Key = o.Key + keyDelta;
                }
                _changed = true;
                if (anchor.Key != _soundingKey) Sound(anchor.Key);
                break;
            }
            case DragKind.Resize when _dragNote is { } anchor:
            {
                var origin = _origin.First(o => ReferenceEquals(o.Note, anchor));
                long anchorStart = clip.Start + origin.Start - clip.Offset;
                long end = Snap(FrameAt(p.X), alt);
                long newLength = Math.Max(alt ? 1 : (long)Math.Round(GridFrames / 2), end - anchorStart);
                long delta = newLength - origin.Length;
                foreach (var o in _origin) o.Note.Length = Math.Max(1, o.Length + delta);
                _lastLength = newLength;
                _changed = true;
                break;
            }
            case DragKind.Select:
            {
                double x0 = Math.Min(_pressPoint.X, p.X), y0 = Math.Min(_pressPoint.Y, p.Y);
                _rubber = new Rect(x0, y0, Math.Abs(p.X - _pressPoint.X), Math.Abs(p.Y - _pressPoint.Y));
                _selected.Clear();
                foreach (var o in _origin) _selected.Add(o.Note);
                double f0 = FrameAt(_rubber.Left), f1 = FrameAt(_rubber.Right);
                int k0 = KeyAt(_rubber.Bottom), k1 = KeyAt(_rubber.Top);
                foreach (var n in Notes)
                    if (n.Key >= k0 && n.Key <= k1 && AbsStart(n) < f1 && AbsStart(n) + n.Length > f0) _selected.Add(n);
                break;
            }
        }
        _canvas.Invalidate();
    }

    private void SetVelocityFromPointer(Point p)
    {
        if (_dragNote is not { } anchor) return;
        double lane = Height - GridBottom - 8;
        int velocity = Math.Clamp((int)Math.Round((Height - 4 - p.Y) / lane * 127), 1, 127);
        var origin = _origin.FirstOrDefault(o => ReferenceEquals(o.Note, anchor));
        int delta = velocity - (origin.Note is null ? anchor.Velocity : origin.Velocity);
        foreach (var o in _origin) o.Note.Velocity = Math.Clamp(o.Velocity + delta, 1, 127);
        _changed = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_drag == DragKind.None) return;
        e.Handled = true;
        FinishDrag(commit: true);
    }

    private void FinishDrag(bool commit)
    {
        // Se copia el estado antes de soltar el puntero: soltarlo dispara PointerCaptureLost (que vuelve a entrar aquí).
        var drag = _drag;
        string? before = _before;
        bool changed = _changed, selectOnRelease = _selectOnRelease;
        var dragNote = _dragNote;
        int moved = _origin.Count;
        _drag = DragKind.None;
        _before = null;
        _changed = false;
        _selectOnRelease = false;
        _dragNote = null;
        _rubber = default;
        _canvas.ReleasePointerCaptures();
        Silence();
        if (drag == DragKind.None) return;
        if (drag == DragKind.Move && selectOnRelease && dragNote is { } only)
        {
            _selected.Clear();
            _selected.Add(only);
        }
        if (commit && changed && before is not null && drag is DragKind.Create or DragKind.Move or DragKind.Resize or DragKind.Velocity)
        {
            ExtendClipToNotes();
            _vm.CommitNoteEdit(before, drag switch
            {
                DragKind.Create => "Escribir nota",
                DragKind.Move => moved == 1 ? "Mover nota" : $"Mover {moved} notas",
                DragKind.Resize => "Cambiar duración",
                _ => "Cambiar velocidad",
            });
        }
        _canvas.Invalidate();
    }

    /// <summary>Si una nota pasa del final del clip, el clip se alarga hasta el compás siguiente.</summary>
    private void ExtendClipToNotes()
    {
        if (Data is not { } clip || Notes.Count == 0) return;
        long end = Notes.Max(n => n.End);
        if (end <= clip.Offset + clip.Length) return;
        double bar = _vm.FramesPerBar;
        long timelineEnd = clip.Start + end - clip.Offset;
        long rounded = (long)Math.Round(Math.Ceiling(timelineEnd / bar) * bar);
        clip.Length = Math.Max(clip.Length, rounded - clip.Start);
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_canvas);
        int delta = point.Properties.MouseWheelDelta;
        if ((e.KeyModifiers & VirtualKeyModifiers.Control) != 0)
        {
            ZoomTimeAt(point.Position.X, delta > 0 ? 0.8 : 1.25);
        }
        else if ((e.KeyModifiers & VirtualKeyModifiers.Menu) != 0)
        {
            _keyHeight = Math.Clamp(_keyHeight + (delta > 0 ? 2 : -2), 7, 30);
        }
        else if ((e.KeyModifiers & VirtualKeyModifiers.Shift) != 0 || point.Properties.IsHorizontalMouseWheel)
        {
            int sign = point.Properties.IsHorizontalMouseWheel ? Math.Sign(delta) : -Math.Sign(delta);
            ScrollTime(sign);
        }
        else
        {
            double visible = GridBottom / _keyHeight;
            _topKey = Math.Clamp(_topKey + Math.Sign(delta) * 3, visible - 1, 127);
        }
        e.Handled = true;
        _canvas.Invalidate();
    }

    internal void ZoomTimeAt(double x, double factor)
    {
        double anchor = FrameAt(x);
        _framesPerDip = Math.Clamp(_framesPerDip * factor, 2, _vm.Project.SampleRate);
        _viewStart = Math.Max(0, anchor - (x - KeyboardWidth) * _framesPerDip);
    }

    internal void ScrollTime(int direction)
    {
        double step = Math.Max(0, Width - KeyboardWidth) * _framesPerDip * 0.1;
        _viewStart = Math.Max(0, _viewStart + direction * step);
    }

    // ---------- sonido de prueba ----------

    private void Sound(int key)
    {
        Silence();
        _soundingKey = key;
        _vm.PreviewNote(key, 100);
    }

    private void Silence()
    {
        if (_soundingKey < 0) return;
        _vm.PreviewNote(_soundingKey, 0);
        _soundingKey = -1;
    }

    // ---------- teclado y botones ----------

    private IEnumerable<MidiNote> Targets => _selected.Count > 0 ? _selected.ToList() : Notes.ToList();

    /// <summary>Atajos cuando el editor tiene el foco. Devuelve true si la tecla se usó.</summary>
    public bool HandleKey(VirtualKey key, bool ctrl, bool shift)
    {
        if (Data is null || !_vm.CanEdit) return false;
        switch (key)
        {
            case VirtualKey.Delete or VirtualKey.Back when _selected.Count > 0:
                Apply(_selected.Count == 1 ? "Borrar nota" : $"Borrar {_selected.Count} notas", () =>
                {
                    foreach (var n in _selected) Notes.Remove(n);
                    _selected.Clear();
                });
                return true;
            case VirtualKey.A when ctrl:
                _selected.Clear();
                foreach (var n in Notes) _selected.Add(n);
                _canvas.Invalidate();
                return true;
            case VirtualKey.Escape:
                _selected.Clear();
                _canvas.Invalidate();
                return true;
            case VirtualKey.Up or VirtualKey.Down when _selected.Count > 0:
                Transpose((key == VirtualKey.Up ? 1 : -1) * (shift ? 12 : 1));
                return true;
            case VirtualKey.Left or VirtualKey.Right when _selected.Count > 0:
            {
                long step = (long)Math.Round(shift ? GridFrames / 4 : ctrl ? _vm.FramesPerBar : GridFrames) * (key == VirtualKey.Right ? 1 : -1);
                var targets = _selected.ToList();
                if (targets.Min(n => n.Start) + step < 0) return true;
                Apply("Mover notas", () => { foreach (var n in targets) n.Start += step; ExtendClipToNotes(); });
                return true;
            }
            case VirtualKey.Q when !ctrl:
                Quantize();
                return true;
            case VirtualKey.C when ctrl && _selected.Count > 0:
                _clipboard = _selected.OrderBy(n => n.Start).Select(n => n.Clone()).ToList();
                return true;
            case VirtualKey.V when ctrl && _clipboard is { Count: > 0 } clipboard:
            {
                var clip = Data;
                long first = clipboard.Min(n => n.Start);
                long at = Math.Max(clip.Start, _vm.CursorFrame) - clip.Start + clip.Offset;
                var pasted = clipboard.Select(n => { var c = n.Clone(); c.Start = c.Start - first + at; return c; }).ToList();
                Apply("Pegar notas", () =>
                {
                    Notes.AddRange(pasted);
                    _selected.Clear();
                    foreach (var n in pasted) _selected.Add(n);
                    ExtendClipToNotes();
                });
                return true;
            }
            case VirtualKey.D when ctrl && _selected.Count > 0:
            {
                var source = _selected.ToList();
                long span = source.Max(n => n.End) - source.Min(n => n.Start);
                long step = (long)Math.Max(GridFrames, Math.Ceiling(span / GridFrames) * GridFrames);
                var copies = source.Select(n => { var c = n.Clone(); c.Start += step; return c; }).ToList();
                Apply("Duplicar notas", () =>
                {
                    Notes.AddRange(copies);
                    _selected.Clear();
                    foreach (var n in copies) _selected.Add(n);
                    ExtendClipToNotes();
                });
                return true;
            }
        }
        return false;
    }

    private void Apply(string name, Action edit)
    {
        string before = _vm.BeginNoteEdit();
        edit();
        _vm.CommitNoteEdit(before, name);
        _canvas.Invalidate();
    }

    /// <summary>Lleva el inicio de las notas seleccionadas (o de todas) a la cuadrícula.</summary>
    public void Quantize()
    {
        if (Data is not { } clip || Notes.Count == 0) return;
        var targets = Targets.ToList();
        // La cuadrícula se alinea con los compases de la línea de tiempo, no con el inicio del clip.
        long origin = clip.Offset - clip.Start;
        Apply(targets.Count == Notes.Count ? "Cuantizar todas las notas" : $"Cuantizar {targets.Count} notas",
            () => MidiEdits.Quantize(targets, GridFrames, origin));
    }

    public void Transpose(int semitones)
    {
        var targets = Targets.ToList();
        if (targets.Count == 0 || !MidiEdits.CanTranspose(targets, semitones)) return;
        Apply(semitones > 0 ? $"Subir {semitones} semitono(s)" : $"Bajar {-semitones} semitono(s)", () => MidiEdits.Transpose(targets, semitones));
        if (targets.Count == 1) { Sound(targets[0].Key); Silence(); }
    }

    /// <summary>Cambia la velocidad (fuerza) de las notas seleccionadas o de todas.</summary>
    public void SetVelocity(int velocity)
    {
        var targets = Targets.ToList();
        if (targets.Count == 0) return;
        Apply("Cambiar velocidad", () => { foreach (var n in targets) n.Velocity = Math.Clamp(velocity, 1, 127); });
    }
}
