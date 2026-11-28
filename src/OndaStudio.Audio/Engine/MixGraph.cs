using OndaStudio.Core.Mixing;
using OndaStudio.Core.Project;
using OndaStudio.Audio.Files;
using OndaStudio.Core.Audio;

namespace OndaStudio.Audio.Engine;

/// <summary>De dónde sale la señal de cada pista normal (el grafo se encarga de los buses).</summary>
internal interface IMixSource
{
    /// <summary>
    /// Llena <paramref name="buffer"/> (frames × canales de la pista) con la señal del tramo actual.
    /// Se llama siempre, aunque la pista no se oiga (<paramref name="audible"/> falso), para que las lecturas sigan al día.
    /// Devuelve false si no hay nada que procesar (silencio sin colas).
    /// </summary>
    bool Fill(TrackPlayback track, Span<float> buffer, int frames, bool audible);
}

/// <summary>
/// Grafo de mezcla: pistas → buses/grupos → Master. Lo usan igual la reproducción y la exportación, así suenan idéntico.
/// <list type="bullet">
/// <item>Las pistas se procesan en orden topológico: un bus va después de todo lo que le llega.</item>
/// <item>Por pista: señal → EQ y rack → paneo → volumen → salida; los envíos toman el punto que corresponda.</item>
/// <item>Solo: una pista en solo hace sonar los buses a los que llega; un bus o grupo en solo hace sonar las pistas que salen a él.</item>
/// <item>Volumen, paneo, mute/solo y nivel de envío cambian en rampa (≈5 ms): sin chasquidos al moverlos.</item>
/// <item>Todo se reserva al construirlo: <see cref="Process"/> no reserva memoria ni se bloquea.</item>
/// </list>
/// </summary>
internal sealed class MixGraph
{
    /// <summary>Frames máximos por llamada a <see cref="Process"/> (quien llama parte los bloques más grandes).</summary>
    public const int MaxChunk = 4096;

    /// <summary>Constante de tiempo de las rampas: un cambio llega al 99 % en unos 23 ms.</summary>
    public const double SmoothingSeconds = 0.005;

    private const float Settled = 1e-5f;

    private readonly int[] _order;
    private readonly int[] _out;
    private readonly int[][] _sends;
    private readonly SendMix[][] _sendMixes;
    private readonly float[][] _sums;
    private readonly bool[] _fed;
    private readonly bool[] _audible;
    private readonly bool[] _down;
    private readonly bool[] _up;
    private readonly float[] _buffer = new float[MaxChunk * 2];
    private readonly float[] _dry = new float[MaxChunk * 2];
    private readonly float[] _pre = new float[MaxChunk * 2];
    private readonly float[] _gains = new float[MaxChunk];
    private readonly float _k;

    public MixGraph(TrackPlayback[] tracks, int sampleRate = 48000)
    {
        Tracks = tracks;
        _k = (float)(1 - Math.Exp(-1.0 / (SmoothingSeconds * Math.Max(8000, sampleRate))));
        int n = tracks.Length;
        _out = new int[n];
        _sends = new int[n][];
        _sendMixes = new SendMix[n][];
        _sums = new float[n][];
        _fed = new bool[n];
        _audible = new bool[n];
        _down = new bool[n];
        _up = new bool[n];

        var index = new Dictionary<string, int>();
        for (int i = 0; i < n; i++) index.TryAdd(tracks[i].Setup.Id, i);
        var edges = new List<int>[n];
        for (int i = 0; i < n; i++) edges[i] = [];

        // Conexiones válidas: solo hacia buses y nunca cerrando un ciclo (la interfaz y el proyecto ya lo impiden;
        // aquí se vuelve a comprobar para que un dato raro no cuelgue el hilo de audio).
        for (int i = 0; i < n; i++)
        {
            var routing = tracks[i].Setup.Routing ?? TrackRouting.Master;
            _out[i] = -1;
            if (routing.Output is { } output && index.TryGetValue(output, out int o) && tracks[o].IsBus && !Reaches(edges, o, i))
            {
                _out[i] = o;
                edges[i].Add(o);
            }
            var sends = new List<int>();
            var mixes = new List<SendMix>();
            foreach (var send in routing.Sends)
            {
                if (!index.TryGetValue(send.Target, out int s) || !tracks[s].IsBus || sends.Contains(s) || Reaches(edges, s, i)) continue;
                sends.Add(s);
                mixes.Add(send.Mix);
                edges[i].Add(s);
            }
            _sends[i] = sends.ToArray();
            _sendMixes[i] = mixes.ToArray();
            _sums[i] = tracks[i].IsBus ? new float[MaxChunk * 2] : [];
        }

        // Orden topológico (Kahn): primero lo que no recibe nada.
        var incoming = new int[n];
        foreach (var list in edges)
            foreach (int to in list) incoming[to]++;
        var ready = new Queue<int>();
        for (int i = 0; i < n; i++)
            if (incoming[i] == 0) ready.Enqueue(i);
        var order = new List<int>(n);
        while (ready.Count > 0)
        {
            int i = ready.Dequeue();
            order.Add(i);
            foreach (int to in edges[i])
                if (--incoming[to] == 0) ready.Enqueue(to);
        }
        _order = order.ToArray();
    }

