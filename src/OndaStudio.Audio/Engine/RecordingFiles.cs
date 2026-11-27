using System.Diagnostics;
using OndaStudio.Core.Audio;

namespace OndaStudio.Audio.Engine;

/// <summary>
/// Nombres de las tomas y marcas de "grabación en curso". Si el programa se cierra de golpe,
/// la marca queda en la carpeta y en el siguiente arranque se repara el WAV.
/// </summary>
/// <summary>Toma reparada tras un cierre inesperado.</summary>
public sealed record RecoveredTake(string Path, string? TrackId, long PunchIn);

public static class RecordingFiles
{
    private const string MarkerSuffix = ".grabando";

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Onda Studio", "Grabaciones");

    public static string NewTakePath(string folder, string baseName = "Toma")
    {
        Directory.CreateDirectory(folder);
        foreach (char bad in Path.GetInvalidFileNameChars()) baseName = baseName.Replace(bad, '_');
        string stamp = DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss");
        string path = Path.Combine(folder, $"{baseName} {stamp}.wav");
        for (int i = 2; File.Exists(path) || File.Exists(path + MarkerSuffix); i++)
            path = Path.Combine(folder, $"{baseName} {stamp} ({i}).wav");
        return path;
    }

    /// <summary>Marca «grabando»: proceso, pista y punto de grabación, para recolocar la toma si hay un corte.</summary>
    public static void CreateMarker(string wavPath, string? trackId = null, long punchIn = 0)
    {
        string marker = wavPath + MarkerSuffix;
        File.WriteAllLines(marker, [Environment.ProcessId.ToString(), trackId ?? "", punchIn.ToString()]);
        File.SetAttributes(marker, FileAttributes.Hidden);
    }

    public static void DeleteMarker(string wavPath)
    {
        try
        {
            File.Delete(wavPath + MarkerSuffix);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// Busca tomas interrumpidas (marca sin proceso vivo), repara sus encabezados y las devuelve
    /// con la pista y el punto de grabación anotados.
    /// </summary>
    public static IReadOnlyList<RecoveredTake> RecoverInterrupted(string folder)
    {
        var recovered = new List<RecoveredTake>();
        if (!Directory.Exists(folder)) return recovered;
        foreach (string marker in Directory.EnumerateFiles(folder, "*.wav" + MarkerSuffix))
        {
            string wav = marker[..^MarkerSuffix.Length];
            if (IsOwnedByLiveProcess(marker)) continue;
            try
            {
                if (File.Exists(wav) && new FileInfo(wav).Length > 44)
                {
                    WavFile.Repair(wav);
                    string[] lines = File.ReadAllLines(marker);
                    string? trackId = lines.Length > 1 && lines[1].Length > 0 ? lines[1] : null;
                    long punchIn = lines.Length > 2 && long.TryParse(lines[2], out long p) ? p : 0;
                    recovered.Add(new RecoveredTake(wav, trackId, punchIn));
                }
                File.SetAttributes(marker, FileAttributes.Normal);
                File.Delete(marker);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"No se pudo recuperar {wav}: {ex.Message}");
            }
        }
        return recovered;
    }

    private static bool IsOwnedByLiveProcess(string marker)
    {
        try
        {
            string first = File.ReadLines(marker).FirstOrDefault() ?? "";
            if (!int.TryParse(first.Trim(), out int pid) || pid == Environment.ProcessId) return false;
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.ProcessName.Contains("OndaStudio", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
