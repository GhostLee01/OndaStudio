using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using OndaStudio.App.ViewModels;

namespace OndaStudio.App.Controls;

/// <summary>Cabecera compacta de una pista, con las pestañas Vol, EQ y Bus.</summary>
public sealed partial class TrackHeader : UserControl
{
    private TrackViewModel? _track;
    private bool _loaded;

    public TrackHeader()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Attach(e.NewValue as TrackViewModel);
        // Las listas virtualizadas reciclan controles: se suelta la pista al salir de pantalla.
        Loaded += (_, _) => { _loaded = true; Attach(DataContext as TrackViewModel); };
        Unloaded += (_, _) => { _loaded = false; Detach(); };
    }

    /// <summary>La aplicación la asigna una vez: las cabeceras avisan a través de ella.</summary>
    internal static MainViewModel? Owner { get; set; }

    /// <summary>Se avisa cuando conviene devolver el foco a la línea de tiempo.</summary>
    internal static Action? FocusTimeline { get; set; }

    private void Detach()
    {
        if (_track is not null) _track.PropertyChanged -= OnTrackChanged;
        _track = null;
    }

    private void Attach(TrackViewModel? track)
    {
        if (!_loaded || ReferenceEquals(track, _track)) return;
        Detach();
        if (track is null) return;
        _track = track;
        ColorBar.Fill = track.ColorBrush;
        KindItem.Text = track.ChannelsLabel;
        ToolTipService.SetToolTip(ArmButton, track.ArmToolTip);
        ToolTipService.SetToolTip(MonitorButton, track.MonitorToolTip);
        MonitorButton.IsEnabled = track.IsAudio;
        InputCombo.Visibility = track.IsAudio ? Visibility.Visible : Visibility.Collapsed;
        InstrumentCombo.Visibility = track.IsMidi ? Visibility.Visible : Visibility.Collapsed;
        // Un bus o grupo no graba, no monitorea ni lleva clips: en su lugar se ve qué le llega.
        var notBus = track.IsBus ? Visibility.Collapsed : Visibility.Visible;
        ArmButton.Visibility = MonitorButton.Visibility = FxButton.Visibility = RecLabel.Visibility = notBus;
        BusInfo.Visibility = track.IsBus ? Visibility.Visible : Visibility.Collapsed;

        Bind(NameBox, TextBox.TextProperty, nameof(TrackViewModel.Name), BindingMode.OneWay);
        Bind(ArmButton, ToggleButton.IsCheckedProperty, nameof(TrackViewModel.Armed));
        Bind(MonitorButton, ToggleButton.IsCheckedProperty, nameof(TrackViewModel.Monitoring));
        Bind(SoloButton, ToggleButton.IsCheckedProperty, nameof(TrackViewModel.Solo));
        Bind(MuteButton, ToggleButton.IsCheckedProperty, nameof(TrackViewModel.Mute));
        Bind(LockButton, ToggleButton.IsCheckedProperty, nameof(TrackViewModel.Locked));
        Bind(VolumeSlider, RangeBase.ValueProperty, nameof(TrackViewModel.VolumeDb));
        Bind(PanSlider, RangeBase.ValueProperty, nameof(TrackViewModel.PanPercent));
        Bind(LowSlider, RangeBase.ValueProperty, nameof(TrackViewModel.LowDb));
        Bind(MidSlider, RangeBase.ValueProperty, nameof(TrackViewModel.MidDb));
        Bind(HighSlider, RangeBase.ValueProperty, nameof(TrackViewModel.HighDb));
        if (track.IsAudio)
        {
            InputCombo.ItemsSource = track.InputOptions;
            Bind(InputCombo, Selector.SelectedIndexProperty, nameof(TrackViewModel.InputIndex));
        }
        else if (track.IsMidi)
        {
            InstrumentCombo.ItemsSource = track.InstrumentNames;
            Bind(InstrumentCombo, Selector.SelectedIndexProperty, nameof(TrackViewModel.InstrumentIndex));
        }
        OutCombo.ItemsSource = track.OutputOptions;
        Bind(OutCombo, Selector.SelectedIndexProperty, nameof(TrackViewModel.OutputIndex));
        SendCombo.ItemsSource = track.SendOptions;
        Bind(SendCombo, Selector.SelectedIndexProperty, nameof(TrackViewModel.SendIndex));
        Bind(SendOnButton, ToggleButton.IsCheckedProperty, nameof(TrackViewModel.SendEnabled));
        Bind(PreButton, ToggleButton.IsCheckedProperty, nameof(TrackViewModel.SendPreFader));
        Bind(SendSlider, RangeBase.ValueProperty, nameof(TrackViewModel.SendLevelDb));
        track.PropertyChanged += OnTrackChanged;
        foreach (string name in new[]
                 {
                     nameof(TrackViewModel.LaneHeight), nameof(TrackViewModel.HeaderBackground), nameof(TrackViewModel.VolumeText),
                     nameof(TrackViewModel.PanText), nameof(TrackViewModel.LowText), nameof(TrackViewModel.LockGlyph),
                     nameof(TrackViewModel.ShowVol), nameof(TrackViewModel.MeterLeftWidth), nameof(TrackViewModel.RoutingInfo),
                     nameof(TrackViewModel.SendEnabled), nameof(TrackViewModel.SendLevelText), nameof(TrackViewModel.HasSendTargets),
                 })
            Refresh(name);
        Refresh(nameof(TrackViewModel.MidText));
        Refresh(nameof(TrackViewModel.HighText));
    }

    private void Bind(FrameworkElement element, DependencyProperty property, string path, BindingMode mode = BindingMode.TwoWay) =>
        element.SetBinding(property, new Binding { Source = _track, Path = new PropertyPath(path), Mode = mode });

    private void OnTrackChanged(object? sender, PropertyChangedEventArgs e) => Refresh(e.PropertyName);

    private void Refresh(string? name)
    {
        if (_track is not { } track) return;
        switch (name)
        {
            case nameof(TrackViewModel.LaneHeight): Frame.Height = track.LaneHeight; break;
            case nameof(TrackViewModel.HeaderBackground): Frame.Background = track.HeaderBackground; break;
            case nameof(TrackViewModel.VolumeText): VolumeText.Text = track.VolumeText; break;
            case nameof(TrackViewModel.PanText): PanText.Text = track.PanText; break;
            case nameof(TrackViewModel.LowText) or nameof(TrackViewModel.LowDb): LowText.Text = track.LowText; break;
            case nameof(TrackViewModel.MidText) or nameof(TrackViewModel.MidDb): MidText.Text = track.MidText; break;
            case nameof(TrackViewModel.HighText) or nameof(TrackViewModel.HighDb): HighText.Text = track.HighText; break;
            case nameof(TrackViewModel.LockGlyph): LockIcon.Glyph = track.LockGlyph; break;
            case nameof(TrackViewModel.ChannelsLabel): KindItem.Text = track.ChannelsLabel; break;
            case nameof(TrackViewModel.ShowVol) or nameof(TrackViewModel.ShowEq) or nameof(TrackViewModel.ShowBus):
                VolPanel.Visibility = track.ShowVol ? Visibility.Visible : Visibility.Collapsed;
                EqPanel.Visibility = track.ShowEq ? Visibility.Visible : Visibility.Collapsed;
                BusPanel.Visibility = track.ShowBus ? Visibility.Visible : Visibility.Collapsed;
                break;
            case nameof(TrackViewModel.RoutingInfo):
                BusInfo.Text = track.RoutingInfo;
                ToolTipService.SetToolTip(BusInfo, track.RoutingInfo);
                if (!track.IsBus) ToolTipService.SetToolTip(SendCombo, "Envíos de esta pista: " + track.RoutingInfo + " (● = envío activo)");
                break;
            case nameof(TrackViewModel.SendEnabled):
                PreButton.IsEnabled = SendSlider.IsEnabled = track.SendEnabled;
                break;
            case nameof(TrackViewModel.SendLevelText): SendText.Text = track.SendLevelText; break;
            case nameof(TrackViewModel.HasSendTargets):
                SendRow.Visibility = track.HasSendTargets ? Visibility.Visible : Visibility.Collapsed;
                NoBusHint.Visibility = track.HasSendTargets ? Visibility.Collapsed : Visibility.Visible;
                break;
            case nameof(TrackViewModel.MeterLeftWidth) or nameof(TrackViewModel.MeterRightWidth):
                MeterLeft.Width = track.MeterLeftWidth;
                MeterRight.Width = track.MeterRightWidth;
                break;
        }
    }

    private void Frame_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (_track is null || Owner is null) return;
        Owner.SelectedTrack = _track;
        // Clic en una parte vacía de la cabecera: las flechas vuelven a mover clips y pistas.
        if (e.OriginalSource is not (TextBox or Slider or ComboBox or ButtonBase)) FocusTimeline?.Invoke();
    }

    private void NameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_track is null) return;
        _track.Name = NameBox.Text;
        NameBox.Text = _track.Name;
    }

    private void NameBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) FocusTimeline?.Invoke();
    }

    private void Fx_Click(object sender, RoutedEventArgs e)
    {
        if (_track is not null) Owner?.RequestTrackFx(_track);
    }

    private void NewBus_Click(object sender, RoutedEventArgs e)
    {
        if (_track is not null) Owner?.AddBus(OndaStudio.Core.Project.TrackKind.Bus, sendFrom: _track);
    }

    private void Send_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_track is { SendEnabled: true } t) ValueEditor.Show(SendText, "Nivel del envío (dB)", t.SendLevelDb, -60, 6, v => t.SendLevelDb = v);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_track is not null) Owner?.RequestTrackDelete(_track);
    }

    private void Volume_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_track is { } t) ValueEditor.Show(VolumeText, "Volumen (dB)", t.VolumeDb, -60, 6, v => t.VolumeDb = v);
    }

    private void Pan_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_track is { } t) ValueEditor.Show(PanText, "Paneo (−100 a 100)", t.PanPercent, -100, 100, v => t.PanPercent = v);
    }

    private void Low_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_track is { } t) ValueEditor.Show(LowText, "Graves · 120 Hz (dB)", t.LowDb, -18, 18, v => t.LowDb = v);
    }

    private void Mid_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_track is { } t) ValueEditor.Show(MidText, "Medios · 1 kHz (dB)", t.MidDb, -18, 18, v => t.MidDb = v);
    }

    private void High_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_track is { } t) ValueEditor.Show(HighText, "Agudos · 8 kHz (dB)", t.HighDb, -18, 18, v => t.HighDb = v);
    }
}
