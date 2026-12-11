using System.Text.RegularExpressions;
using MannyConnect.Core.Model;

namespace MannyConnect.Core.Launching;

/// <summary>
/// Checks on values that come from connection files. Connection files are often shared, so a value must never be
/// able to turn into a command-line option, an extra .rdp setting, or a non-web URL.
/// </summary>
public static class ConnectionSafety
{
    /// <summary>Throws <see cref="LaunchException"/> if the host or user name could be misread as a command-line option.</summary>
    public static void Validate(ConnectionNode node)
    {
        var host = node.Hostname.Trim();
        if (node.Protocol is not (ProtocolType.HTTP or ProtocolType.HTTPS or ProtocolType.IntApp))
        {
            if (host.StartsWith('-') || host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\'' or '`'))
                throw new LaunchException($"The host name \"{host}\" isn't valid (it can't start with '-' or contain spaces or quotes).");
        }
        var user = node.Username;
        if (user.StartsWith('-') || user.Any(char.IsControl))
            throw new LaunchException($"The user name \"{user}\" isn't valid (it can't start with '-' or contain control characters).");
        if (node.Domain.Any(char.IsControl) || node.Domain.StartsWith('-'))
            throw new LaunchException("The domain isn't valid.");
        if (node.Protocol is ProtocolType.SSH2 or ProtocolType.PowerShell)
        {
            try
            {
                Ssh.JumpHost.ParseList(node.Get("SSHJumpHost"));
                Ssh.PortForward.ParseList(node.Get("SSHPortForwards"));
            }
            catch (FormatException ex)
            {
                throw new LaunchException(ex.Message);
            }
        }
    }

    /// <summary>Removes characters that would start a new line in a settings file.</summary>
    public static string SingleLine(string? value) =>
        string.IsNullOrEmpty(value) ? "" : new string(value.Where(c => c is not ('\r' or '\n' or '\0')).ToArray());

    /// <summary>Escapes quotes (and the backslashes before them) for Windows command-line parsing.</summary>
    public static string EscapeBackslashesAndQuotes(string value) =>
        Regex.Replace(value, @"(\\*)""", "$1$1\\\"");

    /// <summary>Prefixes cmd.exe metacharacters with ^ (as mRemoteNG does).</summary>
    public static string EscapeShellMetacharacters(string value) =>
        Regex.Replace(value, @"([()%!^""<>&|])", "^$1");
}
