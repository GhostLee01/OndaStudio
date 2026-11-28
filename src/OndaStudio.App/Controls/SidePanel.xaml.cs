using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using OndaStudio.App.ViewModels;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace OndaStudio.App.Controls;

/// <summary>Panel lateral: archivos del proyecto, árbol de efectos y favoritos.</summary>
public sealed partial class SidePanel : UserControl
{
    /// <summary>Claves de los datos que se arrastran desde el panel.</summary>
    public const string MediaKey = "onda-media", EffectKey = "onda-effect", PresetKey = "onda-preset",
        RackEffectKey = "onda-rack-effect", RackFavoriteKey = "onda-rack-favorite";

    private readonly Dictionary<TreeViewNode, string> _effects = [];
    private readonly Dictionary<TreeViewNode, RackKind> _rackEffects = [];
    private MainViewModel? _vm;
    private List<MediaEntry> _entries = [];
    private string _signature = "";
    private MediaPlayer? _player;

    public SidePanel()
    {
        InitializeComponent();
        foreach (string filter in new[] { "Todos", "Audio", "MIDI", "Video" }) FilterCombo.Items.Add(filter);
        FilterCombo.SelectedIndex = 0;
        BuildEffects();
        Unloaded += (_, _) => StopPreview();
    }

    /// <summary>El usuario eligió un efecto (se aplica en la ventana).</summary>
    public event Action<string>? EffectInvoked;
    public event Action<RackKind>? RackEffectInvoked;
    public event Action<RackFavorite>? RackFavoriteInvoked;

    /// <summary>El usuario quiere agregar archivos al proyecto.</summary>
    public event Action? AddRequested;

    public void Attach(MainViewModel vm)
    {
        _vm = vm;
        vm.MediaChanged += RefreshFiles;
        vm.PresetsChanged += RefreshFavorites;
        vm.PropertyChanged += (_, e) =>
        {
            // Al reproducir el proyecto, la preescucha se calla.
            if (e.PropertyName == nameof(MainViewModel.IsPlaying) && vm.IsPlaying) StopPreview();
        };
        RefreshFiles();
        RefreshFavorites();
    }

