using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;

namespace OndaStudio.App.ViewModels;

/// <summary>
/// Buses, grupos y envíos (fase 2, bloque 2). Cada pista sale a Master o a un bus/grupo y puede enviar a buses.
/// Nunca se permite un ciclo: las listas solo ofrecen destinos válidos y cada cambio se vuelve a comprobar.
/// Salida, envíos y pre/post quedan en el historial; el nivel de envío es en vivo, como el volumen.
/// </summary>
public sealed partial class MainViewModel
{
    private static readonly string BusColor = "#94A3B8";
    private static readonly string GroupColor = "#F59E0B";

    /// <summary>
    /// Agrega un bus auxiliar o un grupo. Un grupo nuevo recibe la salida de la pista seleccionada (si es una pista normal).
    /// Con <paramref name="sendFrom"/> (botón «+ Bus» de la pestaña Bus) esa pista queda enviando al bus nuevo, en un solo paso de deshacer.
    /// </summary>
    public TrackViewModel? AddBus(TrackKind kind, TrackViewModel? sendFrom = null)
    {
        if (!CanEdit || kind == TrackKind.Normal) return null;
        string before = EditHistory.Snapshot(Project);
        int count = Project.Tracks.Count(t => t.Kind == kind) + 1;
        var data = new TrackData
        {
            Name = kind == TrackKind.Bus ? $"Bus {count}" : $"Grupo {count}",
            Kind = kind,
            Channels = 2,
            Color = kind == TrackKind.Bus ? BusColor : GroupColor,
        };
        var member = kind == TrackKind.Group && SelectedTrack is { IsBus: false } selected ? selected : null;
        Project.Tracks.Add(data);
        if (member is not null) member.Data.Output = data.Id;
        if (kind == TrackKind.Bus && sendFrom is not null && Project.Tracks.Contains(sendFrom.Data)) sendFrom.Data.Sends.Add(new SendData { Target = data.Id });
        var vm = CreateTrackViewModel(data);
        vm.RefreshInputOptions(InputChannelCount);
        Tracks.Add(vm);
        if (sendFrom is null) SelectedTrack = vm;
        Project.FormatVersion = ProjectStore.CurrentVersion;
        SyncEngineTracks(routingOnly: true);
        sendFrom?.ShowSendTo(data.Id);
        TracksStructureChanged();
        History.Record(kind == TrackKind.Bus ? "Agregar bus" : "Agregar grupo", before, Project);
        NotifyEditing();
        if (sendFrom is not null)
        {
            StatusText = $"«{data.Name}» creado y «{sendFrom.Name}» le envía a 0 dB (post-fader). Ajusta el nivel en la pestaña Bus.";
            return vm;
        }
        StatusText = kind == TrackKind.Bus
            ? $"«{data.Name}» creado: en la pestaña Bus de cada pista elige este bus y actívale un envío."
            : member is not null
                ? $"«{data.Name}» creado y «{member.Name}» sale ahora por él. Elige el grupo en el «Out» de otras pistas para sumarlas."
                : $"«{data.Name}» creado: elígelo en el «Out» de las pistas que quieras agrupar.";
        return vm;
    }

    /// <summary>Cambia la salida de una pista (null = Master). Rechaza destinos que no son buses o que formarían un ciclo.</summary>
    public bool SetOutput(TrackViewModel track, string? targetId)
    {
        if (track.Data.Output == targetId) return true;
        if (!CanEdit || !Routing.CanSetOutput(Project, track.Data, targetId))
        {
            StatusText = CanEdit ? "Ese ruteo no es posible: formaría un ciclo (la señal volvería a la misma pista)." : "No se puede cambiar el ruteo ahora.";
            RefreshRouting();
            return false;
        }
        string before = EditHistory.Snapshot(Project);
        track.Data.Output = targetId;
        string where = targetId is null ? "Master" : Project.Tracks.First(t => t.Id == targetId).Name;
        CommitRouting($"Salida de «{track.Name}» a {where}", before);
        return true;
    }

