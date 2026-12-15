using System.Text;
using MannyConnect.Core.Model;

namespace MannyConnect.Core.Launching;

/// <summary>Finds a local PowerShell and builds the command that opens a WinRM session (Enter-PSSession).</summary>
public static class PowerShellRemoting
{
    public const string MissingPwshMessage =
        "WinRM connections on macOS and Linux need PowerShell 7 (pwsh), which isn't installed. " +
        "Install it (macOS: brew install powershell; Linux: see Microsoft's \"Install PowerShell on Linux\" page), " +
        "or set this connection's \"Connect using\" to SSH, which needs nothing extra on this computer.";

    private static readonly string[] UnixCandidates =
    {
        "/opt/homebrew/bin/pwsh", "/usr/local/bin/pwsh", "/usr/bin/pwsh", "/snap/bin/pwsh",
        "/usr/local/microsoft/powershell/7/pwsh", "/opt/microsoft/powershell/7/pwsh",
    };

    /// <summary>
    /// The PowerShell to run locally: on Windows, PowerShell 7 if installed, otherwise the built-in powershell.exe;
    /// elsewhere pwsh, or null when it isn't installed. GUI apps on macOS don't get the shell's PATH, so the usual
    /// install folders are checked as well.
    /// </summary>
    public static string? FindLocal(Func<string, bool>? exists = null, string? path = null)
    {
        exists ??= File.Exists;
        path ??= Environment.GetEnvironmentVariable("PATH") ?? "";
        if (OperatingSystem.IsWindows())
        {
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                if (exists(Path.Combine(dir.Trim('"'), "pwsh.exe"))) return Path.Combine(dir.Trim('"'), "pwsh.exe");
            var pwsh7 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
            if (exists(pwsh7)) return pwsh7;
            var builtin = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            return exists(builtin) ? builtin : "powershell.exe";
        }
        foreach (var dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
            if (exists(Path.Combine(dir, "pwsh"))) return Path.Combine(dir, "pwsh");
        return UnixCandidates.FirstOrDefault(exists);
    }

    /// <summary>The WinRM port: the connection's port, or 5985/5986 when it's empty or still SSH's 22.</summary>
    public static int Port(ConnectionNode node)
    {
        var ssl = Ssl(node);
        var port = node.Port;
        return port is <= 0 or 22 ? (ssl ? 5986 : 5985) : port;
    }

    private static bool Ssl(ConnectionNode node) => string.Equals(node.Get("WinRMUseSsl"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The script that opens the session. The password is never put on the command line: with a user name the
    /// script asks for the password in the terminal, and without one Windows uses the signed-in account.
    /// </summary>
    public static string Script(ConnectionNode node)
    {
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var host = node.Hostname.Trim();
        var user = node.Username.Trim();
        var domain = node.Get("Domain").Trim();
        if (user.Length > 0 && domain.Length > 0 && !user.Contains('\\') && !user.Contains('@')) user = domain + "\\" + user;

        var sb = new StringBuilder();
        sb.Append("$ErrorActionPreference = 'Stop'; ");
        sb.Append($"$p = @{{ ComputerName = {Q(host)}; Port = {Port(node)} }}; ");
        if (Ssl(node)) sb.Append("$p.UseSSL = $true; ");
        if (user.Length > 0)
        {
            // Asked in the terminal (not Get-Credential's separate window in Windows PowerShell 5.1).
            sb.Append($"$pw = Read-Host -AsSecureString -Prompt {Q($"Password for {user} on {host}")}; ");
            sb.Append($"$p.Credential = New-Object System.Management.Automation.PSCredential({Q(user)}, $pw); ");
        }
        sb.Append("try { Enter-PSSession @p } catch { ");
        sb.Append("Write-Host ('Could not open a WinRM session: ' + $_.Exception.Message) -ForegroundColor Red; ");
        sb.Append("if ($_.Exception.Message -match 'WSMan') { Write-Host 'PowerShell on macOS and Linux needs the WSMan client for WinRM: run  Install-Module PSWSMan -Scope CurrentUser; Install-WSMan  (as root), or use SSH instead.' -ForegroundColor Yellow } ");
        sb.Append("}");
        return sb.ToString();
    }

    /// <summary>Arguments for powershell/pwsh that run <see cref="Script"/> and stay open.</summary>
    public static List<string> Arguments(ConnectionNode node) => new()
    {
        "-NoLogo", "-NoExit", "-NoProfile",
        "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Script(node))),
    };
}
