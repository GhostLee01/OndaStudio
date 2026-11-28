using System.Text.Json;
using System.Text.Json.Serialization;
using OndaStudio.Core.Audio;

namespace OndaStudio.Core.Project;

/// <summary>Proyecto multipista. Se guarda como JSON (.onda) junto a su carpeta Audio.</summary>
public sealed class ProjectData
{
    public int FormatVersion { get; set; } = 1;
    public string Name { get; set; } = "Proyecto";
    public int SampleRate { get; set; } = 48000;
    public double Bpm { get; set; } = 120;
    public int BeatsPerBar { get; set; } = 4;
    public int BeatUnit { get; set; } = 4;
    public bool MetronomeOn { get; set; } = true;
    public double MetronomeVolume { get; set; } = 0.6;
    public int CountInBars { get; set; } = 1;
    public long Cursor { get; set; }
    public List<TrackData> Tracks { get; set; } = [];

    /// <summary>Archivos incorporados al proyecto (estén o no colocados en una pista).</summary>
    public List<MediaItem> Media { get; set; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReferenceVideo? Video { get; set; }
}

public enum MediaKind { Audio, Midi, Video }

/// <summary>Clase de pista: normal (audio o MIDI, con clips), bus auxiliar (recibe envíos) o grupo (recibe la salida de sus pistas).</summary>
public enum TrackKind { Normal, Bus, Group }

/// <summary>Envío de una pista a un bus: nivel y si se toma antes o después del volumen.</summary>
public sealed class SendData
{
    /// <summary>Id del bus que recibe el envío.</summary>
    public string Target { get; set; } = "";

    /// <summary>Nivel del envío en dB (−60 = apagado, hasta +6).</summary>
    public double LevelDb { get; set; }

    /// <summary>Pre-fader: después del EQ y el paneo, antes del volumen de la pista.</summary>
    public bool PreFader { get; set; }

    public SendData Clone() => new() { Target = Target, LevelDb = LevelDb, PreFader = PreFader };
}

/// <summary>Un archivo de la lista del proyecto; la ruta es relativa a su carpeta.</summary>
public sealed class MediaItem
{
    public string File { get; set; } = "";
    public string Name { get; set; } = "";
    public MediaKind Kind { get; set; }
}

/// <summary>Forma de la curva de un fundido.</summary>
public enum FadeCurve { Linear, Logarithmic, Exponential, SCurve }

public sealed class TrackData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Pista";

    /// <summary>1 = mono, 2 = estéreo.</summary>
    public int Channels { get; set; } = 1;

    /// <summary>Primera entrada del dispositivo que graba esta pista (0 = entrada 1).</summary>
    public int Input { get; set; }

    public double VolumeDb { get; set; }

    /// <summary>-1 (izquierda) a 1 (derecha).</summary>
    public double Pan { get; set; }

    public bool Mute { get; set; }
    public bool Solo { get; set; }
    public bool Armed { get; set; }

    /// <summary>
    /// Se escucha la entrada a través de la pista. No se guarda: al abrir un proyecto el micrófono
    /// no debe sonar de golpe por los altavoces (acople).
    /// </summary>
    [JsonIgnore]
    public bool Monitor { get; set; }

    public string Color { get; set; } = "#38BDF8";

    /// <summary>Pista MIDI: sus clips contienen notas y suenan con el sintetizador.</summary>
    public bool IsMidi { get; set; }

    /// <summary>Instrumento General MIDI (0–127) de una pista MIDI.</summary>
    public int Program { get; set; }

    /// <summary>Bloqueada: sus clips no se pueden cambiar ni se graba encima.</summary>
    public bool Locked { get; set; }

