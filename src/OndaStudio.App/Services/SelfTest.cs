using System.Text.Json;
using Microsoft.UI.Xaml;
using NAudio.Wave;
using OndaStudio.App.ViewModels;
using OndaStudio.Audio;
using OndaStudio.Audio.Files;
using OndaStudio.Audio.Midi;
using OndaStudio.Core.Editing;
using OndaStudio.Core.Project;

namespace OndaStudio.App.Services;

/// <summary>
/// Autoprueba de la app real con el dispositivo simulado (no abre el micrófono ni los altavoces
/// y no toca las preferencias del usuario): graba una guía con conteo previo, graba otra pista
/// encima con la salida volviendo por la entrada, mide la alineación, prueba la mezcla,
/// guarda y vuelve a abrir el proyecto. Deja capturas y selftest.json.
/// </summary>
internal static partial class SelfTest
{
    public static async Task RunAsync(MainWindow window, string folder)
    {
        var checks = new Dictionary<string, object?>();
        void Check(string name, bool pass, object? info = null) => checks[name] = new { pass, info };
        CheckFn check = Check;
        string? error = null;
        var vm = window.ViewModel;
        try
        {
            await window.Initialized.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await Task.Delay(800);
            int rate = vm.Project.SampleRate;

            Check("dispositivos-listados", true, new
            {
                entradas = DeviceCatalog.CaptureDevices().Select(d => d.Name).ToArray(),
                salidas = DeviceCatalog.RenderDevices().Select(d => d.Name).ToArray(),
                asio = DeviceCatalog.AsioDrivers(),
            });
            Check("proyecto-creado", vm.ProjectPath is not null && File.Exists(vm.ProjectPath), vm.ProjectPath);
            Check("motor-abierto", vm.Engine.IsOpen, vm.EngineInfo);
            Check("carga-inicial-antes-del-proyecto", File.Exists(Path.Combine(folder, "00-carga-inicial.png")));

            // 1) Pista guía: tono simulado, conteo de 1 compás, metrónomo encendido.
            vm.Bpm = 120;
            vm.SignatureIndex = 2;
            vm.CountInIndex = 1;
            vm.MetronomeOn = true;
            var guide = vm.Tracks[0];
            guide.Name = "Guía";
            Check("guia-de-primeros-pasos", vm.ShowGettingStarted);
            await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "00-inicio.png"));

