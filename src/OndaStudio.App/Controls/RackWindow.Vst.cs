using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OndaStudio.Audio.Vst3;
using OndaStudio.Core.Audio;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace OndaStudio.App.Controls;

internal sealed partial class RackWindow
{
    private readonly Button _vstEditor = new() { Content = "Abrir editor" };
    private readonly Button _vstNumbers = new() { Content = "Parámetros" };
    private readonly Button _vstSave = new() { Content = "Guardar estado" };
    private readonly Button _vstRetry = new() { Content = "Reintentar", Visibility = Visibility.Collapsed };
    private readonly TextBlock _vstStatus = new() { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _vstPanel = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly StackPanel _vstParameterPanel = new() { Spacing = 5 };
    private bool _vstPickerOpen, _vstCommand;
    private string? _visibleVstSlot;

    private void InitializeVstPanel()
    {
        _vstPanel.Children.Add(Row(_vstEditor, _vstNumbers, _vstSave));
        _vstPanel.Children.Add(_vstStatus);
        _vstPanel.Children.Add(_vstRetry);
        _vstPanel.Children.Add(_vstParameterPanel);
        _vstRetry.Click += (_, _) =>
        {
            if (Active?.Vst is { } slot && _vm.FindRackTrack(_path, _trackId) is { } track)
                _vm.RetryVst(track, slot);
        };
        _vstEditor.Click += async (_, _) => await WithVstAsync(async (live, _, _) =>
        {
            await live.CommandAsync(new("editor"), _closed.Token);
            _status.Text = "Usa Guardar estado para incorporar los cambios del editor al proyecto.";
        });
        _vstNumbers.Click += async (_, _) => await WithVstAsync(ShowVstParametersAsync);
        _vstSave.Click += async (_, _) => await WithVstAsync(async (_, slot, track) =>
        {
            if (await _vm.CaptureVstStateAsync(track, slot, _closed.Token))
            {
                _vm.SaveNow();
                _status.Text = $"Estado de «{slot.Plugin.Name}» guardado en el proyecto.";
            }
        });
    }

    private async Task WithVstAsync(Func<VstLiveEffect, VstSlot, ViewModels.TrackViewModel, Task> action)
    {
        if (_vstCommand || Active?.Vst is not { } slot || _vm.FindRackTrack(_path, _trackId) is not { Locked: false } track
            || _vm.LiveVst(track, slot) is not { } live) return;
        _vstCommand = true;
        RefreshVstStatus();
        try { await action(live, slot, track); }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception ex) { _status.Text = ex.GetBaseException().Message; }
        finally { _vstCommand = false; }
    }

    private async Task ShowVstParametersAsync(VstLiveEffect live, VstSlot slot, ViewModels.TrackViewModel track)
    {
        var reply = await live.CommandAsync(new("parameters"), _closed.Token);
        if (Active?.Vst?.Id != slot.Id) return;
        _vstParameterPanel.Children.Clear();
        foreach (var parameter in reply.Parameters ?? [])
        {
            var box = new NumberBox
            {
                Header = string.IsNullOrWhiteSpace(parameter.Name) ? $"Parámetro {parameter.Id}" : parameter.Name,
                Minimum = 0, Maximum = 1, SmallChange = parameter.Steps > 0 ? 1d / parameter.Steps : 0.01,
                Value = Math.Clamp(parameter.Value, 0, 1), SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            };
            box.ValueChanged += async (_, e) =>
            {
                if (!double.IsFinite(e.NewValue) || Active?.Vst?.Id != slot.Id || !_vm.CanEdit) return;
                try
                {
                    await live.CommandAsync(new("parameter", Parameter: parameter.Id, Value: e.NewValue), _closed.Token);
                    if (await _vm.CaptureVstStateAsync(track, slot, _closed.Token)) _vm.SaveNow();
                }
                catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
                catch (Exception ex) { _status.Text = ex.GetBaseException().Message; }
            };
            _vstParameterPanel.Children.Add(box);
        }
        if (_vstParameterPanel.Children.Count == 0) _status.Text = "El plugin no expone parámetros editables.";
    }

