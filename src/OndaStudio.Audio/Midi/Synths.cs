using MeltySynth;

namespace OndaStudio.Audio.Midi;

/// <summary>
/// Un sintetizador para una pista MIDI. Todos los métodos se llaman desde un único hilo
/// (el de audio, o el de exportación) y no reservan memoria al renderizar.
/// </summary>
public interface ISynth
{
    void Message(int status, int data1, int data2);
    void AllNotesOff(bool immediate);
    void Render(Span<float> left, Span<float> right);
    int ActiveVoices { get; }
}

/// <summary>Crea los sintetizadores de las pistas: con un SoundFont (.sf2) si hay uno cargado, o el integrado.</summary>
public sealed class SynthFactory
{
    public static SynthFactory BuiltIn { get; } = new(null, null);

    public SynthFactory(SoundFont? font, string? path)
    {
        Font = font;
        Path = path;
    }

    public SoundFont? Font { get; }
    public string? Path { get; }
    public bool HasSoundFont => Font is not null;
    public string Name => Font is null ? "Sintetizador integrado" : System.IO.Path.GetFileNameWithoutExtension(Path) ?? "SoundFont";

    public ISynth Create(int sampleRate) => Font is null ? new BasicSynth(sampleRate) : new SoundFontSynth(Font, sampleRate);

    /// <summary>Carga un .sf2 (puede tardar: llamar fuera del hilo de la interfaz).</summary>
    public static SynthFactory Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("No se encontró el SoundFont.", path);
        try
        {
            return new SynthFactory(new SoundFont(path), path);
        }
        catch (Exception ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException and not UnauthorizedAccessException)
        {
            throw new InvalidDataException("El archivo no es un SoundFont (.sf2) válido: " + ex.Message, ex);
        }
    }
}

/// <summary>Sintetizador con SoundFont (MeltySynth).</summary>
internal sealed class SoundFontSynth(SoundFont font, int sampleRate) : ISynth
{
    private readonly Synthesizer _synth = new(font, new SynthesizerSettings(sampleRate) { MaximumPolyphony = 96, EnableReverbAndChorus = true });

    public int ActiveVoices => _synth.ActiveVoiceCount;

    public void Message(int status, int data1, int data2) => _synth.ProcessMidiMessage(status & 0x0F, status & 0xF0, data1, data2);

    public void AllNotesOff(bool immediate) => _synth.NoteOffAll(immediate);

    public void Render(Span<float> left, Span<float> right) => _synth.Render(left, right);
}

/// <summary>
/// Sintetizador integrado, para que las pistas MIDI suenen sin descargar nada: modelos sencillos
/// por familia de instrumentos (piano aditivo, FM, cuerda pulsada, órgano, sierras filtradas…)
/// y una batería sintetizada en el canal 10.
/// </summary>
internal sealed class BasicSynth : ISynth
{
    private const int MaxVoices = 48;
    private const float MasterGain = 0.22f;

    private enum Model { Piano, EPiano, Bell, Organ, Pluck, DistGuitar, Bass, Pad, Brass, Reed, Flute, Lead, Drum }

    private sealed class Voice
    {
        public bool Active;
        public int Channel, Key;
        public long Age;
        public Model Model;
        public float Velocity, Freq;
        public double Phase, Phase2, ModPhase;
        public float Time; // segundos desde el inicio
        public bool Released, Held;
        public float ReleaseLevel, ReleaseTime, Level;
        // Filtro de estado variable
        public float Low, Band;
        // Cuerda pulsada (Karplus-Strong)
        public float[] Delay = new float[4096];
        public int DelayLength, DelayIndex;
        public float LastSample;
        // Batería
        public uint Noise = 22222;
        public float NoiseLow;
    }

    private readonly int _rate;
    private readonly float _dt;
    private readonly Voice[] _voices = new Voice[MaxVoices];
    private readonly int[] _program = new int[16];
    private readonly float[] _volume = new float[16];
    private readonly float[] _expression = new float[16];
    private readonly float[] _bend = new float[16];
    private readonly float[] _mod = new float[16];
    private readonly bool[] _pedal = new bool[16];
    private long _age;

    public BasicSynth(int sampleRate)
    {
        _rate = sampleRate;
        _dt = 1f / sampleRate;
        for (int i = 0; i < MaxVoices; i++) _voices[i] = new Voice();
        for (int c = 0; c < 16; c++)
        {
            _volume[c] = 100 / 127f;
            _expression[c] = 1;
        }
    }

