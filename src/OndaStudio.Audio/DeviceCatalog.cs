using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace OndaStudio.Audio;

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault, int Channels, int MixSampleRate);

/// <summary>Lista los dispositivos WASAPI y los drivers ASIO instalados.</summary>
public static class DeviceCatalog
{
    public static IReadOnlyList<AudioDeviceInfo> CaptureDevices() => List(DataFlow.Capture);

    public static IReadOnlyList<AudioDeviceInfo> RenderDevices() => List(DataFlow.Render);

    public static IReadOnlyList<string> AsioDrivers()
    {
        try
        {
            return AsioDevice.GetDriverNames();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>Canales de entrada que ofrece un driver ASIO (0 si no se pudo abrir).</summary>
    public static int AsioInputChannels(string driver)
    {
        try
        {
            using var asio = AsioDevice.Open(driver);
            return asio.Capabilities.NbInputChannels;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Abre el panel de control del driver ASIO (allí se elige el tamaño de búfer).</summary>
    public static void ShowAsioControlPanel(string driver)
    {
        using var asio = AsioDevice.Open(driver);
        asio.ShowControlPanel();
    }

    private static List<AudioDeviceInfo> List(DataFlow flow)
    {
        var result = new List<AudioDeviceInfo>();
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        try
        {
            using var def = enumerator.GetDefaultAudioEndpoint(flow, Role.Console);
            defaultId = def.ID;
        }
        catch
        {
            // Sin dispositivo predeterminado.
        }

        var devices = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
        for (int i = 0; i < devices.Count; i++)
        {
            using var device = devices[i];
            int channels = 2, rate = 48000;
            try
            {
                using var client = device.CreateAudioClient();
                channels = client.MixFormat.Channels;
                rate = client.MixFormat.SampleRate;
            }
            catch
            {
                // Algunos dispositivos no se dejan consultar; se usan valores típicos.
            }
            result.Add(new AudioDeviceInfo(device.ID, device.FriendlyName, device.ID == defaultId, channels, rate));
        }
        result.Sort((a, b) => a.IsDefault == b.IsDefault ? string.Compare(a.Name, b.Name, StringComparison.CurrentCulture) : a.IsDefault ? -1 : 1);
        return result;
    }
}
