using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using NAudio.Wave;
using OndaStudio.Audio.Engine;
using OndaStudio.Audio.Vst3;
using OndaStudio.Audio.Midi;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Midi;
using OndaStudio.Core.Mixing;
using OndaStudio.Core.Project;

namespace OndaStudio.Audio.Files;

public enum ExportFormat { Wav, Mp3, Flac, Ogg }
public sealed record ExportOptions(ExportFormat Format, int SampleRate = 48000, int Bits = 24, int Quality = 192, bool PreventClipping = true);
public sealed record ExportResult(string Path, double Peak, double AttenuationDb);
public sealed record MediaInfo(int SampleRate, int Channels, double Seconds);
public sealed record MediaSourceInfo(MediaInfo? Audio, bool HasVideo, string? AudioCodec, string? Container);

/// <summary>Conversiones fuera del hilo de audio, con archivos temporales y publicación atómica.</summary>
public sealed partial class AudioFiles(string toolsFolder)
{
    private const string LocalProtocols = "file,crypto,data";
    public bool IsAvailable => File.Exists(Path.Combine(toolsFolder, "ffmpeg.exe")) && File.Exists(Path.Combine(toolsFolder, "ffprobe.exe"));

    private async Task<string> RunAsync(string tool, IEnumerable<string> arguments, CancellationToken cancellation)
    {
        string executable = Path.Combine(toolsFolder, tool + ".exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("Faltan los conversores de audio (ffmpeg.exe y ffprobe.exe en la carpeta tools junto a la aplicación). Vuelve a compilar o copia esa carpeta.", executable);
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("No se pudo iniciar el conversor.");
        var errors = process.StandardError.ReadToEndAsync(cancellation);
        var output = process.StandardOutput.ReadToEndAsync(cancellation);
        try
        {
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
            string detail = await errors.ConfigureAwait(false);
            string result = await output.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidDataException("No se pudo convertir el audio. " + detail[..Math.Min(detail.Length, 1600)]);
            return result;
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            try { await Task.WhenAll(errors, output).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    public async Task<MediaInfo> ProbeAsync(string path, CancellationToken cancellation = default)
    {
        var info = await InspectAsync(path, cancellation).ConfigureAwait(false);
        return info.Audio ?? throw new InvalidDataException("El archivo no contiene una pista de audio.");
    }

    /// <summary>Identifica las pistas por contenido. La portada de un archivo de audio no cuenta como video.</summary>
    public async Task<MediaSourceInfo> InspectAsync(string path, CancellationToken cancellation = default)
    {
        var json = await RunAsync("ffprobe", ["-v", "error", "-protocol_whitelist", LocalProtocols,
            "-show_entries", "stream=codec_type,codec_name,sample_rate,channels:stream_disposition=attached_pic:format=format_name,duration",
            "-of", "json", Path.GetFullPath(path)], cancellation).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        double seconds = 0;
        string? container = null, codec = null;
        if (document.RootElement.TryGetProperty("format", out var format))
        {
            if (format.TryGetProperty("duration", out var duration))
                double.TryParse(duration.GetString(), CultureInfo.InvariantCulture, out seconds);
            if (format.TryGetProperty("format_name", out var name)) container = name.GetString();
        }
        bool hasVideo = false;
        MediaInfo? audio = null;
        foreach (var stream in document.RootElement.GetProperty("streams").EnumerateArray())
        {
            if (!stream.TryGetProperty("codec_type", out var type)) continue;
            if (type.GetString() == "video" && !(stream.TryGetProperty("disposition", out var disposition)
                && disposition.TryGetProperty("attached_pic", out var picture) && picture.GetInt32() != 0))
                hasVideo = true;
            if (type.GetString() != "audio" || audio is not null) continue;
            if (stream.TryGetProperty("codec_name", out var encoding)) codec = encoding.GetString();
            int sampleRate = stream.TryGetProperty("sample_rate", out var rate)
                && int.TryParse(rate.GetString(), CultureInfo.InvariantCulture, out int parsedRate) ? parsedRate : 0;
            int channels = stream.TryGetProperty("channels", out var count) ? count.GetInt32() : 0;
            audio = new MediaInfo(sampleRate, channels, seconds);
        }
        return new MediaSourceInfo(audio, hasVideo, codec, container);
    }

    public async Task<WavInfo> ImportAsync(string source, string destination, int rate, int? channels = null,
        CancellationToken cancellation = default, MediaSourceInfo? inspection = null)
    {
        if (File.Exists(destination)) throw new IOException("El archivo de destino ya existe.");
        inspection ??= await InspectAsync(source, cancellation).ConfigureAwait(false);
        var info = inspection.Audio ?? throw new InvalidDataException("El archivo no contiene una pista de audio.");
        int ch = channels ?? Math.Clamp(info.Channels, 1, 2);
        string filter = "aresample=" + rate.ToString(CultureInfo.InvariantCulture) + ":first_pts=0";
        // Vorbis puede entregar un último bloque más corto que la duración indicada por
        // el contenedor. Conserva esa duración en la línea de tiempo rellenando la cola.
        if (inspection.Container == "ogg" && inspection.AudioCodec == "vorbis" && info.Seconds > 0 && double.IsFinite(info.Seconds))
            filter += ",apad=whole_dur=" + info.Seconds.ToString("R", CultureInfo.InvariantCulture);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp.wav";
        try
        {
            await RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-protocol_whitelist", LocalProtocols, "-i", Path.GetFullPath(source),
                "-map", "0:a:0", "-vn", "-ar", rate.ToString(CultureInfo.InvariantCulture), "-ac", ch.ToString(CultureInfo.InvariantCulture),
                "-af", filter,
                "-c:a", "pcm_f32le", "-f", "wav", temporary], cancellation).ConfigureAwait(false);
            var wav = WavFile.ReadInfo(temporary);
            if (wav.Frames == 0) throw new InvalidDataException("El archivo de audio está vacío.");
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
            return WavFile.ReadInfo(destination);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static TrackSetup[] Setups(ProjectData project, string projectPath) =>
        project.Tracks.Select(t => new TrackSetup(t.Id, t.IsMidi || t.IsBus ? 2 : t.Channels,
            t.IsMidi || t.IsBus ? [] : t.Clips.Select(c => new ClipSource(ProjectStore.Resolve(projectPath, c.File), c.Start, c.Offset, c.Length, c)).ToArray(),
            new TrackMix { Gain = GainOf(t.VolumeDb), Pan = (float)t.Pan, Mute = t.Mute, Solo = t.Solo,
                LowDb = (float)t.LowDb, MidDb = (float)t.MidDb, HighDb = (float)t.HighDb,
                Rack = CreateRack(t, project.SampleRate, project.Bpm) },
            t.IsMidi && !t.IsBus ? MidiSetup(t) : null,
            RoutingOf(t), t.Automation, CrossfadeSpans(t))).ToArray();

    public static CrossfadeSpan[]? CrossfadeSpans(TrackData track) =>
        track.Crossfades is { Count: > 0 } ? Crossfades.Find(track).Where(span => span.Enabled).ToArray() : null;

    /// <summary>Ganancia lineal de un volumen en dB (−60 dB o menos = silencio).</summary>
    public static float GainOf(double db) => db <= -60 ? 0f : (float)Math.Pow(10, db / 20);

    /// <summary>Ruteo de una pista tal como lo usa el motor (los niveles de envío se crean nuevos).</summary>
    public static TrackRouting RoutingOf(TrackData track, Func<SendData, SendMix>? mixFor = null) =>
        new(track.IsBus, track.Output, track.Sends.Select(s => new SendSetup(s.Target, mixFor?.Invoke(s) ?? NewSendMix(s))).ToArray());

    public static SendMix NewSendMix(SendData send) => new() { Level = GainOf(send.LevelDb), PreFader = send.PreFader };

    /// <summary>Instrumento y clips de una pista MIDI tal como los usa el motor.</summary>
    public static MidiTrackSetup MidiSetup(TrackData track) => new(track.Program, track.Drums,
        track.Clips.Where(c => c.Notes is not null).Select(c => new MidiClipSource(c.Start, c.Offset, c.Length, c.Notes!, c.Muted)).ToArray());

    public static float MeasurePeak(ClipSource source, int channels, CancellationToken cancellation = default)
    {
        using var reader = new TrackReader(channels, [source]);
        var buffer = new float[8192 * channels];
        float peak = 0;
        for (long position = source.Start; position < source.Start + source.Length; position += 8192)
        {
            cancellation.ThrowIfCancellationRequested();
            var span = buffer.AsSpan(0, (int)Math.Min(8192, source.Start + source.Length - position) * channels);
            reader.Read(position, span);
            foreach (float value in span) peak = Math.Max(peak, Math.Abs(value));
        }
        return peak;
    }

    /// <summary>
    /// Mezcla exacta desde disco, sin metrónomo. Usa el mismo grafo de mezcla que la reproducción
    /// (lector, EQ, paneo, buses, grupos y envíos), así el archivo suena igual que lo que se escucha.
    /// </summary>
    public static double RenderMix(ProjectData project, string projectPath, string destination, long from, long to,
        IProgress<double>? progress = null, CancellationToken cancellation = default, SynthFactory? synths = null)
    {
        synths ??= SynthFactory.BuiltIn;
        if (from < 0 || to <= from) throw new ArgumentException("Selecciona un intervalo de audio válido.");
        var setups = Setups(project, projectPath);
        using var monoVst = new VstOfflineScope(project.SampleRate, 1, cancellation);
        using var stereoVst = new VstOfflineScope(project.SampleRate, 2, cancellation);
        // Las pistas MIDI se sintetizan aquí mismo, con un sintetizador propio para la exportación.
        var tracks = setups.Select(s => new TrackPlayback(s, 1, project.SampleRate, s.Midi is not null ? synths.Create(project.SampleRate) : null)).ToArray();
        try
        {
            var graph = new MixGraph(tracks, project.SampleRate);
            graph.UpdateAudibility();
            for (int i = 0; i < tracks.Length; i++)
            {
                if (!graph.IsAudible(i)) continue;
                if (project.Tracks[i].Rack is { Bypassed: false } rack && rack.Effects.Any(e => !e.Bypassed && e.Vst is not null))
                {
                    int channels = tracks[i].Channels;
                    tracks[i].Mix.Rack = new RackProcessor(rack, project.SampleRate, channels, project.Bpm,
                        external: (channels == 1 ? monoVst : stereoVst).Create);
                }
                if (tracks[i].IsMidi || tracks[i].IsBus) continue;
                foreach (var source in tracks[i].Setup.Clips.Where(c => c.Edits?.Muted != true && c.Start < to && c.Start + c.Length > from))
                {
                    if (!File.Exists(source.Path)) throw new FileNotFoundException("Falta un archivo del proyecto. No se exportó una mezcla incompleta.", source.Path);
                    var info = WavFile.ReadInfo(source.Path);
                    if (info.SampleRate != project.SampleRate || source.Offset + source.Length > info.Frames)
                        throw new InvalidDataException("Un archivo del proyecto está truncado o tiene otra frecuencia: " + source.Path);
                }
            }
            var reader = new OfflineSource();
            var mix = new float[MixGraph.MaxChunk * 2];
            double peak = 0;
            using var writer = new WavWriter(destination, project.SampleRate, 2, SampleFormat.Float32);
            // Pre-roll limitado para estabilizar los filtros en exportaciones de selección.
            long start = Math.Max(0, from - Math.Max(project.SampleRate, RackTailFrames(project)));
            for (long position = start; position < to;)
            {
                cancellation.ThrowIfCancellationRequested();
                int frames = (int)Math.Min(MixGraph.MaxChunk, to - position);
                if (position < from) frames = (int)Math.Min(frames, from - position);
                var samples = mix.AsSpan(0, frames * 2);
                samples.Clear();
                reader.Position = position;
                graph.Process(samples, frames, reader, position);
                if (position >= from)
                {
                    foreach (float sample in samples) peak = Math.Max(peak, Math.Abs(sample));
                    writer.Write(samples);
                    progress?.Report((double)(position + frames - from) / (to - from));
                }
                position += frames;
            }
            return peak;
        }
        finally { foreach (var track in tracks) track.Dispose(); }
    }

    /// <summary>Señal de las pistas para la exportación: directo del disco o del sintetizador, sin anillos.</summary>
    private sealed class OfflineSource : IMixSource
    {
        private readonly float[] _left = new float[MixGraph.MaxChunk];
        private readonly float[] _right = new float[MixGraph.MaxChunk];

        public long Position { get; set; }

        public bool Fill(TrackPlayback track, Span<float> buffer, int frames, bool audible)
        {
            if (!audible) return false; // lo que no se oye no se lee
            if (track.Midi is { } midi)
            {
                midi.Render(Position, _left.AsSpan(0, frames), _right.AsSpan(0, frames));
                for (int f = 0; f < frames; f++)
                {
                    buffer[2 * f] = _left[f];
                    buffer[2 * f + 1] = _right[f];
                }
            }
            else track.Reader.Read(Position, buffer);
            return true;
        }
    }

    public async Task<ExportResult> ExportAsync(ProjectData project, string projectPath, string destination, long from, long to,
        ExportOptions options, IProgress<double>? progress = null, CancellationToken cancellation = default, SynthFactory? synths = null)
    {
        if (options.SampleRate is < 8000 or > 192000) throw new ArgumentOutOfRangeException(nameof(options));
        destination = Path.GetFullPath(destination);
        if (string.Equals(destination, Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase) ||
            project.Tracks.SelectMany(t => t.Clips).Any(c => !c.IsMidi && string.Equals(ProjectStore.Resolve(projectPath, c.File), destination, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Elige un archivo distinto de las grabaciones originales y del proyecto.");
        string temp = Path.Combine(Path.GetDirectoryName(destination)!, ".onda-" + Guid.NewGuid().ToString("N"));
        string mixPath = temp + ".wav", encoded = temp + ".export";
        try
        {
            double peak = await Task.Run(() => RenderMix(project, projectPath, mixPath, from, to, progress, cancellation, synths), cancellation).ConfigureAwait(false);
            double gain = options.PreventClipping && peak > 0.89125094 ? 0.89125094 / peak : 1;
            await EncodeAsync(mixPath, encoded, options, gain, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (File.Exists(destination)) File.Replace(encoded, destination, null);
            else File.Move(encoded, destination);
            return new ExportResult(destination, peak, 20 * Math.Log10(gain));
        }
        finally
        {
            if (File.Exists(mixPath)) File.Delete(mixPath);
            if (File.Exists(encoded)) File.Delete(encoded);
        }
    }

    private static int EncodingRate(ExportOptions options) => options.Format == ExportFormat.Mp3
        ? Math.Min(48000, options.SampleRate) : options.SampleRate;

    private Task<string> EncodeAsync(string input, string output, ExportOptions options, double gain, CancellationToken cancellation)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-protocol_whitelist", LocalProtocols,
            "-i", input, "-ar", EncodingRate(options).ToString(CultureInfo.InvariantCulture) };
        if (gain != 1) args.AddRange(["-af", "volume=" + gain.ToString("R", CultureInfo.InvariantCulture)]);
        args.AddRange(options.Format switch
        {
            ExportFormat.Wav => ["-c:a", options.Bits == 16 ? "pcm_s16le" : options.Bits == 32 ? "pcm_f32le" : "pcm_s24le", "-f", "wav"],
            ExportFormat.Mp3 => ["-c:a", "libmp3lame", "-b:a", Math.Clamp(options.Quality, 96, 320) + "k", "-f", "mp3"],
            ExportFormat.Flac => ["-c:a", "flac", "-sample_fmt", options.Bits == 16 ? "s16" : "s32", "-compression_level", Math.Clamp(options.Quality, 0, 8).ToString(), "-f", "flac"],
            ExportFormat.Ogg => ["-c:a", "libvorbis", "-q:a", Math.Clamp(options.Quality, 0, 10).ToString(), "-f", "ogg"],
            _ => throw new ArgumentOutOfRangeException(nameof(options)),
        });
        args.Add(output);
        return RunAsync("ffmpeg", args, cancellation);
    }
}

