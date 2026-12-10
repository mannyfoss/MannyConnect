using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using MannyConnect.App.ViewModels;
using MannyConnect.App.Views;
using MannyConnect.Core.Settings;

namespace MannyConnect.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Policy.Load();
            var settings = AppSettings.Load();
            ApplyTheme(settings.Theme);

            if (LicenseNotice.MustShow(AppContext.BaseDirectory))
            {
                // Portable copy, first start for this user: show the license, then open the app.
                // Don't let closing the license window (the only window so far) end the app on its own.
                var shutdownMode = desktop.ShutdownMode;
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var license = new LicenseWindow(firstRun: true);
                license.Closed += (_, _) =>
                {
                    var version = typeof(App).Assembly.GetName().Version?.ToString(3);
                    LicenseNotice.RecordShown(version, AppContext.BaseDirectory);
                    var main = CreateMainWindow(settings);
                    desktop.MainWindow = main;
                    main.Show();
                    desktop.ShutdownMode = shutdownMode;
                };
                desktop.MainWindow = license;
            }
            else
            {
                desktop.MainWindow = CreateMainWindow(settings);
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static MainWindow CreateMainWindow(AppSettings settings)
    {
        var vm = new MainViewModel(settings);
        var window = new MainWindow { DataContext = vm };
        vm.Attach(window);
        return window;
    }

    /// <summary>Switches between the compact and standard layouts.</summary>
    public static void ApplyDensity(Window window, InterfaceSize size)
    {
        var compact = size switch
        {
            InterfaceSize.Compact => true,
            InterfaceSize.Standard => false,
            _ => IsSmallScreen(window),
        };
        if (Current?.Styles.OfType<Avalonia.Themes.Fluent.FluentTheme>().FirstOrDefault() is { } fluent)
            fluent.DensityStyle = compact ? Avalonia.Themes.Fluent.DensityStyle.Compact : Avalonia.Themes.Fluent.DensityStyle.Normal;
        if (Current is not null) Current.Resources["ControlContentThemeFontSize"] = compact ? 13.0 : 14.0;
        window.Classes.Set("compact", compact);
    }

    /// <summary>Sets how much the connection tree shows per entry (window classes "tree-compact" / "tree-names").</summary>
    public static void ApplyTreeStyle(Window window, TreeStyle style)
    {
        window.Classes.Set("tree-compact", style == TreeStyle.Compact);
        window.Classes.Set("tree-names", style == TreeStyle.NamesOnly);
    }

    /// <summary>True when the screen offers less than ~900 × 1400 logical pixels (e.g. 1920×1200 at 150%).</summary>
    public static bool IsSmallScreen(Window window)
    {
        var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        if (screen is null) return false;
        var height = screen.WorkingArea.Height / screen.Scaling;
        var width = screen.WorkingArea.Width / screen.Scaling;
        return height < 900 || width < 1400;
    }

    public static void ApplyTheme(ThemeChoice theme)
    {
        if (Current is null) return;
        Current.RequestedThemeVariant = theme switch
        {
            ThemeChoice.Light => ThemeVariant.Light,
            ThemeChoice.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }
}