    public int ActiveVoices
    {
        get
        {
            int n = 0;
            foreach (var v in _voices) if (v.Active) n++;
            return n;
        }
    }

    public void Message(int status, int data1, int data2)
    {
        int ch = status & 0x0F;
        switch (status & 0xF0)
        {
            case 0x90 when data2 > 0: NoteOn(ch, data1, data2); break;
            case 0x80:
            case 0x90: NoteOff(ch, data1); break;
            case 0xC0: _program[ch] = data1 & 127; break;
            case 0xE0: _bend[ch] = ((data2 << 7 | data1) - 8192) / 8192f; break;
            case 0xB0:
                switch (data1)
                {
                    case 1: _mod[ch] = data2 / 127f; break;
                    case 7: _volume[ch] = data2 / 127f; break;
                    case 11: _expression[ch] = data2 / 127f; break;
                    case 64:
                        _pedal[ch] = data2 >= 64;
                        if (!_pedal[ch])
                            foreach (var v in _voices)
                                if (v.Active && v.Channel == ch && v.Held) Release(v);
                        break;
                    case 120: AllNotesOff(true); break;
                    case 121: _bend[ch] = 0; _mod[ch] = 0; _expression[ch] = 1; _pedal[ch] = false; break;
                    case 123: foreach (var v in _voices) if (v.Active && v.Channel == ch) Release(v); break;
                }
                break;
        }
    }

    public void AllNotesOff(bool immediate)
    {
        foreach (var v in _voices)
        {
            if (!v.Active) continue;
            if (immediate) v.Active = false;
            else Release(v);
        }
        Array.Clear(_pedal);
    }

    private static Model ModelOf(int program) => program switch
    {
        <= 3 => Model.Piano,
        <= 5 => Model.EPiano,
        <= 7 => Model.Pluck,
        <= 15 => Model.Bell,
        <= 23 => Model.Organ,
        29 or 30 => Model.DistGuitar,
        <= 31 => Model.Pluck,
        <= 39 => Model.Bass,
        45 or 46 => Model.Pluck,
        <= 55 => Model.Pad,
        <= 63 => Model.Brass,
        <= 71 => Model.Reed,
        <= 79 => Model.Flute,
        <= 87 => Model.Lead,
        <= 103 => Model.Pad,
        <= 111 => Model.Pluck,
        <= 119 => Model.Bell,
        _ => Model.Pad,
    };

    private void NoteOn(int ch, int key, int velocity)
    {
        // Misma tecla en el mismo canal: se reutiliza la voz (no se acumulan).
        Voice? voice = null;
        foreach (var v in _voices)
            if (v.Active && v.Channel == ch && v.Key == key) { voice = v; break; }
        if (voice is null)
            foreach (var v in _voices)
                if (!v.Active) { voice = v; break; }
        if (voice is null)
        {
            // Sin voces libres: se roba la más vieja (preferentemente una ya liberada).
            voice = _voices[0];
            foreach (var v in _voices)
                if ((v.Released && !voice.Released) || (v.Released == voice.Released && v.Age < voice.Age)) voice = v;
        }

        voice.Active = true;
        voice.Channel = ch;
        voice.Key = key;
        voice.Age = ++_age;
        voice.Model = ch == 9 ? Model.Drum : ModelOf(_program[ch]);
        voice.Velocity = MathF.Pow(velocity / 127f, 1.4f);
        voice.Freq = 440f * MathF.Pow(2, (key - 69) / 12f);
        voice.Phase = voice.Phase2 = voice.ModPhase = 0;
        voice.Time = 0;
        voice.Released = voice.Held = false;
        voice.Level = 0;
        voice.Low = voice.Band = 0;
        voice.NoiseLow = 0;
        voice.LastSample = 0;
        if (voice.Model is Model.Pluck or Model.DistGuitar)
        {
            int length = Math.Clamp((int)Math.Round(_rate / voice.Freq), 2, voice.Delay.Length);
            voice.DelayLength = length;
            voice.DelayIndex = 0;
            // Excitación: ruido filtrado (más brillante cuanto más fuerte se toca).
            float bright = 0.35f + 0.6f * voice.Velocity;
            float state = 0;
            for (int i = 0; i < length; i++)
            {
                float noise = NextNoise(voice);
                state += bright * (noise - state);
                voice.Delay[i] = state;
            }
        }
    }

