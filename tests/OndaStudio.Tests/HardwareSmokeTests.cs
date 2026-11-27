using OndaStudio.Audio;
using OndaStudio.Audio.Output;

namespace OndaStudio.Tests;

/// <summary>
/// Pruebas con el hardware real. Solo se ejecutan con ONDA_HW_TESTS=1 (si no, pasan sin hacer nada)
/// para que las pruebas normales nunca abran dispositivos. Envían silencio: no suena nada.
/// </summary>
public sealed class HardwareSmokeTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("ONDA_HW_TESTS") == "1";

    [Fact]
    public async Task SalidaWasapiCompartida_LlamaAlMotorConMarcasDeTiempoCrecientes()
    {
        if (!Enabled) return;
        using var output = WasapiOutput.Open(new EngineSettings { Backend = AudioBackend.WasapiShared, SampleRate = 48000, BufferMs = 10 });
        int calls = 0, frames = 0;
        long lastTicks = 0;
        bool monotonic = true;
        output.Start((stereo, audible) =>
        {
            stereo.Clear();
            if (audible <= lastTicks) monotonic = false;
            lastTicks = audible;
            frames += stereo.Length / 2;
            calls++;
        });
        await Task.Delay(600);
        output.Stop();

        Assert.True(calls > 20, $"Solo {calls} llamadas en 0,6 s ({output.Description})");
        Assert.InRange(frames, 48000 * 0.4, 48000 * 0.9);
        Assert.True(monotonic);
        Assert.InRange(output.LatencyMs, 1, 200);
    }
}