    /// <summary>Ecualizador de pista en dB: graves, medios y agudos.</summary>
    public double LowDb { get; set; }
    public double MidDb { get; set; }
    public double HighDb { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EffectRack? Rack { get; set; }

    /// <summary>Pista MIDI de batería (canal 10 de General MIDI).</summary>
    public bool Drums { get; set; }

    /// <summary>Formato 5: normal, bus o grupo (los buses y grupos son estéreo y no llevan clips).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TrackKind Kind { get; set; }

    /// <summary>Formato 5: id del bus o grupo al que sale la pista; null = Master.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Output { get; set; }

    /// <summary>Formato 5: envíos a buses.</summary>
    public List<SendData> Sends { get; set; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomationData? Automation { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CrossfadeData>? Crossfades { get; set; }

    [JsonIgnore]
    public bool IsBus => Kind != TrackKind.Normal;

    /// <summary>Si un clip puede ir en esta pista: audio en pistas de audio, MIDI en pistas MIDI y nada en buses.</summary>
    public bool Accepts(ClipData clip) => !IsBus && IsMidi == clip.IsMidi;

    public List<ClipData> Clips { get; set; } = [];
}

/// <summary>Una nota de un clip MIDI. Las posiciones son frames desde el origen del clip (como en un archivo de audio).</summary>
public sealed class MidiNote
{
    public long Start { get; set; }
    public long Length { get; set; }
    public int Key { get; set; } = 60;
    public int Velocity { get; set; } = 100;

    [JsonIgnore]
    public long End => Start + Length;

    public MidiNote Clone() => new() { Start = Start, Length = Length, Key = Key, Velocity = Velocity };
}

/// <summary>Un fragmento de un archivo de audio colocado en la línea de tiempo.</summary>
public sealed class ClipData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Identifica los fragmentos contiguos de una edición de onda.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WaveGroup { get; set; }
    public bool Muted { get; set; }
    public string? Name { get; set; }
    public double GainDb { get; set; }
    public bool Invert { get; set; }
    public long FadeIn { get; set; }
    public long FadeOut { get; set; }
    public FadeCurve FadeInCurve { get; set; }
    public FadeCurve FadeOutCurve { get; set; }
    public long EnvelopeOffset { get; set; }
    public long EnvelopeLength { get; set; }
    public double LowDb { get; set; }
    public double MidDb { get; set; }
    public double HighDb { get; set; }
    public bool Compressor { get; set; }
    public double ThresholdDb { get; set; } = -18;
    public double Ratio { get; set; } = 4;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomationData? Automation { get; set; }
    /// <summary>Ruta relativa a la carpeta del proyecto (vacía en los clips MIDI).</summary>
    public string File { get; set; } = "";

    /// <summary>Notas de un clip MIDI (null en los clips de audio).</summary>
    public List<MidiNote>? Notes { get; set; }

    [JsonIgnore]
    public bool IsMidi => Notes is not null;

    /// <summary>Posición en la línea de tiempo (frames).</summary>
    public long Start { get; set; }

    /// <summary>Desde qué frame del archivo empieza a sonar.</summary>
    public long Offset { get; set; }

    /// <summary>Duración en frames.</summary>
    public long Length { get; set; }

    [JsonIgnore]
    public long End => Start + Length;
}

public static class ProjectStore
{
    public const string Extension = ".onda";

    /// <summary>Extensión de Onda Studio 1.x: se sigue pudiendo abrir.</summary>
    public const string LegacyExtension = ".ondaproj";
    public const string AudioFolderName = "Audio";

    /// <summary>Versión del formato: 1 grabación, 2 edición y efectos, 3 MIDI, 4 Onda Studio 2.0, 5 buses, grupos y envíos.</summary>
    public const int CurrentVersion = 5;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string DefaultParentFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Onda Studio", "Proyectos");

    public static string FolderOf(string projectPath) => Path.GetDirectoryName(Path.GetFullPath(projectPath))!;

    public static string AudioFolder(string projectPath) => Path.Combine(FolderOf(projectPath), AudioFolderName);

    public static string Resolve(string projectPath, string relative) => Path.GetFullPath(Path.Combine(FolderOf(projectPath), relative));

    public static string MakeRelative(string projectPath, string fullPath) => Path.GetRelativePath(FolderOf(projectPath), fullPath);

    /// <summary>Crea la carpeta del proyecto (con nombre único), su carpeta Audio y el archivo .ondaproj.</summary>
    public static string CreateNew(string parentFolder, string name, ProjectData project)
    {
        Directory.CreateDirectory(parentFolder);
        string folder = Path.Combine(parentFolder, name);
        for (int i = 2; Directory.Exists(folder); i++) folder = Path.Combine(parentFolder, $"{name} ({i})");
        Directory.CreateDirectory(Path.Combine(folder, AudioFolderName));
        project.Name = Path.GetFileName(folder);
        string path = Path.Combine(folder, project.Name + Extension);
        Save(project, path);
        return path;
    }

    public static ProjectData Load(string path)
    {
        ProjectData project;
        using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)))
            project = JsonSerializer.Deserialize<ProjectData>(reader.ReadToEnd(), Options)
                ?? throw new InvalidDataException("El archivo de proyecto está vacío.");
        if (project.SampleRate < 8000 || project.SampleRate > 384000) throw new InvalidDataException("Frecuencia de proyecto no válida.");
        project.Bpm = Math.Clamp(project.Bpm, 20, 300);
        project.BeatsPerBar = Math.Clamp(project.BeatsPerBar, 1, 16);
        project.Tracks ??= [];
        project.Media ??= [];
        project.Video = project.Video?.Sanitize();
        project.Media.RemoveAll(m => m is null || string.IsNullOrWhiteSpace(m.File));
        if (project.FormatVersion is < 1 or > CurrentVersion) throw new InvalidDataException("Versión de proyecto no compatible.");
        project.BeatUnit = project.BeatUnit is 2 or 4 or 8 or 16 ? project.BeatUnit : 4;
        project.CountInBars = Math.Clamp(project.CountInBars, 0, 2);
        project.MetronomeVolume = Math.Clamp(project.MetronomeVolume, 0, 1);
        var ids = new HashSet<string>();
        foreach (var t in project.Tracks)
        {
            if (!ids.Add(t.Id)) throw new InvalidDataException("El proyecto contiene pistas con identificadores repetidos.");
            t.Channels = Math.Clamp(t.Channels, 1, 2);
            t.Input = Math.Max(0, t.Input);
            t.VolumeDb = Math.Clamp(t.VolumeDb, -60, 6);
            t.Pan = Math.Clamp(t.Pan, -1, 1);
            t.Program = Math.Clamp(t.Program, 0, 127);
            t.LowDb = Math.Clamp(t.LowDb, -18, 18); t.MidDb = Math.Clamp(t.MidDb, -18, 18); t.HighDb = Math.Clamp(t.HighDb, -18, 18);
            if (t.IsMidi) t.Channels = 2;
            t.Clips ??= [];
            t.Sends ??= [];
            t.Automation = t.Automation?.Sanitize(clip: false);
            t.Rack = t.Rack?.Sanitize();
            if (!Enum.IsDefined(t.Kind)) t.Kind = TrackKind.Normal;
            if (t.IsBus)
            {
                // Un bus solo suma lo que recibe: es estéreo y no graba ni lleva clips.
                t.IsMidi = false;
                t.Channels = 2;
                t.Armed = false;
                t.Clips.Clear();
            }
            foreach (var c in t.Clips)
            {
                if (c.Start < 0 || c.Offset < 0 || c.Length <= 0 || c.Start > long.MaxValue - c.Length || c.Offset > long.MaxValue - c.Length)
                    throw new InvalidDataException("El proyecto contiene un clip con posiciones no válidas.");
                c.GainDb = Math.Clamp(c.GainDb, -60, 24);
                c.LowDb = Math.Clamp(c.LowDb, -18, 18); c.MidDb = Math.Clamp(c.MidDb, -18, 18); c.HighDb = Math.Clamp(c.HighDb, -18, 18);
                c.ThresholdDb = Math.Clamp(c.ThresholdDb, -60, 0); c.Ratio = Math.Clamp(c.Ratio, 1, 20);
                c.FadeIn = Math.Max(0, c.FadeIn); c.FadeOut = Math.Max(0, c.FadeOut);
                if (!Enum.IsDefined(c.FadeInCurve)) c.FadeInCurve = FadeCurve.Linear;
                if (!Enum.IsDefined(c.FadeOutCurve)) c.FadeOutCurve = FadeCurve.Linear;
                if (t.IsMidi) c.Notes ??= [];
                else c.Notes = null;
                c.Automation = c.Automation?.Sanitize(clip: true);
                if (c.Notes is { } notes)
                {
                    notes.RemoveAll(n => n is null || n.Start < 0 || n.Length <= 0 || n.Start > long.MaxValue - n.Length);
                    foreach (var n in notes)
                    {
                        n.Key = Math.Clamp(n.Key, 0, 127);
                        n.Velocity = Math.Clamp(n.Velocity, 1, 127);
                    }
                    notes.Sort(MidiNoteOrder.Instance);
                }
            }
        }
        // Salidas y envíos a pistas que no existen, que no son buses o que formarían un ciclo se descartan.
        Routing.Sanitize(project);
        Crossfades.Update(project);
        return project;
    }

    public static bool IsProjectFile(string path) =>
        Path.GetExtension(path) is var e && (e.Equals(Extension, StringComparison.OrdinalIgnoreCase) || e.Equals(LegacyExtension, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// «Guardar como»: crea otro proyecto (carpeta nueva en <paramref name="parentFolder"/>) y copia los archivos
    /// que usa. El proyecto de origen no se toca. Devuelve la ruta del .onda nuevo.
    /// </summary>
    public static string SaveAs(ProjectData project, string sourcePath, string parentFolder, string name)
    {
        var copy = JsonSerializer.Deserialize<ProjectData>(JsonSerializer.Serialize(project, Options), Options)!;
        copy.FormatVersion = CurrentVersion;
        string path = CreateNew(parentFolder, name, copy);
        var files = copy.Tracks.SelectMany(t => t.Clips).Select(c => c.File).Concat(copy.Media.Select(m => m.File))
            .Concat(copy.Video is { } video ? [video.File] : [])
            .Where(f => !string.IsNullOrEmpty(f) && !Path.IsPathRooted(f)).Distinct(StringComparer.OrdinalIgnoreCase);
        string root = FolderOf(path) + Path.DirectorySeparatorChar;
        foreach (string relative in files)
        {
            string from = Resolve(sourcePath, relative), to = Resolve(path, relative);
            if (!File.Exists(from) || !to.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to, overwrite: false);
        }
        return path;
    }

    /// <summary>Guarda de forma atómica (archivo temporal + reemplazo): un corte nunca deja el proyecto a medias.</summary>
    public static void Save(ProjectData project, string path)
    {
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(project, Options));
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < 3 && ex is IOException or UnauthorizedAccessException
                    && (ex.HResult & 0xffff) is 5 or 32 or 33)
                {
                    Thread.Sleep(20 * (attempt + 1));
                }
            }
        }
        finally
        {
            try { File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>Orden de las notas: por inicio y luego por altura.</summary>
public sealed class MidiNoteOrder : IComparer<MidiNote>
{
    public static MidiNoteOrder Instance { get; } = new();

    public int Compare(MidiNote? a, MidiNote? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return -1;
        if (b is null) return 1;
        int c = a.Start.CompareTo(b.Start);
        return c != 0 ? c : a.Key.CompareTo(b.Key);
    }
}
