using System.Text.Json;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OndaStudio.Audio.Files;
using OndaStudio.Core.Project;
using Windows.Foundation;
using Windows.Graphics.DirectX;

namespace OndaStudio.App.Controls;

public sealed partial class WaveEditorView
{
    private enum WaveDisplay { Wave, Spectrogram, Split }
    private const int SpectrogramWidth = 480, SpectrogramHeight = 180;
    private WaveDisplay Display => (WaveDisplay)Math.Max(0, DisplayModeBox.SelectedIndex);
    private WaveAnalysis? _analysis;
    private (string Path, int Channels, int Rate, string Clips)? _analysisKey;
    private (WaveAnalysis Source, long From, long To)? _spectrogramKey;
    private CancellationTokenSource? _spectrogramJob;
    private (byte[] Pixels, long From, long To)? _spectrogramPending;
    private CanvasBitmap? _spectrogramBitmap;
    private long _spectrogramFrom, _spectrogramTo;
    private bool _spectrogramFailed;
    private SpectrumWindow? _spectrumWindow;

    private float WaveHeight(float viewHeight) => Display switch
    {
        WaveDisplay.Spectrogram => 0,
        WaveDisplay.Split => viewHeight * 0.52f,
        _ => viewHeight,
    };

    internal void SetWaveDisplay(int mode) => DisplayModeBox.SelectedIndex = mode;
    internal bool HasSpectrogram => _spectrogramBitmap is not null;

    private void DisplayMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        if (Display == WaveDisplay.Wave) ClearSpectrogram();
        RefreshAnalysis();
        InvalidateAll();
    }

    private void RefreshAnalysis()
    {
        if (Display == WaveDisplay.Wave && _spectrumWindow is null) return;
        if (_vm is not { IsEditorView: true, ProjectPath: { } path } || _pieces.Count == 0 || _vm.EditorClip is not { } clip
            || _vm.TrackOf(clip) is not { } track) return;
        string savedClips = JsonSerializer.Serialize(_pieces.Select(p => p.Data));
        var sourceKey = (Path: path, Channels: track.Channels, Rate: Rate, Clips: savedClips);
        if (_analysisKey != sourceKey)
        {
            _analysisKey = sourceKey;
            _analysis = new WaveAnalysis(path, JsonSerializer.Deserialize<ClipData[]>(savedClips)!, track.Channels, Rate);
        }
        UpdateSpectrumPosition();
        if (Display == WaveDisplay.Wave || _analysis is null) return;
        long from = Math.Clamp((long)Math.Floor(_viewStart), RegionStart, RegionEnd - 1);
        long to = Math.Clamp((long)Math.Ceiling(_viewStart + WaveWidth * _framesPerDip), from + 1, RegionEnd);
        var key = (Source: _analysis, From: from, To: to);
        if (_spectrogramKey == key) return;
        _spectrogramKey = key;
        _spectrogramJob?.Cancel();
        _spectrogramPending = null;
        _spectrogramFailed = false;
        _ = BuildSpectrogramAsync(key.Source, from, to);
    }

    private async Task BuildSpectrogramAsync(WaveAnalysis source, long from, long to)
    {
        var job = new CancellationTokenSource();
        _spectrogramJob = job;
        try
        {
            await Task.Delay(85, job.Token);
            var bytes = await Task.Run(() => source.Spectrogram(from, to, SpectrogramWidth, SpectrogramHeight, job.Token), job.Token);
            if (job.IsCancellationRequested) return;
            _spectrogramPending = (bytes, from, to);
            Wave.Invalidate();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (job.IsCancellationRequested) return;
            Services.Log.Write($"No se pudo calcular el espectrograma: {ex.Message}");
            _spectrogramFailed = true;
            Wave.Invalidate();
        }
        finally
        {
            if (ReferenceEquals(_spectrogramJob, job)) _spectrogramJob = null;
            job.Dispose();
        }
    }

    private void DrawSpectrogram(CanvasControl sender, CanvasDrawingSession ds, float width, float top, float height)
    {
        if (height <= 0 || Display == WaveDisplay.Wave) return;
        if (_spectrogramPending is { } pending)
        {
            _spectrogramBitmap?.Dispose();
            _spectrogramBitmap = CanvasBitmap.CreateFromBytes(sender, pending.Pixels, SpectrogramWidth, SpectrogramHeight,
                DirectXPixelFormat.B8G8R8A8UIntNormalized);
            (_spectrogramFrom, _spectrogramTo) = (pending.From, pending.To);
            _spectrogramPending = null;
        }
        if (_spectrogramBitmap is { } bitmap)
        {
            float start = X(_spectrogramFrom);
            ds.DrawImage(bitmap, new Rect(start, top, Math.Max(1, X(_spectrogramTo) - start), height), bitmap.Bounds);
        }
        else
        {
            ds.DrawText(_spectrogramFailed ? "Espectrograma no disponible" : "Calculando espectrograma…", 12, top + 10, RulerText, _rulerFormat);
            return;
        }
        ds.DrawLine(0, top, width, top, RulerTick);
        double nyquist = Rate / 2.0;
        foreach (double frequency in new[] { 100d, 1000d, 10000d })
        {
            if (frequency >= nyquist) continue;
            float y = top + (float)(height * Math.Log(nyquist / frequency) / Math.Log(nyquist / WaveAnalysis.MinimumFrequency));
            ds.DrawLine(0, y, width, y, MidLine);
            string label = frequency < 1000 ? $"{frequency:0} Hz" : $"{frequency / 1000:0} kHz";
            ds.DrawText(label, 6, Math.Clamp(y - 15, top, Math.Max(top, top + height - 15)), RulerText, _rulerFormat);
        }
    }

    internal SpectrumWindow? OpenSpectrum()
    {
        if (_vm?.IsEditorView != true || _pieces.Count == 0) return null;
        if (_spectrumWindow is null)
        {
            var spectrum = new SpectrumWindow();
            _spectrumWindow = spectrum;
            spectrum.Closed += (_, _) => _spectrumWindow = null;
            RefreshAnalysis();
        }
        _spectrumWindow.Activate();
        return _spectrumWindow;
    }

    private void Spectrum_Click(object sender, RoutedEventArgs e) => OpenSpectrum();

    private void UpdateSpectrumPosition()
    {
        if (_spectrumWindow is null || _vm is null || _analysis is null || _pieces.Count == 0) return;
        long frame = Math.Clamp(_vm.PlayheadFrame ?? _vm.CursorFrame, RegionStart, RegionEnd - 1);
        _spectrumWindow.Update(_analysis, frame);
    }

    private void ClearSpectrogram()
    {
        _spectrogramJob?.Cancel();
        _spectrogramKey = null;
        _spectrogramPending = null;
        _spectrogramBitmap?.Dispose();
        _spectrogramBitmap = null;
    }

    internal void CloseAnalysis()
    {
        ClearSpectrogram();
        _analysisKey = null;
        _analysis = null;
        _spectrumWindow?.Close();
    }
}