    /// <summary>Activa o quita el envío de una pista a un bus. Un envío nuevo empieza post-fader a 0 dB.</summary>
    public bool SetSend(TrackViewModel track, string busId, bool enabled)
    {
        var existing = track.Data.Sends.FirstOrDefault(s => s.Target == busId);
        if (enabled == existing is not null) return true;
        if (!CanEdit || (enabled && !Routing.CanSend(Project, track.Data, busId)))
        {
            StatusText = CanEdit ? "Ese envío no es posible: formaría un ciclo (la señal volvería a la misma pista)." : "No se puede cambiar el ruteo ahora.";
            RefreshRouting();
            return false;
        }
        string before = EditHistory.Snapshot(Project);
        string bus = Project.Tracks.First(t => t.Id == busId).Name;
        if (enabled) track.Data.Sends.Add(new SendData { Target = busId });
        else track.Data.Sends.Remove(existing!);
        CommitRouting(enabled ? $"Envío de «{track.Name}» a {bus}" : $"Quitar envío de «{track.Name}» a {bus}", before);
        return true;
    }

    /// <summary>Pasa un envío a pre-fader (no lo cambia el volumen de la pista) o a post-fader.</summary>
    public void SetSendPreFader(TrackViewModel track, string busId, bool preFader)
    {
        if (!CanEdit || track.Data.Sends.FirstOrDefault(s => s.Target == busId) is not { } send || send.PreFader == preFader) return;
        string before = EditHistory.Snapshot(Project);
        send.PreFader = preFader;
        CommitRouting(preFader ? "Envío pre-fader" : "Envío post-fader", before);
    }

    /// <summary>Nivel de un envío en dB (en vivo, sin historial). Para la autoprueba y el diálogo numérico.</summary>
    public void SetSendLevel(TrackViewModel track, string busId, double db)
    {
        track.ShowSendTo(busId);
        track.SendLevelDb = db;
    }

    private void CommitRouting(string name, string before)
    {
        Project.FormatVersion = ProjectStore.CurrentVersion;
        History.Record(name, before, Project);
        SyncEngineTracks(routingOnly: true);
        ProjectChanged();
        NotifyEditing();
        TimelineChanged?.Invoke();
        StatusText = name + " · Ctrl+Z para deshacer";
    }

    /// <summary>Vuelve a armar en cada pista las opciones de «Out» y de envíos (solo destinos sin ciclo).</summary>
    private void RefreshRouting()
    {
        var names = Project.Tracks.ToDictionary(t => t.Id, t => t.Name);
        foreach (var track in Tracks)
        {
            var data = track.Data;
            var outputs = new List<(string? Id, string Name)> { (null, "Master") };
            outputs.AddRange(Routing.OutputChoices(Project, data).Select(t => ((string?)t.Id, t.Name)));
            var sends = Routing.SendChoices(Project, data).Select(t => (t.Id, t.Name)).ToList();
            string info;
            if (track.IsBus)
            {
                int members = Project.Tracks.Count(t => t.Output == data.Id);
                int senders = Project.Tracks.Count(t => t.Sends.Any(s => s.Target == data.Id));
                info = (track.IsGroup ? "Grupo" : "Bus") + (members + senders == 0 ? " · aún no le llega nada"
                    : $" · {Plural(members, "pista", "pistas")} por Out" + (senders > 0 ? $", {Plural(senders, "envío", "envíos")}" : ""));
            }
            else
            {
                info = data.Sends.Count == 0 ? "Sin envíos" : string.Join(", ", data.Sends.Select(s => names.GetValueOrDefault(s.Target, "?") + (s.PreFader ? " (pre)" : "")));
            }
            track.RefreshRouting(outputs, sends, info);
        }

        static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
    }

    /// <summary>Conecta los avisos de ruteo de una pista nueva.</summary>
    private void WireRouting(TrackViewModel track)
    {
        track.OutputRequested = (t, id) => SetOutput(t, id);
        track.SendToggled = (t, id, on) => SetSend(t, id, on);
        track.SendPreToggled = SetSendPreFader;
        track.Renamed = t => { if (t.IsBus) RefreshRouting(); };
    }
}
