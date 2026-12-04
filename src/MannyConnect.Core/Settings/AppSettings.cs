using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace MannyConnect.Core.Settings;

public sealed class ExternalTool
{
    public string DisplayName { get; set; } = "New tool";
    public string FileName { get; set; } = "";
    public string Arguments { get; set; } = "";
    public bool WaitForExit { get; set; }

    public override string ToString() => DisplayName;
}

public enum ThemeChoice { System, Light, Dark }

/// <summary>Interface density. Automatic picks Compact on small or highly scaled screens.</summary>
public enum InterfaceSize { Automatic, Compact, Standard }

/// <summary>How much the connection tree shows for each entry.</summary>
public enum TreeStyle
{
    /// <summary>Two lines: name, then host / user, with the protocol badge.</summary>
    Detailed,
    /// <summary>One line: protocol badge and name (host shown as a tooltip).</summary>
    Compact,
    /// <summary>Names only, as tight as possible – best for very large connection files.</summary>
    NamesOnly,
}

/// <summary>When to ask before pasting several lines into a terminal tab.</summary>
public enum PasteWarning
{
    /// <summary>Only when the remote shell hasn't enabled bracketed paste (so lines would run one by one).</summary>
    WhenUnprotected,
    Always,
    Never,
}

/// <summary>Which RDP client macOS and Linux use. Windows always uses Microsoft's RDP control or mstsc.</summary>
public enum RdpClientChoice
{
    /// <summary>The built-in client when this build includes it, otherwise the external one.</summary>
    Automatic,
    /// <summary>The FreeRDP-based client bundled with MannyConnect, in a tab.</summary>
    Builtin,
    /// <summary>xfreerdp on Linux (in a tab or its own window), Windows App on macOS.</summary>
    External,
}

public sealed class AppSettings
{
    public ThemeChoice Theme { get; set; } = ThemeChoice.System;
    public InterfaceSize InterfaceSize { get; set; } = InterfaceSize.Automatic;
    public TreeStyle TreeStyle { get; set; } = TreeStyle.Compact;
    public string? LastFile { get; set; }
    public List<string> RecentFiles { get; set; } = new();
    public bool OpenLastFileOnStartup { get; set; } = true;
    public bool AutoSave { get; set; } = true;

    /// <summary>Full path to putty.exe (Windows). Empty = auto-detect.</summary>
    public string PuttyPath { get; set; } = "";
    /// <summary>Prefer PuTTY over the built-in OpenSSH client on Windows.</summary>
    public bool PreferPutty { get; set; } = true;
    /// <summary>VNC viewer executable. Empty = auto-detect.</summary>
    public string VncViewerPath { get; set; } = "";
    /// <summary>FreeRDP executable (Linux). Empty = auto-detect xfreerdp3 / xfreerdp / wlfreerdp.</summary>
    public string FreeRdpPath { get; set; } = "";
    /// <summary>Terminal command for Linux. Use {cmd} where the command goes. Empty = auto-detect.</summary>
    public string TerminalCommand { get; set; } = "";
    /// <summary>On Windows, remove credentials MannyConnect added to Credential Manager after mstsc starts.</summary>
    public bool CleanupRdpCredentials { get; set; } = true;

    /// <summary>Open SSH, Telnet, raw and VNC connections in tabs inside MannyConnect.</summary>
    public bool EmbedSessions { get; set; } = true;
    /// <summary>Open RDP in tabs too (Windows: Microsoft RDP control; Linux: embedded FreeRDP).</summary>
    public bool EmbedRdp { get; set; } = true;
    /// <summary>macOS and Linux: the bundled FreeRDP client or an external one.</summary>
    public RdpClientChoice RdpClient { get; set; } = RdpClientChoice.Automatic;

    /// <summary>Open HTTP/HTTPS connections in a built-in browser tab (the system's web engine).</summary>
    public bool EmbedWeb { get; set; } = true;

    /// <summary>Look for a newer release on GitHub at most once a day (notify only; never downloads).</summary>
    public bool CheckForUpdates { get; set; } = true;
    public DateTime? LastUpdateCheckUtc { get; set; }
    public string? SkippedUpdateVersion { get; set; }
    public string TerminalFontFamily { get; set; } = "Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, Liberation Mono, monospace";
    public double TerminalFontSize { get; set; } = 14;
    public PasteWarning MultiLinePasteWarning { get; set; } = PasteWarning.WhenUnprotected;
    /// <summary>Drop a trailing newline from single-line pastes so they don't run immediately.</summary>
    public bool TrimTrailingNewlineOnPaste { get; set; } = true;

    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 800;
    public double TreeWidth { get; set; } = 320;

