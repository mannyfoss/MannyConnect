using System.Text;
using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;
using MannyConnect.Core.Serialization;
using Xunit;

namespace MannyConnect.Tests;

public class RemotingTests
{
    private static ConnectionNode Node(ProtocolType protocol, string host = "srv01", params (string Key, string Value)[] props)
    {
        var n = new ConnectionNode("test");
        n.Set("Protocol", protocol.ToString());
        n.Set("Hostname", host);
        foreach (var (k, v) in props) n.Set(k, v);
        return n;
    }

    private static string Decode(List<string> args) =>
        Encoding.Unicode.GetString(Convert.FromBase64String(args[args.IndexOf("-EncodedCommand") + 1]));

    // ------------------------------------------------------------------ protocols

    [Fact]
    public void NewProtocolsHaveDefaultsAndRoundTrip()
    {
        Assert.Equal(22, ProtocolInfo.DefaultPort(ProtocolType.PowerShell));
        Assert.Equal(21, ProtocolInfo.DefaultPort(ProtocolType.FTP));
        Assert.Equal(445, ProtocolInfo.DefaultPort(ProtocolType.SMB));

        var file = new ConnectionFile("t");
        var ps = Node(ProtocolType.PowerShell, "dc01", ("PowerShellTransport", "WinRM"), ("WinRMUseSsl", "true"), ("PowerShellEdition", "pwsh"));
        var ftp = Node(ProtocolType.FTP, "files", ("FtpEncryption", "Implicit"), ("FtpPassive", "false"), ("RemotePath", "/pub"));
        var smb = Node(ProtocolType.SMB, "nas", ("SmbShare", "media"));
        file.Root.Add(ps); file.Root.Add(ftp); file.Root.Add(smb);

        var back = ConfConsSerializer.Parse(ConfConsSerializer.Serialize(file), _ => null).Root.Children;
        Assert.Equal(ProtocolType.PowerShell, back[0].Protocol);
        Assert.Equal("WinRM", back[0].Get("PowerShellTransport"));
        Assert.Equal("true", back[0].Get("WinRMUseSsl"));
        Assert.Equal("pwsh", back[0].Get("PowerShellEdition"));
        Assert.Equal(ProtocolType.FTP, back[1].Protocol);
        Assert.Equal("Implicit", back[1].Get("FtpEncryption"));
        Assert.Equal("false", back[1].Get("FtpPassive"));
        Assert.Equal("/pub", back[1].Get("RemotePath"));
        Assert.Equal(ProtocolType.SMB, back[2].Protocol);
        Assert.Equal("media", back[2].Get("SmbShare"));
    }

    [Fact]
    public void MRemoteNgPowerShellNameIsKept()
    {
        // mRemoteNG 1.77 calls it "PowerShell": files from it must open as PowerShell, and ours must read back in it.
        var xml = ConfConsSerializer.Serialize(new ConnectionFile("t") { Root = { Children = { Node(ProtocolType.PowerShell) } } });
        Assert.Contains("Protocol=\"PowerShell\"", xml);
    }

    // ------------------------------------------------------------------ WinRM

    [Theory]
    [InlineData(22, false, 5985)]
    [InlineData(0, false, 5985)]
    [InlineData(22, true, 5986)]
    [InlineData(15985, false, 15985)]
    public void WinRmPort(int port, bool ssl, int expected)
    {
        var n = Node(ProtocolType.PowerShell, "dc01", ("PowerShellTransport", "WinRM"), ("Port", port.ToString()), ("WinRMUseSsl", ssl ? "true" : "false"));
        Assert.Equal(expected, PowerShellRemoting.Port(n));
    }

    [Fact]
    public void WinRmScriptNeverContainsThePassword()
    {
        var n = Node(ProtocolType.PowerShell, "dc01", ("PowerShellTransport", "WinRM"), ("Username", "admin"), ("Domain", "CORP"),
            ("Password", "Sup3r-Secret!"));
        var args = PowerShellRemoting.Arguments(n);
        var script = Decode(args);
        Assert.DoesNotContain("Sup3r-Secret!", script);
        Assert.DoesNotContain(args, a => a.Contains("Sup3r-Secret!"));
        Assert.Contains("'CORP\\admin'", script);
        Assert.Contains("Read-Host -AsSecureString", script);
        Assert.Contains("ComputerName = 'dc01'; Port = 5985", script);
        Assert.Equal(new[] { "-NoLogo", "-NoExit", "-NoProfile", "-EncodedCommand" }, args.Take(4));
    }

    [Fact]
    public void WinRmScriptQuotesHostileValues()
    {
        var n = Node(ProtocolType.PowerShell, "dc01'; Remove-Item C:\\ -Recurse; '", ("PowerShellTransport", "WinRM"), ("Username", "o'brien"));
        var script = Decode(PowerShellRemoting.Arguments(n));
        Assert.Contains("ComputerName = 'dc01''; Remove-Item C:\\ -Recurse; '''", script);
        Assert.Contains("'o''brien'", script);
    }

