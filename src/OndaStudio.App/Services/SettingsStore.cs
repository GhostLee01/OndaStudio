using System.Text.Json;
using System.Text.Json.Serialization;
using OndaStudio.Audio;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;

namespace OndaStudio.App.Services;

/// <summary>Posición y tamaño de la ventana (píxeles físicos) para abrirla donde se dejó.</summary>
public sealed record WindowPlacement(int X, int Y, int Width, int Height, bool Maximized);

/// <summary>Preferencias del equipo (se guardan en %LOCALAPPDATA%\OndaStudio\settings.json).</summary>
public sealed class AppSettings
{
    public AudioBackend Backend { get; set; } = AudioBackend.WasapiShared;
    public string? InputDeviceId { get; set; }
    public string? AsioDriver { get; set; }
    public string? OutputDeviceId { get; set; }
    public double BufferMs { get; set; } = 10;

    /// <summary>Con búfer automático (<see cref="BufferMs"/> = 0): el menor tamaño que este equipo sostuvo sin cortes.</summary>
    public double AutoBufferMs { get; set; }
    public SampleFormat Format { get; set; } = SampleFormat.Pcm24;

    /// <summary>Ajuste fino de la compensación de latencia (ms). Positivo = la toma se adelanta.</summary>
    public double LatencyOffsetMs { get; set; }

    public int DefaultSampleRate { get; set; } = 48000;
    public string ProjectsFolder { get; set; } = ProjectStore.DefaultParentFolder;
    public string? LastProjectPath { get; set; }
    public bool LimitEnabled { get; set; }
    public int LimitMinutes { get; set; } = 60;

    /// <summary>Teclado MIDI elegido (por nombre: el número cambia al conectar otros).</summary>
    public string? MidiInputName { get; set; }

    /// <summary>SoundFont (.sf2) para las pistas MIDI; vacío = sintetizador integrado.</summary>
    public string? SoundFontPath { get; set; }

    /// <summary>Dónde estaba la ventana al cerrar.</summary>
    public WindowPlacement? Window { get; set; }

    /// <summary>Presets de edición guardados por el usuario.</summary>
    public List<OndaStudio.Core.Editing.EffectPreset> UserPresets { get; set; } = [];
    public List<RackFavorite> RackFavorites { get; set; } = [];
    public List<VstPlugin> VstPlugins { get; set; } = [];
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OndaStudio");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Write($"No se pudieron leer las preferencias: {ex.Message}");
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, Options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"No se pudieron guardar las preferencias: {ex.Message}");
        }
    }
}

/// <summary>Registro sencillo de errores en %LOCALAPPDATA%\OndaStudio\onda.log.</summary>
public static class Log
{
    private static readonly object Gate = new();

    public static string FilePath => Path.Combine(SettingsStore.Folder, "onda.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(SettingsStore.Folder);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch
        {
        }
    }
}
