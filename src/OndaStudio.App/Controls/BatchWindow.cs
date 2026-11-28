using System.Collections.ObjectModel;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OndaStudio.App.ViewModels;
using OndaStudio.Audio.Files;
using OndaStudio.Core.Audio;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace OndaStudio.App.Controls;

internal sealed class BatchWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ListView _files = new() { SelectionMode = ListViewSelectionMode.Multiple };
    private readonly ObservableCollection<StackPanel> _items = [];
    private readonly Dictionary<string, BatchRow> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly ComboBox _format = new() { Header = "Formato", ItemsSource = new[] { "WAV 24 bits", "MP3 192 kbps", "FLAC", "Ogg Vorbis" }, SelectedIndex = 0 };
    private readonly ComboBox _rate = new() { Header = "Frecuencia", ItemsSource = new[] { "44,1 kHz", "48 kHz", "96 kHz" }, SelectedIndex = 1 };
    private readonly ComboBox _chain = new() { Header = "Cadena de Favoritos", MinWidth = 155 };
    private readonly CheckBox _normalize = new() { Content = "Normalizar sonoridad" };
    private readonly NumberBox _target = new()
    {
        Header = "Objetivo LUFS", Value = -23, Minimum = -36, Maximum = -12, SmallChange = 0.5,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = 127, IsEnabled = false,
    };
    private readonly CheckBox _protect = new() { Content = "Proteger picos a −1 dBTP antes de codificar", IsChecked = true };
    private readonly Button _add = new() { Content = "Agregar archivos…" }, _remove = new() { Content = "Quitar selección" };
    private readonly Button _browse = new() { Content = "Elegir carpeta…" }, _run = new() { Content = "Procesar lote" }, _cancel = new() { Content = "Cancelar" };
    private readonly TextBlock _folder = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Text = "Elige la carpeta de destino" };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1 };
    private CancellationTokenSource? _operation;
    private RackFavorite[] _favorites = [];
    private string? _destination;
    private bool _closed;
    private sealed record BatchRow(StackPanel Control, TextBlock Detail);

    public BatchWindow(MainViewModel vm)
    {
        _vm = vm;
        Title = "Procesamiento por lotes · Onda Studio";
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = Math.Max(1, MainWindow.GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0);
        int width = Math.Min(area.Width, (int)(760 * scale)), height = Math.Min(area.Height, (int)(565 * scale));
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Math.Min(area.Width, (int)(510 * scale));
            presenter.PreferredMinimumHeight = Math.Min(area.Height, (int)(460 * scale));
        }
        _files.ItemsSource = _items;
        _rate.SelectedIndex = _vm.Project.SampleRate == 44100 ? 0 : _vm.Project.SampleRate >= 96000 ? 2 : 1;
        Content = BuildView();
        RefreshFavorites();
        _add.Click += async (_, _) => await PickSourcesAsync();
        _browse.Click += async (_, _) => await PickFolderAsync();
        _run.Click += async (_, _) => await RunAsync();
        _cancel.Click += (_, _) => Cancel();
        _files.SelectionChanged += (_, _) => RefreshActions();
        _remove.Click += (_, _) =>
        {
            foreach (var selected in _files.SelectedItems.OfType<StackPanel>().ToArray())
                if (selected.Tag is string path && _rows.Remove(path)) _items.Remove(selected);
            RefreshActions();
        };
        _format.SelectionChanged += (_, _) => RefreshActions();
        _rate.SelectionChanged += (_, _) => RefreshActions();
        _normalize.Checked += (_, _) => RefreshActions();
        _normalize.Unchecked += (_, _) => RefreshActions();
        AppWindow.Closing += (_, e) =>
        {
            if (!IsProcessing) return;
            e.Cancel = true;
            Cancel();
        };
        Closed += (_, _) => { _closed = true; _operation?.Cancel(); };
        RefreshActions();
    }

    internal bool IsProcessing => _operation is not null;

    internal void Cancel()
    {
        if (_operation is not { IsCancellationRequested: false } operation) return;
        operation.Cancel();
        _summary.Text = "Cancelando el lote…";
    }

    private Grid BuildView()
    {
        var root = new Grid { Margin = new Thickness(18, 12, 18, 14), RowSpacing = 8, RequestedTheme = ElementTheme.Dark };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new());
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.Children.Add(Row(_add, _remove));
        Grid.SetRow(_files, 1);
        root.Children.Add(_files);
        var footer = new StackPanel { Spacing = 8 };
        var destination = new Grid { ColumnSpacing = 9 };
        destination.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        destination.ColumnDefinitions.Add(new());
        destination.Children.Add(_browse);
        Grid.SetColumn(_folder, 1);
        destination.Children.Add(_folder);
        footer.Children.Add(destination);
        var options = new Grid { ColumnSpacing = 9 };
        options.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        options.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        options.ColumnDefinitions.Add(new());
        options.Children.Add(_format);
        Grid.SetColumn(_rate, 1);
        options.Children.Add(_rate);
        Grid.SetColumn(_chain, 2);
        options.Children.Add(_chain);
        footer.Children.Add(options);
        _normalize.VerticalAlignment = VerticalAlignment.Bottom;
        footer.Children.Add(Row(_normalize, _target));
        footer.Children.Add(_protect);
        footer.Children.Add(_progress);
        footer.Children.Add(Row(_run, _cancel));
        footer.Children.Add(_summary);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        return root;
    }

    private static StackPanel Row(params UIElement[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var item in items) row.Children.Add(item);
        return row;
    }

    internal void RefreshFavorites()
    {
        if (_operation is not null) return;
        string? current = _chain.SelectedItem as string;
        _favorites = _vm.RackFavorites.ToArray();
        string[] choices = ["Sin efectos", .. _favorites.Select(item => item.Name)];
        _chain.ItemsSource = choices;
        _chain.SelectedIndex = Math.Max(0, Array.IndexOf(choices, current));
    }

    private async Task PickSourcesAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var files = await picker.PickMultipleFilesAsync();
        if (!_closed) AddSources(files.Select(f => f.Path));
    }

    internal void AddSources(IEnumerable<string> sources)
    {
        foreach (string path in sources)
        {
            if (_rows.ContainsKey(path)) continue;
            var row = new StackPanel { Tag = path, Spacing = 1 };
            row.Children.Add(new TextBlock { Text = Path.GetFileName(path), TextTrimming = TextTrimming.CharacterEllipsis });
            var detail = new TextBlock { Text = "Pendiente", FontSize = 11, Opacity = 0.72, TextTrimming = TextTrimming.CharacterEllipsis };
            row.Children.Add(detail);
            ToolTipService.SetToolTip(row, path);
            _rows.Add(path, new(row, detail));
            _items.Add(row);
        }
        RefreshActions();
    }

    private async Task PickFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        if (await picker.PickSingleFolderAsync() is { } folder && !_closed) SetDestination(folder.Path);
    }

    internal void SetDestination(string path)
    {
        _destination = path;
        _folder.Text = path;
        ToolTipService.SetToolTip(_folder, path);
        RefreshActions();
    }

    private void RefreshActions()
    {
        bool idle = _operation is null;
        _add.IsEnabled = _browse.IsEnabled = _format.IsEnabled = _rate.IsEnabled = _chain.IsEnabled
            = _normalize.IsEnabled = _protect.IsEnabled = _files.IsEnabled = idle;
        _remove.IsEnabled = idle && _files.SelectedItems.Count > 0;
        _cancel.IsEnabled = !idle;
        _run.IsEnabled = idle && _items.Count > 0 && _destination is not null;
        _target.IsEnabled = idle && _normalize.IsChecked == true;
        if (_format.SelectedIndex == (int)ExportFormat.Mp3 && _rate.SelectedIndex == 2) _rate.SelectedIndex = 1;
    }

    internal async Task<IReadOnlyList<BatchItemResult>?> RunAsync()
    {
        if (_operation is not null || _destination is null || _items.Count == 0) return null;
        var format = (ExportFormat)_format.SelectedIndex;
        int rate = format == ExportFormat.Mp3 && _rate.SelectedIndex == 2 ? 48000 : new[] { 44100, 48000, 96000 }[_rate.SelectedIndex];
        int quality = format == ExportFormat.Mp3 ? 192 : 5;
        var export = new ExportOptions(format, rate, 24, quality, _protect.IsChecked == true);
        double? target = _normalize.IsChecked == true ? double.IsFinite(_target.Value) ? _target.Value : -23 : null;
        var favorite = _chain.SelectedIndex > 0 ? _favorites[_chain.SelectedIndex - 1].Rack : null;
        var options = new BatchOptions(export, favorite, _vm.Project.Bpm, target);
        string[] files = _items.Select(item => (string)item.Tag).ToArray();
        using var operation = new CancellationTokenSource();
        _operation = operation;
        _progress.Maximum = files.Length;
        _progress.Value = 0;
        _summary.Text = $"Procesando {files.Length} archivos…";
        foreach (var row in _rows.Values) row.Detail.Text = "Pendiente";
        RefreshActions();
        var progress = new Progress<BatchProgress>(item =>
        {
            if (_closed || !_rows.TryGetValue(item.Source, out var row)) return;
            _progress.Value = item.Completed;
            if (item.Result is not { } result)
            {
                row.Detail.Text = "Procesando…";
                return;
            }
            row.Detail.Text = result.Output is { } output
                ? "Guardado · " + Path.GetFileName(output) + (result.PeakLimited ? " · ajuste por pico real" : "")
                : "Error · " + result.Error;
            ToolTipService.SetToolTip(row.Control, result.Output ?? result.Error);
        });
        try
        {
            var result = await _vm.Files.ProcessBatchAsync(files, _destination, options, progress, operation.Token);
            if (!_closed)
            {
                int complete = result.Count(item => item.Output is not null);
                _summary.Text = $"{complete} guardados · {result.Count - complete} con error";
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            if (!_closed)
            {
                foreach (var row in _rows.Values)
                    if (row.Detail.Text == "Procesando…") row.Detail.Text = "Cancelado";
                _summary.Text = $"Lote cancelado · {_progress.Value:0} de {files.Length} intentados";
            }
        }
        catch (Exception ex)
        {
            if (!_closed) _summary.Text = ex.Message;
        }
        finally
        {
            _operation = null;
            if (!_closed) RefreshActions();
        }
        return null;
    }
}
