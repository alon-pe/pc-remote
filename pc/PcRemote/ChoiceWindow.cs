using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PcRemote;

/// <summary>A question with its own answer buttons (MessageBox only has Yes/No/Cancel). The last button is the
/// highlighted one; closing the window counts as the first (Cancel).</summary>
public sealed class ChoiceWindow : Window
{
    public int Answer { get; private set; }

    internal ChoiceWindow(string title, string text, string[] buttons)
    {
        Title = "PC Remote";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = (Brush)FindResource("Bg");
        FontFamily = (FontFamily)FindResource("UiFont");

        var p = new StackPanel { Margin = new Thickness(24, 20, 24, 20), MaxWidth = 440 };
        p.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Fg"), TextWrapping = TextWrapping.Wrap });
        p.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 8, 0, 0), Foreground = (Brush)FindResource("Body"), TextWrapping = TextWrapping.Wrap });
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        for (int i = 0; i < buttons.Length; i++)
        {
            int n = i;
            var b = new Button { Content = buttons[i], Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6), IsCancel = i == 0 };
            if (i == buttons.Length - 1) { b.Style = (Style)FindResource("Primary"); b.IsDefault = true; }
            b.Click += (_, _) => { Answer = n; Close(); };
            row.Children.Add(b);
        }
        p.Children.Add(row);
        Content = p;
    }

    /// <summary>Shows the question; returns the index of the button pressed (0 if closed).</summary>
    public static int Ask(Window owner, string title, string text, params string[] buttons)
    {
        var w = new ChoiceWindow(title, text, buttons);
        if (owner.IsVisible) w.Owner = owner;
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.ShowDialog();
        return w.Answer;
    }
}
