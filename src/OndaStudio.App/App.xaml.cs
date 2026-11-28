using Microsoft.UI.Xaml;
using OndaStudio.App.Controls;
using OndaStudio.App.Services;
using OndaStudio.Audio;
using WinRT.Interop;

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

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // OndaStudio.exe --selftest "carpeta": prueba automática con el dispositivo simulado.
        string[] argv = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(argv, "--selftest");
        string? selfTestFolder = i < 0 ? null : i + 1 < argv.Length ? argv[i + 1] : Path.Combine(Path.GetTempPath(), "OndaStudio-autoprueba");
        var startup = new StartupWindow();
        bool handoff = false;
        startup.Closed += (_, _) => { if (!handoff) Exit(); };
        startup.Activate();

        try
        {
            // Cede el hilo para que WinUI pinte la ventana antes de abrir dispositivos y proyecto.
            await Task.Delay(180);
            startup.LoadingProject();
            if (selfTestFolder is not null)
            {
                Directory.CreateDirectory(selfTestFolder);
                await WindowCapture.SavePngAsync(WindowNative.GetWindowHandle(startup), Path.Combine(selfTestFolder, "00-carga-inicial.png"));
            }

            _window = new MainWindow();
            if (selfTestFolder is not null) _window.ViewModel.EnableSelfTestMode(selfTestFolder, SimulatedInput.Tone);
            await _window.ViewModel.InitializeAsync();

            _window.PlaceOnScreen(restore: selfTestFolder is null);
            _window.Activate();
            await _window.Initialized.Task;
            handoff = true;
            startup.Close();
            if (selfTestFolder is not null) _ = SelfTest.RunAsync(_window, selfTestFolder);
        }
        catch (Exception ex)
        {
            Log.Write($"No se pudo iniciar Onda Studio: {ex}");
            _window?.Close();
            startup.ShowFailure();
        }
    }
}
