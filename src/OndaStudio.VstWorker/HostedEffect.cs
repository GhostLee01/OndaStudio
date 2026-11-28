using System.Collections.Concurrent;
using OndaStudio.Audio.Vst3;
using OndaStudio.Core.Audio;
using Vst3HostSharp;

namespace OndaStudio.VstWorker;

internal sealed class HostedEffect : IDisposable
{
    private readonly Vst3Plugin _plugin;
    private readonly ManagedAudioProcessor _audio;
    private readonly float[][] _input, _output;
    private readonly int _channels;
    private readonly VstTransport _transport;
    private readonly Thread _thread;
    private readonly object _processing = new();
    private readonly ConcurrentQueue<(uint Id, double Value)> _parameters = new();
    private Form? _editor;

    internal HostedEffect(string path, int rate, int channels, VstTransport transport)
    {
        _channels = channels;
        _transport = transport;
        _plugin = new Vst3Plugin(ResolveBinary(path));
        _plugin.InitializePlugin(VstTransport.Frames, rate, IntPtr.Zero);
        _audio = _plugin.AudioProcessor ?? throw new InvalidDataException("El plugin no pudo inicializarse.");
        int input = MainBus(_audio.managedProcessData.Inputs), output = MainBus(_audio.managedProcessData.Outputs);
        if (input < 0 || output < 0) throw new InvalidDataException("Se requiere una entrada y una salida de audio mono o estéreo.");
        _input = _audio.managedProcessData.Inputs[input].ChannelBuffers32;
        _output = _audio.managedProcessData.Outputs[output].ChannelBuffers32;
        for (int i = 0; i < _plugin.InputBussesCount; i++) _plugin.ActivateBus(MediaType.kAudio, BusDirection.kInput, i, i == input);
        for (int i = 0; i < _plugin.OutputBussesCount; i++) _plugin.ActivateBus(MediaType.kAudio, BusDirection.kOutput, i, i == output);
        _thread = new Thread(ProcessAudio) { Name = "Procesamiento VST3", IsBackground = true, Priority = ThreadPriority.AboveNormal };
    }

    internal bool HasEditor => _plugin.HasEditor;
    internal void Start() => _thread.Start();

    internal static string ResolveBinary(string path)
    {
        if (File.Exists(path)) return path;
        string candidate = Path.Combine(path, "Contents", "x86_64-win", Path.GetFileName(path));
        return File.Exists(candidate) ? candidate : throw new FileNotFoundException("No se encontró el binario VST3 x64.", candidate);
    }

    private static int MainBus(ManagedAudioBusBuffers[] buses) =>
        Array.FindIndex(buses, bus => bus.BusType == 0 && bus.NumChannels is 1 or 2);

    private void ProcessAudio()
    {
        try
        {
            _audio.SetProcessing(true);
            var block = new float[VstTransport.MaxSamples];
            WaitHandle[] events = [_transport.Stopped, _transport.InputReady];
            while (WaitHandle.WaitAny(events) == 1)
            {
                while (_transport.ReadInput(block, out int sequence, out int samples))
                {
                    int frames = samples / _channels;
                    CopyInput(block, frames);
                    lock (_processing)
                    {
                        while (_parameters.TryDequeue(out var edit)) _audio.AddParameterData(edit.Id, edit.Value);
                        _audio.PerformProcessData();
                    }
                    CopyOutput(block, frames);
                    _transport.Respond(sequence, block.AsSpan(0, samples));
                }
            }
            _audio.SetProcessing(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            Environment.Exit(3);
        }
    }

    private void CopyInput(float[] block, int frames)
    {
        for (int ch = 0; ch < _input.Length; ch++) Array.Clear(_input[ch], frames, VstTransport.Frames - frames);
        for (int i = 0; i < frames; i++)
        {
            float left = block[i * _channels], right = _channels == 2 ? block[i * _channels + 1] : left;
            _input[0][i] = _input.Length == 1 ? (left + right) * 0.5f : left;
            if (_input.Length == 2) _input[1][i] = right;
        }
    }

    private void CopyOutput(float[] block, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            float left = _output[0][i], right = _output.Length == 2 ? _output[1][i] : left;
            if (!float.IsFinite(left)) left = 0;
            if (!float.IsFinite(right)) right = 0;
            block[i * _channels] = _channels == 1 ? (left + right) * 0.5f : left;
            if (_channels == 2) block[i * _channels + 1] = right;
        }
    }

