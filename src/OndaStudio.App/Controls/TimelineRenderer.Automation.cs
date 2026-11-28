using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Microsoft.UI.Xaml;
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
    private sealed record AutomationTarget(string TrackId, string? ClipId, AutomationParameter Parameter);

    private static readonly Color AutomationColor = Color.FromArgb(255, 94, 234, 212);
    private AutomationTarget? _automation;
    private AutomationPoint[]? _automationPreview;
    private AutomationPoint[]? _automationOriginal;
    private int _automationNode = -1;
    private Point _automationPress;

    internal MenuFlyoutSubItem AutomationMenu(string label, Func<TrackViewModel?> track, Func<ClipView?>? clip = null)
    {
        var menu = new MenuFlyoutSubItem { Text = label };
        foreach (var parameter in Enum.GetValues<AutomationParameter>())
        {
            var item = new MenuFlyoutItem { Text = ParameterName(parameter) };
            item.Click += (_, _) =>
            {
                var targetClip = clip?.Invoke();
                if (track() is { } targetTrack && (clip is null || targetClip is { IsMidi: false }))
                    ShowAutomation(targetTrack, targetClip, parameter);
            };
            menu.Items.Add(item);
        }
        return menu;
    }

    internal void ShowAutomation(TrackViewModel track, ClipView? clip, AutomationParameter parameter)
    {
        if (!_vm.CanEdit || track.Locked) return;
        CancelDrag();
        _vm.ShowMultitrack();
        _automation = new(track.Id, clip?.Data.Id, parameter);
        _vm.ShowAutomationHint();
        _overlay.IsTabStop = true;
        _overlay.Focus(FocusState.Programmatic);
        _overlay.Invalidate();
    }

    internal bool CloseAutomation()
    {
        if (_automation is null) return false;
        _automation = null;
        CancelDrag();
        return true;
    }

    private static string ParameterName(AutomationParameter parameter) => parameter switch
    {
        AutomationParameter.Volume => "Volumen",
        AutomationParameter.Pan => "Paneo",
        _ => "Wet/Dry",
    };

    private readonly record struct AutomationLane(int Index, TrackViewModel Track, ClipData? Clip,
        AutomationParameter Parameter, AutomationPoint[] Points, double Min, double Max, double Default)
    {
        public long ToSource(long frame) => Clip is null ? frame : Clip.Offset + Math.Clamp(frame - Clip.Start, 0, Clip.Length - 1);
        public long First => Clip?.Start ?? 0;
        public long Last => Clip is null ? long.MaxValue : Clip.End - 1;
    }

    private AutomationLane? ActiveAutomation()
    {
        if (_automation is not { } target) return null;
        for (int i = 0; i < _vm.Tracks.Count; i++)
        {
            var track = _vm.Tracks[i];
            if (track.Id != target.TrackId) continue;
            var clip = target.ClipId is { } id ? track.Clips.FirstOrDefault(c => c.Data.Id == id)?.Data : null;
            if (target.ClipId is not null && clip is null) break;
            var parameter = target.Parameter;
            var automation = clip is null ? track.Data.Automation : clip.Automation;
            var (min, max) = AutomationData.Range(parameter, clip is not null);
            double initial = parameter switch
            {
                AutomationParameter.Volume when clip is null => track.VolumeDb,
                AutomationParameter.Pan when clip is null => track.Data.Pan,
                AutomationParameter.WetDry => 1,
                _ => 0,
            };
            return new(i, track, clip, parameter, automation?.Points(parameter) ?? [], min, max, initial);
        }
        return null;
    }

    private (float Top, float Bottom) CurveBounds(AutomationLane lane) =>
        ((float)(lane.Index * _vm.LaneHeight + 21), (float)((lane.Index + 1) * _vm.LaneHeight - 9));

    private static float AutomationY(AutomationLane lane, float top, float bottom, double value) =>
        (float)(bottom - (bottom - top) * ((value - lane.Min) / (lane.Max - lane.Min)));

    private Point AutomationPosition(AutomationLane lane, AutomationPoint point)
    {
        var (top, bottom) = CurveBounds(lane);
        double start = lane.Clip is { } clip ? clip.Start + ((double)point.Frame - clip.Offset) : point.Frame;
        return new Point(X(start), AutomationY(lane, top, bottom, point.Value));
    }

    private void DrawAutomation(CanvasDrawingSession ds)
    {
        if (ActiveAutomation() is not { } lane) return;
        long from = Math.Max(lane.First, FrameAt(0));
        long to = Math.Min(lane.Last, FrameAt(Width));
        if (to < from) return;
        var points = _automationPreview ?? lane.Points;
        var (top, bottom) = CurveBounds(lane);
        float x = Math.Max(0, X(from)), end = Math.Min((float)Width, X(to));
        if (end <= x) return;
        ds.FillRectangle(x, top - 20, end - x, bottom - top + 28, Color.FromArgb(179, 15, 23, 32));
        string label = lane.Clip is null ? "Pista" : "Clip";
        ds.DrawText($"{label} · {ParameterName(lane.Parameter)}", new Rect(x + 5, top - 19, Math.Max(1, end - x - 5), 16), AutomationColor, _clipFormat);
        double firstValue = points.Length == 0 ? lane.Default : AutomationData.ValueAt(points, lane.ToSource(from));
        float y = AutomationY(lane, top, bottom, firstValue);
        foreach (var point in points)
        {
            var screen = AutomationPosition(lane, point);
            if (screen.X < Math.Max(0, X(from)) || screen.X > end) continue;
            ds.DrawLine(x, y, (float)screen.X, (float)screen.Y, AutomationColor, 1.5f);
            x = (float)screen.X;
            y = (float)screen.Y;
            ds.FillCircle(x, y, 4.5f, AutomationColor);
            ds.DrawCircle(x, y, 4.5f, Colors.Black);
        }
        double lastValue = points.Length == 0 ? lane.Default : AutomationData.ValueAt(points, lane.ToSource(to));
        ds.DrawLine(x, y, end, AutomationY(lane, top, bottom, lastValue), AutomationColor, 1.5f);
    }

    private bool PressAutomation(AutomationLane lane, Point p, PointerRoutedEventArgs e)
    {
        long frame = FrameAt(p.X);
        if ((int)(p.Y / _vm.LaneHeight) != lane.Index || frame < lane.First || frame > lane.Last) return false;
        var point = e.GetCurrentPoint(_overlay);
        int node = Array.FindIndex(lane.Points, n =>
        {
            var screen = AutomationPosition(lane, n);
            return n.Frame >= lane.ToSource(lane.First) && n.Frame <= lane.ToSource(lane.Last)
                && Math.Abs(p.X - screen.X) <= 8 && Math.Abs(p.Y - screen.Y) <= 8;
        });
        if (point.Properties.IsRightButtonPressed)
        {
            ShowAutomationMenu(lane, node, p);
            return true;
        }
        if (!point.Properties.IsLeftButtonPressed || lane.Track.Locked || !_overlay.CapturePointer(e.Pointer)) return true;
        _automationPress = p;
        _automationOriginal = lane.Points;
        _automationNode = node;
        _automationPreview = node < 0 ? ProposedNodes(lane, p) : lane.Points;
        _overlay.Invalidate();
        return true;
    }

    private AutomationPoint[] ProposedNodes(AutomationLane lane, Point p)
    {
        var (top, bottom) = CurveBounds(lane);
        double value = lane.Min + (lane.Max - lane.Min) * Math.Clamp((bottom - p.Y) / (bottom - top), 0, 1);
        long frame = lane.ToSource(Math.Clamp(FrameAt(p.X), lane.First, lane.Last));
        if (_automationNode < 0)
            return lane.Points.Where(n => n.Frame != frame).Append(new(frame, value)).OrderBy(n => n.Frame).ToArray();
        int node = _automationNode;
        if (node > 0) frame = Math.Max(frame, lane.Points[node - 1].Frame + 1);
        if (node + 1 < lane.Points.Length) frame = Math.Min(frame, lane.Points[node + 1].Frame - 1);
        var points = (AutomationPoint[])lane.Points.Clone();
        points[node] = new(frame, value);
        return points;
    }

    private void MoveAutomation(Point p)
    {
        if (ActiveAutomation() is not { } lane || lane.Track.Locked || !ReferenceEquals(lane.Points, _automationOriginal))
        {
            CancelDrag();
            return;
        }
        if (_automationNode >= 0 && ReferenceEquals(_automationPreview, lane.Points)
            && Math.Abs(p.X - _automationPress.X) < 2 && Math.Abs(p.Y - _automationPress.Y) < 2) return;
        _automationPreview = ProposedNodes(lane, p);
        _overlay.Invalidate();
    }

    private void ReleaseAutomation()
    {
        var points = _automationPreview;
        var original = _automationOriginal;
        _automationPreview = null;
        _automationOriginal = null;
        _automationNode = -1;
        _overlay.ReleasePointerCaptures();
        if (points is not null && ActiveAutomation() is { } lane && ReferenceEquals(original, lane.Points) && !ReferenceEquals(points, original))
            _vm.SetAutomation(lane.Track.Id, lane.Clip?.Id, lane.Parameter, points);
        _overlay.Invalidate();
    }

    private void ShowAutomationMenu(AutomationLane lane, int node, Point p)
    {
        var menu = new MenuFlyout();
        void Item(string label, Action action)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        void Set(IEnumerable<AutomationPoint> points) => _vm.SetAutomation(lane.Track.Id, lane.Clip?.Id, lane.Parameter, points);
        if (!lane.Track.Locked && node >= 0)
        {
            double scale = lane.Parameter == AutomationParameter.Volume ? 1 : 100;
            string unit = scale == 1 ? "dB" : "%";
            var point = lane.Points[node];
            Item("Editar valor…", () => ValueEditor.Show(_overlay, $"{ParameterName(lane.Parameter)} ({unit})", point.Value * scale,
                lane.Min * scale, lane.Max * scale, value => Set(lane.Points.Select((n, i) => i == node ? n with { Value = value / scale } : n)), p));
            Item("Eliminar nodo", () => Set(lane.Points.Where((_, i) => i != node)));
        }
        if (!lane.Track.Locked && lane.Points.Length > 0) Item("Quitar envolvente", () => Set([]));
        Item("Salir de automatización (Esc)", () => CloseAutomation());
        menu.ShowAt(_overlay, new FlyoutShowOptions { Position = p });
    }
}