    /// <summary>0 = Archivos, 1 = Efectos, 2 = Favoritos.</summary>
    public void SelectTab(int tab)
    {
        FilesTab.IsChecked = tab == 0;
        EffectsTab.IsChecked = tab == 1;
        FavoritesTab.IsChecked = tab == 2;
        FilesPage.Visibility = tab == 0 ? Visibility.Visible : Visibility.Collapsed;
        EffectsPage.Visibility = tab == 1 ? Visibility.Visible : Visibility.Collapsed;
        FavoritesPage.Visibility = tab == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Tab_Click(object sender, RoutedEventArgs e) =>
        SelectTab(ReferenceEquals(sender, EffectsTab) ? 1 : ReferenceEquals(sender, FavoritesTab) ? 2 : 0);

    // ---------- archivos ----------

    private void RefreshFiles()
    {
        if (_vm is null) return;
        var all = _vm.MediaEntries();
        var shown = FilterCombo.SelectedIndex <= 0 ? all.ToList() : all.Where(m => (int)m.Kind == FilterCombo.SelectedIndex - 1).ToList();
        string signature = string.Join('\n', shown.Select(m => $"{m.Kind}|{m.Name}|{m.FullPath}"));
        if (signature == _signature) return;
        _signature = signature;
        _entries = shown;
        FilesList.Items.Clear();
        foreach (var entry in shown) FilesList.Items.Add(Row(entry));
    }

    private static StackPanel Row(MediaEntry entry)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Tag = entry };
        row.Children.Add(new FontIcon
        {
            Glyph = entry.Kind switch { MediaKind.Midi => "", MediaKind.Video => "", _ => "" },
            FontFamily = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["IconFont"],
            FontSize = 12,
        });
        row.Children.Add(new TextBlock { Text = entry.Name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 });
        ToolTipService.SetToolTip(row, entry.FullPath);
        return row;
    }

    private static MediaEntry? EntryOf(object? item) => (item as FrameworkElement)?.Tag as MediaEntry;

    private void Filter_Changed(object sender, SelectionChangedEventArgs e) => RefreshFiles();

    private void Add_Click(object sender, RoutedEventArgs e) => AddRequested?.Invoke();

    private void Files_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (AutoPlayCheck.IsChecked == true && EntryOf(e.ClickedItem) is { } entry) Preview(entry);
    }

    private async void Files_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_vm is null || EntryOf(FilesList.SelectedItem) is not { } entry) return;
        StopPreview();
        await _vm.PlaceMediaAsync(entry, _vm.SelectedTrack);
    }

    private void Files_DragStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (EntryOf(e.Items.FirstOrDefault()) is not { } entry) { e.Cancel = true; return; }
        e.Data.Properties[MediaKey] = entry.FullPath;
        e.Data.RequestedOperation = DataPackageOperation.Copy;
    }

    public MediaEntry? Find(string fullPath) =>
        _vm?.MediaEntries().FirstOrDefault(m => string.Equals(m.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));

    // ---------- preescucha ----------

    /// <summary>Preescucha independiente del motor: no mueve el cursor ni toca el proyecto.</summary>
    private void Preview(MediaEntry entry)
    {
        StopPreview();
        if (entry.Kind != MediaKind.Audio || _vm is null || _vm.IsRecording || _vm.IsPlaying) return;
        try
        {
            _player = new MediaPlayer { Source = MediaSource.CreateFromUri(new Uri(entry.FullPath)) };
            _player.Play();
        }
        catch (Exception ex)
        {
            Services.Log.Write($"No se pudo preescuchar «{entry.FullPath}»: {ex.Message}");
        }
    }

    public void StopPreview()
    {
        _player?.Dispose();
        _player = null;
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopPreview();

    private void AutoPlay_Click(object sender, RoutedEventArgs e)
    {
        if (AutoPlayCheck.IsChecked != true) StopPreview();
    }

    // ---------- efectos ----------

    private void BuildEffects()
    {
        foreach (var category in RackCatalog.All.GroupBy(effect => effect.Category))
        {
            var node = new TreeViewNode { Content = category.Key, IsExpanded = category.Key == "Filtros y EQ" };
            foreach (var effect in category)
            {
                var child = new TreeViewNode { Content = effect.Name };
                _rackEffects[child] = effect.Kind;
                node.Children.Add(child);
            }
            EffectsTree.RootNodes.Add(node);
        }
        var clips = new TreeViewNode { Content = "Edición de clip" };
        foreach (var (id, name) in new (string, string)[] { ("amplify", "Amplificar…"), ("normalize", "Normalizar a −1 dBFS"),
                     ("invert", "Invertir polaridad"), ("fadein", "Fundido de entrada"), ("fadeout", "Fundido de salida"),
                     ("eq", "EQ de 3 bandas…"), ("compressor", "Compresor de clip…") })
        {
            var child = new TreeViewNode { Content = name };
            _effects[child] = id;
            clips.Children.Add(child);
        }
        EffectsTree.RootNodes.Add(clips);
    }

    private void Effects_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (EffectsTree.SelectedNode is not { } node) return;
        if (_effects.TryGetValue(node, out string? id)) EffectInvoked?.Invoke(id);
        else if (_rackEffects.TryGetValue(node, out var kind)) RackEffectInvoked?.Invoke(kind);
    }

    private void Effects_DragStarting(TreeView sender, TreeViewDragItemsStartingEventArgs e)
    {
        if (e.Items.FirstOrDefault() is not TreeViewNode node) { e.Cancel = true; return; }
        if (_effects.TryGetValue(node, out string? id)) e.Data.Properties[EffectKey] = id;
        else if (_rackEffects.TryGetValue(node, out var kind)) e.Data.Properties[RackEffectKey] = (int)kind;
        else { e.Cancel = true; return; }
        e.Data.RequestedOperation = DataPackageOperation.Copy;
    }

    // ---------- favoritos ----------

    private void RefreshFavorites()
    {
        if (_vm is null) return;
        FavoritesList.Items.Clear();
        foreach (var favorite in _vm.RackFavorites)
        {
            var text = new TextBlock { Text = "★ " + favorite.Name, FontSize = 12, Tag = favorite };
            ToolTipService.SetToolTip(text, "Cadena de efectos");
            var menu = new MenuFlyout();
            var remove = new MenuFlyoutItem { Text = "Quitar de Favoritos" };
            remove.Click += (_, _) => _vm.RemoveRackFavorite(favorite.Name);
            menu.Items.Add(remove);
            text.ContextFlyout = menu;
            FavoritesList.Items.Add(text);
        }
        foreach (var preset in _vm.Presets)
        {
            var text = new TextBlock { Text = preset.BuiltIn ? preset.Name : "★ " + preset.Name, FontSize = 12, Tag = preset.Name };
            ToolTipService.SetToolTip(text, preset.Description);
            FavoritesList.Items.Add(text);
        }
    }

    private void Favorites_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_vm is null || FavoritesList.SelectedItem is not FrameworkElement item) return;
        if (item.Tag is RackFavorite favorite) RackFavoriteInvoked?.Invoke(favorite);
        else if (item.Tag is string name && _vm.Presets.FirstOrDefault(p => p.Name == name) is { } preset) _vm.ApplyPreset(preset);
    }

    private void Favorites_DragStarting(object sender, DragItemsStartingEventArgs e)
    {
        object? tag = (e.Items.FirstOrDefault() as FrameworkElement)?.Tag;
        if (tag is RackFavorite favorite) e.Data.Properties[RackFavoriteKey] = favorite.Name;
        else if (tag is string name) e.Data.Properties[PresetKey] = name;
        else { e.Cancel = true; return; }
        e.Data.RequestedOperation = DataPackageOperation.Copy;
    }
}
