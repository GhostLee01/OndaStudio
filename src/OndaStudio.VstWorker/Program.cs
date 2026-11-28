using System.Text;
using System.Text.Json;
using OndaStudio.Audio.Vst3;
using OndaStudio.Core.Audio;
using Vst3HostSharp;
using VstType = Vst3HostSharp.StructsAndEnums.VstType;

namespace OndaStudio.VstWorker;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;
        try
        {
            if (args.Length == 2 && args[0] == "scan")
            {
                Reply(Inspect(args[1]));
                return 0;
            }
            if (args.Length != 5 || args[0] != "run" || !int.TryParse(args[3], out int rate)
                || !int.TryParse(args[4], out int channels) || channels is < 1 or > 2) return 2;

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            using var ui = new Control();
            _ = ui.Handle;
            using var transport = new VstTransport(args[1], create: false);
            using var effect = new HostedEffect(args[2], rate, channels, transport);
            effect.Start();
            Reply(new(true, HasEditor: effect.HasEditor));
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await Console.In.ReadLineAsync() is { } line)
                    {
                        var command = JsonSerializer.Deserialize<VstCommand>(line) ?? throw new InvalidDataException("Comando VST3 inválido.");
                        await ui.InvokeAsync(() => Reply(effect.Handle(command)));
                    }
                }
                catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
                finally
                {
                    if (!ui.IsDisposed) await ui.InvokeAsync(Application.ExitThread);
                }
            });
            Application.Run();
            return 0;
        }
        catch (Exception ex)
        {
            Reply(new(false, ex.GetBaseException().Message));
            return 1;
        }
    }

    private static VstReply Inspect(string path)
    {
        var info = new Vst3PluginInfo(path);
        if (info.PluginType == VstType.VstInstrument) return new(false, "El módulo es un instrumento. El rack admite efectos de audio.");
        if (info.ClassCount <= 0 || string.IsNullOrWhiteSpace(info.Name))
            return new(false, "El módulo no pudo abrirse o no contiene una clase VST3 utilizable.");
        return new(true, Plugin: new(path, info.Name, info.Vendor));
    }

    private static void Reply(VstReply reply)
    {
        Console.Out.WriteLine(VstTransport.ReplyPrefix + JsonSerializer.Serialize(reply));
        Console.Out.Flush();
    }
}
