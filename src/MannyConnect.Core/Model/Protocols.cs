namespace MannyConnect.Core.Model;

/// <summary>
/// Protocol identifiers. Names and numeric values match mRemoteNG so that
/// confCons.xml files round-trip unchanged.
/// </summary>
public enum ProtocolType
{
    RDP = 0,
    VNC = 1,
    SSH1 = 2,
    SSH2 = 3,
    Telnet = 4,
    Rlogin = 5,
    RAW = 6,
    HTTP = 7,
    HTTPS = 8,
    ICA = 9,
    IntApp = 20,
}

public static class ProtocolInfo
{
    public static readonly ProtocolType[] All =
    {
        ProtocolType.RDP, ProtocolType.SSH2, ProtocolType.SSH1, ProtocolType.VNC, ProtocolType.Telnet,
        ProtocolType.Rlogin, ProtocolType.RAW, ProtocolType.HTTP, ProtocolType.HTTPS, ProtocolType.ICA,
        ProtocolType.IntApp,
    };

    public static int DefaultPort(ProtocolType p) => p switch
    {
        ProtocolType.RDP => 3389,
        ProtocolType.VNC => 5900,
        ProtocolType.SSH1 or ProtocolType.SSH2 => 22,
        ProtocolType.Telnet => 23,
        ProtocolType.Rlogin => 513,
        ProtocolType.RAW => 23,
        ProtocolType.HTTP => 80,
        ProtocolType.HTTPS => 443,
        ProtocolType.ICA => 1494,
        _ => 0,
    };

    public static string DisplayName(ProtocolType p) => p switch
    {
        ProtocolType.SSH1 => "SSH v1",
        ProtocolType.SSH2 => "SSH v2",
        ProtocolType.IntApp => "External App",
        ProtocolType.Rlogin => "rlogin",
        _ => p.ToString(),
    };

    /// <summary>Short label used for the coloured badge in the tree.</summary>
    public static string Badge(ProtocolType p) => p switch
    {
        ProtocolType.SSH1 or ProtocolType.SSH2 => "SSH",
        ProtocolType.Telnet => "TEL",
        ProtocolType.Rlogin => "RLG",
        ProtocolType.HTTP => "WEB",
        ProtocolType.HTTPS => "WEB",
        ProtocolType.IntApp => "APP",
        _ => p.ToString(),
    };

    public static ProtocolType Parse(string? value, ProtocolType fallback = ProtocolType.RDP)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        if (Enum.TryParse<ProtocolType>(value.Trim(), true, out var p)) return p;
        return fallback;
    }

    public static bool IsTerminal(ProtocolType p) =>
        p is ProtocolType.SSH1 or ProtocolType.SSH2 or ProtocolType.Telnet or ProtocolType.Rlogin or ProtocolType.RAW;
}
