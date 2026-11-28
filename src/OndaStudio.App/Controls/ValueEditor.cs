using System.Globalization;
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
        var box = new TextBox
        {
            Header = label,
            Text = Math.Round(value, 3).ToString(CultureInfo.CurrentCulture),
            Width = 150,
            IsSpellCheckEnabled = false,
        };
        var accept = new Button { Content = "Aplicar", VerticalAlignment = VerticalAlignment.Bottom };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(box);
        row.Children.Add(accept);
        var flyout = new Flyout { Content = row };
        bool done = false;
        void Commit()
        {
            if (done) return;
            string input = box.Text.Trim();
            if ((!double.TryParse(input, NumberStyles.Float, CultureInfo.CurrentCulture, out double typed)
                && !double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out typed))
                || !double.IsFinite(typed))
            {
                box.Focus(FocusState.Programmatic);
                box.SelectAll();
                return;
            }
            done = true;
            flyout.Hide();
            apply(Math.Clamp(typed, min, max));
        }
        accept.Click += (_, _) => Commit();
        flyout.Opened += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            box.SelectAll();
        };
        box.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key == VirtualKey.Enter) Commit();
        }), handledEventsToo: true);
        flyout.ShowAt(anchor, new FlyoutShowOptions { Position = at, Placement = at is null ? FlyoutPlacementMode.Bottom : FlyoutPlacementMode.Auto });
    }
}