    private void RefreshVstStatus()
    {
        if (Active?.Vst is not { } slot || _vm.FindRackTrack(_path, _trackId) is not { } track) return;
        if (_selection is not null)
        {
            _vstStatus.Text = VstHost.IsKnown(slot.Plugin.Path)
                ? "Se aplicará con el estado guardado en la cadena."
                : "Plugin ausente del catálogo. Escanea su carpeta desde el rack de una pista.";
            _vstEditor.IsEnabled = _vstNumbers.IsEnabled = _vstSave.IsEnabled = false;
            _vstRetry.Visibility = Visibility.Collapsed;
            return;
        }
        var live = _vm.LiveVst(track, slot);
        string text = live is null ? "Plugin ausente del catálogo. Escanea su carpeta para recuperarlo."
            : live.Error ?? (live.IsReady ? $"{slot.Plugin.Vendor} · {VstLiveEffect.BridgeFrames} muestras de búfer"
                : "Preparando el plugin en su proceso aislado…");
        if (_vstStatus.Text != text) _vstStatus.Text = text;
        bool enable = live?.IsReady == true && !_vstCommand && !track.Locked && _vm.CanEdit;
        _vstEditor.IsEnabled = enable && live!.HasEditor;
        _vstNumbers.IsEnabled = _vstSave.IsEnabled = enable;
        _vstRetry.Visibility = live?.Error is not null && !track.Locked && _vm.CanEdit ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void AddVst(VstPlugin plugin)
    {
        if (_selection is not null || _rack.Effects.Length >= EffectRack.MaximumEffects) return;
        var effect = RackCatalog.Create(RackKind.Vst3) with { Vst = VstSlot.Create(plugin) };
        SetRack(_rack with { Effects = [.. _rack.Effects, effect] }, "Agregar VST3", _rack.Effects.Length);
    }

    private async Task PickVstAsync()
    {
        if (_vstPickerOpen || Content is not FrameworkElement root) return;
        if (!VstHost.Available)
        {
            _status.Text = "El host VST3 está disponible en la compilación Windows x64.";
            return;
        }
        _vstPickerOpen = true;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        var list = new ListView { Height = 195 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 430 };
        var scan = new Button { Content = "Escanear carpetas VST3" };
        var addFolder = new Button { Content = "Elegir carpeta…" };
        var layout = new StackPanel { Spacing = 8 };
        layout.Children.Add(Row(scan, addFolder));
        layout.Children.Add(list);
        layout.Children.Add(status);
        var dialog = new ContentDialog
        {
            Title = "Añadir efecto VST3", XamlRoot = root.XamlRoot, Content = layout,
            PrimaryButtonText = "Añadir al rack", CloseButtonText = "Cerrar", IsPrimaryButtonEnabled = false,
        };
        VstPlugin[] choices = [];
        bool scanning = false;
        Reload();
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !scanning && list.SelectedIndex >= 0;
        scan.Click += async (_, _) => await ScanAsync(VstHost.StandardFolders());
        addFolder.Click += async (_, _) =>
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            if (await picker.PickSingleFolderAsync() is { } folder && !stop.IsCancellationRequested) await ScanAsync([folder.Path]);
        };
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && list.SelectedIndex >= 0)
                AddVst(choices[list.SelectedIndex]);
        }
        finally
        {
            stop.Cancel();
            _vstPickerOpen = false;
        }

        void Reload()
        {
            choices = _vm.VstPlugins.ToArray();
            list.ItemsSource = choices.Select(p => string.IsNullOrWhiteSpace(p.Vendor) ? p.Name : p.Name + " · " + p.Vendor).ToArray();
            if (choices.Length == 0) status.Text = "Escanea los efectos instalados o elige una carpeta que contenga archivos .vst3.";
        }

        async Task ScanAsync(IEnumerable<string> folders)
        {
            if (scanning) return;
            scanning = true;
            scan.IsEnabled = addFolder.IsEnabled = dialog.IsPrimaryButtonEnabled = false;
            status.Text = "Buscando módulos de Windows x64…";
            var progress = new Progress<string>(name => { if (!stop.IsCancellationRequested) status.Text = $"Comprobando «{name}»…"; });
            try
            {
                var results = await _vm.ScanVstAsync(folders, progress, stop.Token);
                Reload();
                int count = results.Count(r => r.Plugin is not null);
                status.Text = $"{count} efectos encontrados · {results.Count - count} módulos omitidos";
                ToolTipService.SetToolTip(status, string.Join("\n", results.Where(r => r.Error is not null)
                    .Take(12).Select(r => $"{Path.GetFileNameWithoutExtension(r.Path)} · {r.Error}")));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { status.Text = ex.Message; }
            finally
            {
                scanning = false;
                scan.IsEnabled = addFolder.IsEnabled = true;
                dialog.IsPrimaryButtonEnabled = list.SelectedIndex >= 0;
            }
        }
    }
}
