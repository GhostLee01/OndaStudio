using Microsoft.UI.Xaml;
using OndaStudio.App.Services;
using OndaStudio.Audio;

namespace OndaStudio.App;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => Log.Write($"Error no controlado: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"Error no controlado (dominio): {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Write($"Tarea sin observar: {e.Exception}");
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();

        // OndaStudio.exe --selftest "carpeta": prueba automática con el dispositivo simulado.
        string[] argv = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(argv, "--selftest");
        string? selfTestFolder = null;
        if (i >= 0)
        {
            selfTestFolder = i + 1 < argv.Length ? argv[i + 1] : Path.Combine(Path.GetTempPath(), "OndaStudio-autoprueba");
            Directory.CreateDirectory(selfTestFolder);
            _window.ViewModel.EnableSelfTestMode(selfTestFolder, SimulatedInput.Tone);
        }

        // Dentro de la pantalla: donde se dejó la última vez, centrada o maximizada si la pantalla es chica.
        // (La autoprueba no usa ni guarda la posición del usuario.) Se hace antes de mostrarla para que no salte.
        _window.PlaceOnScreen(restore: selfTestFolder is null);
        _window.Activate();
        if (selfTestFolder is not null) _ = SelfTest.RunAsync(_window, selfTestFolder);
    }
}
