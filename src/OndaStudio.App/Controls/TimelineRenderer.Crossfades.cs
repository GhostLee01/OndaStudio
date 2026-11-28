using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using OndaStudio.App.ViewModels;
using OndaStudio.Core.Project;
using Windows.Foundation;
using Windows.UI;

namespace OndaStudio.App.Controls;

internal sealed partial class TimelineRenderer
{
    private static readonly Color CrossfadeColor = Color.FromArgb(255, 196, 181, 253);
    private readonly Dictionary<string, CrossfadeSpan[]> _crossfades = new(StringComparer.Ordinal);
    private (string Track, CrossfadeSpan Span, double PressX)? _crossfadeDrag;
    private long _crossfadeLength;

    private CrossfadeSpan[] CrossfadesFor(TrackViewModel track)
    {
        if (!_crossfades.TryGetValue(track.Id, out var result))
            _crossfades[track.Id] = result = Crossfades.Find(track.Data).ToArray();
        return result;
    }

    private void DrawCrossfades(CanvasDrawingSession ds, TrackViewModel track, float laneBottom)
    {
        foreach (var saved in CrossfadesFor(track))
        {
            if (saved.Settings is not { } settings) continue;
            var span = saved;
            bool dragging = _crossfadeDrag is { } drag && drag.Track == track.Id && drag.Span == span;
            if (dragging) span = span with { Settings = settings with { Duration = _crossfadeLength } };
            float left = Math.Max(0, X(span.Start)), right = Math.Min((float)Width, X(span.End));
            if (right <= left) continue;
            float y = laneBottom - 25;
            var area = new Rect(left, y, right - left, 22);
            ds.FillRectangle(area, Color.FromArgb(216, 28, 23, 43));
            ds.DrawRectangle(area, span.Enabled ? CrossfadeColor : RulerMuted, 1);
            if (!span.Enabled) continue;

            float top = y + 4, bottom = y + 18;
            double firstFrame = Math.Max(span.Start, _viewStart), lastFrame = Math.Min(span.End, _viewStart + VisibleFrames);
            float previousX = left;
            float previousGain = (float)span.IncomingGain(firstFrame);
            for (int step = 1; step <= 24; step++)
            {
                double frame = firstFrame + (lastFrame - firstFrame) * (step / 24.0);
                float x = X(frame), gain = (float)span.IncomingGain(frame);
                ds.DrawLine(previousX, bottom - previousGain * (bottom - top), x, bottom - gain * (bottom - top), CrossfadeColor, 1.3f);
                ds.DrawLine(previousX, top + previousGain * (bottom - top), x, top + gain * (bottom - top), Colors.White, 1.3f);
                previousX = x;
                previousGain = gain;
            }
            float handle = X(span.FadeStart + span.Length);
            if (!track.Locked && right - left >= 9 && handle >= left && handle <= right)
                ClipShapes.DrawHandle(ds, Math.Clamp(handle, left + 4, right - 4), y + 7, dragging);
        }
    }

    private bool PressCrossfade(TrackViewModel track, int lane, long frame, Point p, PointerRoutedEventArgs e)
    {
        if (track.Locked || p.Y < (lane + 1) * _vm.LaneHeight - 25) return false;
        var point = e.GetCurrentPoint(_overlay);
        foreach (var span in CrossfadesFor(track))
        {
            if (frame < span.Start || frame > span.End) continue;
            if (point.Properties.IsRightButtonPressed && frame < span.End)
            {
                var menu = new MenuFlyout();
                AddCrossfadeCommands(menu.Items, track, span, p);
                menu.ShowAt(_overlay, new FlyoutShowOptions { Position = p });
                return true;
            }
            if (!point.Properties.IsLeftButtonPressed || !span.Enabled || X(span.End) - X(span.Start) < 9) continue;
            float handle = Math.Clamp(X(span.FadeStart + span.Length), X(span.Start) + 4, X(span.End) - 4);
            if (Math.Abs(p.X - handle) > 7 || !_overlay.CapturePointer(e.Pointer)) continue;
            _crossfadeDrag = (track.Id, span, p.X);
            _crossfadeLength = span.Length;
            return true;
        }
        return false;
    }

    private void DragCrossfade(Point point)
    {
        if (_crossfadeDrag is not { } drag) return;
        _crossfadeLength = (long)Math.Clamp(drag.Span.Length + (point.X - drag.PressX) * _framesPerDip * 2, 1, drag.Span.Overlap);
        _lanes.Invalidate();
    }

    private void ReleaseCrossfade()
    {
        if (_crossfadeDrag is not { } drag) return;
        _crossfadeDrag = null;
        _overlay.ReleasePointerCaptures();
        if (_crossfadeLength != drag.Span.Length)
            _vm.SetCrossfade(drag.Track, drag.Span, true, drag.Span.Curve,
                _crossfadeLength == drag.Span.Overlap ? null : _crossfadeLength);
        InvalidateAll();
    }

    private void AddCrossfadeCommands(IList<MenuFlyoutItemBase> items, TrackViewModel track, CrossfadeSpan span, Point p)
    {
        void Item(string label, Action action)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => action();
            items.Add(item);
        }
        if (!span.Enabled)
        {
            Item("Activar fundido cruzado", () => _vm.SetCrossfade(track.Id, span, true, span.Curve, span.Settings?.Duration));
            return;
        }
        foreach (var (curve, label) in ClipShapes.Curves)
        {
            var item = new ToggleMenuFlyoutItem { Text = label, IsChecked = span.Curve == curve };
            item.Click += (_, _) => _vm.SetCrossfade(track.Id, span, true, curve, span.Settings?.Duration);
            items.Add(item);
        }
        items.Add(new MenuFlyoutSeparator());
        double rate = _vm.Project.SampleRate;
        Item("Escribir la duración…", () => ValueEditor.Show(_overlay, "Duración (ms)",
            span.Length * 1000 / rate, 1000 / rate, span.Overlap * 1000 / rate,
            ms => _vm.SetCrossfade(track.Id, span, true, span.Curve, Math.Max(1, (long)Math.Round(ms * rate / 1000))), p));
        if (span.Settings?.Duration is not null)
            Item("Usar todo el solape", () => _vm.SetCrossfade(track.Id, span, true, span.Curve, null));
        Item("Desactivar y sumar ambos clips", () => _vm.SetCrossfade(track.Id, span, false, span.Curve, span.Settings?.Duration));
    }
}
