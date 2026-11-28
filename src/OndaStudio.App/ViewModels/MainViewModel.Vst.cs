using OndaStudio.Audio.Files;
using OndaStudio.Audio.Vst3;
using OndaStudio.Core.Audio;

namespace OndaStudio.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly Dictionary<(string Project, string Track, string Slot), VstLiveEffect> _vst = [];
    private long _vstTransportTail;
    internal IReadOnlyList<VstPlugin> VstPlugins => _settings.VstPlugins ??= [];
    internal bool HasLiveVst => _vst.Values.Any(effect => effect.IsReady);

    internal async Task<IReadOnlyList<VstScanResult>> ScanVstAsync(IEnumerable<string> roots, IProgress<string> progress,
        CancellationToken cancellation)
    {
        var results = new List<VstScanResult>();
        var modules = await Task.Run(() => VstHost.FindModules(roots).ToArray(), cancellation);
        var catalog = VstPlugins.ToDictionary(p => p.Path, StringComparer.OrdinalIgnoreCase);
        foreach (string path in modules)
        {
            cancellation.ThrowIfCancellationRequested();
            progress.Report(Path.GetFileNameWithoutExtension(path));
            var result = await VstHost.ScanAsync(path, cancellation);
            results.Add(result);
            if (result.Plugin is { } plugin) catalog[path] = plugin;
            else catalog.Remove(path);
        }
        _settings.VstPlugins = catalog.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        VstHost.UseCatalog(_settings.VstPlugins);
        RefreshVstRacks();
        SaveSettings();
        return results;
    }

    private void RefreshVstRacks()
    {
        foreach (var track in Tracks.Where(t => t.Data.Rack?.Effects.Any(e => e.Vst is not null) == true))
        {
            track.Mix.Rack = null;
            ConfigureRack(track);
        }
        PruneVst();
    }

    internal VstLiveEffect? LiveVst(TrackViewModel track, VstSlot slot)
    {
        if (track.Data.Rack?.Effects.FirstOrDefault(effect => effect.Vst?.Id == slot.Id)?.Vst is not { } currentSlot) return null;
        slot = currentSlot;
        if (ProjectPath is not { } path || !VstHost.Available || !VstHost.IsKnown(slot.Plugin.Path)) return null;
        var key = (path, track.Id, slot.Id);
        int rate = Project.SampleRate, channels = AudioFiles.RackChannels(track.Data);
        if (_vst.TryGetValue(key, out var current))
        {
            if (current.Matches(slot, rate, channels)) return current;
            current.Dispose();
        }
        return _vst[key] = new VstLiveEffect(slot, rate, channels);
    }

    internal void RetryVst(TrackViewModel track, VstSlot slot)
    {
        if (!CanEdit || track.Locked || ProjectPath is not { } path || !Tracks.Contains(track)) return;
        if (_vst.Remove((path, track.Id, slot.Id), out var failed)) failed.Dispose();
        track.Mix.Rack = null;
        ConfigureRack(track);
    }

    private void PruneVst()
    {
        var slots = Tracks.SelectMany(track => (track.Data.Rack?.Effects ?? []).Where(e => e.Vst is not null)
            .Select(e => (ProjectPath ?? "", track.Id, e.Vst!.Id))).ToHashSet();
        foreach (var key in _vst.Keys.Where(key => !slots.Contains(key) || !VstHost.IsKnown(_vst[key].Plugin.Path)).ToArray())
        {
            _vst[key].Dispose();
            _vst.Remove(key);
        }
        _vstTransportTail = Tracks.Sum(track => (long)(track.Data.Rack is { Bypassed: false } rack
            ? rack.Effects.Count(e => !e.Bypassed && e.Vst is not null) : 0)) * VstLiveEffect.BridgeFrames;
    }

    internal async Task<bool> CaptureVstStateAsync(TrackViewModel track, VstSlot slot, CancellationToken cancellation = default)
    {
        var live = LiveVst(track, slot);
        if (live is null) return false;
        var saved = await live.CommandAsync(new("snapshot"), cancellation);
        if (!Tracks.Contains(track) || track.Data.Rack is not { } rack || saved.State is not { } bytes) return false;
        int index = Array.FindIndex(rack.Effects, effect => effect.Vst?.Id == slot.Id);
        if (index < 0) return false;
        var current = rack.Effects[index];
        if (current.Vst!.State.AsSpan().SequenceEqual(bytes)) return true;
        live.AcceptState(bytes);
        var effects = (RackEffect[])rack.Effects.Clone();
        effects[index] = current with { Vst = current.Vst with { State = bytes } };
        track.Data.Rack = rack with { Effects = effects };
        ConfigureRack(track);
        return true;
    }

    internal Task CaptureCurrentVstStatesAsync(CancellationToken cancellation = default, bool forExport = false)
    {
        if (ProjectPath is not { } path || !HasLiveVst) return Task.CompletedTask;
        var targets = Tracks.Where(track => !forExport || track.Data.Rack is { Bypassed: false })
            .SelectMany(track => (track.Data.Rack?.Effects ?? [])
            .Where(effect => effect.Vst is not null && (!forExport || !effect.Bypassed))
            .Select(effect => (track, slot: effect.Vst!)))
            .Where(item => _vst.TryGetValue((path, item.track.Id, item.slot.Id), out var live) && live.IsReady).ToArray();
        return Task.WhenAll(targets.Select(async item =>
        {
            try { await CaptureVstStateAsync(item.track, item.slot, cancellation); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (!forExport)
            {
                Services.Log.Write($"No se pudo actualizar el estado VST3 de «{item.slot.Plugin.Name}»: {ex.GetBaseException().Message}");
            }
        }));
    }

    private void DisposeVst()
    {
        foreach (var effect in _vst.Values) effect.Dispose();
        _vst.Clear();
    }
}