    public List<ExternalTool> ExternalTools { get; set; } = new();

    // ------------------------------------------------------------------ persistence

    /// <summary>
    /// Like Environment.GetFolderPath, but returns the path even if it doesn't exist yet. On Linux and macOS
    /// the plain call returns "" when ~/.config (or ~/.local/share) is missing, which would put files in the
    /// current directory.
    /// </summary>
    private static string SpecialFolder(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

    [JsonIgnore]
    public static string Folder => Path.Combine(
        SpecialFolder(Environment.SpecialFolder.ApplicationData), "MannyConnect");

    [JsonIgnore]
    public static string FilePath => Path.Combine(Folder, "settings.json");

    [JsonIgnore]
    public static string KnownHostsFile => Path.Combine(Folder, "known_hosts");

    /// <summary>Web certificates the user chose to trust in the built-in browser.</summary>
    public static string TrustedWebCertificatesFile => Path.Combine(Folder, "trusted_web_certificates");

    /// <summary>Built-in browser data (cookies, cache). Kept per machine, not in the roaming profile.</summary>
    public static string WebDataFolder => Path.Combine(
        SpecialFolder(Environment.SpecialFolder.LocalApplicationData), "MannyConnect", "WebView");

    /// <summary>Where a brand new connections file goes by default.</summary>
    [JsonIgnore]
    public static string DefaultConnectionsFile => Path.Combine(Folder, "confCons.xml");

    /// <summary>mRemoteNG's own connections file, if it exists on this machine.</summary>
    [JsonIgnore]
    public static string MRemoteNgConnectionsFile => Path.Combine(
        SpecialFolder(Environment.SpecialFolder.ApplicationData), "mRemoteNG", "confCons.xml");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        MigrateFromPreviousName();
        AppSettings settings;
        try
        {
            settings = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception)
        {
            settings = new AppSettings();
        }

        if (settings.ExternalTools.Count == 0)
            settings.ExternalTools.AddRange(ImportMRemoteNgExternalTools());
        return settings;
    }

    /// <summary>
    /// The app was called NextRemote before 0.3. On first run, copy that settings folder (settings, known
    /// host keys, default connections file) to the new one and point saved paths at the copies.
    /// The old folder is left alone so nothing is lost.
    /// </summary>
    private static void MigrateFromPreviousName()
    {
        try
        {
            var old = Path.Combine(SpecialFolder(Environment.SpecialFolder.ApplicationData), "NextRemote");
            if (Directory.Exists(Folder) || !Directory.Exists(old)) return;

            foreach (var file in Directory.EnumerateFiles(old, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(Folder, Path.GetRelativePath(old, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: false);
            }

            if (File.Exists(FilePath))
            {
                // Paths appear JSON-escaped in settings.json (backslashes doubled on Windows).
                static string Escaped(string s) => JsonSerializer.Serialize(s, JsonOptions)[1..^1];
                var json = File.ReadAllText(FilePath)
                    .Replace(Escaped(old + Path.DirectorySeparatorChar), Escaped(Folder + Path.DirectorySeparatorChar));
                File.WriteAllText(FilePath, json);
            }
        }
        catch (Exception)
        {
            // Migration is a convenience; start fresh if it fails.
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception)
        {
            // Settings are a convenience; never crash because of them.
        }
    }

    public void AddRecent(string path)
    {
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > 8) RecentFiles.RemoveRange(8, RecentFiles.Count - 8);
        LastFile = path;
    }

    /// <summary>Reads mRemoteNG's extApps.xml so existing external tools carry over.</summary>
    public static IEnumerable<ExternalTool> ImportMRemoteNgExternalTools(string? path = null)
    {
        path ??= Path.Combine(SpecialFolder(Environment.SpecialFolder.ApplicationData), "mRemoteNG", "extApps.xml");
        if (!File.Exists(path)) return Array.Empty<ExternalTool>();
        try
        {
            var doc = MannyConnect.Core.Serialization.SafeXml.Load(path);
            return doc.Descendants("App").Select(a => new ExternalTool
            {
                DisplayName = (string?)a.Attribute("DisplayName") ?? "Tool",
                FileName = (string?)a.Attribute("FileName") ?? "",
                Arguments = (string?)a.Attribute("Arguments") ?? "",
                WaitForExit = bool.TryParse((string?)a.Attribute("WaitForExit"), out var w) && w,
            }).ToList();
        }
        catch (Exception)
        {
            return Array.Empty<ExternalTool>();
        }
    }
}