    internal VstReply Handle(VstCommand command)
    {
        lock (_processing)
        {
            return command.Action switch
            {
                "restore" => command.State is { Length: > 0 and <= VstSlot.MaxStateBytes } state && _plugin.SetState(state) != 0
                    ? new(false, "El plugin rechazó el estado guardado.") : new(true),
                "snapshot" => Snapshot(),
                "editor" => ShowEditor(command.Value == 1),
                "parameters" => ListParameters(),
                "parameter" => SetParameter(command.Parameter, command.Value),
                _ => new(false, "Comando VST3 desconocido."),
            };
        }
    }

    private VstReply Snapshot()
    {
        byte[]? bytes = _plugin.GetState();
        return bytes is { Length: <= VstSlot.MaxStateBytes } ? new(true, State: bytes)
            : new(false, "El plugin no entregó un estado válido de hasta 8 MB.");
    }

    private VstReply ListParameters()
    {
        var parameters = new List<VstParameter>();
        int count = Math.Clamp(_plugin.GetParameterCount(), 0, 256);
        for (int i = 0; i < count; i++)
        {
            var info = _plugin.GetParameterInfo(i);
            var hidden = ManagedParameterInfo.ParameterFlags.IsHidden | ManagedParameterInfo.ParameterFlags.IsReadOnly;
            if ((info.Flags & hidden) != 0) continue;
            double value = _plugin.GetParameterNormalized(info.Id);
            if (double.IsFinite(value)) parameters.Add(new(info.Id, info.Title.TrimEnd('\0'), value, Math.Max(0, info.StepCount)));
        }
        return new(true, Parameters: parameters.ToArray());
    }

    private VstReply SetParameter(uint id, double value)
    {
        if (!double.IsFinite(value) || value is < 0 or > 1) return new(false, "Valor de parámetro inválido.");
        _plugin.SetParameterNormalized(id, value);
        _parameters.Enqueue((id, value));
        return new(true);
    }

    private VstReply ShowEditor(bool onTop)
    {
        if (!HasEditor) return new(false, "El plugin no ofrece un editor nativo.");
        if (_editor is null)
        {
            var form = new Form { Text = Path.GetFileNameWithoutExtension(_plugin.VstFilePath), StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                AutoScaleMode = AutoScaleMode.None };
            if (!_plugin.ShowEditor(form.Handle, 0))
            {
                form.Dispose();
                return new(false, "No se pudo abrir el editor nativo.");
            }
            int width = 500, height = 360;
            _plugin.GetEditorSize(ref width, ref height);
            SetSize(width, height);
            form.FormClosing += (_, e) => { e.Cancel = true; form.Hide(); };
            _plugin.PluginSize_Changed += (w, h) =>
            {
                if (form.IsDisposed) return;
                if (form.InvokeRequired) form.BeginInvoke(() => SetSize((int)w, (int)h));
                else SetSize((int)w, (int)h);
            };
            _editor = form;
            void SetSize(int w, int h) => form.ClientSize = new Size(Math.Clamp(w, 100, 3840), Math.Clamp(h, 100, 2160));
        }
        _editor.TopMost = onTop;
        _editor.Show();
        _editor.Activate();
        return new(true, EditorHandle: _editor.Handle.ToInt64());
    }

    public void Dispose()
    {
        _transport.Stop();
        if (!_thread.Join(1000)) Environment.Exit(4);
        _plugin.Dispose();
        _editor?.Dispose();
    }
}