            window.ShowAudioSettings();
            await Task.Delay(600);
            await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "04-desplegable-audio.png"));
            window.HideAudioSettings();
            await Task.Delay(300);

            // «Grabar» sin ninguna pista armada: se arma sola la pista seleccionada.
            Check("ninguna-pista-armada-al-empezar", vm.Tracks.All(t => !t.Armed));
            vm.Seek(0);
            vm.ToggleRecord();
            Check("autoarmado-de-la-pista-seleccionada", guide.Armed && vm.IsRecording);
            Check("entrada-activa-al-armar", vm.Engine.InputEnabled, vm.Engine.InputDescription);
            await Task.Delay(700);
            Check("conteo-previo", vm.ClockMode == "count", vm.BarBeatText);
            await WaitPosition(vm, (long)(0.9 * rate));
            await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "01-grabando.png"));
            await WaitPosition(vm, 3 * rate);
            await vm.StopRecordingAsync();
            var guideClip = guide.Clips.SingleOrDefault();
            Check("toma-guia", guideClip is not null && guideClip.Data.Start == 0 && Math.Abs(guideClip.Data.Length - 3 * rate) < 0.3 * rate,
                guideClip is null ? null : new { guideClip.Data.Start, guideClip.Data.Offset, segundos = (double)guideClip.Data.Length / rate });

            // 2) Segunda pista encima: la salida vuelve por la entrada (como un micrófono frente al altavoz).
            guide.Armed = false;
            vm.MetronomeOn = false;
            vm.UseSimulatedInput(SimulatedInput.Loopback);
            vm.AddTrack(1);
            var voice = vm.Tracks[^1];
            voice.Name = "Voz";
            voice.Armed = true;
            vm.Seek(0);
            vm.ToggleRecord();
            await WaitPosition(vm, (long)(2.6 * rate));
            await vm.StopRecordingAsync();
            var voiceClip = voice.Clips.SingleOrDefault();
            Check("toma-encima", voiceClip is not null && voiceClip.Data.Start == 0, voiceClip?.Data.Length);
            if (guideClip is not null && voiceClip is not null)
            {
                int lag = BestLag(guideClip, voiceClip, (int)(0.2 * rate), (int)(2.2 * rate), 100);
                Check("alineacion-de-la-toma-encima", Math.Abs(lag) <= 1, new { desfaseMuestras = lag, latenciaSimuladaMs = 45 });
            }

            // 3) Mezcla: volumen, paneo y solo mientras suena.
            voice.Armed = false;
            guide.VolumeDb = -6;
            voice.PanPercent = -30;
            voice.Solo = true;
            vm.MetronomeOn = true;
            vm.ResetLastMasterPeak();
            vm.Seek(0);
            vm.PlayStop();
            await Task.Delay(1300);
            await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "02-mezcla.png"));
            bool playing = vm.IsPlaying;
            vm.StopPlayback();
            Check("reproduce-mezcla", playing && vm.LastMasterPeak > 0.05f, vm.LastMasterPeak);
            Check("sin-cortes", vm.Engine.Underruns == 0, vm.Engine.Underruns);
            voice.Solo = false;

            // 4) Guardar y volver a abrir.
            vm.SaveNow();
            string path = vm.ProjectPath!;
            bool reloaded = await vm.LoadProjectAsync(path);
            Check("proyecto-recargado", reloaded && vm.Tracks.Count == 2 && vm.Tracks.All(t => t.Clips.Count == 1)
                && vm.Tracks[0].Name == "Guía" && vm.Tracks[0].VolumeDb == -6 && vm.Tracks[1].PanPercent == -30 && vm.Bpm == 120,
                vm.Tracks.Select(t => new { t.Name, t.VolumeDb, t.PanPercent, clips = t.Clips.Count }).ToArray());

            // 5) Ediciones reales a través del modelo de la ventana.
            var selected = vm.Tracks[0].Clips[0];
            string originalId = selected.Data.Id;
            long originalLength = selected.Data.Length;
            vm.SelectClip(vm.Tracks[0], selected);
            vm.Seek(rate);
            vm.SplitSelected();
            Check("dividir-clip", vm.Tracks[0].Clips.Count == 2 && vm.Tracks[0].Clips.Sum(c => c.Data.Length) == originalLength);
            vm.Undo();
            Check("deshacer-division", vm.Tracks[0].Clips.Count == 1 && vm.Tracks[0].Clips[0].Data.Length == originalLength);
            vm.Redo();
            Check("rehacer-division", vm.Tracks[0].Clips.Count == 2);
            vm.DuplicateClip();
            Check("duplicar-clip", vm.Tracks[0].Clips.Count == 3);
            vm.Undo();
            vm.MoveClip(originalId, 1, rate * 4);
            Check("mover-entre-pistas", vm.Tracks[1].Clips.Any(c => c.Data.Id == originalId && c.Data.Start == rate * 4));
            vm.Undo();
            selected = vm.Tracks[0].Clips.First(c => c.Data.Id == originalId);
            vm.SelectClip(vm.Tracks[0], selected);
            vm.SetSelection(100, rate - 100);
            vm.TrimToSelection();
            Check("recortar-clip", vm.SelectedClip?.Data.Length == rate - 200);
            vm.Undo();
            selected = vm.Tracks[0].Clips.First(c => c.Data.Id == originalId);
            vm.SelectClip(vm.Tracks[0], selected);
            vm.ToggleClipMute();
            Check("silenciar-clip", vm.SelectedClip?.Data.Muted == true);
            vm.Undo();
            var effects = ClipEdits.Copy(vm.SelectedClip!.Data);
            effects.GainDb = -3; effects.MidDb = 2; effects.Compressor = true;
            vm.ApplyEffects(effects, .03, .05);
            Check("efectos-y-fundidos", vm.SelectedClip!.Data.FadeIn == (long)(.03 * rate) && vm.SelectedClip.Data.Compressor && vm.SelectedClip.Data.MidDb == 2,
                new { vm.SelectedClip.Data.FadeIn, esperado = (long)(.03 * rate) });
            await vm.NormalizeAsync();
            Check("normalizar", !vm.IsBusy && vm.SelectedClip!.Data.GainDb != -3);
            vm.CopyClip(); vm.Seek(rate * 4); vm.PasteClip();
            Check("copiar-pegar", vm.Tracks[0].Clips.Count == 3);
            vm.Undo();
            vm.SetSelection(0, rate);
            vm.LoopEnabled = true; vm.Seek(0); vm.PlayStop();
            await Task.Delay(1300);
            Check("bucle", vm.IsPlaying && vm.Engine.Position < rate && vm.Engine.Position >= 0);
            vm.StopPlayback(); vm.LoopEnabled = false;
            foreach (var format in Enum.GetValues<ExportFormat>())
            {
                string export = Path.Combine(folder, "mezcla." + format.ToString().ToLowerInvariant());
                await vm.ExportAsync(export, true, new ExportOptions(format, 48000, 24, format == ExportFormat.Mp3 ? 192 : 5));
                var media = await vm.Files.ProbeAsync(export);
                Check("exportar-" + format, File.Exists(export) && Math.Abs(media.Seconds - 1) < .1 && media.Channels == 2);
            }
            await vm.ImportAudioAsync(Path.Combine(folder, "mezcla.ogg"), vm.Tracks[1], rate * 4);
            Check("importar-en-pista", vm.Tracks.Count == 2 && vm.Tracks[1].Clips.Any(c => c.Data.Start == rate * 4));
            vm.SaveNow();
            await vm.LoadProjectAsync(path);
            Check("persistencia-fase3", vm.Project.FormatVersion >= 2 && vm.Tracks[0].Clips.Any(c => c.Data.Compressor && c.Data.FadeIn == (long)(.03 * rate)));
            vm.SelectClip(vm.Tracks[0], vm.Tracks[0].Clips[0]);
            vm.SetSelection(0, rate);
            vm.InfoOpen = false;
            window.ZoomFit();
            var effectsDialog = window.ShowEffectsAsync();
            await Task.Delay(500);
            await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "05-efectos.png"));
            window.HideEditorDialog();
            await effectsDialog;

            await Phase4Async(window, folder, check);

            await Task.Delay(1000);
            await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "03-final.png"));

            await V2Async(window, folder, check);
            await V2Phase2Async(window, folder, check);
            await V2BusesAsync(window, folder, check);
            await V2AutomationAsync(window, folder, check);
            await V2CrossfadesAsync(window, folder, check);
            await V2WaveEditingAsync(window, folder, check);
            await WhatsAppImportAsync(window, folder, check);
            await V2RackAsync(window, folder, check);
            await V2DeliveryAsync(window, folder, check);
            await V2VstAsync(window, folder, check);
        }
        catch (Exception ex)
        {
            error = ex.ToString();
        }

        bool ok = error is null && checks.Values.All(c => (bool)c!.GetType().GetProperty("pass")!.GetValue(c)!);
        var report = new { ok, checks, error };
        await File.WriteAllTextAsync(Path.Combine(folder, "selftest.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        if (!Environment.GetCommandLineArgs().Contains("--keep-open")) Application.Current.Exit();
    }

    /// <summary>Fase 4: MIDI (en vivo, grabado, editor de notas, .mid), flechas, orden de pistas y presets.</summary>
    private delegate void CheckFn(string name, bool pass, object? info = null);

    private static async Task Phase4Async(MainWindow window, string folder, CheckFn Check)
    {
        var vm = window.ViewModel;
        int rate = vm.Project.SampleRate;
        foreach (var t in vm.Tracks) { t.Armed = false; t.Solo = false; }

        // 0) Volver a grabar en la misma pista: la toma nueva reemplaza lo que había debajo.
        var regrab = vm.Tracks[0];
        string regrabId = regrab.Id;
        int clipsBefore = regrab.Clips.Count;
        vm.SelectedTrack = regrab;
        vm.CountInIndex = 0;
        vm.MetronomeOn = false;
        vm.Seek(rate / 2);
        vm.ToggleRecord(); // se arma sola la pista seleccionada
        await WaitPosition(vm, (long)(1.4 * rate));
        await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "08-regrabando.png"));
        await WaitPosition(vm, (long)(1.8 * rate));
        await vm.StopRecordingAsync();
        regrab = vm.Tracks.First(t => t.Id == regrabId);
        var sorted = regrab.Clips.OrderBy(c => c.Data.Start).ToList();
        var newTake = vm.SelectedClip;
        bool noOverlap = sorted.Zip(sorted.Skip(1)).All(p => p.First.Data.End <= p.Second.Data.Start);
        Check("regrabar-reemplaza-sin-superponer", noOverlap && newTake is not null && sorted.Contains(newTake) && newTake.Data.Start >= rate / 2,
            sorted.Select(c => new { c.Data.Name, c.Data.Start, c.Data.End }).ToArray());
        await Task.Delay(300);
        await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "09-regrabado.png"));
        regrab.Armed = false;
        vm.Undo();
        regrab = vm.Tracks.First(t => t.Id == regrabId);
        Check("deshacer-regrabacion", regrab.Clips.Count == clipsBefore, regrab.Clips.Count);
        regrab.Armed = false;

        // 1) Mover con las flechas: dos pasos de un tiempo se deshacen de una vez.
        var guide = vm.Tracks[0];
        var clip = guide.Clips.OrderBy(c => c.Data.Start).First();
        long start = clip.Data.Start;
        vm.SnapToBeat = true;
        vm.SelectClip(guide, clip);
        vm.Nudge(1, MainViewModel.NudgeSize.Normal);
        vm.Nudge(1, MainViewModel.NudgeSize.Normal);
        long beat = (long)Math.Round(vm.Tempo.FramesPerBeat(rate));
        Check("flechas-mueven-el-clip", clip.Data.Start == start + 2 * beat, new { antes = start, despues = clip.Data.Start, beat });
        vm.Undo();
        clip = vm.Tracks[0].Clips.First(c => c.Data.Id == clip.Data.Id);
        Check("flechas-un-solo-deshacer", clip.Data.Start == start, clip.Data.Start);
        vm.SnapToBeat = false;

        // 2) ↑ ↓ cambian el clip de pista; Alt+↑ ↓ reordenan pistas.
        vm.SelectClip(vm.Tracks[0], clip);
        vm.MoveSelectionToTrack(1);
        Check("flecha-abajo-cambia-de-pista", vm.Tracks[1].Clips.Any(c => c.Data.Id == clip.Data.Id));
        vm.Undo();
        string firstName = vm.Tracks[0].Name;
        vm.SelectedTrack = vm.Tracks[0];
        vm.MoveSelectedTrack(1);
        Check("reordenar-pistas", vm.Tracks[1].Name == firstName && vm.Project.Tracks[1].Name == firstName);
        vm.Undo();
        Check("deshacer-reordenar", vm.Tracks[0].Name == firstName);

        // 3) Selección múltiple: Ctrl+clic en dos clips y moverlos juntos.
        var a = vm.Tracks[0].Clips[0];
        var b = vm.Tracks[1].Clips[0];
        long aStart = a.Data.Start, bStart = b.Data.Start;
        vm.SelectClip(vm.Tracks[0], a);
        vm.ToggleClipSelection(vm.Tracks[1], b);
        vm.Nudge(1, MainViewModel.NudgeSize.Bar);
        long bar = (long)Math.Round(vm.Tempo.FramesPerBar(rate));
        Check("seleccion-multiple", vm.SelectedClips.Count == 2 && a.Data.Start == aStart + bar && b.Data.Start == bStart + bar);
        vm.Undo();

        // 4) Presets de edición.
        var target = vm.Tracks[0].Clips[0];
        vm.SelectClip(vm.Tracks[0], target);
        var voice = vm.Presets.First(p => p.Name == "Voz clara");
        vm.ApplyPreset(voice);
        target = vm.Tracks[0].Clips.First(c => c.Data.Id == target.Data.Id);
        Check("preset-voz-clara", target.Data.LowDb == voice.LowDb && target.Data.Compressor && target.Data.Ratio == voice.Ratio);
        vm.SaveUserPreset(EffectPreset.From("Mi voz", target.Data, rate, false));
        Check("preset-propio", vm.Presets.First().Name == "Mi voz" && !vm.Presets.First().BuiltIn);
        vm.DeleteUserPreset("Mi voz");
        vm.Undo();

        // 5) Pista MIDI: el teclado suena en vivo con el transporte parado (sintetizador integrado).
        vm.AddMidiTrack();
        var midi = vm.Tracks[^1];
        Check("pista-midi", midi.IsMidi && vm.SelectedTrack == midi && vm.Engine.Synths.Name.Length > 0);
        await Task.Delay(300);
        vm.ResetLastMasterPeak();
        vm.SimulateMidi(0x90, 60, 110);
        await Task.Delay(350);
        vm.SimulateMidi(0x80, 60, 0);
        await Task.Delay(150);
        Check("midi-en-vivo-suena", vm.LastMasterPeak > 0.01f, vm.LastMasterPeak);

        // 6) Grabar desde el teclado con conteo previo: las notas quedan donde se escuchaban.
        midi.Armed = true;
        vm.CountInIndex = 1;
        vm.MetronomeOn = true;
        vm.Seek(0);
        vm.ToggleRecord();
        Check("grabacion-midi-sin-microfono", vm.IsRecording && !vm.Engine.ActiveTakes.Any(), vm.Engine.InputDescription);
        await WaitPosition(vm, (long)(0.4 * rate));
        var played = new List<long>();
        for (int i = 0; i < 4; i++)
        {
            played.Add(vm.Engine.Position);
            vm.SimulateMidi(0x90, 60 + i * 2, 100);
            await Task.Delay(150);
            vm.SimulateMidi(0x80, 60 + i * 2, 0);
            await Task.Delay(100);
        }
        await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "06-grabando-midi.png"));
        await vm.StopRecordingAsync();
        var take = midi.Clips.SingleOrDefault();
        var notes = take?.Data.Notes ?? [];
        // La nota se coloca en lo que se oía: un poco antes de la posición que se estaba calculando (latencia de salida).
        // El reloj del dispositivo simulado va algo atrasado, así que aquí solo se exige el sentido y el orden de magnitud;
        // la precisión a la muestra la comprueba Phase4Tests.Engine_RecordsMidiWhereItWasHeard.
        var offsets = notes.Select((n, i) => (double)(played[Math.Min(i, played.Count - 1)] - (take!.Data.Start + n.Start)) * 1000 / rate).ToArray();
        var gaps = notes.Zip(notes.Skip(1), (x, y) => (double)(y.Start - x.Start) * 1000 / rate).ToArray();
        Check("toma-midi", take is not null && notes.Count == 4 && notes.Select(n => n.Key).SequenceEqual([60, 62, 64, 66]) && take.Data.Start == 0,
            new { notas = notes.Count, teclas = notes.Select(n => n.Key).ToArray() });
        Check("toma-midi-colocada-donde-se-oia", offsets.Length == 4 && offsets.All(o => o > 0 && o < 100) && gaps.All(g => Math.Abs(g - 250) < 60),
            new { adelantoMs = offsets.Select(o => Math.Round(o, 1)).ToArray(), separacionMs = gaps.Select(g => Math.Round(g, 1)).ToArray() });
        midi.Armed = false;
        vm.MetronomeOn = false;

        // 7) Editor de notas: escribir, cuantizar y deshacer.
        if (take is not null)
        {
            vm.SelectClip(midi, take);
            vm.OpenPianoRoll();
            await Task.Delay(500);
            Check("editor-de-notas-abierto", vm.IsPianoRollOpen && vm.PianoRollClip == take);
            var pianoRoll = window.PianoRoll;
            pianoRoll.Fit();
            double atFit = pianoRoll.VisibleStartFrame;
            pianoRoll.ScrollTime(1);
            bool canScrollRight = pianoRoll.VisibleStartFrame > 0;
            pianoRoll.ScrollTime(-1);
            pianoRoll.ScrollTime(-1);
            double atScrollLimit = pianoRoll.VisibleStartFrame;
            pianoRoll.ZoomTimeAt(300, 1.25);
            double atZoomLimit = pianoRoll.VisibleStartFrame;
            Check("piano-roll-inicio-compas-1", atFit == 0 && canScrollRight && atScrollLimit == 0 && atZoomLimit == 0,
                new { atFit, canScrollRight, atScrollLimit, atZoomLimit });
            pianoRoll.Fit();
            int count = take.Data.Notes!.Count;
            string before = vm.BeginNoteEdit();
            take.Data.Notes.Add(new MidiNote { Start = rate / 2 + 37, Length = rate / 4, Key = 72, Velocity = 90 });
            vm.CommitNoteEdit(before, "Escribir nota");
            Check("escribir-nota", take.Data.Notes.Count == count + 1);
            window.PianoRoll.GridIndex = 1; // corcheas
            window.PianoRoll.Quantize();
            take = midi.Clips.First();
            double eighth = vm.FramesPerWholeNote / 8;
            Check("cuantizar", take.Data.Notes!.All(n => Math.Abs(Math.IEEERemainder(take.Data.Start + n.Start - take.Data.Offset, eighth)) < 2),
                take.Data.Notes!.Select(n => n.Start).ToArray());
            vm.Undo();
            vm.Undo();
            // Deshacer reconstruye las vistas: se vuelve a buscar la pista por su id.
            midi = vm.Tracks.First(t => t.Id == midi.Id);
            take = midi.Clips.First();
            Check("deshacer-notas", take.Data.Notes!.Count == count && vm.IsPianoRollOpen && vm.PianoRollClip == take, take.Data.Notes!.Count);
            window.PianoRoll.Fit();
            await Task.Delay(400);
            await WindowCapture.SavePngAsync(window.Handle, Path.Combine(folder, "07-editor-de-notas.png"));
        }

        // 8) Reproducir y exportar la pista MIDI (sola).
        midi = vm.Tracks.First(t => t.Id == midi.Id);
        midi.Solo = true;
        Check("solo-en-la-pista-midi", vm.Project.Tracks.Single(t => t.Solo).Id == midi.Id);
        vm.ResetLastMasterPeak();
        vm.Seek(0);
        vm.PlayStop();
        await Task.Delay(1300);
        bool playing = vm.IsPlaying;
        vm.StopPlayback();
        Check("reproduce-midi", playing && vm.LastMasterPeak > 0.01f, vm.LastMasterPeak);
        string wav = Path.Combine(folder, "midi-solo.wav");
        await vm.ExportAsync(wav, false, new ExportOptions(ExportFormat.Wav, rate, 24));
        float peak = 0;
        if (File.Exists(wav))
        {
            using var reader = new WaveFileReader(wav);
            var data = new float[reader.SampleCount * reader.WaveFormat.Channels];
            reader.ToSampleProvider().Read(data);
            peak = data.Length == 0 ? 0 : data.Max(Math.Abs);
        }
        Check("exporta-midi-en-la-mezcla", peak > 0.01f, peak);
        midi.Solo = false;

        // 9) Archivos .mid: exportar las pistas MIDI e importarlas de nuevo.
        string mid = Path.Combine(folder, "notas.mid");
        vm.ExportMidi(mid);
        int tracksBefore = vm.Tracks.Count;
        await vm.ImportMidiAsync(mid);
        var imported = vm.Tracks.Skip(tracksBefore).ToList();
        Check("exportar-e-importar-mid", File.Exists(mid) && imported.Count == 1 && imported[0].IsMidi && imported[0].Clips.Single().Data.Notes!.Count == 4,
            imported.Select(t => new { t.Name, notas = t.Clips.Sum(c => c.Data.Notes?.Count ?? 0) }).ToArray());
        vm.Undo();
        Check("deshacer-importar-mid", vm.Tracks.Count == tracksBefore);

        // 10) Guardar y volver a abrir con MIDI.
        vm.InfoOpen = false;
        vm.SaveNow();
        string path = vm.ProjectPath!;
        await vm.LoadProjectAsync(path);
        var reloaded = vm.Tracks.FirstOrDefault(t => t.IsMidi);
        Check("persistencia-midi", vm.Project.FormatVersion == ProjectStore.CurrentVersion && reloaded is not null && reloaded.Clips.Sum(c => c.Data.Notes!.Count) == 4);

        // Estado final para la captura: pista MIDI con el editor de notas abierto.
        if (reloaded is { Clips.Count: > 0 })
        {
            vm.SelectClip(reloaded, reloaded.Clips[0]);
            vm.OpenPianoRoll();
        }
        vm.InfoOpen = false;
        window.ZoomFit();
        vm.Seek(rate / 2);
    }

    private static async Task WaitPosition(MainViewModel vm, long frame)
    {
        var timeout = DateTime.UtcNow.AddSeconds(30);
        while (vm.Engine.Position < frame)
        {
            if (DateTime.UtcNow > timeout) throw new TimeoutException($"El transporte no llegó a {frame}.");
            await Task.Delay(20);
        }
    }

    /// <summary>Desfase (en muestras) que mejor alinea la toma con la guía, en la línea de tiempo.</summary>
    private static int BestLag(ClipView guide, ClipView take, int from, int to, int range)
    {
        float[] a = ReadTimeline(guide, from - range, to + range);
        float[] b = ReadTimeline(take, from - range, to + range);
        int best = 0;
        double bestScore = double.MinValue;
        for (int lag = -range; lag <= range; lag++)
        {
            double sum = 0;
            for (int i = range; i < a.Length - range; i++) sum += a[i] * b[i + lag];
            if (sum > bestScore)
            {
                bestScore = sum;
                best = lag;
            }
        }
        return best;
    }

    private static float[] ReadTimeline(ClipView clip, long from, long to)
    {
        using var reader = new WaveFileReader(clip.FullPath);
        int channels = reader.WaveFormat.Channels;
        var all = new float[reader.SampleCount * channels];
        reader.ToSampleProvider().Read(all);
        var result = new float[to - from];
        for (long t = from; t < to; t++)
        {
            long f = t - clip.Data.Start + clip.Data.Offset;
            if (f >= 0 && f < reader.SampleCount) result[t - from] = all[f * channels];
        }
        return result;
    }
}
