using System.Text.Json;
using MannyConnect.Core.Model;

namespace MannyConnect.Core.Settings;

/// <summary>
/// Organisation-wide restrictions set by IT administrators. Policies only ever restrict what users can do.
/// <list type="bullet">
/// <item>Windows: registry values under <c>HKLM\SOFTWARE\Policies\MannyConnect</c> (deployable with Group Policy / Intune).</item>
/// <item>Linux / macOS: <c>/etc/mannyconnect/policy.json</c> (root-owned).</item>
/// </list>
/// </summary>
public sealed class Policy
{
    public const string RegistryKey = @"SOFTWARE\Policies\MannyConnect";
    public const string LinuxPolicyFile = "/etc/mannyconnect/policy.json";

    /// <summary>Protocols users may not connect with, e.g. Telnet, RAW, Rlogin, VNC, HTTP.</summary>
    public HashSet<ProtocolType> DisabledProtocols { get; init; } = new();

    /// <summary>Don't let users save passwords in connection files (they're asked when connecting).</summary>
    public bool DisableSavingPasswords { get; init; }

    /// <summary>Connection files must have a file password before anything is saved.</summary>
    public bool RequireFilePassword { get; init; }

    /// <summary>Don't run external tools (including External App connections and pre/post tools).</summary>
    public bool DisableExternalTools { get; init; }

    /// <summary>Always ask before pasting several lines into a terminal (users can't turn it off).</summary>
    public bool ForcePasteWarning { get; init; }
    public bool DisableUpdateCheck { get; init; }

    /// <summary>SSH tunnels (L, R and D port forwards) aren't opened.</summary>
    public bool DisablePortForwarding { get; init; }

    /// <summary>File transfer is turned off: the SFTP browser in SSH tabs, FTP connections and opening SMB shares.</summary>
    public bool DisableFileTransfer { get; init; }

    /// <summary>Where the policy came from, for display; null when no policy is set.</summary>
    public string? Source { get; init; }

    public bool IsActive => Source is not null;

    public static Policy Current { get; private set; } = new();

    public bool IsProtocolAllowed(ProtocolType p) => !DisabledProtocols.Contains(p);

    public static Policy Load()
    {
        try
        {
            Current = OperatingSystem.IsWindows() ? LoadFromRegistry() : LoadFromFile(LinuxPolicyFile);
        }
        catch (Exception)
        {
            Current = new Policy();
        }
        return Current;
    }

    /// <summary>For tests and previews.</summary>
    public static void Set(Policy policy) => Current = policy;

    private static HashSet<ProtocolType> ParseProtocols(string? list)
    {
        var set = new HashSet<ProtocolType>();
        if (string.IsNullOrWhiteSpace(list)) return set;
        foreach (var part in list.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var name = part.Trim();
            if (name.Equals("SSH", StringComparison.OrdinalIgnoreCase)) { set.Add(ProtocolType.SSH1); set.Add(ProtocolType.SSH2); continue; }
            if (name.Equals("ExternalApp", StringComparison.OrdinalIgnoreCase)) name = "IntApp";
            if (Enum.TryParse<ProtocolType>(name, true, out var p)) set.Add(p);
        }
        return set;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static Policy LoadFromRegistry()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RegistryKey);
        if (key is null) return new Policy();
        bool Flag(string name) => key.GetValue(name) is int i ? i != 0 : key.GetValue(name) is string s && (s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase));
        return new Policy
        {
            DisabledProtocols = ParseProtocols(key.GetValue("DisabledProtocols") as string),
            DisableSavingPasswords = Flag("DisableSavingPasswords"),
            RequireFilePassword = Flag("RequireFilePassword"),
            DisableExternalTools = Flag("DisableExternalTools"),
            ForcePasteWarning = Flag("ForcePasteWarning"),
            DisableUpdateCheck = Flag("DisableUpdateCheck"),
            DisablePortForwarding = Flag("DisablePortForwarding"),
            DisableFileTransfer = Flag("DisableFileTransfer"),
            Source = @"HKLM\" + RegistryKey,
        };
    }

    private sealed class PolicyJson
    {
        public string[]? DisabledProtocols { get; set; }
        public bool DisableSavingPasswords { get; set; }
        public bool RequireFilePassword { get; set; }
        public bool DisableExternalTools { get; set; }
        public bool ForcePasteWarning { get; set; }
        public bool DisableUpdateCheck { get; set; }
        public bool DisablePortForwarding { get; set; }
        public bool DisableFileTransfer { get; set; }
    }

    public static Policy LoadFromFile(string path)
    {
        if (!File.Exists(path)) return new Policy();
        var json = JsonSerializer.Deserialize<PolicyJson>(File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
            ?? new PolicyJson();
        return new Policy
        {
            DisabledProtocols = ParseProtocols(json.DisabledProtocols is null ? null : string.Join(',', json.DisabledProtocols)),
            DisableSavingPasswords = json.DisableSavingPasswords,
            RequireFilePassword = json.RequireFilePassword,
            DisableExternalTools = json.DisableExternalTools,
            ForcePasteWarning = json.ForcePasteWarning,
            DisableUpdateCheck = json.DisableUpdateCheck,
            DisablePortForwarding = json.DisablePortForwarding,
            DisableFileTransfer = json.DisableFileTransfer,
            Source = path,
        };
    }

    public string Describe()
    {
        var parts = new List<string>();
        if (DisabledProtocols.Count > 0) parts.Add("blocked protocols: " + string.Join(", ", DisabledProtocols.Select(ProtocolInfo.DisplayName)));
        if (DisableSavingPasswords) parts.Add("passwords aren't saved in connection files");
        if (RequireFilePassword) parts.Add("connection files need a file password");
        if (DisableExternalTools) parts.Add("external tools are disabled");
        if (ForcePasteWarning) parts.Add("multi-line paste warning is always on");
        if (DisableUpdateCheck) parts.Add("update checks are off");
        if (DisablePortForwarding) parts.Add("SSH port forwarding is off");
        if (DisableFileTransfer) parts.Add("file transfer (SFTP, FTP, SMB) is off");
        return parts.Count == 0 ? "no restrictions" : string.Join("; ", parts);
    }
}
