using Microsoft.UI.Xaml;
using Windows.System;

namespace OndaStudio.App.Controls;

public sealed partial class WaveEditorView
{
    private long? _keyboardAnchor;

    internal bool HandleKey(VirtualKey key, bool ctrl, bool shift, bool alt)
    {
        if (_vm is null) return false;
        if (ctrl && shift && key == VirtualKey.V)
        {
            _ = _vm.MixPasteWaveAsync();
            return true;
        }
        if (key is VirtualKey.Up or VirtualKey.Down) return true;
        if (key is not (VirtualKey.Left or VirtualKey.Right) || alt) return false;
        if (!_vm.CanEdit || _pieces.Count == 0) return true;

        int direction = key == VirtualKey.Right ? 1 : -1;
        long current = Math.Clamp(_vm.CursorFrame, RegionStart, RegionEnd);
        var selection = Selection();
        if (shift)
        {
            if (_keyboardAnchor is null)
            {
                if (selection is { } range)
                {
                    _keyboardAnchor = direction > 0 ? range.From : range.To;
                    current = direction > 0 ? range.To : range.From;
                }
                else _keyboardAnchor = current;
            }
            long next = NextFrame(current);
            _vm.Seek(next);
            _vm.SetSelection(_keyboardAnchor.Value, next);
            RevealFrame(next);
        }
        else
        {
            _keyboardAnchor = null;
            long next = selection is { } range ? (direction > 0 ? range.To : range.From) : NextFrame(current);
            _vm.SetSelection(next, next);
            _vm.Seek(next);
            RevealFrame(next);
        }
        return true;

        long NextFrame(long frame) => direction > 0 ? (frame < RegionEnd ? frame + 1 : frame) : (frame > RegionStart ? frame - 1 : frame);
    }

    internal void ZoomToSamples()
    {
        if (_vm is null || _pieces.Count == 0) return;
        long frame = Math.Clamp(Selection()?.From ?? _vm.CursorFrame, RegionStart, RegionEnd);
        _framesPerDip = MinFramesPerDip;
        _viewStart = frame - WaveWidth * _framesPerDip / 2;
        ViewChanged();
    }

    private void RevealFrame(long frame)
    {
        double width = WaveWidth * _framesPerDip;
        if (frame >= _viewStart && frame <= _viewStart + width) return;
        _viewStart = frame - width / 2;
        ViewChanged();
    }

    private void UpdateEditButtons()
    {
        if (_vm is null) return;
        bool hasRange = _vm.CanEdit && Selection() is not null;
        bool editable = _vm.EditorClip is { } clip && !_vm.IsLocked(clip);
        CopyButton.IsEnabled = hasRange;
        CutButton.IsEnabled = SilenceButton.IsEnabled = hasRange && editable;
        PasteButton.IsEnabled = MixButton.IsEnabled = editable && _vm.CanPaste;
    }

    private void CutSelection_Click(object sender, RoutedEventArgs e) => _vm?.CutClip();
    private void CopySelection_Click(object sender, RoutedEventArgs e) => _vm?.CopyClip();
    private void PasteSelection_Click(object sender, RoutedEventArgs e) => _vm?.PasteClip();
    private async void MixSelection_Click(object sender, RoutedEventArgs e) { if (_vm is not null) await _vm.MixPasteWaveAsync(); }
    private void SilenceSelection_Click(object sender, RoutedEventArgs e) => _vm?.SilenceWaveSelection();
    private void SampleZoom_Click(object sender, RoutedEventArgs e) { ZoomToSamples(); FocusWave(); }
}
