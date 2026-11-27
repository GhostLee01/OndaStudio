using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OndaStudio.App.Controls;
using OndaStudio.App.ViewModels;
using OndaStudio.Core.Project;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace OndaStudio.App;

/// <summary>Onda Studio 2.0: vistas, panel lateral, pestañas de pista, zoom y guardado.</summary>
public sealed partial class MainWindow
{
    private void InitializeV2()
    {
        TrackHeader.Owner = ViewModel;
        TrackHeader.FocusTimeline = () => OverlayCanvas.Focus(FocusState.Programmatic);
        Side.Attach(ViewModel);
        Side.AddRequested += AddMediaFiles;
        Side.EffectInvoked += id => _ = ApplyEffectAsync(id);
        WaveEditor.Attach(ViewModel);
        WaveEditor.EffectsRequested += () => _ = ShowEffectsAsync();
        ViewModel.ViewModeChanged += ShowCurrentView;
        ViewModel.TrackDeleteRequested += track => _ = ConfirmAndDeleteAsync(track);
        ViewModel.TrackFxRequested += track => _ = ShowTrackEffectsAsync(track);
    }

    public Controls.SidePanel SidePanel => Side;

    public WaveEditorView Editor => WaveEditor;

    // ---------- vistas ----------

    private void ShowCurrentView()
    {
        bool editor = ViewModel.IsEditorView;
        bool changed = (EditorViewHost.Visibility == Visibility.Visible) != editor;
        MultitrackView.Visibility = editor ? Visibility.Collapsed : Visibility.Visible;
        EditorViewHost.Visibility = editor ? Visibility.Visible : Visibility.Collapsed;
        MultitrackToggle.IsChecked = !editor;
        EditorToggle.IsChecked = editor;
        if (!changed) return;
        _timeline.CancelDrag();
        WaveEditor.Cancel();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (editor) WaveEditor.FocusWave();
            else
            {
                _timeline.InvalidateAll();
                OverlayCanvas.Focus(FocusState.Programmatic);
            }
        });
    }

    private void Multitrack_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowMultitrack();
        ShowCurrentView();
    }

    private void Editor_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowEditor();
        ShowCurrentView();
    }

    private void ToggleView_Click(object sender, RoutedEventArgs e) => ViewModel.ToggleView();

    private void PanelToggle_Click(object sender, RoutedEventArgs e) => ShowSidePanel(PanelToggle.IsChecked == true);

    private void PanelMenu_Click(object sender, RoutedEventArgs e) => ShowSidePanel(Side.Visibility != Visibility.Visible);

    private void ShowSidePanel(bool show)
    {
        Side.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PanelToggle.IsChecked = show;
        if (!show) Side.StopPreview();
    }

    private void TrackTab_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.TrackTab = ReferenceEquals(sender, EqTab) ? 1 : ReferenceEquals(sender, BusTab) ? 2 : 0;
        VolTab.IsChecked = ViewModel.TrackTab == 0;
        EqTab.IsChecked = ViewModel.TrackTab == 1;
        BusTab.IsChecked = ViewModel.TrackTab == 2;
    }

    // ---------- zoom ----------

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomHorizontal(closer: true);

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomHorizontal(closer: false);

    private void ZoomHorizontal(bool closer)
    {
        if (ViewModel.IsEditorView)
        {
            if (closer) WaveEditor.ZoomIn();
            else WaveEditor.ZoomOut();
        }
        else if (closer) _timeline.ZoomIn();
        else _timeline.ZoomOut();
    }

    private void ZoomVerticalIn_Click(object sender, RoutedEventArgs e) => ZoomVertical(closer: true);

    private void ZoomVerticalOut_Click(object sender, RoutedEventArgs e) => ZoomVertical(closer: false);

    private void ZoomVertical(bool closer)
    {
        if (ViewModel.IsEditorView) WaveEditor.ZoomVertical(closer);
        else ViewModel.LaneHeight += closer ? 16 : -16;
    }

    private void ZoomSelection_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsEditorView) WaveEditor.ZoomToSelection();
        else _timeline.ZoomToSelection();
    }

    private void ZoomFit_Click(object sender, RoutedEventArgs e) => FitCurrentView();

    private void FitCurrentView()
    {
        if (ViewModel.IsEditorView) WaveEditor.Fit();
        else _timeline.Fit();
    }

    // ---------- efectos ----------

    /// <summary>Botón FX de una pista: la vista numérica sobre todos sus clips de audio.</summary>
    private async Task ShowTrackEffectsAsync(TrackViewModel track)
    {
        var clips = track.Clips.Where(c => !c.IsMidi).ToList();
        if (clips.Count == 0)
        {
            ViewModel.StatusMessage(track.IsMidi ? "Los efectos de clip son para pistas de audio." : "La pista no tiene clips de audio todavía.");
            return;
        }
        if (track.Locked)
        {
            ViewModel.StatusMessage("La pista está bloqueada: quita el candado para cambiarla.");
            return;
        }
        ViewModel.ClearClipSelection();
        ViewModel.SelectClip(track, clips[0]);
        foreach (var clip in clips.Skip(1)) ViewModel.ToggleClipSelection(track, clip);
        await ShowEffectsAsync(allSelected: true);
    }

    /// <summary>Un efecto del árbol, sobre <paramref name="target"/> o sobre la selección actual.</summary>
    private async Task ApplyEffectAsync(string id, ClipView? target = null)
    {
        if (target is not null && ViewModel.TrackOf(target) is { } owner && !ViewModel.IsClipSelected(target.Data.Id))
        {
            ViewModel.ClearClipSelection();
            ViewModel.SelectClip(owner, target);
        }
        if (ViewModel.SelectedClip is not { IsMidi: false } clip)
        {
            ViewModel.StatusMessage("Selecciona un clip de audio para aplicar el efecto.");
            return;
        }
        switch (id)
        {
            case "normalize": await ViewModel.NormalizeAsync(); break;
            case "invert": ViewModel.ToggleInvert(); break;
            case "fadein": ViewModel.ApplyFade(clip, fadeIn: true); break;
            case "fadeout": ViewModel.ApplyFade(clip, fadeIn: false); break;
            default: await ShowEffectsAsync(allSelected: ViewModel.SelectedClips.Count > 1); break;
        }
    }

    // ---------- archivos y guardado ----------

    private static readonly string[] MediaExtensions =
        [.. Audio.Files.AudioFiles.Extensions, .. Audio.Midi.MidiFiles.Extensions, ".mp4", ".mkv", ".mov"];

    private async void AddMediaFiles()
    {
        if (!ViewModel.CanEdit) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
        foreach (string extension in MediaExtensions) picker.FileTypeFilter.Add(extension);
        InitializeWithWindow.Initialize(picker, Handle);
        foreach (var file in await picker.PickMultipleFilesAsync()) await ViewModel.AddMediaAsync(file.Path);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SaveNow();
        ViewModel.StatusMessage("Proyecto guardado");
    }

    private async void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEdit) return;
        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.MusicLibrary, SuggestedFileName = ViewModel.ProjectName + " - copia" };
        picker.FileTypeChoices.Add("Proyecto de Onda Studio", new List<string> { ProjectStore.Extension });
        InitializeWithWindow.Initialize(picker, Handle);
        if (await picker.PickSaveFileAsync() is not { } file) return;
        // El selector crea un archivo vacío; el proyecto va en su propia carpeta con ese nombre.
        string parent = Path.GetDirectoryName(file.Path)!, name = Path.GetFileNameWithoutExtension(file.Path);
        try
        {
            if (new FileInfo(file.Path) is { Exists: true, Length: 0 }) File.Delete(file.Path);
        }
        catch (IOException ex)
        {
            Services.Log.Write($"No se pudo quitar el archivo vacío del selector: {ex.Message}");
        }
        await ViewModel.SaveAsAsync(parent, name);
        _timeline.Fit();
    }
}