    [Fact]
    public void WinRmWithoutUserUsesSignedInAccount()
    {
        var script = Decode(PowerShellRemoting.Arguments(Node(ProtocolType.PowerShell, "dc01", ("PowerShellTransport", "WinRM"))));
        Assert.DoesNotContain("Credential", script);
        Assert.Contains("Enter-PSSession @p", script);
    }

    [Fact]
    public void FindsLocalPowerShell()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(Path.Combine(@"C:\Tools", "pwsh.exe"),
                PowerShellRemoting.FindLocal(p => p == Path.Combine(@"C:\Tools", "pwsh.exe"), @"C:\Windows;C:\Tools"));
            Assert.EndsWith("powershell.exe", PowerShellRemoting.FindLocal(_ => false, ""), StringComparison.OrdinalIgnoreCase);
            return;
        }
        Assert.Equal("/home/me/bin/pwsh", PowerShellRemoting.FindLocal(p => p == "/home/me/bin/pwsh", "/usr/bin:/home/me/bin"));
        // Apps started from Finder don't get the shell's PATH: Homebrew's folder is checked anyway.
        Assert.Equal("/opt/homebrew/bin/pwsh", PowerShellRemoting.FindLocal(p => p == "/opt/homebrew/bin/pwsh", "/usr/bin"));
        Assert.Null(PowerShellRemoting.FindLocal(_ => false, "/usr/bin"));
    }

    // ------------------------------------------------------------------ PowerShell over SSH (external terminal)

    [Theory]
    [InlineData("", "powershell.exe -NoLogo")]
    [InlineData("powershell", "powershell.exe -NoLogo")]
    [InlineData("pwsh", "pwsh -NoLogo")]
    public void PowerShellOverSshRunsTheShellInATerminal(string edition, string remote)
    {
        var n = Node(ProtocolType.PowerShell, "srv2022", ("Username", "Administrator"), ("Port", "22"), ("PowerShellEdition", edition),
            ("SSHJumpHost", "root@pve"));
        var cmd = Launcher.BuildTerminalCommand(n);
        Assert.Equal("ssh", cmd[0]);
        Assert.Equal("-t", cmd[1]);
        Assert.Equal(remote, cmd[^1]);
        Assert.Contains("-J", cmd);
        Assert.Contains("srv2022", string.Join(" ", cmd));
    }

    [Fact]
    public void PowerShellChecksSshSettingsToo()
    {
        var n = Node(ProtocolType.PowerShell, "srv", ("SSHJumpHost", "-oProxyCommand=evil"));
        Assert.Throws<LaunchException>(() => ConnectionSafety.Validate(n));
    }

    // ------------------------------------------------------------------ file shares

    [Theory]
    [InlineData("nas", "", "", "", "", true, @"\\nas")]
    [InlineData("nas", "media", "films/2024", "", "", true, @"\\nas\media\films\2024")]
    [InlineData("fe80::1", "c$", "", "", "", true, @"\\fe80--1.ipv6-literal.net\c$")]
    [InlineData("nas", "media", "../secret/./x", "", "", true, @"\\nas\media\secret\x")]
    [InlineData("nas", "", "ignored", "", "", true, @"\\nas")]
    [InlineData("nas", "", "", "", "", false, "smb://nas")]
    [InlineData("nas", "my share", "a b", "jo", "", false, "smb://jo@nas/my%20share/a%20b")]
    [InlineData("nas", "media", "", "jo", "CORP", false, "smb://CORP;jo@nas/media")]
    [InlineData("nas", "media", "", @"CORP\jo", "", false, "smb://CORP;jo@nas/media")]
    [InlineData("fe80::1", "c$", "", "", "", false, "smb://[fe80::1]/c%24")]
    public void FileShareTargets(string host, string share, string folder, string user, string domain, bool windows, string expected)
    {
        var n = Node(ProtocolType.SMB, host, ("SmbShare", share), ("RemotePath", folder), ("Username", user), ("Domain", domain),
            ("Password", "never-shown"));
        var target = FileShares.Target(n, windows);
        Assert.Equal(expected, target);
        Assert.DoesNotContain("never-shown", target);
    }

    [Fact]
    public void FileShareOfOtherProtocolIsTheComputer()
    {
        // "Open file share" on an RDP entry opens the computer's list of shares; SMB-only settings don't apply.
        var n = Node(ProtocolType.RDP, "srv01", ("SmbShare", "data"));
        Assert.Equal(@"\\srv01", FileShares.Target(n, windows: true));
    }

    [Theory]
    [InlineData("nas/evil", "media")]
    [InlineData("-x", "a\"b")]
    [InlineData("nas", "a/b")]
    [InlineData("nas", "a|b")]
    [InlineData("", "media")]
    [InlineData("user@nas", "media")]
    public void FileShareRejectsBadNames(string host, string share)
    {
        var n = Node(ProtocolType.SMB, host, ("SmbShare", share));
        Assert.Throws<LaunchException>(() => FileShares.Target(n, windows: true));
        Assert.Throws<LaunchException>(() => FileShares.Target(n, windows: false));
    }
}
