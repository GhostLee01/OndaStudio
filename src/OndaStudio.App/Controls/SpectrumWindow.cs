using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OndaStudio.Audio.Files;
using Windows.Graphics;
using Windows.UI;

namespace OndaStudio.App.Controls;

internal sealed class SpectrumWindow : Window
{
    private static readonly int[] Sizes = [1024, 2048, 4096, 8192];
    private static readonly Color GridColor = Color.FromArgb(255, 41, 51, 67);
    private static readonly Color LabelColor = Color.FromArgb(255, 156, 170, 192);
    private static readonly Color CurveColor = Color.FromArgb(255, 94, 234, 212);
    private readonly CanvasControl _canvas = new() { ClearColor = Color.FromArgb(255, 14, 17, 23) };
    private readonly CanvasTextFormat _labels = new() { FontSize = 11 };
    private readonly ComboBox _size = new() { ItemsSource = Sizes, SelectedIndex = 2 };
    private readonly TextBlock _readout = new() { VerticalAlignment = VerticalAlignment.Center, Text = "Calculando…" };
    private readonly DispatcherQueueTimer _timer;
    private readonly CancellationTokenSource _close = new();
    private WaveAnalysis? _source, _latestSource;
    private long _requestedFrame, _latestFrame;
    private int _latestSize;
    private bool _reading;
    private float[]? _spectrum;

    public SpectrumWindow()
    {
        Title = "Analizador FFT · Onda Studio";
        AppWindow.Resize(new SizeInt32(760, 450));
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsAlwaysOnTop = true;
        var root = new Grid { RequestedTheme = ElementTheme.Dark };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(12, 7, 12, 7) };
        toolbar.Children.Add(new TextBlock { Text = "Tamaño FFT", VerticalAlignment = VerticalAlignment.Center });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_size, "Tamaño FFT");
        toolbar.Children.Add(_size);
        toolbar.Children.Add(_readout);
        root.Children.Add(toolbar);
        Grid.SetRow(_canvas, 1);
        root.Children.Add(_canvas);
        Content = root;
        _canvas.Draw += DrawSpectrum;
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(110);
        _timer.Tick += (_, _) => ReadSpectrum();
        _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            _close.Cancel();
            if (!_reading) _close.Dispose();
            _canvas.RemoveFromVisualTree();
            _labels.Dispose();
        };
    }

    internal bool HasSpectrum => _spectrum is not null;

    internal void Update(WaveAnalysis source, long frame)
    {
        if (!ReferenceEquals(_source, source)) _spectrum = null;
        _source = source;
        _requestedFrame = frame;
    }

    private async void ReadSpectrum()
    {
        if (_reading || _source is not { } source || _size.SelectedItem is not int size) return;
        long frame = _requestedFrame;
        if (ReferenceEquals(source, _latestSource) && size == _latestSize && frame == _latestFrame) return;
        (_latestSource, _latestSize, _latestFrame) = (source, size, frame);
        _reading = true;
        try
        {
            var result = await Task.Run(() => source.Spectrum(frame, size, _close.Token), _close.Token);
            if (_close.IsCancellationRequested || !ReferenceEquals(source, _source) || _size.SelectedItem as int? != size) return;
            _spectrum = result;
            int peak = 1;
            for (int bin = 2; bin < result.Length; bin++)
                if (result[bin] > result[peak]) peak = bin;
            _readout.Text = result[peak] <= -119 ? $"Muestra {frame:N0} · silencio"
                : $"Muestra {frame:N0} · {peak * (double)source.Rate / size:N0} Hz · {result[peak]:0.0} dBFS";
            _canvas.Invalidate();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_close.IsCancellationRequested) return;
            Services.Log.Write($"No se pudo calcular la FFT: {ex.Message}");
            _readout.Text = "FFT no disponible";
        }
        finally
        {
            _reading = false;
            if (_close.IsCancellationRequested) _close.Dispose();
        }
    }

    private void DrawSpectrum(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_latestSource is not { } source || sender.ActualWidth < 90 || sender.ActualHeight < 55) return;
        var ds = args.DrawingSession;
        const float left = 55, top = 12;
        float right = (float)sender.ActualWidth - 18, bottom = (float)sender.ActualHeight - 23;
        double nyquist = source.Rate / 2.0, minFrequency = WaveAnalysis.MinimumFrequency;
        float X(double frequency) => left + (right - left) * (float)(Math.Log(frequency / minFrequency) / Math.Log(nyquist / minFrequency));
        float Y(float db) => top + (bottom - top) * Math.Clamp(-db / 120, 0, 1);
        for (int db = 0; db >= -120; db -= 20)
        {
            float y = Y(db);
            ds.DrawLine(left, y, right, y, GridColor);
            ds.DrawText($"{db}", 10, y - 6, LabelColor, _labels);
        }
        ds.DrawText("dBFS", 8, top + 8, LabelColor, _labels);
        foreach (double frequency in new[] { 50d, 100d, 200d, 500d, 1000d, 2000d, 5000d, 10000d, 20000d })
        {
            if (frequency >= nyquist) continue;
            float x = X(frequency);
            ds.DrawLine(x, top, x, bottom, GridColor);
            string label = frequency < 1000 ? $"{frequency:0}" : $"{frequency / 1000:0}k";
            ds.DrawText(label, x - 8, bottom + 3, LabelColor, _labels);
        }
        ds.DrawText("Hz", 10, bottom + 3, LabelColor, _labels);
        if (_spectrum is not { } spectrum) return;
        int transformSize = (spectrum.Length - 1) * 2;
        float? previousX = null;
        float previousY = bottom;
        for (int bin = 1; bin < spectrum.Length; bin++)
        {
            double frequency = bin * (double)source.Rate / transformSize;
            if (frequency < minFrequency) continue;
            float x = X(frequency), y = Y(spectrum[bin]);
            if (previousX is { } px) ds.DrawLine(px, previousY, x, y, CurveColor, 1.5f);
            previousX = x;
            previousY = y;
        }
    }
}
