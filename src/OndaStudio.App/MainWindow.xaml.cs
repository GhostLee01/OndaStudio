using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OndaStudio.App.Controls;
using OndaStudio.App.Services;
using OndaStudio.App.ViewModels;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace OndaStudio.App;

public sealed partial class MainWindow : Window
{
    private readonly TimelineRenderer _timeline;
    private readonly PianoRollRenderer _pianoRoll;
    private readonly LevelMeterRenderer _meter;
    private readonly Stopwatch _frameClock = Stopwatch.StartNew();
    private readonly float[] _master = new float[2];
    private double _lastFrame;
    private double _lastReadout;
    private int _frameCount;
    private bool _closing;
    private bool _finishingClose;

    public MainWindow()
    {
        ViewModel = new MainViewModel();
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = new MicaBackdrop();
        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = Colors.White;
        titleBar.ButtonHoverBackgroundColor = Color.FromArgb(40, 255, 255, 255);
        // El tamaño y la posición se aplican en PlaceOnScreen, justo antes de mostrar la ventana (App.OnLaunched).
        AppWindow.Changed += OnAppWindowChanged;
        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "OndaStudio.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);

        _timeline = new TimelineRenderer(RulerCanvas, LanesCanvas, OverlayCanvas, HScroll, ViewModel);
        InitializeReferenceVideo();
        EditMenu.Items.Add(_timeline.AutomationMenu("Automatización de clip", () => ViewModel.SelectedTrack, () => ViewModel.SelectedClip));
        TracksMenu.Items.Add(_timeline.AutomationMenu("Automatización de pista", () => ViewModel.SelectedTrack));
        _timeline.EffectsRequested += () => Effects_Click(this, new RoutedEventArgs());
        _timeline.RackSelectionRequested += () => OpenSelectionRack();
        _pianoRoll = new PianoRollRenderer(PianoRollCanvas, ViewModel);
        foreach (var grid in PianoRollRenderer.Grids) GridCombo.Items.Add(grid.Name);
        GridCombo.SelectedIndex = _pianoRoll.GridIndex;
        ViewModel.PresetsChanged += BuildPresetsMenu;
        BuildPresetsMenu();
        _meter = new LevelMeterRenderer(MeterCanvas);
        MeterCanvas.Tapped += (_, _) => { ViewModel.Engine.ResetLoudness(); UpdateMeterReadout(); };
        ViewModel.PropertyChanged += OnViewModelChanged;
        CompositionTarget.Rendering += OnRendering;
        AppWindow.Closing += OnClosing;
        InitializeV2();
        Root.Loaded += (_, _) =>
        {
            UpdateTitleBarRegions();
            _timeline.Fit();
            Initialized.TrySetResult();
        };
        Root.SizeChanged += (_, e) =>
        {
            UpdateTitleBarRegions();
            ApplyCompactLayout(e.NewSize.Width);
            ViewModel.SetWindowHeight(e.NewSize.Height);
        };
    }

    // ---------- posición y tamaño de la ventana ----------

    private const double PreferredWidth = 1500, PreferredHeight = 940, MinimumWidth = 1040, MinimumHeight = 600;
    private RectInt32? _normalBounds;

    /// <summary>
    /// Coloca la ventana dentro del área visible de la pantalla (sin la barra de tareas): donde se dejó
    /// la última vez si sigue cabiendo, centrada si cabe, o maximizada si la pantalla es más chica.
    /// </summary>
    public void PlaceOnScreen(bool restore)
    {
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        if (restore && ViewModel.SavedWindow is { Width: > 0, Height: > 0 } saved
            && DisplayArea.GetFromRect(new RectInt32(saved.X, saved.Y, saved.Width, saved.Height), DisplayAreaFallback.None) is { } savedDisplay)
        {
            var area = savedDisplay.WorkArea;
            SetMinimumSize(presenter, area);
            int w = Math.Min(saved.Width, area.Width), h = Math.Min(saved.Height, area.Height);
            int x = Math.Clamp(saved.X, area.X, area.X + area.Width - w), y = Math.Clamp(saved.Y, area.Y, area.Y + area.Height - h);
            AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
            _normalBounds = new RectInt32(x, y, w, h);
            if (saved.Maximized) presenter?.Maximize();
            return;
        }

        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = GetDpiForWindow(Handle) / 96.0;
        SetMinimumSize(presenter, work);
        int width = (int)(PreferredWidth * scale), height = (int)(PreferredHeight * scale);
        bool small = width > work.Width * 0.95 || height > work.Height * 0.95;
        if (small)
        {
            // Pantalla más chica que la ventana ideal: abre maximizada; al restaurar queda centrada al 90 %.
            width = Math.Min(width, (int)(work.Width * 0.9));
            height = Math.Min(height, (int)(work.Height * 0.9));
        }
        var bounds = new RectInt32(work.X + (work.Width - width) / 2, work.Y + (work.Height - height) / 2, width, height);
        AppWindow.MoveAndResize(bounds);
        _normalBounds = bounds;
        if (small) presenter?.Maximize();
        else presenter?.Restore();
    }

