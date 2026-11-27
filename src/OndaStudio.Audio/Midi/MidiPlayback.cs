using OndaStudio.Core.Midi;

namespace OndaStudio.Audio.Midi;

/// <summary>
/// Reproduce las notas de una pista MIDI con su sintetizador, con precisión de muestra: el bloque
/// se parte en cada evento. Si la posición salta (búsqueda, bucle) se apagan las notas y se
/// continúa desde el nuevo punto. Lo usa un único hilo (audio o exportación).
/// </summary>
internal sealed class MidiPlayback
{
    private readonly ScheduledMidi[] _events;
    private readonly int _program;
    private readonly int _channel;
    private int _next;
    private long _expected = long.MinValue;
    private bool _programSent;

    public MidiPlayback(ISynth synth, ScheduledMidi[] events, int program, bool drums)
    {
        Synth = synth;
        _events = events;
        _program = program;
        _channel = drums ? GeneralMidi.DrumChannel : 0;
    }

    public ISynth Synth { get; }
    public int Channel => _channel;

    /// <summary>Envía el instrumento al sintetizador (una vez, desde el hilo que renderiza).</summary>
    public void EnsureProgram()
    {
        if (_programSent) return;
        _programSent = true;
        if (_channel != GeneralMidi.DrumChannel) Synth.Message(0xC0 | _channel, _program, 0);
    }

    /// <summary>Mensaje en vivo (teclado): se fuerza al canal de la pista.</summary>
    public void Live(int status, int data1, int data2)
    {
        EnsureProgram();
        int type = status & 0xF0;
        if (type is 0xC0) return; // el instrumento lo elige la pista
        if (type is < 0x80 or >= 0xF0) return;
        Synth.Message(type | _channel, data1, data2);
    }

    /// <summary>Detiene lo que suena (al parar el transporte).</summary>
    public void Stop()
    {
        Synth.AllNotesOff(false);
        _expected = long.MinValue;
    }

    /// <summary>
    /// Renderiza <paramref name="left"/>.Length frames a partir de <paramref name="position"/>. Desde
    /// <paramref name="silenceFrom"/> no empiezan notas programadas (se está grabando encima); lo tocado en vivo sí suena.
    /// </summary>
    public void Render(long position, Span<float> left, Span<float> right, long silenceFrom = long.MaxValue)
    {
        EnsureProgram();
        int frames = left.Length;
        if (position != _expected)
        {
            // Salto (inicio, búsqueda, vuelta del bucle o pistas reconstruidas): nada queda colgado.
            Synth.AllNotesOff(false);
            _next = MidiSchedule.IndexAt(_events, position);
        }
        int done = 0;
        while (done < frames)
        {
            long at = position + done;
            while (_next < _events.Length && _events[_next].Frame <= at)
            {
                var e = _events[_next++];
                if (e.Frame < position) continue; // ya pasado (no se «persiguen» notas iniciadas antes)
                if (e.Frame >= silenceFrom && !e.IsNoteOff) continue;
                Synth.Message(e.Status, e.Data1, e.Data2);
            }
            long nextFrame = _next < _events.Length ? _events[_next].Frame : long.MaxValue;
            int count = (int)Math.Min(frames - done, nextFrame - at);
            if (count <= 0) count = 1;
            Synth.Render(left.Slice(done, count), right.Slice(done, count));
            done += count;
        }
        _expected = position + frames;
    }

    /// <summary>Sin transporte: solo lo que se toca en vivo.</summary>
    public void RenderIdle(Span<float> left, Span<float> right)
    {
        EnsureProgram();
        Synth.Render(left, right);
        _expected = long.MinValue;
    }
}
