using System.Windows;
using System.Windows.Controls;

namespace ImageCommander.UI.ViewModels;

/// <summary>A small dialog that asks for one line of text (WPF has none).</summary>
public static class TextPrompt
{
    /// <summary>The text entered, or null if cancelled.</summary>
    public static string? Show(string title, string label, string initial = "") => Show(title, label, initial, null, false).Text;

    /// <summary>Like <see cref="Show(string, string, string)"/> with a check box under the text (if <paramref name="option"/>
    /// is given); returns its state too.</summary>
    public static (string? Text, bool Option) Show(string title, string label, string initial, string? option, bool optionValue)
    {
        var box = new TextBox { Text = initial, Padding = new Thickness(4, 3, 4, 3), Margin = new Thickness(0, 6, 0, 12), MinWidth = 320 };
        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Abbrechen", IsCancel = true, MinWidth = 80 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 });
        panel.Children.Add(box);
        var check = option == null ? null : new CheckBox { Content = new TextBlock { Text = option, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
            IsChecked = optionValue, Margin = new Thickness(0, -4, 0, 12) };
        if (check != null) panel.Children.Add(check);
        panel.Children.Add(buttons);

        var owner = Application.Current?.MainWindow;
        var window = new Window
        {
            Title = title,
            Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner,
            ShowInTaskbar = false,
        };
        ok.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return window.ShowDialog() == true ? (box.Text, check?.IsChecked == true) : (null, false);
    }
}