    private void NoteOff(int ch, int key)
    {
        foreach (var v in _voices)
        {
            if (!v.Active || v.Channel != ch || v.Key != key || v.Released) continue;
            if (v.Model == Model.Drum) continue; // la batería suena hasta extinguirse
            if (_pedal[ch]) v.Held = true;
            else Release(v);
        }
    }

    private static void Release(Voice v)
    {
        if (v.Released) return;
        v.Released = true;
        v.Held = false;
        v.ReleaseLevel = v.Level;
        v.ReleaseTime = v.Time;
    }

    private static float NextNoise(Voice v)
    {
        v.Noise ^= v.Noise << 13;
        v.Noise ^= v.Noise >> 17;
        v.Noise ^= v.Noise << 5;
        return (v.Noise & 0xFFFFFF) / (float)0x800000 - 1f;
    }

    public void Render(Span<float> left, Span<float> right)
    {
        left.Clear();
        right.Clear();
        int frames = Math.Min(left.Length, right.Length);
        foreach (var v in _voices)
        {
            if (!v.Active) continue;
            int ch = v.Channel;
            float gain = MasterGain * _volume[ch] * _volume[ch] * _expression[ch] * v.Velocity;
            float bend = MathF.Pow(2, _bend[ch] * 2 / 12f);
            float vibratoDepth = 0.004f + _mod[ch] * 0.02f;
            // Paneo leve según la tecla para dar amplitud a los acordes.
            float pan = Math.Clamp((v.Key - 64) / 96f, -0.35f, 0.35f);
            float gl = gain * (1 - pan), gr = gain * (1 + pan);
            for (int i = 0; i < frames; i++)
            {
                float s = Sample(v, bend, vibratoDepth);
                if (!v.Active) break;
                left[i] += s * gl;
                right[i] += s * gr;
            }
        }
    }

    /// <summary>Envolvente ADSR lineal/exponencial simple.</summary>
    private float Envelope(Voice v, float attack, float decay, float sustain, float release)
    {
        float level;
        if (v.Time < attack) level = v.Time / attack;
        else level = sustain + (1 - sustain) * MathF.Exp(-(v.Time - attack) / Math.Max(decay, 1e-3f));
        if (v.Released)
        {
            float t = v.Time - v.ReleaseTime;
            level = v.ReleaseLevel * MathF.Exp(-t / Math.Max(release, 1e-3f));
            if (level < 0.0005f) v.Active = false;
        }
        else if (sustain <= 0 && v.Time > attack && level < 0.0005f) v.Active = false;
        v.Level = level;
        return level;
    }

    private float Filter(Voice v, float input, float cutoff, float resonance)
    {
        float f = Math.Clamp(2 * MathF.Sin(MathF.PI * Math.Min(cutoff, _rate * 0.2f) / _rate), 0.001f, 0.99f);
        float q = Math.Clamp(1 - resonance, 0.05f, 1f);
        v.Low += f * v.Band;
        float high = input - v.Low - q * v.Band;
        v.Band += f * high;
        return v.Low;
    }

    private static float Saw(double phase) => (float)(2 * (phase - Math.Floor(phase + 0.5)));

    private static float Square(double phase) => phase - Math.Floor(phase) < 0.5 ? 1f : -1f;

    private static float Sin(double phase) => MathF.Sin((float)(2 * Math.PI * (phase - Math.Floor(phase))));

