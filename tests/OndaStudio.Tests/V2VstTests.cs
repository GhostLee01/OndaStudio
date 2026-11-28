using System.Diagnostics;
using System.Runtime.InteropServices;
using OndaStudio.Audio.Vst3;
using OndaStudio.Core.Audio;
using OndaStudio.Core.Project;

namespace OndaStudio.Tests;

public sealed class V2VstTests
{
    [Fact]
    public void SharedTransportKeepsFrameOrderAndBoundsTheQueue()
    {
        string key = Guid.NewGuid().ToString("N");
        using var host = new VstTransport(key, true);
        using var worker = new VstTransport(key, false);
        float[] audio = [0.1f, -0.2f, 0.3f, 0.4f];
        for (int i = 0; i < VstTransport.QueueLength; i++) Assert.True(host.Submit(i, audio));
        Assert.False(host.Submit(999, audio));
        var buffer = new float[8];
        for (int i = 0; i < VstTransport.QueueLength; i++)
        {
            Assert.True(worker.ReadInput(buffer, out int id, out int length));
            Assert.Equal(i, id);
            Assert.Equal(audio, buffer[..length]);
            Assert.True(worker.Respond(id, buffer.AsSpan(0, length)));
        }
        for (int i = 0; i < VstTransport.QueueLength; i++)
        {
            Assert.Equal(i, host.NextResult());
            Assert.True(host.ReadOutput(buffer, out int id, out int length));
            Assert.Equal(i, id);
            Assert.Equal(audio, buffer[..length]);
        }
        Assert.Null(host.NextResult());
    }

    [Fact]
    public async Task ScannerRejectsAnX64DllWithoutAPluginFactoryAndCanScanAgain()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        Assert.True(VstHost.Available);
        var folder = Directory.CreateTempSubdirectory("onda-vst-invalid-").FullName;
        try
        {
            string notPlugin = Path.Combine(folder, "No es un VST3.vst3");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "vst3", "Vst3Pont.dll"), notPlugin);
            var first = await VstHost.ScanAsync(notPlugin);
            Assert.Null(first.Plugin);
            Assert.NotEmpty(first.Error ?? "");
            var second = await VstHost.ScanAsync(notPlugin);
            Assert.Null(second.Plugin);
            Assert.NotEmpty(second.Error ?? "");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void ProjectRoundTripKeepsThePluginIdentityAndOpaqueState()
    {
        var folder = Directory.CreateTempSubdirectory("onda-vst-project-").FullName;
        try
        {
            string file = Path.Combine(folder, "rack.onda");
            var plugin = new VstPlugin(Path.Combine(folder, "Plugin.vst3"), "Plugin", "Editor");
            var slot = VstSlot.Create(plugin) with { State = [1, 0, 2, 255] };
            var effect = RackCatalog.Create(RackKind.Vst3) with { Vst = slot, Bypassed = true };
            ProjectStore.Save(new ProjectData { Tracks = [new() { Rack = new([effect]) }] }, file);
            var restored = Assert.Single(ProjectStore.Load(file).Tracks[0].Rack!.Effects);
            Assert.True(restored.Bypassed);
            Assert.Equal(slot.Id, restored.Vst!.Id);
            Assert.Equal(plugin, restored.Vst.Plugin);
            Assert.Equal(slot.State, restored.Vst.State);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task RealEffectProcessesBlocksRestoresStateAndSurvivesWorkerExit()
    {
        string? fixture = Environment.GetEnvironmentVariable("ONDA_VST_TEST_PLUGIN");
        if (string.IsNullOrWhiteSpace(fixture)) return;
        var scan = await VstHost.ScanAsync(fixture);
        Assert.True(scan.Plugin is not null, scan.Error);
        var slot = VstSlot.Create(scan.Plugin!);
        VstHost.UseCatalog([scan.Plugin!]);
        try
        {
            using var live = new VstLiveEffect(slot, 48000, 2);
            await live.Initialization.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(live.IsReady, live.Error);
            var parameters = await live.CommandAsync(new("parameters"));
            Assert.NotEmpty(parameters.Parameters!);
            var stored = await live.CommandAsync(new("snapshot"));
            Assert.NotEmpty(stored.State!);
            using (var offline = new VstOfflineScope(48000, 2, default))
            {
                var processor = offline.Create(slot with { State = stored.State });
                var input = Enumerable.Range(0, 1024).Select(i => (float)Math.Sin(i * 0.04) * 0.15f).ToArray();
                processor.Process(input);
                Assert.All(input, value => Assert.True(float.IsFinite(value)));
                Assert.True(input.Max(value => Math.Abs(value)) > 0.005f);
            }

            using var process = Process.GetProcessById(live.WorkerProcessId!.Value);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            for (int i = 0; i < 100 && live.IsReady; i++) await Task.Delay(15);
            Assert.False(live.IsReady);
            var dry = Enumerable.Repeat(0.25f, live.Latency * 4).ToArray();
            live.Process(dry);
            Assert.All(dry[..(live.Latency * 2)], value => Assert.Equal(0, value));
            Assert.All(dry[(live.Latency * 2)..], value => Assert.Equal(0.25f, value));
        }
        finally { VstHost.UseCatalog([]); }
    }
}
