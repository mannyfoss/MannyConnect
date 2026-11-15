using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;
using MannyConnect.Core.Serialization;
using Xunit;

namespace MannyConnect.Tests;

/// <summary>Regression tests for the security review (values from shared connection files are untrusted).</summary>
public class SecurityTests
{
    private static ConnectionNode Node(string protocol, string host, string user = "")
    {
        var n = new ConnectionNode("t");
        n.Set("Protocol", protocol);
        n.Set("Hostname", host);
        if (user != "") n.Set("Username", user);
        return n;
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("ms-settings:privacy")]
    [InlineData("javascript:alert(1)")]
    [InlineData("\\\\attacker\\share\\x.exe")]
    [InlineData("search-ms:query=x")]
    public void WebConnectionsOnlyOpenHttpUrls(string host)
    {
        Assert.Throws<LaunchException>(() => Launcher.BuildUrl(Node("HTTPS", host)));
    }

    [Fact]
    public void NormalWebAddressesStillWork()
    {
        Assert.Equal("https://intranet.school.vic.edu.au/", Launcher.BuildUrl(Node("HTTPS", "https://intranet.school.vic.edu.au")));
        Assert.Equal("http://printer.local:8080/status", Launcher.BuildUrl(Node("HTTP", "printer.local:8080/status")));
    }

    [Theory]
    [InlineData("-oProxyCommand=calc", "")]
    [InlineData("host name", "")]
    [InlineData("host\"quote", "")]
    [InlineData("server", "-oProxyCommand=calc")]
    [InlineData("server", "bob\r\nalternate shell:s:calc")]
    public void HostAndUserCannotBecomeOptions(string host, string user)
    {
        Assert.Throws<LaunchException>(() => ConnectionSafety.Validate(Node("SSH2", host, user)));
    }

    [Fact]
    public void SshCommandEndsOptionsBeforeDestination()
    {
        var cmd = Launcher.BuildTerminalCommand(Node("SSH2", "web01", "admin"));
        Assert.Equal(new[] { "ssh", "--", "admin@web01" }, cmd);
    }

    [Fact]
    public void RdpFileCannotBeInjectedWithLineBreaks()
    {
        var n = Node("RDP", "dc01");
        n.SetRaw("Username", "bob\r\nalternate shell:s:calc.exe\r\nremoteapplicationprogram:s:x");
        n.SetRaw("LoadBalanceInfo", "a\ndrivestoredirect:s:*");
        var rdp = Launcher.BuildRdpFile(n);
        var lines = rdp.Split("\r\n");
        Assert.DoesNotContain(lines, l => l.StartsWith("alternate shell"));
        Assert.DoesNotContain(lines, l => l.StartsWith("drivestoredirect"));
    }

    [Fact]
    public void ExternalToolVariablesAreEscapedLikeMRemoteNG()
    {
        var n = Node("RDP", "srv");
        n.Set("Password", "p\"w&calc");
        Assert.Equal("p\\^\"w^&calc", Launcher.ExpandVariables("%PASSWORD%", n));
        Assert.Equal("p^\"w^&calc", Launcher.ExpandVariables("%-PASSWORD%", n));
        Assert.Equal("p\"w&calc", Launcher.ExpandVariables("%!PASSWORD%", n));
    }

    [Fact]
    public void XmlWithDtdIsRejected()
    {
        const string billionLaughs = "<?xml version=\"1.0\"?><!DOCTYPE l [<!ENTITY a \"aaaa\"><!ENTITY b \"&a;&a;&a;\">]><Connections ConfVersion=\"2.6\">&b;</Connections>";
        Assert.Throws<ConnectionFileException>(() => ConfConsSerializer.Parse(billionLaughs, _ => null));
        const string xxe = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY f SYSTEM \"file:///etc/passwd\">]><Connections Name=\"&f;\" ConfVersion=\"2.6\"/>";
        Assert.Throws<ConnectionFileException>(() => ConfConsSerializer.Parse(xxe, _ => null));
    }
}
