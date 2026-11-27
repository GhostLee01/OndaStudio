using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using OndaStudio.Core.Audio;
using Windows.UI;

namespace OndaStudio.App.Controls;

/// <summary>Medidores de pico en dBFS con retención del pico e indicador de saturación (Win2D).</summary>
internal sealed class LevelMeterRenderer
{
    private const double MinDb = -60;
    private const double HoldSeconds = 1.5;
    private static readonly int[] Ticks = [-60, -48, -36, -24, -18, -12, -6, 0];

    private readonly CanvasControl _canvas;
    private readonly CanvasTextFormat _scaleFormat = new() { FontSize = 10, FontFamily = "Segoe UI", HorizontalAlignment = CanvasHorizontalAlignment.Center };
    private readonly CanvasTextFormat _labelFormat = new() { FontSize = 10, FontFamily = "Segoe UI" };
    private double[] _level = [];
    private double[] _hold = [];
    private double[] _holdAge = [];
    private double[] _maxSeen = [];
    private bool[] _clip = [];
    private CanvasLinearGradientBrush? _gradient;
    private float _gradientWidth;

    public LevelMeterRenderer(CanvasControl canvas)
    {
        _canvas = canvas;
        canvas.Draw += OnDraw;
        canvas.Tapped += (_, _) => ResetPeaks();
        canvas.SizeChanged += (_, _) => _gradient = null;
        SetChannels(2);
    }

    public int Channels { get; private set; }

    /// <summary>Todavía hay barras bajando (hay que seguir redibujando).</summary>
    public bool IsAnimating => _level.Any(double.IsFinite) || _hold.Any(double.IsFinite);

    public bool AnyClip => _clip.Any(c => c);

    public double MaxSeen(int channel) => channel < _maxSeen.Length ? _maxSeen[channel] : double.NegativeInfinity;

    public void SetChannels(int channels)
    {
        channels = Math.Clamp(channels, 1, 8);
        if (channels == Channels) return;
        Channels = channels;
        _level = Enumerable.Repeat(double.NegativeInfinity, channels).ToArray();
        _hold = Enumerable.Repeat(double.NegativeInfinity, channels).ToArray();
        _holdAge = new double[channels];
        _maxSeen = Enumerable.Repeat(double.NegativeInfinity, channels).ToArray();
        _clip = new bool[channels];
    }

    public void ResetPeaks()
    {
        Array.Fill(_clip, false);
        Array.Fill(_maxSeen, double.NegativeInfinity);
        Array.Fill(_hold, double.NegativeInfinity);
        _canvas.Invalidate();
    }

    /// <summary>Incorpora los picos leídos y avanza la caída de las barras.</summary>
    public void Update(ReadOnlySpan<float> peaks, int channels, int clipMask, double dt)
    {
        if (channels > 0) SetChannels(channels);
        for (int c = 0; c < Channels; c++)
        {
            if (double.IsFinite(_level[c]))
            {
                _level[c] -= 30 * dt;
                if (_level[c] < MinDb - 1) _level[c] = double.NegativeInfinity;
            }
            _holdAge[c] += dt;
            if (_holdAge[c] > HoldSeconds && double.IsFinite(_hold[c]))
            {
                _hold[c] -= 20 * dt;
                if (_hold[c] < MinDb - 1) _hold[c] = double.NegativeInfinity;
            }
            if (c >= channels) continue;
            double db = Decibels.FromGain(peaks[c]);
            if (db > _level[c]) _level[c] = db;
            if (db >= _hold[c])
            {
                _hold[c] = db;
                _holdAge[c] = 0;
            }
            if (db > _maxSeen[c]) _maxSeen[c] = db;
            if ((clipMask & (1 << c)) != 0) _clip[c] = true;
        }
    }

    public void Invalidate() => _canvas.Invalidate();

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float w = (float)sender.ActualWidth;
        float h = (float)sender.ActualHeight;
        // En formato compacto (barra principal) se omite la escala para dar más alto a las barras.
        const float labelW = 16, ledW = 12, gap = 4;
        float scaleH = h < 56 ? 0 : 16;
        float x0 = labelW;
        float barsW = w - labelW - ledW - gap;
        float barH = Math.Max(4, (h - scaleH - gap * (Channels - 1)) / Channels);
        if (barsW <= 10) return;

        float X(double db) => x0 + (float)((Math.Clamp(db, MinDb, 0) - MinDb) / -MinDb) * barsW;
        float Frac(double db) => (float)((db - MinDb) / -MinDb);

        if (_gradient is null || Math.Abs(_gradientWidth - barsW) > 0.5f)
        {
            _gradient?.Dispose();
            _gradient = new CanvasLinearGradientBrush(sender,
            [
                new CanvasGradientStop { Position = 0, Color = Color.FromArgb(255, 22, 163, 74) },
                new CanvasGradientStop { Position = Frac(-18), Color = Color.FromArgb(255, 34, 197, 94) },
                new CanvasGradientStop { Position = Frac(-9), Color = Color.FromArgb(255, 234, 179, 8) },
                new CanvasGradientStop { Position = Frac(-3), Color = Color.FromArgb(255, 249, 115, 22) },
                new CanvasGradientStop { Position = 1, Color = Color.FromArgb(255, 239, 68, 68) },
            ])
            {
                StartPoint = new Vector2(x0, 0),
                EndPoint = new Vector2(x0 + barsW, 0),
            };
            _gradientWidth = barsW;
        }

        var track = Color.FromArgb(255, 26, 31, 41);
        var segment = Color.FromArgb(140, 11, 13, 18);
        var muted = Color.FromArgb(255, 139, 148, 167);
        for (int c = 0; c < Channels; c++)
        {
            float y = c * (barH + gap);
            ds.FillRectangle(x0, y, barsW, barH, track);
            if (double.IsFinite(_level[c]))
            {
                float lx = X(_level[c]);
                if (lx > x0) ds.FillRectangle(x0, y, lx - x0, barH, _gradient);
            }
            for (float sx = x0 + 3; sx < x0 + barsW; sx += 4) ds.FillRectangle(sx, y, 1, barH, segment);
            if (double.IsFinite(_hold[c]))
            {
                var holdColor = _hold[c] > -3 ? Color.FromArgb(255, 252, 165, 165) : Color.FromArgb(255, 226, 232, 240);
                ds.FillRectangle(X(_hold[c]) - 1, y, 2, barH, holdColor);
            }
            string label = Channels == 2 ? (c == 0 ? "L" : "R") : Channels == 1 ? "M" : (c + 1).ToString();
            ds.DrawText(label, 3, y + barH / 2 - 7, muted, _labelFormat);
            ds.FillRectangle(w - ledW + 2, y, ledW - 2, barH, _clip[c] ? Color.FromArgb(255, 239, 68, 68) : Color.FromArgb(255, 58, 31, 34));
        }

        if (scaleH == 0) return;
        float sy = h - scaleH + 3;
        foreach (int t in Ticks)
        {
            float x = X(t);
            ds.DrawLine(x, sy - 3, x, sy, Color.FromArgb(255, 58, 66, 84));
            ds.DrawText(t.ToString(), Math.Clamp(x, x0 + 6, x0 + barsW - 4), sy, Color.FromArgb(255, 107, 116, 136), _scaleFormat);
        }
    }
}
