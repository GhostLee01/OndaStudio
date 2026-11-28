using Microsoft.UI.Xaml;
using OndaStudio.App.Controls;

namespace OndaStudio.App;

public sealed partial class MainWindow
{
    private BatchWindow? _batchWindow;
    private void Batch_Click(object sender, RoutedEventArgs e) => OpenBatch();

    internal BatchWindow OpenBatch()
    {
        if (_batchWindow is null)
        {
            var window = new BatchWindow(ViewModel);
            _batchWindow = window;
            window.Closed += (_, _) => { if (_batchWindow == window) _batchWindow = null; };
        }
        _batchWindow.RefreshFavorites();
        _batchWindow.Activate();
        return _batchWindow;
    }
}
