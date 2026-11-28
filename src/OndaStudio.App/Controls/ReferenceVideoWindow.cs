using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using OndaStudio.App.ViewModels;
using OndaStudio.Core;
using OndaStudio.Core.Project;
using Windows.Graphics;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.UI;
using WinRT.Interop;

namespace OndaStudio.App.Controls;

internal sealed class ReferenceVideoWindow : Window
{
    private readonly MediaPlayerElement _screen = new() { AreTransportControlsEnabled = false, Stretch = Stretch.Uniform };
    private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _position = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _notice = new()
    {
        TextWrapping = TextWrapping.Wrap, MaxWidth = 360, Margin = new Thickness(20), TextAlignment = TextAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
    };
    private readonly Border _cover = new() { Background = new SolidColorBrush(Color.FromArgb(255, 12, 15, 23)) };
    private readonly DispatcherQueueTimer _timer;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private string? _file;
    private int _generation;
    private bool _closed, _running, _refreshStill;
    private TimeSpan? _lastTarget;
    private long _lastTick, _lastSeek;

    public ReferenceVideoWindow(MainViewModel vm)
    {
        Title = "Video de referencia · Onda Studio";
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = Math.Max(1, MainWindow.GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0);
        int width = Math.Min(display.Width, (int)(680 * scale)), height = Math.Min(display.Height, (int)(460 * scale));
        AppWindow.MoveAndResize(new RectInt32(display.X + (display.Width - width) * 3 / 4,
            display.Y + (display.Height - height) / 4, width, height));
        if (AppWindow.Presenter is OverlappedPresenter sizing)
        {
            sizing.PreferredMinimumWidth = Math.Min(display.Width, (int)(360 * scale));
            sizing.PreferredMinimumHeight = Math.Min(display.Height, (int)(245 * scale));
        }

        var root = new Grid { RequestedTheme = ElementTheme.Dark };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new());
        var toolbar = new Grid { Padding = new Thickness(12, 6, 12, 6), ColumnSpacing = 10 };
        toolbar.ColumnDefinitions.Add(new());
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        toolbar.Children.Add(_name);
        Grid.SetColumn(_position, 1);
        toolbar.Children.Add(_position);
        var pin = new ToggleButton { Content = "Mantener encima", FontSize = 12 };
        pin.Click += (_, _) => { if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsAlwaysOnTop = pin.IsChecked == true; };
        Grid.SetColumn(pin, 2);
        toolbar.Children.Add(pin);
        root.Children.Add(toolbar);
        var preview = new Grid { Background = _cover.Background };
        preview.Children.Add(_screen);
        _cover.Child = _notice;
        preview.Children.Add(_cover);
        Grid.SetRow(preview, 1);
        root.Children.Add(preview);
        Content = root;
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(30);
        _timer.Tick += (_, _) =>
        {
            if (vm.Project.Video is not { } video) return;
            bool playing = vm.Engine.IsPlaying;
            long frame = playing ? vm.Engine.AudiblePosition : vm.CursorFrame;
            Follow(video, frame, vm.Project.SampleRate, playing);
        };
        _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            _closed = true;
            _generation++;
            DisposePlayer();
        };
    }

    internal bool IsReady { get; private set; }
    internal int RefreshedStills { get; private set; }
    internal TimeSpan PlayerPosition => _player?.PlaybackSession.Position ?? TimeSpan.Zero;
    internal bool PlayerRunning => _running;

    internal async void SetSource(string projectPath, ReferenceVideo video)
    {
        _name.Text = video.Name;
        string path = ProjectStore.Resolve(projectPath, video.File);
        if (string.Equals(_file, path, StringComparison.OrdinalIgnoreCase)) return;
        _file = path;
        int generation = ++_generation;
        IsReady = false;
        RefreshedStills = 0;
        _lastTarget = null;
        ShowCover("Abriendo video…");
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            if (_closed || generation != _generation) return;
            var player = new MediaPlayer { AutoPlay = false, IsMuted = true };
            player.CommandManager.IsEnabled = false;
            _screen.SetMediaPlayer(player);
            DisposePlayer();
            _player = player;
            player.MediaOpened += (sender, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (_closed || sender != _player || generation != _generation) return;
                IsReady = true;
                _lastTarget = null;
            });
            player.MediaFailed += (sender, error) =>
            {
                string detail = error.ErrorMessage;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_closed || sender != _player || generation != _generation) return;
                    IsReady = false;
                    ShowCover("Windows no pudo reproducir el video de referencia.");
                    Services.Log.Write($"No se pudo mostrar el video «{video.Name}»: {detail}");
                });
            };
            player.MediaEnded += (sender, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (_closed || sender != _player || generation != _generation) return;
                _running = false;
                _lastTarget = null;
            });
            player.PlaybackSession.SeekCompleted += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (_closed || player != _player || generation != _generation || !_refreshStill || _running) return;
                _refreshStill = false;
                // En pausa, decodificar un cuadro también actualiza la imagen del visor.
                player.StepForwardOneFrame();
                RefreshedStills++;
            });
            _source = MediaSource.CreateFromStorageFile(file);
            player.Source = _source;
        }
        catch (Exception ex)
        {
            if (_closed || generation != _generation) return;
            DisposePlayer();
            ShowCover("No se pudo abrir la copia de video. Puedes volver a importar el original.");
            Services.Log.Write($"No se pudo abrir «{path}»: {ex.Message}");
        }
    }

    private void Follow(ReferenceVideo video, long frame, int rate, bool play)
    {
        if (!IsReady || _player is not { } player) return;
        if (video.OffsetAt(frame, rate) is not { } target)
        {
            if (_running) player.Pause();
            _running = false;
            _refreshStill = false;
            _lastTarget = null;
            _position.Text = "";
            ShowCover("El cursor está fuera del video de referencia.");
            return;
        }
        _cover.Visibility = Visibility.Collapsed;
        string text = TimeFormat.Ruler(target.TotalSeconds, 1);
        if (_position.Text != text) _position.Text = text;
        long now = Environment.TickCount64;
        var session = player.PlaybackSession;
        double jump = _lastTarget is { } last ? (target - last).TotalSeconds : double.MaxValue;
        bool transportJump = jump < -0.05 || jump > Math.Max(0.15, (now - _lastTick) / 1000.0 + 0.10);
        bool drift = play && now - _lastSeek >= 300 && Math.Abs((session.Position - target).TotalSeconds) > 0.14;
        bool scrub = !play && Math.Abs(jump) >= 1d / 60;
        if (_running != play || transportJump || drift || scrub)
        {
            if (!play && _running) player.Pause();
            var duration = session.NaturalDuration;
            if (duration > TimeSpan.Zero && target >= duration) target = duration - TimeSpan.FromTicks(1);
            _refreshStill = !play;
            session.Position = target;
            _lastSeek = now;
        }
        if (play && !_running) player.Play();
        _running = play;
        // En reposo la referencia del scrub es el último seek, incluso si llegó por pasos menores a medio cuadro.
        if (play || _lastSeek == now) _lastTarget = target;
        _lastTick = now;
    }

    private void ShowCover(string text)
    {
        if (_notice.Text != text) _notice.Text = text;
        _cover.Visibility = Visibility.Visible;
    }

    private void DisposePlayer()
    {
        _player?.Dispose();
        _source?.Dispose();
        _player = null;
        _source = null;
        _running = false;
        _refreshStill = false;
    }
}
