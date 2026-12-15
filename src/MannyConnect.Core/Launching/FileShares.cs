using MannyConnect.Core.Model;

namespace MannyConnect.Core.Launching;

/// <summary>Opens a computer's Windows (SMB) file share in the system's file manager.</summary>
public static class FileShares
{
    /// <summary>
    /// Where to point the file manager: <c>\\host\share\folder</c> on Windows, <c>smb://user@host/share/folder</c>
    /// elsewhere. With no share, the computer's list of shares. No password is ever included: the file manager asks
    /// for it (and Windows uses the signed-in account first).
    /// </summary>
    public static string Target(ConnectionNode node, bool windows)
    {
        var host = node.Hostname.Trim();
        if (host.Length == 0) throw new LaunchException($"\"{node.Name}\" has no host name.");
        if (host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@' or '"' or '\''))
            throw new LaunchException($"The host name \"{host}\" isn't valid for a file share.");

        var share = node.Protocol == ProtocolType.SMB ? node.Get("SmbShare").Trim().Trim('\\', '/') : "";
        if (share.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0 || share.Any(char.IsControl))
            throw new LaunchException($"The share name \"{share}\" isn't valid.");
        var folders = node.Protocol == ProtocolType.SMB
            ? node.Get("RemotePath").Split('/', '\\').Where(p => p.Length > 0 && p != "." && p != "..").ToArray()
            : Array.Empty<string>();
        if (folders.Any(f => f.Any(char.IsControl))) throw new LaunchException("The start folder isn't valid.");
        if (share.Length == 0) folders = Array.Empty<string>();

        if (windows)
        {
            var path = @"\\" + (host.Contains(':') ? host.Replace(':', '-') + ".ipv6-literal.net" : host);
            if (share.Length > 0) path += @"\" + share;
            foreach (var f in folders) path += @"\" + f;
            return path;
        }

        var user = node.Username.Trim();
        var domain = node.Get("Domain").Trim();
        var userInfo = "";
        if (user.Length > 0)
        {
            // smb://DOMAIN;user@host is the usual form for a domain account in macOS Finder and Linux file managers.
            if (user.Contains('\\')) { var parts = user.Split('\\', 2); domain = parts[0]; user = parts[1]; }
            userInfo = (domain.Length > 0 ? Uri.EscapeDataString(domain) + ";" : "") + Uri.EscapeDataString(user) + "@";
        }
        var url = "smb://" + userInfo + (host.Contains(':') ? $"[{host}]" : host);
        if (share.Length > 0) url += "/" + Uri.EscapeDataString(share);
        foreach (var f in folders) url += "/" + Uri.EscapeDataString(f);
        return url;
    }

    public static void Open(ConnectionNode node) => ProcessUtil.Open(Target(node, OperatingSystem.IsWindows()));
}
