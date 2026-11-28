using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace OndaStudio.App.Controls;

internal sealed class StartupWindow : Window
{
    private readonly TextBlock _status;
    private readonly ProgressBar _progress;
    private readonly Button _close;

    public StartupWindow()
    {
        Title = "Cargando Onda Studio";
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;

        var accent = (Brush)Application.Current.Resources["AccentFillBrush"];
        var contents = new StackPanel { Spacing = 14, Margin = new Thickness(36, 24, 36, 24), VerticalAlignment = VerticalAlignment.Center };
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 11 };
        brand.Children.Add(new FontIcon
        {
            Glyph = "\uE8D6", FontFamily = (FontFamily)Application.Current.Resources["IconFont"], FontSize = 24, Foreground = accent,
        });
        brand.Children.Add(new TextBlock
        {
            Text = "Onda Studio", FontSize = 27, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        contents.Children.Add(brand);
        _status = new TextBlock
        {
            Text = "Iniciando la aplicación…", Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 181, 202)),
            FontSize = 13, TextWrapping = TextWrapping.Wrap,
        };
        contents.Children.Add(_status);
        _progress = new ProgressBar { IsIndeterminate = true, Foreground = accent };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_progress, "Carga inicial de Onda Studio");
        contents.Children.Add(_progress);
        _close = new Button { Content = "Cerrar", Visibility = Visibility.Collapsed };
        _close.Click += (_, _) => Close();
        contents.Children.Add(_close);
        Content = new Border
        {
            RequestedTheme = ElementTheme.Dark,
            Background = new SolidColorBrush(Color.FromArgb(255, 18, 21, 29)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 47, 60, 80)),
            BorderThickness = new Thickness(1),
            Child = contents,
        };

        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = Math.Max(1, MainWindow.GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0);
        int width = Math.Min(display.Width, (int)(450 * scale));
        int height = Math.Min(display.Height, (int)(205 * scale));
        AppWindow.MoveAndResize(new RectInt32(display.X + (display.Width - width) / 2,
            display.Y + (display.Height - height) / 2, width, height));
    }

    public void LoadingProject() => _status.Text = "Abriendo el proyecto y preparando el audio…";

    public void ShowFailure()
    {
        _status.Text = "No se pudo iniciar Onda Studio. El detalle quedó en el registro de errores.";
        _progress.IsIndeterminate = false;
        _progress.Visibility = Visibility.Collapsed;
        _close.Visibility = Visibility.Visible;
    }
}
