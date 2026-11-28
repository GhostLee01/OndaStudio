using System.Globalization;
using System.Text.Json;

namespace OndaStudio.Audio.Files;

public sealed partial class AudioFiles
{
    /// <summary>Crea un video H.264 sin audio, de tiempo cero y velocidad de cuadros fija, para el visor de Windows.</summary>
    public async Task<double> PrepareReferenceVideoAsync(string source, string destination, CancellationToken cancellation = default,
        MediaSourceInfo? inspection = null)
    {
        inspection ??= await InspectAsync(source, cancellation).ConfigureAwait(false);
        if (!inspection.HasVideo) throw new InvalidDataException("El archivo no contiene una pista de video.");
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp.mp4";
        try
        {
            await RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-protocol_whitelist", LocalProtocols,
                "-i", Path.GetFullPath(source), "-map", "0:V:0", "-an", "-sn", "-dn",
                "-vf", "setpts=PTS-STARTPTS,fps=30,scale=w='max(2,min(1280,iw))':h='max(2,min(720,ih))':force_original_aspect_ratio=decrease:force_divisible_by=2:reset_sar=1",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-movflags", "+faststart",
                "-f", "mp4", temporary], cancellation).ConfigureAwait(false);
            string json = await RunAsync("ffprobe", ["-v", "error", "-show_entries", "format=duration", "-of", "json", temporary], cancellation)
                .ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("format", out var format) || !format.TryGetProperty("duration", out var duration)
                || !double.TryParse(duration.GetString(), CultureInfo.InvariantCulture, out double seconds) || !double.IsFinite(seconds) || seconds <= 0)
                throw new InvalidDataException("El video de referencia quedó sin fotogramas.");
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
            return seconds;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