    public TrackPlayback[] Tracks { get; }

    /// <summary>Si la pista se oye según mute y solo (vale después de <see cref="UpdateAudibility"/>).</summary>
    public bool IsAudible(int track) => _audible[track];

    /// <summary>Salida efectiva de la pista (−1 = Master).</summary>
    internal int OutputOf(int track) => _out[track];

    internal int SendCount(int track) => _sends[track].Length;

    private static bool Reaches(List<int>[] edges, int from, int goal)
    {
        if (from == goal) return true;
        var seen = new HashSet<int>();
        var pending = new Stack<int>();
        pending.Push(from);
        while (pending.Count > 0)
        {
            int i = pending.Pop();
            if (i == goal) return true;
            if (!seen.Add(i)) continue;
            foreach (int next in edges[i]) pending.Push(next);
        }
        return false;
    }

    /// <summary>Recalcula qué se oye con los mute y solo actuales (una vez por bloque, sin reservar memoria).</summary>
    public void UpdateAudibility()
    {
        var tracks = Tracks;
        bool anySolo = false;
        foreach (var t in tracks)
        {
            if (t.Mix.Solo)
            {
                anySolo = true;
                break;
            }
        }
        if (!anySolo)
        {
            for (int i = 0; i < tracks.Length; i++) _audible[i] = !tracks[i].Mix.Mute;
            return;
        }
        // Hacia abajo: lo que está en solo hace sonar los buses a los que llega (salida y envíos).
        for (int k = 0; k < _order.Length; k++)
        {
            int i = _order[k];
            _down[i] |= tracks[i].Mix.Solo;
            if (!_down[i]) continue;
            if (_out[i] >= 0) _down[_out[i]] = true;
            foreach (int s in _sends[i]) _down[s] = true;
        }
        // Hacia arriba: un bus o grupo en solo hace sonar las pistas que salen a él.
        for (int k = _order.Length - 1; k >= 0; k--)
        {
            int i = _order[k];
            _up[i] = tracks[i].Mix.Solo || (_out[i] >= 0 && _up[_out[i]]);
        }
        for (int i = 0; i < tracks.Length; i++)
        {
            _audible[i] = (_down[i] || _up[i]) && !tracks[i].Mix.Mute;
            _down[i] = false;
        }
    }

    /// <summary>Mezcla un tramo de hasta <see cref="MaxChunk"/> frames y lo suma a <paramref name="master"/> (estéreo intercalado).</summary>
    public void Process(Span<float> master, int frames, IMixSource source, long position, bool playing = true)
    {
        var tracks = Tracks;
        for (int k = 0; k < _order.Length; k++)
        {
            int i = _order[k];
            var track = tracks[i];
            int channels = track.Channels;
            int n = frames * channels;
            Span<float> buffer;
            bool active;
            if (track.IsBus)
            {
                buffer = _sums[i].AsSpan(0, n);
                active = _fed[i];
                _fed[i] = false;
            }
            else
            {
                buffer = _buffer.AsSpan(0, n);
                active = source.Fill(track, buffer, frames, _audible[i]);
            }
            var rack = track.Mix.Rack;
            if (rack?.Channels != channels) rack = null;
            if (!active && playing && rack is not null && !rack.Bypassed)
            {
                buffer.Clear();
                active = true;
            }
            // Una pista que se acaba de silenciar sigue pasando hasta que su rampa llega a cero.
            if (active && (_audible[i] || track.Smooth.Audible > 0)) Route(i, track, buffer, frames, master, position, playing, rack);
            if (track.IsBus && active) buffer.Clear();
        }
    }

