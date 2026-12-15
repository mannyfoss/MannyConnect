namespace MannyConnect.Core.Model;

public enum PropertyKind
{
    Text,
    Password,
    Bool,
    Integer,
    Choice,
}

/// <summary>A choice for an enum-like property: the stored value and what the user sees.</summary>
public sealed record Choice(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Describes one connection property. The whole app (editor, serializer, inheritance)
/// is driven from this table, so adding a property means adding one line here.
/// </summary>
public sealed class PropertyDef
{
    public required string Key { get; init; }
    /// <summary>Attribute name in confCons.xml.</summary>
    public required string Xml { get; init; }
    public required string Label { get; init; }
    public required string Category { get; init; }
    public PropertyKind Kind { get; init; } = PropertyKind.Text;
    public string Default { get; init; } = "";
    public Choice[]? Choices { get; init; }
    /// <summary>Protocols the property applies to. Null means all protocols.</summary>
    public ProtocolType[]? Protocols { get; init; }
    public bool Inheritable { get; init; } = true;
    public string? Help { get; init; }

    public string InheritXml => "Inherit" + Key;
    public bool Encrypted => Kind == PropertyKind.Password;

    public bool AppliesTo(ProtocolType p) => Protocols is null || Array.IndexOf(Protocols, p) >= 0;
}

public static class Props
{
    // Category names, in display order.
    public const string CatDisplay = "Display";
    public const string CatConnection = "Connection";
    public const string CatProtocol = "Protocol";
    public const string CatSsh = "SSH";
    public const string CatPowerShell = "PowerShell";
    public const string CatFiles = "File transfer";
    public const string CatGateway = "RD Gateway";
    public const string CatAppearance = "Appearance";
    public const string CatRedirect = "Redirect";
    public const string CatVnc = "VNC";
    public const string CatMisc = "Miscellaneous";

    public static readonly string[] CategoryOrder =
        { CatConnection, CatProtocol, CatPowerShell, CatFiles, CatSsh, CatDisplay, CatAppearance, CatRedirect, CatGateway, CatVnc, CatMisc };

    private static readonly ProtocolType[] Rdp = { ProtocolType.RDP };
    private static readonly ProtocolType[] Vnc = { ProtocolType.VNC };
    /// <summary>Connections that use the built-in SSH client (PowerShell when its transport is SSH).</summary>
    private static readonly ProtocolType[] Ssh2 = { ProtocolType.SSH2, ProtocolType.PowerShell };
    private static readonly ProtocolType[] PowerShellOnly = { ProtocolType.PowerShell };
    private static readonly ProtocolType[] FtpOnly = { ProtocolType.FTP };
    private static readonly ProtocolType[] SmbOnly = { ProtocolType.SMB };
    private static readonly ProtocolType[] Putty =
        { ProtocolType.SSH1, ProtocolType.SSH2, ProtocolType.Telnet, ProtocolType.Rlogin, ProtocolType.RAW };
    private static readonly ProtocolType[] Web = { ProtocolType.HTTP, ProtocolType.HTTPS };
    private static readonly ProtocolType[] NotWeb =
    {
        ProtocolType.RDP, ProtocolType.VNC, ProtocolType.SSH1, ProtocolType.SSH2, ProtocolType.Telnet,
        ProtocolType.Rlogin, ProtocolType.RAW, ProtocolType.ICA, ProtocolType.IntApp,
        ProtocolType.PowerShell, ProtocolType.FTP, ProtocolType.SMB,
    };

    private static Choice[] C(params string[] pairs)
    {
        var list = new Choice[pairs.Length / 2];
        for (var i = 0; i < list.Length; i++) list[i] = new Choice(pairs[i * 2], pairs[i * 2 + 1]);
        return list;
    }

    public static readonly Choice[] ProtocolChoices =
        ProtocolInfo.All.Select(p => new Choice(p.ToString(), ProtocolInfo.DisplayName(p))).ToArray();

    public static readonly Choice[] ResolutionChoices = C(
        "FitToWindow", "Fit to panel", "Fullscreen", "Fullscreen", "SmartSize", "Smart size",
        "Res800x600", "800 × 600", "Res1024x768", "1024 × 768", "Res1152x864", "1152 × 864",
        "Res1280x800", "1280 × 800", "Res1280x1024", "1280 × 1024", "Res1366x768", "1366 × 768",
        "Res1440x900", "1440 × 900", "Res1600x900", "1600 × 900", "Res1600x1200", "1600 × 1200",
        "Res1680x1050", "1680 × 1050", "Res1920x1080", "1920 × 1080", "Res1920x1200", "1920 × 1200",
        "Res2048x1536", "2048 × 1536", "Res2560x1440", "2560 × 1440", "Res2560x1600", "2560 × 1600",
        "Res2560x2048", "2560 × 2048", "Res3840x2160", "3840 × 2160");

    public static readonly PropertyDef[] All =
    {
        // ---- Connection
        new() { Key = "Hostname", Xml = "Hostname", Label = "Host name / IP", Category = CatConnection, Inheritable = false,
                Help = "Server name or IP address. For HTTP(S) this can include a path." },
        new() { Key = "Username", Xml = "Username", Label = "User name", Category = CatConnection, Protocols = NotWeb },
        new() { Key = "Password", Xml = "Password", Label = "Password", Category = CatConnection, Kind = PropertyKind.Password, Protocols = NotWeb },
        new() { Key = "Domain", Xml = "Domain", Label = "Domain", Category = CatConnection, Protocols = new[] { ProtocolType.RDP, ProtocolType.ICA, ProtocolType.IntApp, ProtocolType.PowerShell, ProtocolType.SMB } },

        // ---- Protocol
        new() { Key = "Protocol", Xml = "Protocol", Label = "Protocol", Category = CatProtocol, Kind = PropertyKind.Choice, Default = "RDP", Choices = ProtocolChoices },
        new() { Key = "ExtApp", Xml = "ExtApp", Label = "External tool", Category = CatProtocol, Protocols = new[] { ProtocolType.IntApp },
                Help = "Name of an external tool (Tools → External tools) to run for this connection." },
        new() { Key = "Port", Xml = "Port", Label = "Port", Category = CatProtocol, Kind = PropertyKind.Integer, Default = "",
                Protocols = new[] { ProtocolType.RDP, ProtocolType.VNC, ProtocolType.SSH1, ProtocolType.SSH2, ProtocolType.Telnet, ProtocolType.Rlogin, ProtocolType.RAW, ProtocolType.HTTP, ProtocolType.HTTPS, ProtocolType.IntApp, ProtocolType.PowerShell, ProtocolType.FTP, ProtocolType.SMB } },
        new() { Key = "PuttySession", Xml = "PuttySession", Label = "PuTTY session", Category = CatProtocol, Default = "Default Settings", Protocols = Putty,
                Help = "Saved PuTTY session to load (Windows, when PuTTY is used)." },
        new() { Key = "UseConsoleSession", Xml = "ConnectToConsole", Label = "Connect to console / admin session", Category = CatProtocol, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },
        new() { Key = "UseCredSsp", Xml = "UseCredSsp", Label = "Use CredSSP (NLA)", Category = CatProtocol, Kind = PropertyKind.Bool, Default = "true", Protocols = Rdp },
        new() { Key = "RenderingEngine", Xml = "RenderingEngine", Label = "Rendering engine", Category = CatProtocol, Kind = PropertyKind.Choice, Default = "IE",
                Choices = C("IE", "System default browser", "Gecko", "System default browser (Gecko)"), Protocols = Web,
                Help = "Kept for mRemoteNG compatibility only. Web connections open in a MannyConnect tab using the system's web engine (or your default browser if web tabs are turned off in Settings)." },
        new() { Key = "ICAEncryptionStrength", Xml = "ICAEncryptionStrength", Label = "ICA encryption", Category = CatProtocol, Kind = PropertyKind.Choice, Default = "EncrBasic",
                Choices = C("EncrBasic", "Basic", "Encr128BitLogonOnly", "128-bit logon only", "Encr40Bit", "40-bit", "Encr56Bit", "56-bit", "Encr128Bit", "128-bit"),
                Protocols = new[] { ProtocolType.ICA } },
        new() { Key = "RDPAuthenticationLevel", Xml = "RDPAuthenticationLevel", Label = "Server authentication", Category = CatProtocol, Kind = PropertyKind.Choice, Default = "WarnOnFailedAuth",
                Choices = C("NoAuth", "Always connect, even if authentication fails", "AuthRequired", "Don't connect if authentication fails", "WarnOnFailedAuth", "Warn me if authentication fails"),
                Protocols = Rdp },
        new() { Key = "RDPMinutesToIdleTimeout", Xml = "RDPMinutesToIdleTimeout", Label = "Idle timeout (minutes)", Category = CatProtocol, Kind = PropertyKind.Integer, Default = "0", Protocols = Rdp },
        new() { Key = "RDPAlertIdleTimeout", Xml = "RDPAlertIdleTimeout", Label = "Alert on idle disconnect", Category = CatProtocol, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },
        new() { Key = "LoadBalanceInfo", Xml = "LoadBalanceInfo", Label = "Load balance info", Category = CatProtocol, Protocols = Rdp },

        // ---- Display (tree)
        new() { Key = "Description", Xml = "Descr", Label = "Description", Category = CatDisplay },
        new() { Key = "Icon", Xml = "Icon", Label = "Icon", Category = CatDisplay, Default = "mRemoteNG" },
        new() { Key = "Panel", Xml = "Panel", Label = "Panel", Category = CatDisplay, Default = "General" },

        // ---- Appearance (RDP)
        new() { Key = "Resolution", Xml = "Resolution", Label = "Resolution", Category = CatAppearance, Kind = PropertyKind.Choice, Default = "FitToWindow", Choices = ResolutionChoices, Protocols = Rdp },
        new() { Key = "AutomaticResize", Xml = "AutomaticResize", Label = "Automatic resize", Category = CatAppearance, Kind = PropertyKind.Bool, Default = "true", Protocols = Rdp,
                Help = "With \"Fit to window\", resize the remote desktop when the tab or window changes size. When off, it keeps its starting size and is scaled to fit." },
        new() { Key = "DesktopScale", Xml = "RDPDesktopScale", Label = "Display scaling", Category = CatAppearance, Kind = PropertyKind.Choice, Default = "Auto",
                Choices = C("Auto", "Match this screen", "100", "100 %", "125", "125 %", "150", "150 %", "175", "175 %", "200", "200 %",
                            "250", "250 %", "300", "300 %"),
                Protocols = Rdp,
                Help = "How large text and icons appear in the remote session. \"Match this screen\" uses this display's scaling (e.g. 200 % on a Retina Mac) when the desktop follows the window size." },
        new() { Key = "Colors", Xml = "Colors", Label = "Colours", Category = CatAppearance, Kind = PropertyKind.Choice, Default = "Colors16Bit",
                Choices = C("Colors256", "256 colours", "Colors15Bit", "15-bit", "Colors16Bit", "16-bit", "Colors24Bit", "24-bit", "Colors32Bit", "32-bit"), Protocols = Rdp },
        new() { Key = "CacheBitmaps", Xml = "CacheBitmaps", Label = "Cache bitmaps", Category = CatAppearance, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },
        new() { Key = "DisplayWallpaper", Xml = "DisplayWallpaper", Label = "Show wallpaper", Category = CatAppearance, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },
        new() { Key = "DisplayThemes", Xml = "DisplayThemes", Label = "Show themes", Category = CatAppearance, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },
        new() { Key = "EnableFontSmoothing", Xml = "EnableFontSmoothing", Label = "Font smoothing", Category = CatAppearance, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },
        new() { Key = "EnableDesktopComposition", Xml = "EnableDesktopComposition", Label = "Desktop composition", Category = CatAppearance, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },

        // ---- Redirect (RDP)
        new() { Key = "RedirectKeys", Xml = "RedirectKeys", Label = "Key combinations", Category = CatRedirect, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },
        new() { Key = "RedirectDiskDrives", Xml = "RedirectDiskDrives", Label = "Disk drives", Category = CatRedirect, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },
        new() { Key = "RedirectPrinters", Xml = "RedirectPrinters", Label = "Printers", Category = CatRedirect, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },
        new() { Key = "RedirectPorts", Xml = "RedirectPorts", Label = "Ports", Category = CatRedirect, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },
        new() { Key = "RedirectSmartCards", Xml = "RedirectSmartCards", Label = "Smart cards", Category = CatRedirect, Kind = PropertyKind.Bool, Default = "false", Protocols = Rdp },
        new() { Key = "RedirectSound", Xml = "RedirectSound", Label = "Sounds", Category = CatRedirect, Kind = PropertyKind.Choice, Default = "DoNotPlay",
                Choices = C("BringToThisComputer", "Bring to this computer", "LeaveAtRemoteComputer", "Leave at remote computer", "DoNotPlay", "Do not play"), Protocols = Rdp },
        new() { Key = "SoundQuality", Xml = "SoundQuality", Label = "Sound quality", Category = CatRedirect, Kind = PropertyKind.Choice, Default = "Dynamic",
                Choices = C("Dynamic", "Dynamic", "Medium", "Medium", "High", "High"), Protocols = Rdp },

        // ---- PowerShell
        new() { Key = "PowerShellTransport", Xml = "PowerShellTransport", Label = "Connect using", Category = CatPowerShell, Kind = PropertyKind.Choice, Default = "SSH",
                Choices = C("SSH", "SSH (works everywhere)", "WinRM", "WinRM (Enter-PSSession)"), Protocols = PowerShellOnly,
                Help = "SSH needs the OpenSSH server on the computer (built into Windows 10/11 and Server 2019+) and nothing extra here. " +
                       "WinRM uses Windows remoting: built in on Windows; on macOS and Linux it needs PowerShell 7 (pwsh) installed." },
        new() { Key = "PowerShellEdition", Xml = "PowerShellEdition", Label = "PowerShell to start", Category = CatPowerShell, Kind = PropertyKind.Choice, Default = "powershell",
                Choices = C("powershell", "Windows PowerShell (powershell.exe)", "pwsh", "PowerShell 7 (pwsh)"), Protocols = PowerShellOnly,
                Help = "Over SSH: which PowerShell to run on the server. Use PowerShell 7 for Linux and macOS servers." },
        new() { Key = "WinRMUseSsl", Xml = "WinRMUseSsl", Label = "WinRM over HTTPS", Category = CatPowerShell, Kind = PropertyKind.Bool, Default = "false", Protocols = PowerShellOnly,
                Help = "Use port 5986 with TLS instead of 5985. With the port left at 22, the WinRM default port is used." },

        // ---- File transfer
        new() { Key = "FtpEncryption", Xml = "FtpEncryption", Label = "Encryption", Category = CatFiles, Kind = PropertyKind.Choice, Default = "Explicit",
                Choices = C("Explicit", "FTPS: explicit TLS (recommended)", "Implicit", "FTPS: implicit TLS (port 990)", "None", "None: plain FTP (not encrypted)"), Protocols = FtpOnly },
        new() { Key = "FtpPassive", Xml = "FtpPassive", Label = "Passive mode", Category = CatFiles, Kind = PropertyKind.Bool, Default = "true", Protocols = FtpOnly,
                Help = "Passive mode works through firewalls and NAT; turn it off only for servers that need active mode." },
        new() { Key = "SmbShare", Xml = "SmbShare", Label = "Share", Category = CatFiles, Protocols = new[] { ProtocolType.SMB },
                Help = "The share to open, such as Data or C$. Leave empty to list the computer's shares." },
        new() { Key = "RemotePath", Xml = "RemotePath", Label = "Start folder", Category = CatFiles, Protocols = new[] { ProtocolType.FTP, ProtocolType.SMB },
                Help = "Folder to show first, such as /pub or Reports/2026." },

        // ---- SSH (built-in client; MannyConnect additions)
        new() { Key = "SSHPrivateKeyFile", Xml = "SSHPrivateKeyFile", Label = "Private key file", Category = CatSsh, Protocols = Ssh2,
                Help = "A key to try first, such as ~/.ssh/work_ed25519. If it has a passphrase you're asked for it once. " +
                       "Your SSH agent's keys and ~/.ssh/id_ed25519, id_ecdsa and id_rsa are tried as well." },
        new() { Key = "SSHUseAgent", Xml = "SSHUseAgent", Label = "Use SSH agent", Category = CatSsh, Kind = PropertyKind.Bool, Default = "true", Protocols = Ssh2,
                Help = "Log in with keys held by your SSH agent (ssh-agent, 1Password, Secretive, the Windows OpenSSH agent…)." },
        new() { Key = "SSHJumpHost", Xml = "SSHJumpHost", Label = "Jump host", Category = CatSsh, Protocols = Ssh2,
                Help = "Connect through another SSH server first, like ssh -J: [user@]host[:port]. Separate several with commas. " +
                       "Jump hosts use your keys, or ask for their own password; this connection's password is never sent to them." },
        new() { Key = "SSHPortForwards", Xml = "SSHPortForwards", Label = "Port forwarding", Category = CatSsh, Protocols = Ssh2,
                Help = "Tunnels opened with the session, separated by spaces: L8080:intranet:80 (a port on this computer reaches intranet:80 " +
                       "through the server), R9000:localhost:3000 (a port on the server reaches this computer), D1080 (a SOCKS proxy). " +
                       "Ports listen on localhost only." },

        // ---- RD Gateway
        new() { Key = "RDGatewayUsageMethod", Xml = "RDGatewayUsageMethod", Label = "Use gateway", Category = CatGateway, Kind = PropertyKind.Choice, Default = "Never",
                Choices = C("Never", "Never", "Always", "Always", "Detect", "Detect automatically"), Protocols = Rdp },
        new() { Key = "RDGatewayHostname", Xml = "RDGatewayHostname", Label = "Gateway host", Category = CatGateway, Protocols = Rdp },
        new() { Key = "RDGatewayUseConnectionCredentials", Xml = "RDGatewayUseConnectionCredentials", Label = "Gateway credentials", Category = CatGateway, Kind = PropertyKind.Choice, Default = "Yes",
                Choices = C("Yes", "Same as connection", "No", "Use the ones below", "SmartCard", "Smart card"), Protocols = Rdp },
        new() { Key = "RDGatewayUsername", Xml = "RDGatewayUsername", Label = "Gateway user name", Category = CatGateway, Protocols = Rdp },
        new() { Key = "RDGatewayPassword", Xml = "RDGatewayPassword", Label = "Gateway password", Category = CatGateway, Kind = PropertyKind.Password, Protocols = Rdp },
        new() { Key = "RDGatewayDomain", Xml = "RDGatewayDomain", Label = "Gateway domain", Category = CatGateway, Protocols = Rdp },

        // ---- VNC
        new() { Key = "VNCCompression", Xml = "VNCCompression", Label = "Compression", Category = CatVnc, Kind = PropertyKind.Choice, Default = "CompNone",
                Choices = C("CompNone", "None", "Comp0", "0", "Comp1", "1", "Comp2", "2", "Comp3", "3", "Comp4", "4", "Comp5", "5", "Comp6", "6", "Comp7", "7", "Comp8", "8", "Comp9", "9"), Protocols = Vnc },
        new() { Key = "VNCEncoding", Xml = "VNCEncoding", Label = "Encoding", Category = CatVnc, Kind = PropertyKind.Choice, Default = "EncHextile",
                Choices = C("EncRaw", "Raw", "EncRRE", "RRE", "EncCorre", "CoRRE", "EncHextile", "Hextile", "EncZlib", "Zlib", "EncTight", "Tight", "EncZLibHex", "ZlibHex", "EncZRLE", "ZRLE"), Protocols = Vnc },
        new() { Key = "VNCAuthMode", Xml = "VNCAuthMode", Label = "Authentication", Category = CatVnc, Kind = PropertyKind.Choice, Default = "AuthVNC",
                Choices = C("AuthVNC", "VNC", "AuthWin", "Windows"), Protocols = Vnc },
        new() { Key = "VNCProxyType", Xml = "VNCProxyType", Label = "Proxy type", Category = CatVnc, Kind = PropertyKind.Choice, Default = "ProxyNone",
                Choices = C("ProxyNone", "None", "ProxyHTTP", "HTTP", "ProxySocks5", "SOCKS 5", "ProxyUltra", "UltraVNC repeater"), Protocols = Vnc },
        new() { Key = "VNCProxyIP", Xml = "VNCProxyIP", Label = "Proxy address", Category = CatVnc, Protocols = Vnc },
        new() { Key = "VNCProxyPort", Xml = "VNCProxyPort", Label = "Proxy port", Category = CatVnc, Kind = PropertyKind.Integer, Default = "0", Protocols = Vnc },
        new() { Key = "VNCProxyUsername", Xml = "VNCProxyUsername", Label = "Proxy user name", Category = CatVnc, Protocols = Vnc },
        new() { Key = "VNCProxyPassword", Xml = "VNCProxyPassword", Label = "Proxy password", Category = CatVnc, Kind = PropertyKind.Password, Protocols = Vnc },
        new() { Key = "VNCColors", Xml = "VNCColors", Label = "Colours", Category = CatVnc, Kind = PropertyKind.Choice, Default = "ColNormal",
                Choices = C("ColNormal", "Normal", "Col8Bit", "8-bit"), Protocols = Vnc },
        new() { Key = "VNCSmartSizeMode", Xml = "VNCSmartSizeMode", Label = "Smart size", Category = CatVnc, Kind = PropertyKind.Choice, Default = "SmartSAspect",
                Choices = C("SmartSNo", "No smart size", "SmartSFree", "Free", "SmartSAspect", "Keep aspect ratio"), Protocols = Vnc },
        new() { Key = "VNCViewOnly", Xml = "VNCViewOnly", Label = "View only", Category = CatVnc, Kind = PropertyKind.Bool, Default = "false", Protocols = Vnc },

        // ---- Miscellaneous
        new() { Key = "PreExtApp", Xml = "PreExtApp", Label = "Run before connecting", Category = CatMisc, Help = "External tool to run before connecting." },
        new() { Key = "PostExtApp", Xml = "PostExtApp", Label = "Run after disconnecting", Category = CatMisc, Help = "External tool to run after the session ends." },
        new() { Key = "MacAddress", Xml = "MacAddress", Label = "MAC address", Category = CatMisc, Help = "Used for Wake-on-LAN." },
        new() { Key = "UserField", Xml = "UserField", Label = "User field", Category = CatMisc, Help = "Free text, available to external tools as %USERFIELD%." },
    };

    public static readonly Dictionary<string, PropertyDef> ByKey = All.ToDictionary(p => p.Key);

    /// <summary>Attribute order used by mRemoteNG 1.76 (XmlConnectionNodeSerializer26) for clean diffs.</summary>
    public static readonly string[] XmlOrder =
    {
        "Description", "Icon", "Panel", "@Id", "Username", "Domain", "Password", "Hostname", "Protocol", "PuttySession", "Port",
        "UseConsoleSession", "UseCredSsp", "RenderingEngine", "ICAEncryptionStrength", "RDPAuthenticationLevel",
        "RDPMinutesToIdleTimeout", "RDPAlertIdleTimeout", "LoadBalanceInfo", "Colors", "Resolution", "AutomaticResize",
        "DisplayWallpaper", "DisplayThemes", "EnableFontSmoothing", "EnableDesktopComposition", "CacheBitmaps",
        "RedirectDiskDrives", "RedirectPorts", "RedirectPrinters", "RedirectSmartCards", "RedirectSound", "SoundQuality",
        "RedirectKeys", "@Connected", "PreExtApp", "PostExtApp", "MacAddress", "UserField", "ExtApp", "VNCCompression",
        "VNCEncoding", "VNCAuthMode", "VNCProxyType", "VNCProxyIP", "VNCProxyPort", "VNCProxyUsername", "VNCProxyPassword",
        "VNCColors", "VNCSmartSizeMode", "VNCViewOnly", "RDGatewayUsageMethod", "RDGatewayHostname",
        "RDGatewayUseConnectionCredentials", "RDGatewayUsername", "RDGatewayPassword", "RDGatewayDomain",
        // MannyConnect additions (after mRemoteNG's own attributes; mRemoteNG ignores them).
        "DesktopScale", "SSHPrivateKeyFile", "SSHUseAgent", "SSHJumpHost", "SSHPortForwards",
        "PowerShellTransport", "PowerShellEdition", "WinRMUseSsl", "FtpEncryption", "FtpPassive", "SmbShare", "RemotePath",
    };

    public static readonly string[] InheritOrder =
    {
        "CacheBitmaps", "Colors", "Description", "DisplayThemes", "DisplayWallpaper", "EnableFontSmoothing",
        "EnableDesktopComposition", "Domain", "Icon", "Panel", "Password", "Port", "Protocol", "PuttySession",
        "RedirectDiskDrives", "RedirectKeys", "RedirectPorts", "RedirectPrinters", "RedirectSmartCards", "RedirectSound",
        "SoundQuality", "Resolution", "AutomaticResize", "UseConsoleSession", "UseCredSsp", "RenderingEngine", "Username",
        "ICAEncryptionStrength", "RDPAuthenticationLevel", "RDPMinutesToIdleTimeout", "RDPAlertIdleTimeout",
        "LoadBalanceInfo", "PreExtApp", "PostExtApp", "MacAddress", "UserField", "ExtApp", "VNCCompression",
        "VNCEncoding", "VNCAuthMode", "VNCProxyType", "VNCProxyIP", "VNCProxyPort", "VNCProxyUsername",
        "VNCProxyPassword", "VNCColors", "VNCSmartSizeMode", "VNCViewOnly", "RDGatewayUsageMethod", "RDGatewayHostname",
        "RDGatewayUseConnectionCredentials", "RDGatewayUsername", "RDGatewayPassword", "RDGatewayDomain",
        // MannyConnect additions (after mRemoteNG's own attributes; mRemoteNG ignores them).
        "DesktopScale", "SSHPrivateKeyFile", "SSHUseAgent", "SSHJumpHost", "SSHPortForwards",
        "PowerShellTransport", "PowerShellEdition", "WinRMUseSsl", "FtpEncryption", "FtpPassive", "SmbShare", "RemotePath",
    };
}