    private float Sample(Voice v, float bend, float vibratoDepth)
    {
        float t = v.Time;
        v.Time += _dt;
        float vibrato = 1 + vibratoDepth * MathF.Sin(2 * MathF.PI * 5.5f * t) * Math.Min(1, t * 2);
        float f = v.Freq * bend;
        double inc = f * _dt;
        float s;
        switch (v.Model)
        {
            case Model.Piano:
            {
                v.Phase += inc;
                float decay = Math.Clamp(3.2f - (v.Key - 40) * 0.035f, 0.5f, 4f);
                float h1 = Sin(v.Phase), h2 = Sin(v.Phase * 2.001), h3 = Sin(v.Phase * 3.003), h4 = Sin(v.Phase * 4.01);
                s = h1 + h2 * 0.45f * MathF.Exp(-t * 2.5f) + h3 * 0.25f * MathF.Exp(-t * 4f) + h4 * 0.12f * MathF.Exp(-t * 6f);
                s *= 0.55f * Envelope(v, 0.003f, decay, 0f, 0.25f);
                break;
            }
            case Model.EPiano:
            {
                v.Phase += inc;
                v.ModPhase += inc;
                float index = 1.6f * v.Velocity * MathF.Exp(-t * 3f) + 0.3f;
                s = MathF.Sin((float)(2 * Math.PI * (v.Phase - Math.Floor(v.Phase))) + index * Sin(v.ModPhase));
                s += 0.15f * Sin(v.Phase * 14) * MathF.Exp(-t * 9f);
                s *= 0.5f * Envelope(v, 0.002f, 1.6f, 0f, 0.3f);
                break;
            }
            case Model.Bell:
            {
                v.Phase += inc;
                v.ModPhase += inc * 3.5;
                float index = 2.5f * MathF.Exp(-t * 2f);
                s = MathF.Sin((float)(2 * Math.PI * (v.Phase - Math.Floor(v.Phase))) + index * Sin(v.ModPhase));
                s *= 0.45f * Envelope(v, 0.001f, 1.4f, 0f, 0.6f);
                break;
            }
            case Model.Organ:
            {
                v.Phase += inc * vibrato;
                s = Sin(v.Phase) + 0.6f * Sin(v.Phase * 2) + 0.35f * Sin(v.Phase * 3) + 0.25f * Sin(v.Phase * 4) + 0.12f * Sin(v.Phase * 6);
                s *= 0.28f * Envelope(v, 0.01f, 0.1f, 1f, 0.08f);
                break;
            }
            case Model.Pluck:
            case Model.DistGuitar:
            {
                int i = v.DelayIndex;
                int next = i + 1 == v.DelayLength ? 0 : i + 1;
                float current = v.Delay[i];
                float damping = v.Released ? 0.94f : 0.996f;
                v.Delay[i] = damping * 0.5f * (current + v.Delay[next]);
                v.DelayIndex = next;
                s = current;
                if (v.Model == Model.DistGuitar) s = MathF.Tanh(s * 6f) * 0.5f;
                s *= 0.9f;
                v.Level = Math.Abs(s) > v.Level ? Math.Abs(s) : v.Level * 0.9995f;
                if ((v.Released && v.Time - v.ReleaseTime > 0.6f) || v.Time > 8 || (v.Time > 0.3f && v.Level < 0.0005f)) v.Active = false;
                break;
            }
            case Model.Bass:
            {
                v.Phase += inc;
                float env = Envelope(v, 0.004f, 0.9f, 0.35f, 0.12f);
                float raw = 0.7f * Saw(v.Phase) + 0.5f * Sin(v.Phase * 0.5);
                s = Filter(v, raw, 180 + 1600 * MathF.Exp(-t * 7f) * v.Velocity + f * 2, 0.3f) * env * 0.9f;
                break;
            }
            case Model.Pad:
            {
                v.Phase += inc * vibrato * 1.003;
                v.Phase2 += inc * vibrato * 0.997;
                float raw = 0.5f * (Saw(v.Phase) + Saw(v.Phase2));
                float env = Envelope(v, 0.25f, 1f, 0.85f, 0.6f);
                s = Filter(v, raw, 900 + f * 1.5f, 0.15f) * env * 0.55f;
                break;
            }
            case Model.Brass:
            {
                v.Phase += inc * vibrato;
                float env = Envelope(v, 0.05f, 0.4f, 0.8f, 0.15f);
                float cutoff = 400 + 3000 * Math.Min(1, t * 12) * (0.4f + v.Velocity) * (0.7f + 0.3f * env);
                s = Filter(v, Saw(v.Phase), cutoff, 0.2f) * env * 0.6f;
                break;
            }
            case Model.Reed:
            {
                v.Phase += inc * vibrato;
                float raw = 0.6f * Square(v.Phase) + 0.4f * Saw(v.Phase);
                float env = Envelope(v, 0.03f, 0.3f, 0.85f, 0.1f);
                s = Filter(v, raw, 1200 + f * 2.5f, 0.25f) * env * 0.45f;
                break;
            }
            case Model.Flute:
            {
                v.Phase += inc * vibrato;
                float breath = NextNoise(v) * 0.08f * MathF.Exp(-t * 6f);
                s = (Sin(v.Phase) + 0.15f * Sin(v.Phase * 2) + breath) * Envelope(v, 0.06f, 0.3f, 0.9f, 0.12f) * 0.6f;
                break;
            }
            case Model.Lead:
            {
                v.Phase += inc * vibrato;
                float raw = _program[v.Channel] == 80 ? Square(v.Phase) : Saw(v.Phase);
                s = Filter(v, raw, 2500 + f * 2, 0.3f) * Envelope(v, 0.005f, 0.4f, 0.75f, 0.12f) * 0.45f;
                break;
            }
            default:
                s = Drum(v, t);
                break;
        }
        return s;
    }