    private void Route(int i, TrackPlayback track, Span<float> buffer, int frames, Span<float> master, long position, bool playing, RackProcessor? rack)
    {
        int channels = track.Channels;
        int panChannels = track.IsBus || track.Midi is not null ? 2 : track.Setup.Channels;
        var mix = track.Mix;
        var smooth = track.Smooth;
        var automation = track.Setup.Automation;
        var wetDry = automation?.WetDry;
        if (playing && mix.Audition is { } audition && audition.Processor.Channels == channels)
        {
            int start = (int)Math.Clamp(audition.From - position, 0, frames);
            int end = (int)Math.Clamp(audition.To - position, 0, frames);
            if (end > start) audition.Processor.Process(buffer[(start * channels)..(end * channels)]);
        }
        if (wetDry is { Length: > 0 }) buffer.CopyTo(_dry);
        track.Eq.Process(buffer, mix.LowDb, mix.MidDb, mix.HighDb);
        rack?.Process(buffer);

        // Valores pedidos; los que suenan los siguen en rampa (la primera vez se toman tal cual).
        PanLaw.Gains(mix.Pan, panChannels, out float targetLeft, out float targetRight);
        float targetGain = mix.Gain, targetAudible = _audible[i] ? 1f : 0f;
        bool fresh = float.IsNaN(smooth.Gain);
        if (fresh)
        {
            smooth.Gain = targetGain;
            smooth.Left = targetLeft;
            smooth.Right = targetRight;
            smooth.Audible = targetAudible;
        }
        float left = smooth.Left, right = smooth.Right, gain = smooth.Gain, audible = smooth.Audible, k = _k;
        bool steady = left == targetLeft && right == targetRight && gain == targetGain && audible == targetAudible;

        // Punto pre-fader: después del EQ, el paneo y el mute/solo; antes del volumen.
        var pre = _pre.AsSpan(0, frames * 2);
        var gains = _gains.AsSpan(0, frames);
        var pan = automation?.Pan;
        var volume = automation?.Volume;
        int step = playing ? 1 : 0;
        for (int f = 0; f < frames; f++)
        {
            if (!steady)
            {
                left += (targetLeft - left) * k;
                right += (targetRight - right) * k;
                gain += (targetGain - gain) * k;
                audible += (targetAudible - audible) * k;
            }
            long frame = position + (long)f * step;
            int l = f * channels, r = l + channels - 1;
            float inL = buffer[l], inR = buffer[r];
            if (wetDry is { Length: > 0 })
            {
                float wet = (float)AutomationData.ValueAt(wetDry, frame);
                inL = _dry[l] * (1f - wet) + inL * wet;
                inR = _dry[r] * (1f - wet) + inR * wet;
            }
            float panL = left, panR = right;
            if (pan is { Length: > 0 })
                PanLaw.Gains((float)AutomationData.ValueAt(pan, frame), panChannels, out panL, out panR);
            pre[2 * f] = inL * panL * audible;
            pre[2 * f + 1] = inR * panR * audible;
            gains[f] = volume is { Length: > 0 } ? AudioFiles.GainOf(AutomationData.ValueAt(volume, frame)) : gain;
        }
        smooth.Left = Settle(left, targetLeft);
        smooth.Right = Settle(right, targetRight);
        smooth.Gain = Settle(gain, targetGain);
        smooth.Audible = Settle(audible, targetAudible);

        int output = _out[i];
        var destination = output < 0 ? master : _sums[output].AsSpan(0, frames * 2);
        if (output >= 0) _fed[output] = true;
        float peakL = 0, peakR = 0;
        for (int f = 0; f < frames; f++)
        {
            float l = pre[2 * f] * gains[f], r = pre[2 * f + 1] * gains[f];
            destination[2 * f] += l;
            destination[2 * f + 1] += r;
            peakL = Math.Max(peakL, Math.Abs(l));
            peakR = Math.Max(peakR, Math.Abs(r));
        }
        mix.Meter.Offer(0, peakL);
        mix.Meter.Offer(1, peakR);

        var sends = _sends[i];
        var mixes = _sendMixes[i];
        for (int s = 0; s < sends.Length; s++)
        {
            var send = mixes[s];
            // Un envío nuevo en una pista que ya sonaba entra desde cero; al empezar a sonar (o al exportar) va directo a su nivel.
            float target = send.Level, level = float.IsNaN(send.Smoothed) ? (fresh ? target : 0f) : send.Smoothed;
            if (target == 0 && level == 0) continue;
            bool preFader = send.PreFader;
            var sum = _sums[sends[s]].AsSpan(0, frames * 2);
            _fed[sends[s]] = true;
            for (int f = 0; f < frames; f++)
            {
                level += (target - level) * k;
                float g = preFader ? level : level * gains[f];
                sum[2 * f] += pre[2 * f] * g;
                sum[2 * f + 1] += pre[2 * f + 1] * g;
            }
            send.Smoothed = Settle(level, target);
        }
    }

    /// <summary>Al quedar a menos de −100 dB del valor pedido se fija en él (sin colas infinitas ni números subnormales).</summary>
    private static float Settle(float value, float target) => Math.Abs(value - target) < Settled ? target : value;
}
