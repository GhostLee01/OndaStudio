using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OndaStudio.App.ViewModels;
using OndaStudio.Core.Audio;
using Windows.Graphics;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using WinRT.Interop;

namespace OndaStudio.App.Controls;

internal sealed partial class RackWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly string? _path;
    private readonly string _trackId;
    private readonly RackSelection? _selection;
    private readonly RackDefinition[] _available;
    private readonly ComboBox _addBox = new() { PlaceholderText = "Agregar efecto", MinWidth = 168 };
    private readonly ComboBox _viewBox = new() { ItemsSource = new[] { "Vista gráfica", "Vista numérica rápida" }, SelectedIndex = 0 };
    private readonly ListView _chain = new() { SelectionMode = ListViewSelectionMode.Single };
    private readonly Button _up = new() { Content = "↑" }, _down = new() { Content = "↓" }, _remove = new() { Content = "Quitar" };
    private readonly ToggleSwitch _bypass = new() { OffContent = "Rack activo", OnContent = "Rack en bypass", MinWidth = 0 };
    private readonly ToggleSwitch _slotBypass = new() { OffContent = "Efecto activo", OnContent = "Efecto en bypass", MinWidth = 0 };
    private readonly Button _listen = new() { Content = "Preescuchar en bucle" };
    private readonly Button _apply = new() { Content = "Aplicar a la selección" };
    private readonly Button _learn = new() { Content = "Capturar perfil de la selección" };
    private readonly Button _save = new() { Content = "Guardar en Favoritos" };
    private readonly TextBox _name = new() { PlaceholderText = "Nombre de la cadena", MaxLength = 64, Width = 176 };
    private readonly TextBlock _heading = new() { FontSize = 17, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.82, FontSize = 12 };
    private readonly TextBlock _reduction = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ProgressBar _input = new() { Minimum = -60, Maximum = 6, Value = -60, Width = 82 };
    private readonly ProgressBar _output = new() { Minimum = -60, Maximum = 6, Value = -60, Width = 82 };
    private readonly CanvasControl _graph = new() { Height = 235 };
    private readonly Grid _parameters = new() { ColumnSpacing = 10, RowSpacing = 7 };
    private readonly List<NumberBox> _numbers = [];
    private readonly DispatcherQueueTimer _timer;
    private readonly CancellationTokenSource _closed = new();
    private EffectRack _rack;
    private RackProcessor? _meter;
    private bool _refreshing, _listening, _floatingPreview, _preparing, _processing;
    private int _index = -1;
    private long _previewAfter;
    private CancellationTokenSource? _previewRequest;
    private MediaPlayer? _player;
    private string? _previewFile;

    public RackWindow(MainViewModel vm, TrackViewModel track, RackSelection? selection)
    {
        _vm = vm;
        _path = vm.ProjectPath;
        _trackId = track.Id;
        _selection = selection;
        _rack = selection is null ? track.Data.Rack ?? EffectRack.Empty : EffectRack.Empty;
        _available = RackCatalog.All.Where(d => selection is null ? !d.SelectionOnly : d.Kind != RackKind.Vst3).ToArray();
        Title = selection is null ? "Rack de efectos · " + track.Name : "Rack de efectos · Selección";
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double dpi = Math.Max(1, MainWindow.GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Math.Min(area.Width, (int)(540 * dpi));
            presenter.PreferredMinimumHeight = Math.Min(area.Height, (int)(410 * dpi));
        }
        int width = Math.Min(area.Width, (int)(870 * dpi)), height = Math.Min(area.Height, (int)(665 * dpi));
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        _addBox.ItemsSource = _available.Select(e => e.Name).ToArray();
        _apply.Visibility = selection is null ? Visibility.Collapsed : Visibility.Visible;
        Content = BuildContent(track);
        AttachEvents();
        RefreshChain(_rack.Effects.Length == 0 ? -1 : 0);
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(75);
        _timer.Tick += (_, _) => RefreshLive();
        _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            StopListening();
            CaptureMeter(null);
            _closed.Cancel();
            _closed.Dispose();
            _graph.RemoveFromVisualTree();
            _graphText.Dispose();
        };
    }

    private Grid BuildContent(TrackViewModel track)
    {
        var root = new Grid { Margin = new Thickness(18, 14, 18, 14), RowSpacing = 10, RequestedTheme = ElementTheme.Dark };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new());
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var toolbar = Row(_bypass, _viewBox, _listen);
        root.Children.Add(toolbar);

        var layout = new Grid { ColumnSpacing = 15 };
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(195) });
        layout.ColumnDefinitions.Add(new());
        Grid.SetRow(layout, 1);
        root.Children.Add(layout);
        var chain = new Grid { RowSpacing = 7 };
        chain.RowDefinitions.Add(new() { Height = GridLength.Auto });
        chain.RowDefinitions.Add(new());
        chain.RowDefinitions.Add(new() { Height = GridLength.Auto });
        chain.Children.Add(_addBox);
        Grid.SetRow(_chain, 1);
        chain.Children.Add(_chain);
        var actions = Row(_up, _down, _remove);
        Grid.SetRow(actions, 2);
        chain.Children.Add(actions);
        layout.Children.Add(chain);
        var details = new StackPanel { Spacing = 8 };
        details.Children.Add(_heading);
        details.Children.Add(_graph);
        details.Children.Add(_slotBypass);
        details.Children.Add(_parameters);
        details.Children.Add(_learn);
        InitializeVstPanel();
        details.Children.Add(_vstPanel);
        var scroll = new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 6, 0) };
        Grid.SetColumn(scroll, 1);
        layout.Children.Add(scroll);

        var footer = new StackPanel { Spacing = 8 };
        footer.Children.Add(Row(Label("Entrada"), _input, Label("Salida"), _output, _reduction));
        var saveRow = Row(_name, _save);
        var commitRow = Row(saveRow, _apply);
        footer.Children.Add(commitRow);
        _status.Text = _selection is { } range
            ? $"{track.Name} · {(range.To - range.From) / (double)_vm.Project.SampleRate:0.###} s seleccionados"
            : track.Name;
        footer.Children.Add(_status);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        root.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 585;
            layout.ColumnDefinitions[0].Width = new GridLength(compact ? 155 : 195);
            _addBox.MinWidth = compact ? 128 : 168;
            toolbar.Spacing = compact ? 4 : 8;
            commitRow.Orientation = compact && _selection is not null ? Orientation.Vertical : Orientation.Horizontal;
            _graph.Height = e.NewSize.Height < 485 ? 170 : 235;
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_up, "Subir efecto");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_down, "Bajar efecto");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_input, "Nivel de entrada del rack");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_output, "Nivel de salida del rack");
        return root;
    }

    private static StackPanel Row(params UIElement[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var control in controls) row.Children.Add(control);
        return row;
    }

    private static TextBlock Label(string label) => new() { Text = label, VerticalAlignment = VerticalAlignment.Center };

    private void AttachEvents()
    {
        _addBox.SelectionChanged += (_, _) =>
        {
            if (_refreshing || _addBox.SelectedIndex < 0) return;
            RackKind kind = _available[_addBox.SelectedIndex].Kind;
            _addBox.SelectedIndex = -1;
            Add(kind);
        };
        _chain.SelectionChanged += (_, _) =>
        {
            if (_refreshing) return;
            _index = _chain.SelectedIndex;
            RefreshEffect();
        };
        _viewBox.SelectionChanged += (_, _) => UpdateGraphVisibility();
        _up.Click += (_, _) => Move(-1);
        _down.Click += (_, _) => Move(1);
        _remove.Click += (_, _) =>
        {
            if (Active is null) return;
            var remaining = _rack.Effects.Where((_, index) => index != _index).ToArray();
            SetRack(_rack with { Effects = remaining }, "Quitar efecto", Math.Min(_index, remaining.Length - 1));
        };
        _bypass.Toggled += (_, _) =>
        {
            if (!_refreshing) SetRack(_rack with { Bypassed = _bypass.IsOn }, "Cambiar bypass del rack");
        };
        _slotBypass.Toggled += (_, _) =>
        {
            if (!_refreshing && Active is { } effect) ChangeEffect(effect with { Bypassed = _slotBypass.IsOn }, "Cambiar bypass del efecto");
        };
        _learn.Click += async (_, _) => await LearnAsync();
        _listen.Click += (_, _) => { if (_listening) StopListening(); else StartListening(); };
        _apply.Click += async (_, _) => await ApplySelectionAsync();
        _save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_name.Text)) { _name.Focus(FocusState.Programmatic); return; }
            _vm.SaveRackFavorite(_name.Text, _rack);
            _status.Text = $"«{_name.Text.Trim()}» guardada en Favoritos.";
        };
        _graph.Draw += DrawGraph;
        _graph.PointerPressed += GraphPressed;
        _graph.PointerMoved += GraphMoved;
        _graph.PointerReleased += GraphReleased;
        _graph.PointerCaptureLost += (_, _) => _editingGraph = false;
    }

    private RackEffect? Active => _index >= 0 && _index < _rack.Effects.Length ? _rack.Effects[_index] : null;

    internal bool Shows(string? path, string trackId, RackSelection? selection) =>
        _path == path && _trackId == trackId && _selection == selection;

    internal void Add(RackKind kind)
    {
        if (_rack.Effects.Length >= EffectRack.MaximumEffects || !_available.Any(d => d.Kind == kind)) return;
        if (kind == RackKind.Vst3)
        {
            _ = PickVstAsync();
            return;
        }
        SetRack(_rack with { Effects = [.. _rack.Effects, RackCatalog.Create(kind)] }, "Agregar efecto", _rack.Effects.Length);
    }

    internal void LoadFavorite(EffectRack rack)
    {
        var selectionRack = rack.Sanitize(selection: _selection is not null);
        if (selectionRack.Effects.Length != rack.Effects.Length)
        {
            _status.Text = "Esta cadena cambia la duración. Ábrela desde una selección de audio.";
            return;
        }
        SetRack(selectionRack, "Cargar cadena de Favoritos", 0);
    }

    private void Move(int direction)
    {
        int destination = _index + direction;
        if (Active is null || destination < 0 || destination >= _rack.Effects.Length) return;
        var effects = (RackEffect[])_rack.Effects.Clone();
        (effects[_index], effects[destination]) = (effects[destination], effects[_index]);
        SetRack(_rack with { Effects = effects }, "Reordenar efectos", destination);
    }

    private void RefreshChain(int index)
    {
        _index = index;
        _refreshing = true;
        _chain.ItemsSource = _rack.Effects.Select(e => (e.Vst?.Plugin.Name ?? RackCatalog.Get(e.Kind).Name)
            + (e.Bypassed ? " · Bypass" : "")).ToArray();
        _chain.SelectedIndex = index;
        _bypass.IsOn = _rack.Bypassed;
        _refreshing = false;
        RefreshEffect();
    }

    private void RefreshEffect()
    {
        _refreshing = true;
        _numbers.Clear();
        _parameters.Children.Clear();
        _parameters.ColumnDefinitions.Clear();
        _parameters.RowDefinitions.Clear();
        var effect = Active;
        _heading.Text = effect is null ? "Elige un efecto para editarlo" : effect.Vst?.Plugin.Name ?? RackCatalog.Get(effect.Kind).Name;
        _vstPanel.Visibility = effect?.Vst is not null ? Visibility.Visible : Visibility.Collapsed;
        if (_visibleVstSlot != effect?.Vst?.Id)
        {
            _vstParameterPanel.Children.Clear();
            _visibleVstSlot = effect?.Vst?.Id;
        }
        RefreshVstStatus();
        _slotBypass.Visibility = effect is null ? Visibility.Collapsed : Visibility.Visible;
        if (effect is not null)
        {
            _slotBypass.IsOn = effect.Bypassed;
            var parameters = RackCatalog.Get(effect.Kind).Parameters;
            int columns = parameters.Length > 6 ? 3 : 2;
            for (int i = 0; i < columns; i++) _parameters.ColumnDefinitions.Add(new());
            for (int i = 0; i < (parameters.Length + columns - 1) / columns; i++)
                _parameters.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (int i = 0; i < parameters.Length; i++)
            {
                int index = i;
                var p = parameters[i];
                var box = new NumberBox
                {
                    Header = p.Unit.Length == 0 ? p.Name : $"{p.Name} ({p.Unit})", Minimum = p.Minimum, Maximum = p.Maximum,
                    Value = effect.Values[i], SmallChange = p.Step, LargeChange = p.Step * 10, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                box.ValueChanged += (_, e) =>
                {
                    if (!_refreshing && Active is { } active && double.IsFinite(e.NewValue) && e.NewValue != active.Values[index])
                        ChangeEffect(active.WithValue(index, e.NewValue), "Ajustar efecto", $"slot{_index}-p{index}", refresh: false);
                };
                Grid.SetRow(box, i / columns);
                Grid.SetColumn(box, i % columns);
                _parameters.Children.Add(box);
                _numbers.Add(box);
            }
        }
        _refreshing = false;
        _learn.Visibility = effect?.Kind == RackKind.NoiseReduction ? Visibility.Visible : Visibility.Collapsed;
        UpdateGraphVisibility();
        RefreshActions();
    }

    private void SetRack(EffectRack rack, string name, int? index = null, string? parameter = null, bool refresh = true)
    {
        if (!_vm.CanEdit || _vm.FindRackTrack(_path, _trackId) is not { Locked: false } track) return;
        if (_selection is null && !_vm.CommitRack(track, rack, name, parameter)) return;
        _rack = rack;
        if (refresh) RefreshChain(index ?? _index);
        else _graph.Invalidate();
        if (_listening && _selection is { } selection)
        {
            if (_floatingPreview || NeedsRenderedPreview)
            {
                if (!_floatingPreview)
                {
                    _vm.StopRackPreview();
                    _floatingPreview = true;
                }
                _previewRequest?.Cancel();
                _previewAfter = Environment.TickCount64 + 220;
            }
            else CaptureMeter(_vm.UpdateRackPreview(track, selection, _rack));
        }
        RefreshActions();
    }

    private void ChangeEffect(RackEffect effect, string name, string? parameter = null, bool refresh = true)
    {
        if (Active is null) return;
        var effects = (RackEffect[])_rack.Effects.Clone();
        effects[_index] = effect;
        SetRack(_rack with { Effects = effects }, name, parameter: parameter, refresh: refresh);
    }

    private bool NeedsRenderedPreview => !_rack.Bypassed
        && _rack.Effects.Any(e => !e.Bypassed && (RackCatalog.Get(e.Kind).SelectionOnly || e.Vst is not null));

    private void RefreshActions()
    {
        var track = _vm.FindRackTrack(_path, _trackId);
        bool edit = track is { Locked: false } && _vm.CanEdit && !_processing;
        bool active = Active is not null;
        _addBox.IsEnabled = edit && _rack.Effects.Length < EffectRack.MaximumEffects;
        _up.IsEnabled = edit && _index > 0;
        _down.IsEnabled = edit && active && _index + 1 < _rack.Effects.Length;
        _remove.IsEnabled = edit && active;
        _bypass.IsEnabled = _slotBypass.IsEnabled = _parameters.IsHitTestVisible = edit;
        foreach (var number in _numbers) number.IsEnabled = edit;
        _save.IsEnabled = _rack.Effects.Length > 0;
        _learn.IsEnabled = edit && !_preparing;
        _listen.IsEnabled = _listening || edit && _vm.ProjectEnd > 0;
        _apply.IsEnabled = edit && !_rack.Bypassed && _rack.Effects.Any(e => !e.Bypassed);
    }

    private async Task LearnAsync()
    {
        if (Active is not { Kind: RackKind.NoiseReduction } effect || (_selection ?? _vm.CaptureRackSelection()) is not { } selection)
        {
            _status.Text = "Selecciona un tramo que contenga solo el ruido que quieres reducir.";
            return;
        }
        _preparing = true;
        RefreshActions();
        _status.Text = "Midiendo el perfil de ruido…";
        try
        {
            var profile = await _vm.LearnRackProfileAsync(selection, _closed.Token);
            if (profile is null || !ReferenceEquals(effect, Active)) return;
            ChangeEffect(effect with { NoiseProfile = profile }, "Capturar perfil de ruido");
            _status.Text = "Perfil capturado. Arrastra sobre la gráfica para ajustar sus bandas.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally { _preparing = false; }
    }

    private async Task ApplySelectionAsync()
    {
        if (_selection is not { } selection || _processing) return;
        StopListening();
        _processing = true;
        RefreshActions();
        _status.Text = "Procesando selección…";
        try
        {
            if (await _vm.ApplyRackSelectionAsync(selection, _rack) && !_closed.IsCancellationRequested) Close();
            else _status.Text = _vm.StatusText;
        }
        finally { _processing = false; }
    }

    private void StartListening()
    {
        if (_vm.FindRackTrack(_path, _trackId) is not { } track) return;
        if (_selection is { } selection && !_vm.RackSelectionExists(selection))
        {
            _status.Text = "La selección cambió. Vuelve a abrir el rack desde el tramo que quieras procesar.";
            return;
        }
        _floatingPreview = NeedsRenderedPreview;
        if (_floatingPreview)
        {
            _vm.StopPlayback();
            _previewAfter = Environment.TickCount64;
        }
        else if (!_vm.StartRackPreview(track, _selection, _rack)) return;
        _listening = true;
        _listen.Content = "Detener preescucha";
    }

    private void StopListening()
    {
        if (!_listening) return;
        _listening = false;
        _listen.Content = "Preescuchar en bucle";
        _previewAfter = 0;
        _previewRequest?.Cancel();
        if (!_floatingPreview) _vm.StopRackPreview();
        _floatingPreview = false;
        _player?.Dispose();
        _player = null;
        DeletePreview(_previewFile);
        _previewFile = null;
    }

    private void CaptureMeter(RackProcessor? processor)
    {
        if (_meter == processor) return;
        if (_meter is not null) _meter.CaptureSpectrum = false;
        _meter = processor;
        if (_meter is not null) _meter.CaptureSpectrum = true;
    }

    private async void RefreshLive()
    {
        var track = _vm.FindRackTrack(_path, _trackId);
        if (track is null)
        {
            StopListening();
            _status.Text = "La pista ya no está en el proyecto activo.";
        }
        else
        {
            if (_selection is null && !ReferenceEquals(_rack, track.Data.Rack ?? EffectRack.Empty))
            {
                _rack = track.Data.Rack ?? EffectRack.Empty;
                RefreshChain(Math.Min(_index, _rack.Effects.Length - 1));
            }
            if (_listening && (_vm.IsRecording || (!_floatingPreview && (!_vm.IsPlaying
                || (_selection is not null && track.Mix.Audition is null))) || (_floatingPreview && _vm.IsPlaying)))
                StopListening();
        }
        RefreshVstStatus();
        CaptureMeter(_selection is null ? track?.Mix.Rack : track?.Mix.Audition?.Processor);
        var meter = _meter;
        bool live = meter is not null && Environment.TickCount64 - meter.LastProcessed < 180;
        _input.Value = live ? MeterDb(meter!.InputPeak) : -60;
        _output.Value = live ? MeterDb(meter!.OutputPeak) : -60;
        _reduction.Text = live && meter!.ReductionDb >= 0.1f ? $"Reducción {meter.ReductionDb:0.0} dB" : "";
        _hasSpectrum = live && meter!.TryCopySpectrum(_spectrumSamples);
        if (_hasSpectrum) _analyzer.Analyze(_spectrumSamples, 1, _spectrumBins);
        if (_graph.Visibility == Visibility.Visible) _graph.Invalidate();
        RefreshActions();

        if (_listening && _floatingPreview && _previewAfter != 0 && Environment.TickCount64 >= _previewAfter)
        {
            _previewAfter = 0;
            await ListenToRenderAsync();
        }
    }

    private static double MeterDb(float peak) => Math.Clamp(20 * Math.Log10(Math.Max(0.001, peak)), -60, 6);

    private async Task ListenToRenderAsync()
    {
        if (_selection is not { } selection) return;
        _previewRequest?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        _previewRequest = request;
        string path = Path.Combine(Path.GetTempPath(), $"onda-preescucha-{Guid.NewGuid():N}.wav");
        bool playing = false;
        try
        {
            _status.Text = "Preparando preescucha con la nueva duración…";
            if (_vm.RenderRackPreviewAsync(selection, _rack, path, request.Token) is not { } render)
                throw new InvalidOperationException("El tramo seleccionado ya no está disponible.");
            var info = await render;
            var file = await StorageFile.GetFileFromPathAsync(path);
            request.Token.ThrowIfCancellationRequested();
            _player?.Dispose();
            DeletePreview(_previewFile);
            _player = new MediaPlayer { IsLoopingEnabled = true, Source = MediaSource.CreateFromStorageFile(file) };
            _player.Play();
            _previewFile = path;
            playing = true;
            _status.Text = $"Preescucha en bucle · {info.Seconds:0.###} s";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
            StopListening();
        }
        finally
        {
            if (ReferenceEquals(_previewRequest, request)) _previewRequest = null;
            if (!playing) DeletePreview(path);
        }
    }

    private static void DeletePreview(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
