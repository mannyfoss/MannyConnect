using Avalonia;

namespace MannyConnect.App;

internal static class Program
{
    /// <summary>Connections file given on the command line (overrides the last-opened file).</summary>
    public static string? StartupFile { get; private set; }

    /// <summary>Connections to open at startup (--connect "Name" or "Folder/Name"; repeatable).</summary>
    public static List<string> StartupConnections { get; } = new();

    [STAThread]
    public static void Main(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if ((a is "--connect" or "-c" or "/connect") && i + 1 < args.Length) StartupConnections.Add(args[++i]);
            else if (a.StartsWith("--connect=", StringComparison.Ordinal)) StartupConnections.Add(a["--connect=".Length..]);
            else if (a.StartsWith("/cons:", StringComparison.OrdinalIgnoreCase)) StartupFile = a[6..]; // mRemoteNG style
            else if (!a.StartsWith('-') && File.Exists(a)) StartupFile = Path.GetFullPath(a);
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
