using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace OndaStudio.App.Controls;

/// <summary>Cuadro para teclear un valor exacto (doble clic en un control gráfico). Intro aplica, Esc cancela.</summary>
internal static class ValueEditor
{
    public static void Show(FrameworkElement anchor, string label, double value, double min, double max, Action<double> apply, Point? at = null)
    {
        var box = new NumberBox { Header = label, Value = Math.Round(value, 3), Minimum = min, Maximum = max, Width = 150 };
        var accept = new Button { Content = "Aplicar", VerticalAlignment = VerticalAlignment.Bottom };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(box);
        row.Children.Add(accept);
        var flyout = new Flyout { Content = row };
        bool done = false;
        void Commit()
        {
            if (done) return;
            done = true;
            // Al quitar el foco, el cuadro valida lo tecleado.
            accept.Focus(FocusState.Programmatic);
            flyout.Hide();
            if (double.IsFinite(box.Value)) apply(Math.Clamp(box.Value, min, max));
        }
        accept.Click += (_, _) => Commit();
        box.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key == VirtualKey.Enter) Commit();
        }), handledEventsToo: true);
        flyout.ShowAt(anchor, new FlyoutShowOptions { Position = at, Placement = at is null ? FlyoutPlacementMode.Bottom : FlyoutPlacementMode.Auto });
    }
}
