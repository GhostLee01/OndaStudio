using OndaStudio.Audio.Files;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;

namespace OndaStudio.App.ViewModels;

public sealed partial class MainViewModel
{
    private List<ClipData>? _waveClipboard;

    private (TrackViewModel Track, ClipData[] Pieces)? WaveRegion()
    {
        if (!IsEditorView || EditorClip is not { } clip || TrackOf(clip) is not { } track) return null;
        var pieces = ContiguousRun(clip).Select(c => c.Data).ToArray();
        return pieces.Length == 0 ? null : (track, pieces);
    }

    internal (long From, long To)? WaveSelection()
    {
        if (WaveRegion() is not { } region) return null;
        long from = Math.Max(SelectionStart, region.Pieces[0].Start), to = Math.Min(SelectionEnd, region.Pieces[^1].End);
        return to > from ? (from, to) : null;
    }

    private bool CanChangeWave(TrackViewModel track)
    {
        if (!CanEdit || ProjectPath is null) return false;
        if (!track.Locked) return true;
        StatusText = LockedMessage;
        return false;
    }

    private void SelectWaveRegion()
    {
        if (WaveRegion() is { } region) SetSelection(region.Pieces[0].Start, region.Pieces[^1].End);
    }

    private void CopyWaveSelection()
    {
        if (!CanEdit || WaveRegion() is not { } region || WaveSelection() is not { } selection) return;
        _waveClipboard = WaveEdits.Extract(region.Pieces, selection.From, selection.To);
        _clipboard = null;
        OnPropertyChanged(nameof(CanPaste));
        StatusText = $"Copiadas {selection.To - selection.From:N0} muestras";
    }

    private void CutWaveSelection(bool copy)
    {
        if (WaveRegion() is not { } region || !CanChangeWave(region.Track) || WaveSelection() is not { } selection) return;
        if (copy) CopyWaveSelection();
        ReplaceWave(copy ? "Cortar selección" : "Borrar selección", region, selection.From, selection.To, []);
        SetSelection(selection.From, selection.From);
        Seek(selection.From);
    }

    private void PasteWaveSelection()
    {
        if (WaveClipboard() is not { Count: > 0 } copied || WaveRegion() is not { } region || !CanChangeWave(region.Track)) return;
        var selection = WaveSelection();
        long from = selection?.From ?? Math.Clamp(CursorFrame, region.Pieces[0].Start, region.Pieces[^1].End);
        ReplaceWave("Pegar muestras", region, from, selection?.To ?? from, copied);
        SetSelection(from, from + copied[^1].End);
        Seek(from);
    }

    private IReadOnlyList<ClipData>? WaveClipboard() => _waveClipboard ?? (_clipboard is { IsMidi: false } clip
        ? WaveEdits.Extract([clip], clip.Start, clip.End) : null);

    private void PasteWaveOnTimeline()
    {
        if (!CanEdit || SelectedTrack is not { IsAudio: true, Locked: false } track || _waveClipboard is not { Count: > 0 } copied)
        {
            StatusText = "Selecciona una pista de audio editable para pegar las muestras.";
            return;
        }
        string group = Guid.NewGuid().ToString("N");
        var positioned = copied.Select(ClipEdits.Copy).ToArray();
        foreach (var clip in positioned)
        {
            clip.Start = checked(clip.Start + CursorFrame);
            clip.WaveGroup = group;
        }
        Edit("Pegar muestras", () => track.Data.Clips.AddRange(positioned), positioned[0].Id, autoCrossfades: true);
    }

    internal void SilenceWaveSelection() => ProcessWaveSelection("Silenciar selección", (piece, _, _) => piece.Muted = true);

    private void ProcessWaveSelection(string name, Action<ClipData, long, long> change)
    {
        if (WaveRegion() is not { } region || !CanChangeWave(region.Track) || WaveSelection() is not { } selection) return;
        var pieces = WaveEdits.Extract(region.Pieces, selection.From, selection.To);
        foreach (var piece in pieces) change(piece, piece.Start, selection.To - selection.From);
        ReplaceWave(name, region, selection.From, selection.To, pieces);
    }