    private void SetMinimumSize(OverlappedPresenter? presenter, RectInt32 work)
    {
        if (presenter is null) return;
        double scale = GetDpiForWindow(Handle) / 96.0;
        presenter.PreferredMinimumWidth = Math.Min((int)(MinimumWidth * scale), work.Width);
        presenter.PreferredMinimumHeight = Math.Min((int)(MinimumHeight * scale), work.Height);
    }

    /// <summary>Recuerda el tamaño «normal» (sin maximizar) para guardarlo al cerrar.</summary>
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!(args.DidPositionChange || args.DidSizeChange)) return;
        if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
            _normalBounds = new RectInt32(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height);
    }

    private void SaveWindowPlacement()
    {
        if (_normalBounds is not { } bounds) return;
        bool maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        ViewModel.SaveWindow(new WindowPlacement(bounds.X, bounds.Y, bounds.Width, bounds.Height, maximized));
    }

    /// <summary>En ventanas angostas los desplegables de la derecha muestran solo su ícono (el detalle sigue en su información).</summary>
    private void ApplyCompactLayout(double width)
    {
        RecordingSummaryPanel.Visibility = width < 1500 ? Visibility.Collapsed : Visibility.Visible;
        AudioSummaryPanel.Visibility = width < 1360 ? Visibility.Collapsed : Visibility.Visible;
    }

    public MainViewModel ViewModel { get; }

    public IntPtr Handle => WindowNative.GetWindowHandle(this);

    /// <summary>Se completa cuando el proyecto inicial está cargado (lo usa la autoprueba).</summary>
    public TaskCompletionSource Initialized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ZoomFit() => FitCurrentView();

    /// <summary>Desplaza la lista de pistas al final (true) o al principio (autoprueba: ver los buses agregados).</summary>
    public void ScrollTracks(bool toEnd) => TracksScroll.ChangeView(null, toEnd ? TracksScroll.ScrollableHeight : 0, null, true);

    // ---------- bucle de dibujo ----------

    private void OnRendering(object? sender, object e)
    {
        if (_closing) return;
        double now = _frameClock.Elapsed.TotalSeconds;
        double dt = Math.Min(0.1, now - _lastFrame);
        _lastFrame = now;
        _frameCount++;

        bool active = ViewModel.Tick(dt, _master, out int clips);
        _meter.Update(_master, 2, clips, dt);
        if (active || _meter.IsAnimating) _meter.Invalidate();
        if (active)
        {
            // Las ondas se redibujan a 30 fps mientras se graba o se cargan; el cabezal a 60.
            bool lanes = (ViewModel.IsRecording || ViewModel.IsLoadingPeaks) && _frameCount % 2 == 0;
            if (ViewModel.IsEditorView) WaveEditor.OnFrame();
            else _timeline.OnFrame(lanes);
            if (ViewModel.IsPianoRollOpen && ViewModel.PlayheadFrame is not null) _pianoRoll.Invalidate();
        }
        if (now - _lastReadout > 0.15)
        {
            _lastReadout = now;
            UpdateMeterReadout();
        }
    }

    private void UpdateMeterReadout()
    {
        string text = _meter.AnyClip
            ? "⚠ saturó (clic)"
            : $"pico {Decibels.Format(_meter.MaxSeen(0))} · {Decibels.Format(_meter.MaxSeen(1))}";
        if (MeterReadout.Text != text) MeterReadout.Text = text;
        MeterReadout.Foreground = _meter.AnyClip ? new SolidColorBrush(Color.FromArgb(255, 252, 165, 165)) : (Brush)Application.Current.Resources["MutedBrush"];
        var loudness = ViewModel.Engine.ReadLoudness();
        LoudnessReadout.Text = $"I {MeterNumber(loudness.IntegratedLufs)} LUFS   {MeterNumber(loudness.TruePeakDb)} dBTP";
        ToolTipService.SetToolTip(LoudnessReadout,
            $"Integrada {MeterNumber(loudness.IntegratedLufs)} LUFS\nMomentánea {MeterNumber(loudness.MomentaryLufs)} LUFS\n" +
            $"Corto plazo {MeterNumber(loudness.ShortTermLufs)} LUFS\nPico real {MeterNumber(loudness.TruePeakDb)} dBTP");
    }

    private static string MeterNumber(double value) => double.IsFinite(value) ? value.ToString("0.0") : "—";

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.ClockMode):
                Clock.Foreground = ViewModel.ClockMode switch
                {
                    "rec" => new SolidColorBrush(Color.FromArgb(255, 252, 165, 165)),
                    "count" => new SolidColorBrush(Color.FromArgb(255, 251, 191, 36)),
                    "play" => new SolidColorBrush(Color.FromArgb(255, 56, 189, 248)),
                    _ => new SolidColorBrush(Colors.White),
                };
                break;
            case nameof(MainViewModel.IsRecording):
                RecordButton.Background = (Brush)Application.Current.Resources[ViewModel.IsRecording ? "RecordActiveBrush" : "RecordBrush"];
                RecordDot.Visibility = ViewModel.IsRecording ? Visibility.Collapsed : Visibility.Visible;
                _timeline.InvalidateAll();
                break;
            case nameof(MainViewModel.CursorFrame):
            case nameof(MainViewModel.Bpm):
            case nameof(MainViewModel.SignatureIndex):
                _timeline.InvalidateAll();
                _pianoRoll.Invalidate();
                break;
            case nameof(MainViewModel.IsPianoRollOpen):
                if (ViewModel.IsPianoRollOpen)
                {
                    // El panel recién se muestra: se encuadra cuando ya tiene tamaño.
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        _pianoRoll.Fit();
                        PianoRollCanvas.Focus(FocusState.Programmatic);
                    });
                }
                else OverlayCanvas.Focus(FocusState.Programmatic);
                break;
        }
    }

    // ---------- teclado ----------

    private static bool IsDown(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_dialogOpen || ViewModel.IsBusy) return;
        if (e.Key == (VirtualKey)123) // F12
        {
            ViewModel.ToggleView();
            e.Handled = true;
            return;
        }
        var focused = FocusManager.GetFocusedElement(Content.XamlRoot);
        if (focused is TextBox or NumberBox or ComboBox { IsDropDownOpen: true }) return;
        bool ctrl = IsDown(VirtualKey.Control);
        bool shift = IsDown(VirtualKey.Shift);
        bool alt = IsDown(VirtualKey.Menu);
        bool arrow = e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down;
        // Las flechas sobre un deslizador o una lista son de ese control.
        if (arrow && focused is Slider or ComboBox or ListViewItem or ToggleSwitch) return;

        // Con el editor de notas enfocado, sus atajos van primero (Espacio, Ctrl+Z… siguen siendo globales).
        if (ViewModel.IsPianoRollOpen && ReferenceEquals(focused, PianoRollCanvas) && _pianoRoll.HandleKey(e.Key, ctrl, shift))
        {
            e.Handled = true;
            return;
        }
        if (ViewModel.IsEditorView && WaveEditor.HandleKey(e.Key, ctrl, shift, alt))
        {
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case VirtualKey.Left or VirtualKey.Right when !alt:
                ViewModel.Nudge(e.Key == VirtualKey.Right ? 1 : -1, ctrl ? MainViewModel.NudgeSize.Bar : shift ? MainViewModel.NudgeSize.Fine : MainViewModel.NudgeSize.Normal);
                _timeline.InvalidateAll();
                break;
            case VirtualKey.Up or VirtualKey.Down when alt:
                ViewModel.MoveSelectedTrack(e.Key == VirtualKey.Up ? -1 : 1);
                break;
            case VirtualKey.Up or VirtualKey.Down:
                ViewModel.MoveSelectionToTrack(e.Key == VirtualKey.Up ? -1 : 1);
                break;
            case VirtualKey.A when ctrl: ViewModel.SelectAllClips(); break;
            case VirtualKey.T when ctrl && shift: ViewModel.AddMidiTrack(); break;
            case VirtualKey.E when !ctrl:
                if (ViewModel.IsPianoRollOpen && !ViewModel.CanEditNotes) ViewModel.ClosePianoRoll();
                else ViewModel.OpenPianoRoll();
                break;
            case VirtualKey.Z when ctrl: ViewModel.Undo(); break;
            case VirtualKey.Y when ctrl: ViewModel.Redo(); break;
            case VirtualKey.X when ctrl: ViewModel.CutClip(); break;
            case VirtualKey.C when ctrl: ViewModel.CopyClip(); break;
            case VirtualKey.V when ctrl: ViewModel.PasteClip(); break;
            case VirtualKey.D when ctrl: ViewModel.DuplicateClip(); break;
            case VirtualKey.E when ctrl: Export_Click(this, new RoutedEventArgs()); break;
            case VirtualKey.S when !ctrl: ViewModel.SplitSelected(); break;
            case VirtualKey.S when ctrl && shift: SaveAs_Click(this, new RoutedEventArgs()); break;
            case VirtualKey.S when ctrl: Save_Click(this, new RoutedEventArgs()); break;
            case VirtualKey.M when !ctrl: ViewModel.ToggleClipMute(); break;
            case VirtualKey.Delete: ViewModel.DeleteClip(); break;
            case VirtualKey.L when !ctrl: ViewModel.LoopEnabled = !ViewModel.LoopEnabled; break;
            case VirtualKey.Escape:
                if (_timeline.CloseAutomation()) break;
                _timeline.CancelDrag();
                WaveEditor.Cancel();
                ViewModel.SetSelection(0, 0);
                if (!ViewModel.IsEditorView) ViewModel.ClearClipSelection();
                break;
            case VirtualKey.Space:
                ViewModel.PlayStop();
                break;
            case VirtualKey.R when !ctrl:
                ViewModel.ToggleRecord();
                break;
            case VirtualKey.C when !ctrl:
                ViewModel.ToggleMetronome();
                break;
            case VirtualKey.Home:
                ViewModel.GoToStart();
                break;
            case VirtualKey.End:
                ViewModel.GoToEnd();
                break;
            case VirtualKey.F when !ctrl:
                FitCurrentView();
                break;
            case VirtualKey.Add or (VirtualKey)187:
                ZoomHorizontal(closer: true);
                break;
            case VirtualKey.Subtract or (VirtualKey)189:
                ZoomHorizontal(closer: false);
                break;
            case VirtualKey.N when ctrl:
                NewProject_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.O when ctrl:
                OpenProject_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.I when ctrl:
                Import_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.T when ctrl:
                ViewModel.AddTrack(1);
                break;
            case VirtualKey.F1:
                Shortcuts_Click(this, new RoutedEventArgs());
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    // ---------- proyecto ----------

    private async void NewProject_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.NewProjectAsync();
        _timeline.Fit();
    }

    private async void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsRecording) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
        picker.FileTypeFilter.Add(ProjectStore.Extension);
        picker.FileTypeFilter.Add(ProjectStore.LegacyExtension);
        InitializeWithWindow.Initialize(picker, Handle);
        var file = await picker.PickSingleFileAsync();
        if (file is not null && await ViewModel.LoadProjectAsync(file.Path)) _timeline.Fit();
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEdit) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, Handle);
        var files = await picker.PickMultipleFilesAsync();
        foreach (var file in files) await ImportAnyAsync(file.Path, null, null);
        if (files.Count > 0) _timeline.Fit();
    }

    /// <summary>MIDI usa su lector propio. FFmpeg identifica los demás archivos por contenido.</summary>
    private Task ImportAnyAsync(string path, TrackViewModel? track, long? at, bool keepVideoReferences = false) =>
        Audio.Midi.MidiFiles.Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
            ? ViewModel.ImportMidiAsync(path)
            : ViewModel.ImportAudioAsync(path, track, at, keepVideoReferences);

    private void AddMono_Click(object sender, RoutedEventArgs e) => ViewModel.AddTrack(1);

    private void AddStereo_Click(object sender, RoutedEventArgs e) => ViewModel.AddTrack(2);

    private void AddMidi_Click(object sender, RoutedEventArgs e) => ViewModel.AddMidiTrack();

    private void AddDrums_Click(object sender, RoutedEventArgs e) => ViewModel.AddMidiTrack(drums: true);

    private void AddBus_Click(object sender, RoutedEventArgs e) => ViewModel.AddBus(OndaStudio.Core.Project.TrackKind.Bus);

    private void AddGroup_Click(object sender, RoutedEventArgs e) => ViewModel.AddBus(OndaStudio.Core.Project.TrackKind.Group);

    private void NewMidiClip_Click(object sender, RoutedEventArgs e) => ViewModel.CreateMidiClip();

    private void PianoRoll_Click(object sender, RoutedEventArgs e) => ViewModel.OpenPianoRoll();

    private void MidiSettings_Click(object sender, RoutedEventArgs e) => ShowAudioSettings();

    private async void ImportMidi_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEdit) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
        foreach (string extension in Audio.Midi.MidiFiles.Extensions) picker.FileTypeFilter.Add(extension);
        InitializeWithWindow.Initialize(picker, Handle);
        if (await picker.PickSingleFileAsync() is { } file)
        {
            await ViewModel.ImportMidiAsync(file.Path);
            _timeline.Fit();
        }
    }

    private async void ExportMidi_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.MusicLibrary, SuggestedFileName = ViewModel.ProjectName };
        picker.FileTypeChoices.Add("Archivo MIDI", new List<string> { ".mid" });
        InitializeWithWindow.Initialize(picker, Handle);
        if (await picker.PickSaveFileAsync() is { } file) ViewModel.ExportMidi(file.Path);
    }

    private async void ChooseSoundFont_Click(object sender, RoutedEventArgs e)
    {
        HideAudioSettings();
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add(".sf2");
        InitializeWithWindow.Initialize(picker, Handle);
        if (await picker.PickSingleFileAsync() is { } file) await ViewModel.LoadSoundFontAsync(file.Path);
    }

    // ---------- editor de notas ----------

    private void GridCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_pianoRoll is null || GridCombo.SelectedIndex < 0) return;
        _pianoRoll.GridIndex = GridCombo.SelectedIndex;
        _pianoRoll.Invalidate();
    }

    private void SnapNotes_Click(object sender, RoutedEventArgs e) => _pianoRoll.SnapEnabled = SnapNotesToggle.IsChecked == true;

    private void Quantize_Click(object sender, RoutedEventArgs e) => _pianoRoll.Quantize();

    private void TransposeUp_Click(object sender, RoutedEventArgs e) => _pianoRoll.Transpose(1);

    private void TransposeDown_Click(object sender, RoutedEventArgs e) => _pianoRoll.Transpose(-1);

    private void PianoRollFit_Click(object sender, RoutedEventArgs e) => _pianoRoll.Fit();

    /// <summary>Lo usa la autoprueba para escribir notas como lo haría el editor.</summary>
    internal PianoRollRenderer PianoRoll => _pianoRoll;

    // ---------- presets de edición ----------

    private void BuildPresetsMenu()
    {
        PresetsMenu.Items.Clear();
        FillPresetItems(PresetsMenu.Items);
    }

    private void PresetsFlyout_Opening(object? sender, object e)
    {
        PresetsFlyout.Items.Clear();
        FillPresetItems(PresetsFlyout.Items);
    }

    private void FillPresetItems(IList<MenuFlyoutItemBase> items)
    {
        bool userSection = false;
        foreach (var preset in ViewModel.Presets)
        {
            if (!preset.BuiltIn) userSection = true;
            else if (userSection)
            {
                items.Add(new MenuFlyoutSeparator());
                userSection = false;
            }
            var item = new MenuFlyoutItem { Text = preset.BuiltIn ? preset.Name : "★ " + preset.Name };
            ToolTipService.SetToolTip(item, preset.Description);
            item.Click += (_, _) => ViewModel.ApplyPreset(preset);
            items.Add(item);
        }
        items.Add(new MenuFlyoutSeparator());
        var custom = new MenuFlyoutItem { Text = "Crear o retocar en «Efectos»…" };
        custom.Click += (_, _) => Effects_Click(this, new RoutedEventArgs());
        items.Add(custom);
    }

    private async void DeleteSelectedTrack_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedTrack is { } track) await ConfirmAndDeleteAsync(track);
    }

    private async Task ConfirmAndDeleteAsync(TrackViewModel track)
    {
        if (ViewModel.IsRecording) return;
        if (track.Locked)
        {
            ViewModel.StatusMessage("La pista está bloqueada: quita el candado para eliminarla.");
            return;
        }
        if (track.Clips.Count > 0)
        {
            var dialog = new ContentDialog
            {
                Title = $"¿Eliminar «{track.Name}»?",
                Content = "La pista sale del proyecto. Sus grabaciones no se borran: siguen en la carpeta Audio del proyecto.",
                PrimaryButtonText = "Eliminar",
                CloseButtonText = "Cancelar",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot,
                RequestedTheme = ElementTheme.Dark,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        ViewModel.DeleteTrack(track);
    }

    private async void HowTo_Click(object sender, RoutedEventArgs e)
    {
        var steps = new StackPanel { Spacing = 10, MaxWidth = 460 };
        foreach (string step in new[]
                 {
                     "1. Abre «Audio» (arriba a la derecha) y elige tu micrófono o interfaz.",
                     "2. Selecciona la pista donde quieres grabar (o arma varias con ●, cada una con su entrada).",
                     "3. Pulsa «Grabar» (R). Si el clic está activado, escucharás el conteo antes de empezar.",
                     "4. Pulsa «Terminar» (R o Espacio). La toma aparece en la pista, ya guardada en disco.",
                     "5. Pulsa «Reproducir» (Espacio). Para grabar otra pista encima, agrega una pista y repite: Onda Studio la alinea sola con lo que escuchabas.",
                     "Consejo: usa audífonos al grabar encima de otras pistas, para que el micrófono no capte lo que suena.",
                 })
        {
            steps.Children.Add(new TextBlock { Text = step, TextWrapping = TextWrapping.Wrap });
        }
        var dialog = new ContentDialog
        {
            Title = "Cómo grabar",
            Content = steps,
            CloseButtonText = "Entendido",
            XamlRoot = Content.XamlRoot,
            RequestedTheme = ElementTheme.Dark,
        };
        await dialog.ShowAsync();
    }

    /// <summary>Abre el desplegable de audio (lo usa la autoprueba para revisar su aspecto).</summary>
    public void ShowAudioSettings() => AudioButton.Flyout?.ShowAt(AudioButton);

    public void HideAudioSettings() => AudioButton.Flyout?.Hide();

    internal void ShowAutomation(TrackViewModel track, ClipView clip, AutomationParameter parameter) =>
        _timeline.ShowAutomation(track, clip, parameter);

    private async void Shortcuts_Click(object sender, RoutedEventArgs e)
    {
        var rows = new (string Action, string Keys)[]
        {
            ("Grabar en las pistas armadas / terminar", "R"),
            ("Reproducir / detener", "Espacio"),
            ("Metrónomo · bucle", "C · L"),
            ("Ir al inicio / al final", "Inicio / Fin"),
            ("Mover los clips seleccionados (o el cursor)", "← →"),
            ("   … un compás · 1 ms", "Ctrl+← → · Mayús+← →"),
            ("Llevar los clips a la pista de arriba / abajo", "↑ ↓"),
            ("Subir / bajar la pista seleccionada", "Alt+↑ / Alt+↓"),
            ("Seleccionar varios clips · todos", "Ctrl+clic · Ctrl+A"),
            ("Dividir · duplicar · silenciar · eliminar", "S · Ctrl+D · M · Supr"),
            ("Cortar · copiar · pegar", "Ctrl+X · Ctrl+C · Ctrl+V"),
            ("Deshacer · rehacer", "Ctrl+Z · Ctrl+Y"),
            ("Agregar pista mono · MIDI", "Ctrl+T · Ctrl+Mayús+T"),
            ("Editor de notas del clip MIDI", "E o doble clic"),
            ("Notas: transponer · mover · cuantizar", "↑↓ · ← → · Q"),
            ("Acercar / alejar", "+ / − o Ctrl+rueda"),
            ("Desplazar en el tiempo", "Mayús+rueda o rueda sobre la regla"),
            ("Ver todo", "F"),
            ("Multipista / edición de onda", "F12"),
            ("Guardar · guardar como", "Ctrl+S · Ctrl+Mayús+S"),
            ("Proyecto nuevo / abrir · exportar", "Ctrl+N / Ctrl+O · Ctrl+E"),
            ("Importar audio o MIDI", "Ctrl+I"),
        };
        var grid = new Grid { ColumnSpacing = 24, RowSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var action = new TextBlock { Text = rows[i].Action };
            var keys = new TextBlock { Text = rows[i].Keys, FontFamily = (FontFamily)Application.Current.Resources["MonoFont"] };
            Grid.SetRow(action, i);
            Grid.SetRow(keys, i);
            Grid.SetColumn(keys, 1);
            grid.Children.Add(action);
            grid.Children.Add(keys);
        }
        var dialog = new ContentDialog
        {
            Title = "Atajos de teclado",
            Content = new ScrollViewer { Content = grid, MaxHeight = 520 },
            CloseButtonText = "Cerrar",
            XamlRoot = Content.XamlRoot,
            RequestedTheme = ElementTheme.Dark,
        };
        await dialog.ShowAsync();
    }

    // ---------- arrastrar y soltar ----------

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        var data = e.DataView.Properties;
        if (!ViewModel.IsRecording && (data.ContainsKey(SidePanel.MediaKey) || data.ContainsKey(SidePanel.EffectKey)
            || data.ContainsKey(SidePanel.PresetKey) || data.ContainsKey(SidePanel.RackEffectKey) || data.ContainsKey(SidePanel.RackFavoriteKey)))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = data.ContainsKey(SidePanel.MediaKey) ? "Colocar en la pista" : "Aplicar al clip";
            return;
        }
        if (e.DataView.Contains(StandardDataFormats.StorageItems) && !ViewModel.IsRecording)
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Soltar para importar (audio en la pista bajo el ratón, MIDI en pistas nuevas)";
        }
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (!ViewModel.CanEdit) return;
        if (await DropFromPanelAsync(e)) return;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var files = items.OfType<StorageFile>().ToList();
        var project = files.FirstOrDefault(f => ProjectStore.IsProjectFile(f.Path));
        if (project is not null)
        {
            if (await ViewModel.LoadProjectAsync(project.Path)) _timeline.Fit();
            return;
        }
        if (files.FirstOrDefault(f => f.FileType.Equals(".sf2", StringComparison.OrdinalIgnoreCase)) is { } soundFont)
        {
            await ViewModel.LoadSoundFontAsync(soundFont.Path);
            return;
        }
        if (files.Count == 0)
        {
            ViewModel.ShowMessage("Elige archivos", "Puedes soltar audios, videos, archivos MIDI o un proyecto .onda.", InfoBarSeverity.Informational);
            return;
        }
        var point = e.GetPosition(OverlayCanvas);
        var target = _timeline.DropTarget(point);
        long? dropFrame = _timeline.VideoDropFrame(e.GetPosition(VideoLane)) ?? target.Frame;
        foreach (var file in files)
        {
            var liveTrack = target.Track is { } original ? ViewModel.Tracks.FirstOrDefault(t => t.Id == original.Id) : null;
            await ImportAnyAsync(file.Path, liveTrack, dropFrame, keepVideoReferences: true);
        }
        _timeline.Fit();
    }

    /// <summary>Soltar algo arrastrado desde el panel lateral.</summary>
    private async Task<bool> DropFromPanelAsync(DragEventArgs e)
    {
        var data = e.DataView.Properties;
        bool multitrack = !ViewModel.IsEditorView;
        var point = e.GetPosition(OverlayCanvas);
        if (data.TryGetValue(SidePanel.MediaKey, out object? media) && media is string path)
        {
            if (multitrack && Side.Find(path) is { } entry)
            {
                var target = _timeline.DropTarget(point);
                // Sobre la cabecera: en esa pista, en el cursor.
                var track = target.Track ?? _timeline.HitClip(point).Track;
                await ViewModel.PlaceMediaAsync(entry, track, _timeline.VideoDropFrame(e.GetPosition(VideoLane)) ?? target.Frame);
            }
            return true;
        }
        var rackTrack = multitrack ? _timeline.DropTarget(point).Track ?? _timeline.HitClip(point).Track : null;
        if (data.TryGetValue(SidePanel.RackEffectKey, out object? slot) && slot is int kind && RackCatalog.TryGet((RackKind)kind, out _))
        {
            AddRackEffect((RackKind)kind, rackTrack);
            return true;
        }
        if (data.TryGetValue(SidePanel.RackFavoriteKey, out object? chain) && chain is string chainName)
        {
            if (ViewModel.RackFavorites.FirstOrDefault(f => f.Name == chainName) is { } favorite) LoadRackFavorite(favorite, rackTrack);
            return true;
        }
        var clip = multitrack ? _timeline.HitClip(point).Clip : ViewModel.EditorClip;
        // Soltar sobre la cabecera o un hueco de la pista: va a su primer clip de audio.
        if (clip is null && multitrack) clip = _timeline.HitClip(point).Track?.Clips.FirstOrDefault(c => !c.IsMidi);
        if (data.TryGetValue(SidePanel.EffectKey, out object? effect) && effect is string id)
        {
            if (clip is not null) await ApplyEffectAsync(id, clip);
            return true;
        }
        if (data.TryGetValue(SidePanel.PresetKey, out object? preset) && preset is string name)
        {
            if (clip is { IsMidi: false } && ViewModel.TrackOf(clip) is { } owner && ViewModel.Presets.FirstOrDefault(p => p.Name == name) is { } found)
            {
                if (!ViewModel.IsClipSelected(clip.Data.Id))
                {
                    ViewModel.ClearClipSelection();
                    ViewModel.SelectClip(owner, clip);
                }
                ViewModel.ApplyPreset(found);
            }
            return true;
        }
        return false;
    }

    // ---------- cierre ----------

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closing) return;
        if (_batchWindow is { IsProcessing: true } batch)
        {
            args.Cancel = true;
            batch.Cancel();
            ViewModel.ShowMessage("Cancelando el lote", "Las salidas ya guardadas se conservarán. Puedes cerrar cuando termine la cancelación.", InfoBarSeverity.Informational);
            return;
        }
        if (ViewModel.IsBusy)
        {
            args.Cancel = true;
            ViewModel.CancelOperation();
            ViewModel.ShowMessage("Terminando operación", "Se está cancelando la operación. Puedes cerrar cuando desaparezca el indicador de progreso.", InfoBarSeverity.Informational);
            return;
        }
        if (ViewModel.IsRecording)
        {
            args.Cancel = true;
            if (_finishingClose) return;
            _finishingClose = true;
            await ViewModel.StopRecordingAsync();
            _finishingClose = false;
            Close();
            return;
        }
        if (ViewModel.HasLiveVst)
        {
            if (_finishingClose) { args.Cancel = true; return; }
            if (!_vstSavedForClose)
            {
                args.Cancel = true;
                _finishingClose = true;
                ViewModel.StopPlayback();
                await ViewModel.CaptureCurrentVstStatesAsync();
                _vstSavedForClose = true;
                _finishingClose = false;
                Close();
                return;
            }
        }
        _closing = true;
        _videoWindow?.Close();
        _batchWindow?.Close();
        _rackWindow?.Close();
        CompositionTarget.Rendering -= OnRendering;
        WaveEditor.CloseAnalysis();
        SaveWindowPlacement();
        ViewModel.Dispose();
        RulerCanvas.RemoveFromVisualTree();
        LanesCanvas.RemoveFromVisualTree();
        VideoLane.RemoveFromVisualTree();
        OverlayCanvas.RemoveFromVisualTree();
        PianoRollCanvas.RemoveFromVisualTree();
        MeterCanvas.RemoveFromVisualTree();
    }

    private bool _vstSavedForClose;

    private void UpdateTitleBarRegions()
    {
        if (Content?.XamlRoot is null) return;
        double scale = Content.XamlRoot.RasterizationScale;
        var transform = TitleMenu.TransformToVisual(null);
        var bounds = transform.TransformBounds(new Windows.Foundation.Rect(0, 0, TitleMenu.ActualWidth, TitleMenu.ActualHeight));
        var rect = new RectInt32((int)(bounds.X * scale), (int)(bounds.Y * scale), (int)(bounds.Width * scale), (int)(bounds.Height * scale));
        InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(NonClientRegionKind.Passthrough, [rect]);
    }

    [DllImport("user32.dll")]
    internal static extern uint GetDpiForWindow(IntPtr hwnd);
}
