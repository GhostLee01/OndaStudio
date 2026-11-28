using System.Diagnostics;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;

namespace OndaStudio.App.Services;

internal static partial class SelfTest
{
    private static async Task WhatsAppImportAsync(MainWindow window, string folder, CheckFn Check)
    {
        var vm = window.ViewModel;
        string fixture = Path.Combine(folder, "Audio de WhatsApp.opus");
        var command = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        foreach (string argument in new[] { "-v", "error", "-nostdin", "-y", "-i", Path.Combine(folder, "editor-onda-tono.wav"),
                     "-c:a", "libopus", "-f", "ogg", fixture })
            command.ArgumentList.Add(argument);
        using (var process = Process.Start(command)!)
        {
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException(await error);
        }
        byte[] original = await File.ReadAllBytesAsync(fixture);
        vm.ShowMultitrack();
        var track = vm.Tracks.First(t => t.IsAudio);
        string trackId = track.Id;
        long start = vm.ProjectEnd + 100;
        await vm.ImportAudioAsync(fixture, track, start, keepVideoReferences: true);
        var imported = vm.Tracks.Single(t => t.Id == trackId).Clips.FirstOrDefault(c => c.Data.Start == start && c.Title == "Audio de WhatsApp");
        var info = imported is null ? null : WavFile.ReadInfo(imported.FullPath);
        Check("whatsapp-opus-a-la-pista", info is { FormatTag: 3, Frames: > 0 } && info.SampleRate == vm.Project.SampleRate
            && imported!.FullPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));

        string noExtension = Path.Combine(folder, "Nota de voz sin extensión");
        File.Copy(fixture, noExtension, overwrite: true);
        await vm.AddMediaAsync(noExtension);
        var entry = vm.MediaEntries().SingleOrDefault(m => m.Name == Path.GetFileName(noExtension));
        byte[] after = await File.ReadAllBytesAsync(fixture);
        Check("whatsapp-sin-extension-en-archivos", entry is { Kind: MediaKind.Audio }
            && entry.FullPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && original.AsSpan().SequenceEqual(after));
    }
}
