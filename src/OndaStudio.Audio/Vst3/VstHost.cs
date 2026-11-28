using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OndaStudio.Core.Audio;

namespace OndaStudio.Audio.Vst3;

public sealed record VstScanResult(string Path, VstPlugin? Plugin, string? Error);

public static class VstHost
{
    private static HashSet<string> _catalog = new(StringComparer.OrdinalIgnoreCase);
    private static string Executable => Path.Combine(AppContext.BaseDirectory, "vst3", "OndaStudio.VstWorker.exe");
    public static bool Available => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64 && File.Exists(Executable);

    public static void UseCatalog(IEnumerable<VstPlugin> plugins) =>
        Volatile.Write(ref _catalog, plugins.Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase));

    public static bool IsKnown(string path) => Volatile.Read(ref _catalog).Contains(path);

    public static string[] StandardFolders() =>
        [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "VST3"),
         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Common", "VST3")];

    public static IEnumerable<string> FindModules(IEnumerable<string> roots)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var pending = new Stack<string>(roots.Select(Path.GetFullPath));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryPop(out string? path))
        {
            if (!seen.Add(path)) continue;
            if (path.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(path) || Directory.Exists(path)) yield return path;
                continue;
            }
            if (!Directory.Exists(path)) continue;
            foreach (string entry in Directory.EnumerateFileSystemEntries(path, "*", options))
            {
                if (Directory.Exists(entry)) pending.Push(entry);
                else if (entry.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase) && seen.Add(entry)) yield return entry;
            }
        }
    }

    public static async Task<VstScanResult> ScanAsync(string path, CancellationToken cancellation = default)
    {
        path = Path.GetFullPath(path);
        if (!Available) return new(path, null, "El host VST3 x64 no está disponible en esta compilación.");
        if (!IsX64Module(path)) return new(path, null, "Se requiere un módulo VST3 de Windows x64.");
        try
        {
            using var process = StartProcess("scan", path);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var reply = await ReadReplyAsync(process, timeout.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return reply.Ok && reply.Plugin is { } plugin && process.ExitCode == 0
                    ? new(path, plugin with { Path = path }, null)
                    : new(path, null, reply.Error ?? "El módulo VST3 falló durante el escaneo.");
            }
            finally { Kill(process); }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new(path, null, "El módulo superó el límite de tiempo del escaneo.");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or JsonException)
        {
            return new(path, null, ex.Message);
        }
    }

    private static bool IsX64Module(string path)
    {
        try
        {
            string binary = Directory.Exists(path) ? Path.Combine(path, "Contents", "x86_64-win", Path.GetFileName(path)) : path;
            using var stream = File.OpenRead(binary);
            using var portable = new PEReader(stream);
            return portable.PEHeaders.CoffHeader.Machine == Machine.Amd64 && portable.PEHeaders.IsDll;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException) { return false; }
    }

    internal static Process StartProcess(params string[] arguments)
    {
        var options = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false, CreateNoWindow = true, ErrorDialog = false,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (string argument in arguments) options.ArgumentList.Add(argument);
        var process = Process.Start(options) ?? throw new IOException("No se pudo iniciar el proceso VST3.");
        process.BeginErrorReadLine();
        return process;
    }

    internal static async Task<VstReply> ReadReplyAsync(Process process, CancellationToken cancellation)
    {
        var reader = process.StandardOutput;
        while (await reader.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith(VstTransport.ReplyPrefix, StringComparison.Ordinal)) continue;
            return JsonSerializer.Deserialize<VstReply>(line.AsSpan(VstTransport.ReplyPrefix.Length))
                ?? throw new InvalidDataException("Respuesta VST3 inválida.");
        }
        throw new IOException("El proceso aislado del plugin VST3 terminó.");
    }

    internal static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}

internal sealed class VstSession : IDisposable
{
    private readonly Process _process;
    private readonly SemaphoreSlim _command = new(1, 1);
    private int _closed, _audioReaders, _exited;
    public VstTransport Audio { get; }
    public bool HasEditor { get; private set; }
    public int ProcessId => _process.Id;
    public bool Running => Volatile.Read(ref _closed) == 0 && Volatile.Read(ref _exited) == 0;

    private VstSession(Process process, VstTransport audio)
    {
        (_process, Audio) = (process, audio);
        process.Exited += (_, _) => Volatile.Write(ref _exited, 1);
        process.EnableRaisingEvents = true;
    }

    public static async Task<VstSession> OpenAsync(VstSlot slot, int rate, int channels, CancellationToken cancellation)
    {
        if (!VstHost.Available || !VstHost.IsKnown(slot.Plugin.Path))
            throw new InvalidOperationException("El plugin VST3 no está en el catálogo de este equipo.");
        string key = Guid.NewGuid().ToString("N");
        var transport = new VstTransport(key, create: true);
        VstSession? session = null;
        try
        {
            var process = VstHost.StartProcess("run", key, slot.Plugin.Path, rate.ToString(), channels.ToString());
            session = new(process, transport);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var reply = await VstHost.ReadReplyAsync(process, timeout.Token).ConfigureAwait(false);
            if (!reply.Ok) throw new InvalidOperationException(reply.Error);
            session.HasEditor = reply.HasEditor;
            if (slot.State is { Length: > 0 })
                await session.SendAsync(new("restore", slot.State), cancellation).ConfigureAwait(false);
            return session;
        }
        catch
        {
            if (session is null) transport.Dispose();
            else session.Dispose();
            throw;
        }
    }

    public async Task<VstReply> SendAsync(VstCommand message, CancellationToken cancellation)
    {
        await _command.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!Running) throw new IOException("Se cerró el proceso del plugin VST3.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), timeout.Token).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
            var reply = await VstHost.ReadReplyAsync(_process, timeout.Token).ConfigureAwait(false);
            if (!reply.Ok) throw new InvalidOperationException(reply.Error);
            return reply;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException)
        {
            VstHost.Kill(_process);
            throw;
        }
        finally { _command.Release(); }
    }

    // Protege la vista de memoria si la interfaz retira el efecto durante un callback.
    public bool EnterAudio()
    {
        Interlocked.Increment(ref _audioReaders);
        if (Volatile.Read(ref _closed) == 0) return true;
        LeaveAudio();
        return false;
    }

    public void LeaveAudio() => Interlocked.Decrement(ref _audioReaders);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Audio.Stop();
        VstHost.Kill(_process);
        // La vista se libera fuera del hilo de audio y después de la última lectura.
        _ = Task.Run(async () =>
        {
            while (Volatile.Read(ref _audioReaders) != 0) await Task.Delay(5).ConfigureAwait(false);
            Audio.Dispose();
            await _command.WaitAsync().ConfigureAwait(false);
            try { _process.Dispose(); }
            finally { _command.Release(); }
        });
    }
}
