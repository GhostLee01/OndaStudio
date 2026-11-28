namespace OndaStudio.Core.Project;

/// <summary>
/// Ruteo entre pistas: cada pista sale a Master o a un bus/grupo y puede enviar a buses auxiliares.
/// Las conexiones forman un grafo que nunca puede tener ciclos (un bus que se alimenta a sí mismo).
/// </summary>
public static class Routing
{
    public const double MinSendDb = -60;
    public const double MaxSendDb = 6;

    /// <summary>Si <paramref name="target"/> puede recibir la salida de otras pistas (buses y grupos).</summary>
    public static bool CanReceiveOutput(TrackData target) => target.IsBus;

    /// <summary>Si <paramref name="target"/> puede recibir envíos (solo buses auxiliares).</summary>
    public static bool CanReceiveSend(TrackData target) => target.Kind == TrackKind.Bus;

    /// <summary>Pistas a las que <paramref name="track"/> manda señal: su salida y sus envíos.</summary>
    public static IEnumerable<string> Destinations(TrackData track)
    {
        if (track.Output is { } output) yield return output;
        foreach (var send in track.Sends) yield return send.Target;
    }

    /// <summary>
    /// Si conectar <paramref name="from"/> → <paramref name="to"/> cerraría un ciclo: es la misma pista o
    /// desde <paramref name="to"/> ya se llega a <paramref name="from"/>.
    /// </summary>
    public static bool WouldCycle(ProjectData project, string from, string to)
    {
        if (from == to) return true;
        var byId = project.Tracks.ToDictionary(t => t.Id);
        var seen = new HashSet<string>();
        var pending = new Stack<string>();
        pending.Push(to);
        while (pending.Count > 0)
        {
            string id = pending.Pop();
            if (id == from) return true;
            if (!seen.Add(id) || !byId.TryGetValue(id, out var track)) continue;
            foreach (string next in Destinations(track)) pending.Push(next);
        }
        return false;
    }

    /// <summary>Si <paramref name="track"/> puede salir a <paramref name="targetId"/> (null = Master).</summary>
    public static bool CanSetOutput(ProjectData project, TrackData track, string? targetId)
    {
        if (targetId is null) return true;
        var target = project.Tracks.FirstOrDefault(t => t.Id == targetId);
        return target is not null && CanReceiveOutput(target) && !WouldCycle(project, track.Id, targetId);
    }

    /// <summary>Si <paramref name="track"/> puede enviar a <paramref name="targetId"/> (sin repetir envíos).</summary>
    public static bool CanSend(ProjectData project, TrackData track, string targetId)
    {
        var target = project.Tracks.FirstOrDefault(t => t.Id == targetId);
        return target is not null && CanReceiveSend(target) && track.Sends.All(s => s.Target != targetId) && !WouldCycle(project, track.Id, targetId);
    }

    /// <summary>Buses y grupos a los que puede salir la pista sin formar un ciclo.</summary>
    public static List<TrackData> OutputChoices(ProjectData project, TrackData track) =>
        project.Tracks.Where(t => CanReceiveOutput(t) && (t.Id == track.Output || CanSetOutput(project, track, t.Id))).ToList();

    /// <summary>Buses a los que la pista envía o puede enviar sin formar un ciclo.</summary>
    public static List<TrackData> SendChoices(ProjectData project, TrackData track) =>
        project.Tracks.Where(t => CanReceiveSend(t) && (track.Sends.Any(s => s.Target == t.Id) || CanSend(project, track, t.Id))).ToList();

    /// <summary>
    /// Quita las conexiones a una pista (al borrarla): quien salía a ella vuelve a Master y sus envíos desaparecen.
    /// Devuelve cuántas pistas cambiaron.
    /// </summary>
    public static int Disconnect(ProjectData project, string targetId)
    {
        int changed = 0;
        foreach (var t in project.Tracks)
        {
            bool touched = false;
            if (t.Output == targetId)
            {
                t.Output = null;
                touched = true;
            }
            if (t.Sends.RemoveAll(s => s.Target == targetId) > 0) touched = true;
            if (touched) changed++;
        }
        return changed;
    }

    /// <summary>
    /// Deja el ruteo en un estado válido: descarta salidas y envíos a pistas que no existen o no pueden recibirlos,
    /// envíos repetidos y cualquier conexión que cierre un ciclo (se conservan las primeras, en el orden de las pistas).
    /// Devuelve cuántas conexiones se descartaron.
    /// </summary>
    public static int Sanitize(ProjectData project)
    {
        var byId = new Dictionary<string, TrackData>();
        foreach (var t in project.Tracks) byId.TryAdd(t.Id, t);
        int dropped = 0;
        var accepted = new Dictionary<string, List<string>>();
        foreach (var t in project.Tracks)
        {
            t.Sends ??= [];
            if (t.Output is { } output && !(byId.TryGetValue(output, out var target) && CanReceiveOutput(target) && Connect(t.Id, output)))
            {
                t.Output = null;
                dropped++;
            }
            var seen = new HashSet<string>();
            dropped += t.Sends.RemoveAll(s =>
            {
                if (s is null) return true;
                bool keep = s.Target is { } id && byId.TryGetValue(id, out var bus) && CanReceiveSend(bus) && seen.Add(id) && Connect(t.Id, id);
                return !keep;
            });
            foreach (var s in t.Sends) s.LevelDb = double.IsFinite(s.LevelDb) ? Math.Clamp(s.LevelDb, MinSendDb, MaxSendDb) : 0;
        }
        return dropped;

        // Acepta la conexión solo si no se puede volver de «to» a «from» con lo ya aceptado.
        bool Connect(string from, string to)
        {
            if (Reaches(to, from)) return false;
            if (!accepted.TryGetValue(from, out var list)) accepted[from] = list = [];
            list.Add(to);
            return true;
        }

        bool Reaches(string start, string goal)
        {
            var seen = new HashSet<string>();
            var pending = new Stack<string>();
            pending.Push(start);
            while (pending.Count > 0)
            {
                string id = pending.Pop();
                if (id == goal) return true;
                if (!seen.Add(id) || !accepted.TryGetValue(id, out var next)) continue;
                foreach (string n in next) pending.Push(n);
            }
            return false;
        }
    }
}