    private void ReplaceWave(string name, (TrackViewModel Track, ClipData[] Pieces) region, long from, long to,
        IReadOnlyList<ClipData> inserted, MediaItem? media = null)
    {
        string group = _editorGroupId ?? _editorClipId!;
        var replacement = WaveEdits.Replace(region.Pieces, from, to, inserted, group);
        _editorGroupId = group;
        string? selectId = replacement.FirstOrDefault(c => c.End > from)?.Id ?? replacement.LastOrDefault()?.Id;
        Edit(name, () =>
        {
            var clips = region.Track.Data.Clips;
            int index = clips.IndexOf(region.Pieces[0]);
            foreach (var piece in region.Pieces) clips.Remove(piece);
            clips.InsertRange(Math.Min(index, clips.Count), replacement);
            if (media is not null) Project.Media.Add(media);
        }, selectId);
    }

    internal async Task MixPasteWaveAsync()
    {
        if (WaveClipboard() is not { Count: > 0 } copied || WaveRegion() is not { } region
            || !CanChangeWave(region.Track) || ProjectPath is not { } path) return;
        long from = WaveSelection()?.From ?? Math.Clamp(CursorFrame, region.Pieces[0].Start, region.Pieces[^1].End);
        long length = copied[^1].End, end = checked(from + length);
        long replaceTo = Math.Min(end, region.Pieces[^1].End);
        var pieces = WaveEdits.Extract(region.Pieces, from, replaceTo);
        pieces.AddRange(copied.Select(ClipEdits.Copy));
        string file = Path.Combine(ProjectStore.AudioFolder(path), $"mezcla-{Guid.NewGuid():N}.wav");
        string relative = ProjectStore.MakeRelative(path, file);
        int channels = region.Track.Channels, rate = Project.SampleRate;
        StopPlayback();
        IsBusy = true;
        _operation = new();
        CancellationToken cancellation = _operation.Token;
        StatusText = "Mezclando las muestras del portapapeles…";
        bool committed = false;
        try
        {
            await Task.Run(() => WaveRegionReader.Render(path, pieces, channels, rate, 0, length, file, cancellation), cancellation);
            cancellation.ThrowIfCancellationRequested();
            IsBusy = false;
            ReplaceWave("Pegar mezcla", region, from, replaceTo, [new ClipData { Name = "Pegar mezcla", File = relative, Length = length }],
                new MediaItem { File = relative, Name = "Pegar mezcla", Kind = MediaKind.Audio });
            committed = true;
            SetSelection(from, end);
            Seek(from);
        }
        catch (OperationCanceledException) { StatusText = "Operación cancelada"; }
        catch (Exception ex) { ShowError(ex, "No se pudo pegar la mezcla"); }
        finally
        {
            if (!committed && File.Exists(file) && !Project.Tracks.Any(t => t.Clips.Any(c => c.File == relative)))
            {
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            IsBusy = false;
            _operation.Dispose();
            _operation = null;
        }
    }

    private async Task NormalizeWaveSelectionAsync()
    {
        if (WaveRegion() is not { } region || !CanChangeWave(region.Track) || WaveSelection() is not { } selection
            || ProjectPath is not { } path) return;
        var pieces = WaveEdits.Extract(region.Pieces, selection.From, selection.To);
        long length = selection.To - selection.From;
        int channels = region.Track.Channels, rate = Project.SampleRate;
        StopPlayback();
        IsBusy = true;
        _operation = new();
        CancellationToken cancellation = _operation.Token;
        StatusText = "Midiendo el pico de la selección…";
        try
        {
            float peak = await Task.Run(() =>
            {
                using var reader = new WaveRegionReader(path, pieces, channels, rate, validate: true);
                var samples = new float[4096 * channels];
                float maximum = 0;
                for (long frame = 0; frame < length; frame += 4096)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var block = samples.AsSpan(0, (int)Math.Min(4096, length - frame) * channels);
                    reader.Read(frame, block);
                    foreach (float sample in block) maximum = Math.Max(maximum, Math.Abs(sample));
                }
                return maximum;
            }, cancellation);
            cancellation.ThrowIfCancellationRequested();
            IsBusy = false;
            if (peak < 1e-9) { StatusText = "La selección está en silencio"; return; }
            double gain = 20 * Math.Log10(0.89125094 / peak);
            foreach (var piece in pieces) piece.GainDb = Math.Clamp(piece.GainDb + gain, -60, 24);
            ReplaceWave("Normalizar selección a −1 dBFS", region, selection.From, selection.To, pieces);
        }
        catch (OperationCanceledException) { StatusText = "Operación cancelada"; }
        catch (Exception ex) { ShowError(ex, "No se pudo normalizar la selección"); }
        finally { IsBusy = false; _operation.Dispose(); _operation = null; }
    }
}
