namespace MannyConnect.Core.Ssh;

/// <summary>One SSH server to pass through on the way to the target, like OpenSSH's ProxyJump.</summary>
public sealed record JumpHost(string? User, string Host, int Port)
{
    public override string ToString() => (User is null ? "" : User + "@") + (Host.Contains(':') ? $"[{Host}]" : Host) + (Port == 22 ? "" : $":{Port}");

    /// <summary>
    /// Parses a jump host list: <c>[user@]host[:port]</c> entries separated by commas, in the order they are passed
    /// through. IPv6 addresses go in brackets (<c>admin@[fe80::1]:2222</c>). Empty text gives an empty list.
    /// </summary>
    /// <exception cref="FormatException">An entry isn't a valid host.</exception>
    public static IReadOnlyList<JumpHost> ParseList(string? text)
    {
        var list = new List<JumpHost>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (var raw in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            list.Add(Parse(raw));
        if (list.Count > 8) throw new FormatException("At most 8 jump hosts can be chained.");
        return list;
    }

    public static JumpHost Parse(string text)
    {
        var s = text.Trim();
        if (s.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)) s = s[6..];
        string? user = null;
        var at = s.LastIndexOf('@');
        if (at >= 0)
        {
            user = s[..at];
            s = s[(at + 1)..];
            if (user.Length == 0) throw new FormatException($"\"{text}\": the user name before @ is empty.");
        }

        string host;
        var port = 22;
        if (s.StartsWith('['))
        {
            var close = s.IndexOf(']');
            if (close < 0) throw new FormatException($"\"{text}\": missing ] after the IPv6 address.");
            host = s[1..close];
            var rest = s[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':') throw new FormatException($"\"{text}\": expected :port after the ].");
                port = ParsePort(rest[1..], text);
            }
        }
        else
        {
            var colon = s.LastIndexOf(':');
            if (colon >= 0 && s.IndexOf(':') == colon)
            {
                host = s[..colon];
                port = ParsePort(s[(colon + 1)..], text);
            }
            else host = s; // no port, or a bare IPv6 address
        }

        // A leading dash could be read as an option by ssh, which runs a nested ssh for each jump host.
        if (host.Length == 0 || host.StartsWith('-') || (user?.StartsWith('-') ?? false) ||
            host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '"' or '\'' or ';' or '|' or '&' or '`' or '$'))
            throw new FormatException($"\"{text}\" isn't a valid jump host. Use [user@]host[:port].");
        return new JumpHost(user, host, port);
    }

    internal static int ParsePort(string s, string text) =>
        int.TryParse(s, System.Globalization.NumberStyles.None, null, out var p) && p is > 0 and <= 65535
            ? p
            : throw new FormatException($"\"{text}\": \"{s}\" isn't a port number (1–65535).");
}

public enum ForwardKind
{
    /// <summary>-L: a port on this computer reaches a host and port seen from the server.</summary>
    Local,
    /// <summary>-R: a port on the server reaches a host and port seen from this computer.</summary>
    Remote,
    /// <summary>-D: a SOCKS proxy on this computer whose connections leave from the server.</summary>
    Dynamic,
}

/// <summary>One port forward, written like OpenSSH's options without the dash: <c>L8080:intranet:80</c>,
/// <c>R9000:localhost:3000</c> or <c>D1080</c>.</summary>
public sealed record PortForward(ForwardKind Kind, int ListenPort, string? TargetHost, int TargetPort)
{
    public override string ToString() => Kind switch
    {
        ForwardKind.Dynamic => $"D{ListenPort}",
        _ => $"{(Kind == ForwardKind.Local ? 'L' : 'R')}{ListenPort}:{(TargetHost!.Contains(':') ? $"[{TargetHost}]" : TargetHost)}:{TargetPort}",
    };

    /// <summary>A short explanation for the log, e.g. "localhost:8080 → intranet:80 (through the server)".</summary>
    public string Describe() => Kind switch
    {
        ForwardKind.Local => $"localhost:{ListenPort} on this computer → {TargetHost}:{TargetPort} as seen from the server",
        ForwardKind.Remote => $"port {ListenPort} on the server → {TargetHost}:{TargetPort} as seen from this computer",
        _ => $"SOCKS proxy on localhost:{ListenPort}, connecting out from the server",
    };

    /// <summary>
    /// Parses forwards separated by spaces, commas or semicolons. Listening ports are always bound to the loopback
    /// address (this computer's for L and D, the server's for R), so nothing is opened to the network.
    /// </summary>
    /// <exception cref="FormatException">An entry is malformed.</exception>
    public static IReadOnlyList<PortForward> ParseList(string? text)
    {
        var list = new List<PortForward>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (var raw in text.Split(new[] { ' ', ',', ';', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            list.Add(Parse(raw));
        if (list.Count > 32) throw new FormatException("At most 32 port forwards can be set on one connection.");
        var dup = list.GroupBy(f => (f.Kind == ForwardKind.Remote, f.ListenPort)).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) throw new FormatException($"Port {dup.Key.ListenPort} is forwarded twice.");
        return list;
    }

    public static PortForward Parse(string text)
    {
        var s = text.Trim();
        if (s.StartsWith('-')) s = s[1..];
        if (s.Length < 2) throw new FormatException($"\"{text}\" isn't a port forward. Use L8080:host:80, R9000:host:3000 or D1080.");
        var kind = char.ToUpperInvariant(s[0]) switch
        {
            'L' => ForwardKind.Local,
            'R' => ForwardKind.Remote,
            'D' => ForwardKind.Dynamic,
            _ => throw new FormatException($"\"{text}\" must start with L (local), R (remote) or D (SOCKS proxy)."),
        };
        s = s[1..].TrimStart();

        if (kind == ForwardKind.Dynamic)
            return new PortForward(kind, JumpHost.ParsePort(s, text), null, 0);

        var colon = s.IndexOf(':');
        if (colon < 0) throw new FormatException($"\"{text}\": expected {s}:host:port.");
        var listen = JumpHost.ParsePort(s[..colon], text);
        var rest = s[(colon + 1)..];

        string host;
        string portText;
        if (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']');
            if (close < 0 || close + 1 >= rest.Length || rest[close + 1] != ':') throw new FormatException($"\"{text}\": use [IPv6 address]:port.");
            host = rest[1..close];
            portText = rest[(close + 2)..];
        }
        else
        {
            var last = rest.LastIndexOf(':');
            if (last < 0) throw new FormatException($"\"{text}\": expected host:port after the listening port.");
            host = rest[..last];
            portText = rest[(last + 1)..];
        }
        if (host.Length == 0 || host.StartsWith('-') || host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '"' or '\'' or '$' or '`'))
            throw new FormatException($"\"{text}\": the target host is missing or invalid.");
        return new PortForward(kind, listen, host, JumpHost.ParsePort(portText, text));
    }
}