    /// <summary>Batería General MIDI simplificada (canal 10): bombo, caja, platillos, toms, palmas, cencerro.</summary>
    private float Drum(Voice v, float t)
    {
        float noise = NextNoise(v);
        float s;
        switch (v.Key)
        {
            case 35 or 36: // bombo
            {
                float freq = 48 + 110 * MathF.Exp(-t * 30);
                v.Phase += freq * _dt;
                s = Sin(v.Phase) * MathF.Exp(-t * 7f) * 1.3f + noise * 0.05f * MathF.Exp(-t * 200);
                if (t > 0.8f) v.Active = false;
                break;
            }
            case 37: // aro
                v.Phase += 1700 * _dt;
                s = (Sin(v.Phase) * 0.5f + noise * 0.4f) * MathF.Exp(-t * 60f);
                if (t > 0.1f) v.Active = false;
                break;
            case 38 or 40: // caja
            {
                v.Phase += (185 + 40 * MathF.Exp(-t * 40)) * _dt;
                v.NoiseLow += 0.6f * (noise - v.NoiseLow);
                s = Sin(v.Phase) * 0.5f * MathF.Exp(-t * 18f) + (noise - v.NoiseLow * 0.5f) * 0.55f * MathF.Exp(-t * 11f);
                if (t > 0.5f) v.Active = false;
                break;
            }
            case 39: // palmas
            {
                float bursts = t < 0.03f ? MathF.Exp(-(t % 0.01f) * 300f) : MathF.Exp(-(t - 0.02f) * 18f);
                v.NoiseLow += 0.3f * (noise - v.NoiseLow);
                s = (noise - v.NoiseLow) * bursts * 0.7f;
                if (t > 0.4f) v.Active = false;
                break;
            }
            case 42 or 44 or 46 or 49 or 51 or 52 or 55 or 57 or 59: // platillos
            {
                float decay = v.Key switch { 42 or 44 => 45f, 46 => 6f, 51 or 59 => 3f, _ => 1.6f };
                v.NoiseLow += 0.85f * (noise - v.NoiseLow);
                float hp = noise - v.NoiseLow;
                v.Phase += 3300 * _dt;
                v.Phase2 += 5100 * _dt;
                float metal = (Square(v.Phase) + Square(v.Phase2)) * 0.08f;
                s = (hp * 0.6f + metal) * MathF.Exp(-t * decay) * 0.6f;
                if (t > 5 / decay + 0.05f) v.Active = false;
                break;
            }
            case 41 or 43 or 45 or 47 or 48 or 50: // toms
            {
                float baseFreq = 70 + (v.Key - 41) * 14;
                v.Phase += (baseFreq + 60 * MathF.Exp(-t * 20)) * _dt;
                s = Sin(v.Phase) * MathF.Exp(-t * 6f) + noise * 0.08f * MathF.Exp(-t * 40);
                if (t > 1f) v.Active = false;
                break;
            }
            case 56: // cencerro
                v.Phase += 540 * _dt;
                v.Phase2 += 800 * _dt;
                s = (Square(v.Phase) + Square(v.Phase2)) * 0.25f * MathF.Exp(-t * 9f);
                if (t > 0.6f) v.Active = false;
                break;
            default: // percusión menor
                v.Phase += (300 + v.Key * 12) * _dt;
                s = (Sin(v.Phase) * 0.4f + noise * 0.3f) * MathF.Exp(-t * 25f);
                if (t > 0.3f) v.Active = false;
                break;
        }
        return s * 0.9f;
    }
}
