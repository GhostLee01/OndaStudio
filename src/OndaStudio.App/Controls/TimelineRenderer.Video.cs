using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace OndaStudio.App.Controls;

internal sealed partial class TimelineRenderer
{
    private CanvasControl? _videoLane;
    private (double X, long Frame, long Start)? _videoDrag;
    private long _videoStart;

    public void AttachVideoLane(CanvasControl lane, Action open)
    {
        _videoLane = lane;
        lane.Draw += DrawVideo;
        lane.PointerWheelChanged += OnWheel;
        lane.PointerPressed += (_, e) =>
        {
            var pointer = e.GetCurrentPoint(lane);
            if (!pointer.Properties.IsLeftButtonPressed || _vm.Project.Video is not { } video) return;
            long frame = FrameAt(pointer.Position.X);
            if (_vm.CanEdit && frame >= video.Start && frame < video.End(Rate) && lane.CapturePointer(e.Pointer))
            {
                _videoDrag = (pointer.Position.X, frame, video.Start);
                _videoStart = video.Start;
            }
            else _vm.Seek(frame);
            e.Handled = true;
        };
        lane.PointerMoved += (_, e) =>
        {
            if (_videoDrag is not { } drag) return;
            double x = e.GetCurrentPoint(lane).Position.X;
            if (Math.Abs(x - drag.X) < 4 && _videoStart == drag.Start) return;
            _videoStart = _vm.SnapFrame(Math.Max(0, drag.Start + (FrameAt(x) - drag.Frame)),
                (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0);
            lane.Invalidate();
        };
        lane.PointerReleased += (_, e) =>
        {
            if (_videoDrag is not { } drag) return;
            _videoDrag = null;
            lane.ReleasePointerCapture(e.Pointer);
            if (_videoStart != drag.Start) _vm.MoveReferenceVideo(_videoStart);
            else _vm.Seek(drag.Frame);
            lane.Invalidate();
        };
        lane.PointerCaptureLost += (_, _) => { _videoDrag = null; lane.Invalidate(); };
        lane.DoubleTapped += (_, _) => open();
        lane.RightTapped += (_, e) =>
        {
            var menu = new MenuFlyout();
            var show = new MenuFlyoutItem { Text = "Abrir visor de video" };
            show.Click += (_, _) => open();
            menu.Items.Add(show);
            var move = new MenuFlyoutItem { Text = "Mover el inicio al cursor", IsEnabled = _vm.CanEdit };
            move.Click += (_, _) => _vm.MoveReferenceVideo(_vm.CursorFrame);
            menu.Items.Add(move);
            var remove = new MenuFlyoutItem { Text = "Quitar video de referencia", IsEnabled = _vm.CanEdit };
            remove.Click += (_, _) => _vm.RemoveReferenceVideo();
            menu.Items.Add(remove);
            menu.ShowAt(lane, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(lane) });
        };
    }

    public long? VideoDropFrame(Point point) => _videoLane is { } lane && _vm.HasReferenceVideo
        && point.X >= 0 && point.X < lane.ActualWidth && point.Y >= 0 && point.Y < lane.ActualHeight ? _vm.SnapFrame(FrameAt(point.X)) : null;

    private void DrawVideo(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_vm.Project.Video is not { } video) return;
        var drawing = args.DrawingSession;
        float width = (float)sender.ActualWidth, height = (float)sender.ActualHeight;
        long start = _videoDrag is null ? video.Start : _videoStart;
        long end = start + Math.Min(long.MaxValue - start, video.Length(Rate));
        float first = Math.Max(0, X(start)), last = Math.Min(width, X(end));
        if (last > first)
        {
            drawing.FillRoundedRectangle(first, 3, last - first, height - 6, 5, 5, Color.FromArgb(255, 50, 35, 78));
            drawing.DrawRoundedRectangle(first + 0.5f, 3.5f, Math.Max(1, last - first - 1), height - 7, 5, 5,
                Color.FromArgb(255, 144, 113, 198));
            if (last - first > 24)
                drawing.DrawText(video.Name, new Rect(first + 7, 9, last - first - 14, height - 12),
                    Color.FromArgb(255, 226, 212, 251), _clipFormat);
        }
        float cursor = X(_vm.PlayheadFrame ?? _vm.CursorFrame);
        if (cursor >= 0 && cursor <= width)
            drawing.DrawLine(cursor, 0, cursor, height, Color.FromArgb(255, 125, 211, 252));
    }
}
