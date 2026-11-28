using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OndaStudio.Audio.Files;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace OndaStudio.App;

public sealed partial class MainWindow
{
    private bool _dialogOpen;
    private ContentDialog? _editorDialog;
    public void HideEditorDialog() => _editorDialog?.Hide();
    private async Task<ContentDialogResult> ShowEditorDialogAsync(string title, object content, string accept = "Aplicar")
    {
        if (_dialogOpen) return ContentDialogResult.None;
        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = title, Content = content, PrimaryButtonText = accept, CloseButtonText = "Cancelar",
                DefaultButton = ContentDialogButton.Primary, XamlRoot = Content.XamlRoot, RequestedTheme = ElementTheme.Dark,
            };
            _editorDialog = dialog;
            return await dialog.ShowAsync();
        }
        finally { _dialogOpen = false; _editorDialog = null; }
    }
    private static NumberBox Number(string label, double value, double min, double max, double step = 1) =>
        new()
        {
            Header = label, Value = Math.Round(value, 2), Minimum = min, Maximum = max, SmallChange = step,
            // Dos decimales siempre (antes la normalización mostraba 11.45853188).
            NumberFormatter = new Windows.Globalization.NumberFormatting.DecimalFormatter
            {
                FractionDigits = 2, IntegerDigits = 1,
                NumberRounder = new Windows.Globalization.NumberFormatting.IncrementNumberRounder { Increment = 0.01, RoundingAlgorithm = Windows.Globalization.NumberFormatting.RoundingAlgorithm.RoundHalfAwayFromZero },
            },
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    private static double Value(NumberBox box, double fallback = 0) => double.IsFinite(box.Value) ? box.Value : fallback;

    private async void Effects_Click(object sender, RoutedEventArgs e) => await ShowEffectsAsync();

    public async Task ShowEffectsAsync(bool allSelected = false)
    {
        if (!ViewModel.CanEditAudioClip || ViewModel.SelectedClip is not { } clip) return;
        ViewModel.StopPlayback();
        var data = ClipEdits.Copy(clip.Data);
        var selection = ViewModel.IsEditorView ? ViewModel.WaveSelection() : null;
        double duration = (double)(selection is { } range ? range.To - range.From : data.Length) / ViewModel.Project.SampleRate;
        var gain = Number("Amplificar (dB)", data.GainDb, -60, 24, 0.5);
        var fadeIn = Number("Fundido de entrada (segundos)", (double)data.FadeIn / ViewModel.Project.SampleRate, 0, duration, 0.01);
        var fadeOut = Number("Fundido de salida (segundos)", (double)data.FadeOut / ViewModel.Project.SampleRate, 0, duration, 0.01);
        var invert = new CheckBox { Content = "Invertir polaridad", IsChecked = data.Invert };
        static ComboBox CurveBox(string header, FadeCurve value) => new()
        {
            Header = header, HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = Controls.ClipShapes.Curves.Select(c => c.Name).ToList(), SelectedIndex = (int)value,
        };
        var curveIn = CurveBox("Forma de la entrada", data.FadeInCurve);
        var curveOut = CurveBox("Forma de la salida", data.FadeOutCurve);
        var low = Number("Graves · 120 Hz (dB)", data.LowDb, -18, 18);
        var mid = Number("Medios · 1 kHz (dB)", data.MidDb, -18, 18);
        var high = Number("Agudos · 8 kHz (dB)", data.HighDb, -18, 18);
        var compressor = new CheckBox { Content = "Activar compresor", IsChecked = data.Compressor };
        var threshold = Number("Umbral (dBFS)", data.ThresholdDb, -60, 0);
        var ratio = Number("Relación (:1)", data.Ratio, 1, 20, 0.5);
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var controls = new FrameworkElement[] { gain, invert, fadeIn, fadeOut, curveIn, curveOut, low, mid, high, compressor, threshold, ratio };
        for (int i = 0; i < controls.Length; i++)
        {
            if (i % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(controls[i], i / 2); Grid.SetColumn(controls[i], i % 2); grid.Children.Add(controls[i]);
        }
        // Presets: rellenan los controles; luego se pueden retocar antes de aplicar.
        int rate = ViewModel.Project.SampleRate;
        var presets = ViewModel.Presets;
        var presetBox = new ComboBox { Header = "Preset", PlaceholderText = "Elige un punto de partida…", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = presets.Select(p => p.BuiltIn ? p.Name : "★ " + p.Name).ToList() };
        var presetHint = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Visibility = Visibility.Collapsed };
        presetHint.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => presetHint.Visibility = presetHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed);
        var deletePreset = new Button { Content = "Eliminar preset", Visibility = Visibility.Collapsed };
        presetBox.SelectionChanged += (_, _) =>
        {
            if (presetBox.SelectedIndex < 0) return;
            var preset = presets[presetBox.SelectedIndex];
            var target = ClipEdits.Copy(clip.Data);
            target.FadeIn = (long)(Value(fadeIn) * rate);
            target.FadeOut = (long)(Value(fadeOut) * rate);
            target.Invert = invert.IsChecked == true;
            preset.ApplyTo(target, rate);
            gain.Value = target.GainDb; low.Value = target.LowDb; mid.Value = target.MidDb; high.Value = target.HighDb;
            compressor.IsChecked = target.Compressor; threshold.Value = target.ThresholdDb; ratio.Value = target.Ratio;
            invert.IsChecked = target.Invert;
            fadeIn.Value = Math.Min(duration, (double)target.FadeIn / rate); fadeOut.Value = Math.Min(duration, (double)target.FadeOut / rate);
            presetHint.Text = preset.Description;
            deletePreset.Visibility = preset.BuiltIn ? Visibility.Collapsed : Visibility.Visible;
        };
        deletePreset.Click += (_, _) =>
        {
            if (presetBox.SelectedIndex < 0) return;
            ViewModel.DeleteUserPreset(presets[presetBox.SelectedIndex].Name);
            presets = ViewModel.Presets;
            presetBox.ItemsSource = presets.Select(p => p.BuiltIn ? p.Name : "★ " + p.Name).ToList();
            presetHint.Text = "Preset eliminado.";
            deletePreset.Visibility = Visibility.Collapsed;
        };
        var presetName = new TextBox { PlaceholderText = "Nombre del preset nuevo", HorizontalAlignment = HorizontalAlignment.Stretch };
        var includeFades = new CheckBox { Content = "Incluir los fundidos" };
        var savePreset = new Button { Content = "Guardar como preset" };
        savePreset.Click += (_, _) =>
        {
            string name = presetName.Text.Trim();
            if (name.Length == 0) { presetHint.Text = "Escribe un nombre para guardar el preset."; return; }
            var current = ClipEdits.Copy(clip.Data);
            current.GainDb = Value(gain); current.LowDb = Value(low); current.MidDb = Value(mid); current.HighDb = Value(high);
            current.Compressor = compressor.IsChecked == true; current.ThresholdDb = Value(threshold, -18); current.Ratio = Value(ratio, 4);
            current.Invert = invert.IsChecked == true;
            current.FadeIn = (long)(Value(fadeIn) * rate); current.FadeOut = (long)(Value(fadeOut) * rate);
            ViewModel.SaveUserPreset(EffectPreset.From(name, current, rate, includeFades.IsChecked == true));
            presets = ViewModel.Presets;
            presetBox.ItemsSource = presets.Select(p => p.BuiltIn ? p.Name : "★ " + p.Name).ToList();
            presetHint.Text = $"Preset «{name}» guardado. Aparece en «Presets» y en el menú del clip.";
            presetName.Text = "";
        };
        var presetRow = new Grid { ColumnSpacing = 8 };
        presetRow.ColumnDefinitions.Add(new ColumnDefinition());
        presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        presetRow.Children.Add(presetBox);
        Grid.SetColumn(deletePreset, 1);
        deletePreset.VerticalAlignment = VerticalAlignment.Bottom;
        presetRow.Children.Add(deletePreset);
        var saveRow = new Grid { ColumnSpacing = 8 };
        saveRow.ColumnDefinitions.Add(new ColumnDefinition());
        saveRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        saveRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        saveRow.Children.Add(presetName);
        Grid.SetColumn(includeFades, 1);
        Grid.SetColumn(savePreset, 2);
        saveRow.Children.Add(includeFades);
        saveRow.Children.Add(savePreset);

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = "Los cambios se guardan con el proyecto y puedes deshacerlos. El archivo original se conserva.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(presetRow);
        panel.Children.Add(presetHint);
        panel.Children.Add(grid);
        panel.Children.Add(new TextBlock { Text = "Compresor: ataque 10 ms · liberación 100 ms. Normalizar a −1 dBFS está en el menú Editar.", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        panel.Children.Add(saveRow);
        var content = new ScrollViewer { Content = panel, MaxHeight = 520, Width = 500, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        if (await ShowEditorDialogAsync(selection is not null ? "Procesar selección" : "Efectos y fundidos", content) != ContentDialogResult.Primary) return;
        data.GainDb = Value(gain); data.Invert = invert.IsChecked == true;
        data.LowDb = Value(low); data.MidDb = Value(mid); data.HighDb = Value(high);
        data.Compressor = compressor.IsChecked == true; data.ThresholdDb = Value(threshold, -18); data.Ratio = Value(ratio, 4);
        data.FadeInCurve = (FadeCurve)Math.Max(0, curveIn.SelectedIndex);
        data.FadeOutCurve = (FadeCurve)Math.Max(0, curveOut.SelectedIndex);
        ViewModel.ApplyEffects(data, Value(fadeIn), Value(fadeOut), allSelected);
    }

    private async void Normalize_Click(object sender, RoutedEventArgs e) => await ViewModel.NormalizeAsync();

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanExport) return;
        ViewModel.StopPlayback();
        var format = new ComboBox { Header = "Formato", ItemsSource = new[] { "WAV", "MP3", "FLAC", "OGG Vorbis" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var range = new ComboBox { Header = "Qué exportar", ItemsSource = ViewModel.HasSelection ? new[] { "Mezcla completa", "Selección temporal" } : new[] { "Mezcla completa" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var rate = new ComboBox { Header = "Frecuencia", ItemsSource = new[] { "44.1 kHz", "48 kHz", "88.2 kHz", "96 kHz", "176.4 kHz", "192 kHz" }, SelectedIndex = Math.Max(0, ViewModel.RateIndex), HorizontalAlignment = HorizontalAlignment.Stretch };
        var quality = new ComboBox { Header = "Profundidad", HorizontalAlignment = HorizontalAlignment.Stretch };
        void UpdateQuality()
        {
            quality.Header = format.SelectedIndex switch { 1 => "Bitrate", 2 => "Compresión sin pérdida (24 bits)", 3 => "Calidad Vorbis", _ => "Profundidad" };
            quality.ItemsSource = format.SelectedIndex switch
            {
                1 => new[] { "128 kbps", "192 kbps", "256 kbps", "320 kbps" },
                2 => new[] { "Rápida (0)", "Equilibrada (5)", "Máxima (8)" },
                3 => new[] { "Media (3)", "Alta (5)", "Muy alta (7)", "Máxima (9)" },
                _ => new[] { "16 bits PCM", "24 bits PCM", "32 bits flotante" }
            };
            quality.SelectedIndex = 1;
        }
        format.SelectionChanged += (_, _) => UpdateQuality(); UpdateQuality();
        var prevent = new CheckBox { Content = "Reducir nivel si supera −1 dBFS", IsChecked = true };
        var panel = new StackPanel { Spacing = 14, Width = 430 };
        foreach (var control in new FrameworkElement[] { format, range, rate, quality, prevent }) panel.Children.Add(control);
        panel.Children.Add(new TextBlock { Text = "Incluye volumen, paneo, mute, solo y efectos. El metrónomo queda fuera. MP3 usa como máximo 48 kHz.", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        if (await ShowEditorDialogAsync("Exportar audio", panel, "Elegir archivo…") != ContentDialogResult.Primary) return;
        var kind = (ExportFormat)format.SelectedIndex;
        string extension = "." + kind.ToString().ToLowerInvariant();
        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.MusicLibrary, SuggestedFileName = ViewModel.ProjectName + (range.SelectedIndex == 1 ? " - selección" : " - mezcla") };
        picker.FileTypeChoices.Add(kind.ToString(), new List<string> { extension });
        InitializeWithWindow.Initialize(picker, Handle);
        var file = await picker.PickSaveFileAsync();
        if (file is null) return;
        int q = Math.Max(0, quality.SelectedIndex);
        int setting = kind switch { ExportFormat.Mp3 => new[] { 128, 192, 256, 320 }[q], ExportFormat.Flac => new[] { 0, 5, 8 }[q], ExportFormat.Ogg => new[] { 3, 5, 7, 9 }[q], _ => 0 };
        int bits = kind == ExportFormat.Wav ? new[] { 16, 24, 32 }[q] : 24;
        var options = new ExportOptions(kind, ViewModels.MainViewModel.Rates[Math.Max(0, rate.SelectedIndex)], bits, setting, prevent.IsChecked == true);
        await ViewModel.ExportAsync(file.Path, range.SelectedIndex == 1, options);
    }

    private async void EditingHelp_Click(object sender, RoutedEventArgs e)
    {
        var text = new TextBlock { Width = 460, TextWrapping = TextWrapping.Wrap, Text =
            "1. Importa WAV, MP3, FLAC, OGG o M4A, o arrastra un archivo a una pista. Se convierte a la frecuencia del proyecto.\n\n" +
            "2. Haz clic en un clip para seleccionarlo. Arrástralo para moverlo y arrastra sus bordes para recortarlo. «Ajustar» alinea los movimientos con los tiempos.\n\n" +
            "Directo sobre el clip: los cuadros de las esquinas superiores crean fundidos (clic derecho sobre la curva elige la forma) y la línea amarilla sube o baja la ganancia (Mayús: fino; doble clic: teclear). Doble clic en el clip o F12 abre la vista de edición de onda.\n\n" +
            "3. Sitúa el cursor y pulsa S para dividir. Ctrl+D duplica; Supr elimina; Ctrl+X/C/V corta, copia y pega. Ctrl+Z/Y deshace y rehace hasta 50 ediciones.\n\n" +
            "4. «Efectos» abre amplificación, fundidos, inversión de polaridad, ecualizador y compresor. «Editar» incluye normalización y silencio del clip.\n\n" +
            "5. Mayús + arrastrar sobre la regla selecciona un intervalo. «Bucle» lo repite y «Exportar» permite guardar ese intervalo o la mezcla completa.\n\n" +
            "6. Ctrl+clic selecciona varios clips. Las flechas ← → los mueven (Ctrl: un compás; Mayús: 1 ms) y ↑ ↓ los pasan a otra pista. Alt+↑ ↓ cambia el orden de las pistas.\n\n" +
            "7. «Presets» aplica una combinación lista de ecualizador y compresor (Voz clara, Podcast, Bajo…) a los clips seleccionados. En «Efectos» puedes guardar los tuyos.\n\n" +
            "Zoom: Ctrl + rueda horizontal; Alt + rueda cambia la altura de las pistas. Los originales permanecen en Audio."
        };
        await ShowEditorDialogAsync("Cómo editar y exportar", new ScrollViewer { Content = text, MaxHeight = 470 }, "Entendido");
    }

    private async void MidiHelp_Click(object sender, RoutedEventArgs e)
    {
        var text = new TextBlock { Width = 460, TextWrapping = TextWrapping.Wrap, Text =
            "1. Conecta tu teclado MIDI y elígelo en «Audio › Teclado MIDI». Agrega una pista MIDI (Ctrl+Mayús+T) y elige su instrumento en la cabecera.\n\n" +
            "2. Lo que toques suena en la pista MIDI armada (●) o en la seleccionada. Pulsa Grabar (R): las notas quedan donde las escuchabas, con la latencia compensada. El pedal de sostén alarga las notas.\n\n" +
            "3. Doble clic en un clip MIDI (o E) abre el editor de notas: clic escribe una nota y arrastrar elige su duración; arrastra notas para moverlas y su borde derecho para alargarlas; clic derecho borra; Ctrl+arrastrar selecciona varias. Abajo se ajusta la velocidad (fuerza).\n\n" +
            "4. ↑ ↓ transponen las notas seleccionadas (Mayús: una octava), ← → las mueven, Q las cuantiza a la cuadrícula, Ctrl+D las duplica.\n\n" +
            "5. Sonido: el sintetizador integrado funciona sin instalar nada. Para instrumentos realistas elige un SoundFont (.sf2) General MIDI en «MIDI › Elegir SoundFont» (o arrástralo a la ventana).\n\n" +
            "También puedes importar y exportar archivos .mid. Al exportar audio, las pistas MIDI se incluyen en la mezcla."
        };
        await ShowEditorDialogAsync("Cómo usar MIDI", new ScrollViewer { Content = text, MaxHeight = 470 }, "Entendido");
    }
}

