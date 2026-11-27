namespace OndaStudio.Audio;

/// <summary>
/// Búfer automático: empieza en el mínimo del dispositivo y sube un escalón cuando hay varios cortes
/// seguidos, hasta encontrar el menor tamaño que el equipo sostiene sin cortar.
/// Un corte aislado (al mover una ventana, por ejemplo) no lo hace subir.
/// </summary>
public sealed class BufferTuner
{
    /// <summary>Escalones en ms; 0 = el mínimo que acepte el dispositivo.</summary>
    public static readonly double[] Steps = [0, 3, 5, 10, 20, 50];

    public const int GlitchesToRaise = 3;
    public const long WindowMs = 10_000;

    private readonly Queue<long> _recent = new();
    private int _lastCount = -1;

    public BufferTuner(double startMs = 0) => CurrentMs = Snap(startMs);

    public double CurrentMs { get; private set; }

    public bool AtMaximum => CurrentMs >= Steps[^1];

    /// <summary>
    /// Recibe el contador de cortes del motor. Devuelve true si conviene subir el búfer
    /// (<see cref="CurrentMs"/> ya tiene el nuevo valor; hay que reabrir el audio).
    /// </summary>
    public bool Observe(int glitches, long nowMs)
    {
        // El contador vuelve a cero al reabrir el dispositivo.
        if (_lastCount < 0 || glitches < _lastCount) _lastCount = glitches;
        for (int i = _lastCount; i < glitches; i++) _recent.Enqueue(nowMs);
        _lastCount = glitches;
        while (_recent.Count > 0 && nowMs - _recent.Peek() > WindowMs) _recent.Dequeue();
        if (_recent.Count < GlitchesToRaise || AtMaximum) return false;
        CurrentMs = Steps[Array.IndexOf(Steps, CurrentMs) + 1];
        _recent.Clear();
        _lastCount = -1;
        return true;
    }

    /// <summary>Vuelve a empezar desde el mínimo (otro dispositivo u otro modo).</summary>
    public void Reset(double startMs = 0)
    {
        CurrentMs = Snap(startMs);
        _recent.Clear();
        _lastCount = -1;
    }

    private static double Snap(double ms) => Steps.FirstOrDefault(s => s >= ms, Steps[^1]);
}
