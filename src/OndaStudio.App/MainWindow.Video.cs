using Microsoft.UI.Xaml;
using OndaStudio.App.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace OndaStudio.App;

public sealed partial class MainWindow
{
    private ReferenceVideoWindow? _videoWindow;

    private void InitializeReferenceVideo()
    {
        _timeline.AttachVideoLane(VideoLane, () => ShowReferenceVideo());
        ViewModel.ReferenceVideoPlaced += () =>
        {
            _timeline.Fit();
            ShowReferenceVideo();
        };
        ViewModel.ReferenceVideoChanged += () =>
        {
            if (_videoWindow is null) return;
            if (ViewModel.Project.Video is { } video && ViewModel.ProjectPath is { } path) _videoWindow.SetSource(path, video);
            else _videoWindow.Close();
        };
    }

    private async void ImportVideo_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEdit) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, Handle);
        if (await picker.PickSingleFileAsync() is { } chosen) await ViewModel.ImportReferenceVideoAsync(chosen.Path);
    }

    private void OpenVideo_Click(object sender, RoutedEventArgs e) => ShowReferenceVideo();

    internal ReferenceVideoWindow? ShowReferenceVideo()
    {
        if (ViewModel.Project.Video is not { } video || ViewModel.ProjectPath is not { } path) return null;
        if (_videoWindow is null)
        {
            var window = new ReferenceVideoWindow(ViewModel);
            _videoWindow = window;
            window.Closed += (_, _) => { if (_videoWindow == window) _videoWindow = null; };
        }
        _videoWindow.SetSource(path, video);
        _videoWindow.Activate();
        return _videoWindow;
    }
}
