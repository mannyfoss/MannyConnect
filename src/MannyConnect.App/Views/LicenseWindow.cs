using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace MannyConnect.App.Views;

/// <summary>
/// MannyConnect's license (GPL v2). The portable executable shows it once per user before its first start
/// (firstRun: true; the MSI shows it in its setup wizard instead), and Help › View License shows it
/// any time. As usual for GPL software it's for review: there's nothing to accept.
/// </summary>
public sealed class LicenseWindow : Window
{
    public LicenseWindow(bool firstRun = false)
    {
        Title = "MannyConnect – License";
        Width = 680;
        Height = 600;
        MinWidth = 480;
        MinHeight = 380;
        WindowStartupLocation = firstRun ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ShowInTaskbar = firstRun;

        var heading = new TextBlock
        {
            Text = "License",
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
        };
        var intro = new TextBlock
        {
            Text = "MannyConnect is free software, licensed under the GNU General Public License, version 2. "
                + "It gives you the right to copy, change and share MannyConnect; you don't need to accept it to use "
                + (firstRun ? "the program. Please review it, then click Continue. It's only shown once."
                            : "the program. You can see it again any time under Help › View License."),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85,
        };
        var text = new SelectableTextBlock
        {
            Text = ReadLicense(),
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace"),
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(12, 10),
        };
        var scroller = new ScrollViewer
        {
            Content = text,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        var box = new Border
        {
            Child = scroller,
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.Parse("#808080"), 0.4),
            CornerRadius = new CornerRadius(6),
        };

        var next = new Button { Content = firstRun ? "Continue" : "Close", MinWidth = 88, IsDefault = true, IsCancel = !firstRun, CornerRadius = new CornerRadius(6), HorizontalContentAlignment = HorizontalAlignment.Center };
        next.Classes.Add("accent");
        next.Click += (_, _) => Close();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { next },
        };

        var top = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 12), Children = { heading, intro } };
        var bottom = new StackPanel { Margin = new Thickness(0, 12, 0, 0), Children = { buttons } };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel
        {
            Margin = new Thickness(24, 20, 24, 20),
            Children = { top, bottom, box },
        };
        Opened += (_, _) => next.Focus();
    }

    /// <summary>The project's LICENSE file, embedded in the executable.</summary>
    private static string ReadLicense()
    {
        using var stream = typeof(LicenseWindow).Assembly.GetManifestResourceStream("MannyConnect.LICENSE");
        if (stream is null) return "The license text is missing from this build. See https://www.gnu.org/licenses/old-licenses/gpl-2.0.html";
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
