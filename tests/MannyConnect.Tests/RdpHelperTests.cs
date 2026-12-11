using System.Text;
using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;
using MannyConnect.Core.Settings;
using Xunit;

namespace MannyConnect.Tests;

/// <summary>The built-in RDP client's launch, protocol and key mapping (the native helper itself is tested manually).</summary>
public class RdpHelperTests
{
    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    [Theory]
    [InlineData(RdpClientChoice.Automatic, true, RdpEngine.Builtin)]
    [InlineData(RdpClientChoice.Automatic, false, RdpEngine.External)]
    [InlineData(RdpClientChoice.Builtin, true, RdpEngine.Builtin)]
    [InlineData(RdpClientChoice.Builtin, false, RdpEngine.External)]
    [InlineData(RdpClientChoice.External, true, RdpEngine.External)]
    public void ChoosesTheEngine(RdpClientChoice choice, bool available, RdpEngine expected) =>
        Assert.Equal(expected, RdpHelper.Resolve(choice, available));

    [Fact]
    public void PasswordStaysOffTheCommandLineAndOutOfTheEnvironment()
    {
        var psi = RdpHelper.BuildStartInfo("/opt/mannyconnect/mannyconnect-rdp", "/dev/shm/x", "/home/u/.config/MannyConnect/freerdp");
        var input = RdpHelper.BuildArgsInput(new[] { "/v:server01.example.com:3389", "/u:user" }, "S3cret!pw");

        Assert.Equal(new[] { RdpHelper.ArgsOnStdinFlag }, psi.ArgumentList);
        Assert.DoesNotContain(psi.Environment.Values, v => v?.Contains("S3cret") == true);
        Assert.Equal("/dev/shm/x", psi.Environment[RdpHelper.SurfaceDirVariable]);
        Assert.True(psi.RedirectStandardInput && psi.RedirectStandardOutput);
        Assert.Equal("/v:server01.example.com:3389\n/u:user\n/p:S3cret!pw\nARGS-END\n", input);
    }

    [Fact]
    public void RejectsLineBreaksThatWouldAddArguments()
    {
        Assert.Throws<LaunchException>(() => RdpHelper.BuildArgsInput(new[] { "/v:a\n/cert:ignore" }, null));
        Assert.Throws<LaunchException>(() => RdpHelper.BuildArgsInput(new[] { "/v:a" }, "pw\n/cert:ignore"));
        Assert.Throws<LaunchException>(() => RdpHelper.BuildArgsInput(new[] { "ARGS-END", "/cert:ignore" }, null));
    }

    [Fact]
    public void BuiltinArgumentsAskAboutCertificates()
    {
        var node = new ConnectionNode("Lab");
        node.Set("Hostname", "server01.example.com");
        node.Set("Protocol", "RDP");
        node.Set("RedirectPrinters", "true");
        var builtin = Launcher.BuildFreeRdpArgs(node, v3: true, (1280, 800), builtin: true);
        Assert.DoesNotContain("/cert:tofu", builtin);
        Assert.DoesNotContain("/printer", builtin);
        Assert.DoesNotContain(builtin, a => a.StartsWith("/t:"));

        var external = Launcher.BuildFreeRdpArgs(node, v3: true, (1280, 800));
        Assert.Contains("/cert:tofu", external);
    }

    [Theory]
    [InlineData("plain", "p:plain")]
    [InlineData("a,b", "p:a\\,b")]
    [InlineData("say \"hi\", it's", "p:say \\\"hi\\\"\\, it\\'s")]
    [InlineData("DOMAIN\\user", "p:DOMAIN\\\\user")]
    [InlineData("ends\\", "p:ends\\\\")]
    public void GatewaySubOptionsEscapeWhatFreeRdpWouldSplitOrStrip(string value, string expected) =>
        Assert.Equal(expected, Launcher.GatewaySubOption("p", value));

    [Fact]
    public void GatewayCredentialsAreEscaped()
    {
        var node = RdpNode();
        node.Set("Username", "user");
        node.Set("Password", "a,b");
        node.Set("RDGatewayUsageMethod", "Always");
        node.Set("RDGatewayHostname", "gw.example.com:443");
        node.Set("RDGatewayUseConnectionCredentials", "Yes");
        var args = Launcher.BuildFreeRdpArgs(node, v3: true, (1280, 800), builtin: true);
        Assert.Contains("/gateway:u:user,p:a\\,b,g:gw.example.com:443", args);
    }

    private static ConnectionNode RdpNode(string resolution = "FitToWindow", string scale = "Auto", string autoResize = "true")
    {
        var node = new ConnectionNode("Lab");
        node.Set("Hostname", "server01.example.com");
        node.Set("Protocol", "RDP");
        node.Set("Resolution", resolution);
        node.Set("DesktopScale", scale);
        node.Set("AutomaticResize", autoResize);
        node.Set("Colors", "Colors32Bit");
        return node;
    }

    [Fact]
    public void TabUsesTheChosenResolutionScaledToFit()
    {
        var args = Launcher.BuildFreeRdpArgs(RdpNode("Res1920x1080"), v3: true, (1280, 800), builtin: true, displayScale: 2);
        Assert.Contains("/size:1920x1080", args);
        Assert.Contains("/smart-sizing", args);
        Assert.DoesNotContain("+dynamic-resolution", args);
        Assert.Contains("/bpp:32", args);
        Assert.DoesNotContain(args, a => a.StartsWith("/scale"));
    }

    [Fact]
    public void FitToWindowFollowsTheTabAndMatchesScreenScaling()
    {
        var args = Launcher.BuildFreeRdpArgs(RdpNode(), v3: true, (2560, 1600), builtin: true, displayScale: 2);
        Assert.Contains("/size:2560x1600", args);
        Assert.Contains("+dynamic-resolution", args);
        Assert.Contains("/scale-desktop:200", args);
        Assert.Contains("/scale:180", args);

        var standard = Launcher.BuildFreeRdpArgs(RdpNode(), v3: true, (1280, 800), builtin: true, displayScale: 1);
        Assert.DoesNotContain(standard, a => a.StartsWith("/scale"));
    }

    [Fact]
    public void ExplicitScalingAndAutomaticResizeOffAreHonoured()
    {
        var args = Launcher.BuildFreeRdpArgs(RdpNode(scale: "150", autoResize: "false"), v3: true, (1280, 800), builtin: true, displayScale: 2);
        Assert.Contains("/scale-desktop:150", args);
        Assert.Contains("/scale:140", args);
        Assert.DoesNotContain("+dynamic-resolution", args);
        Assert.Contains("/smart-sizing", args);

        var rdp = Launcher.BuildRdpFile(RdpNode(scale: "150"));
        Assert.Contains("desktopscalefactor:i:150", rdp);
        Assert.Contains("devicescalefactor:i:140", rdp);
    }

    [Fact]
    public void ParsesHelperMessages()
    {
        Assert.Equal(new RdpHelperMessage.Surface(1280, 800, 5120, "/dev/shm/d/surface-1"),
            RdpHelperMessage.Parse($"SURFACE 1280 800 5120 {B64("/dev/shm/d/surface-1")}"));
        Assert.Equal(new RdpHelperMessage.Dirty(10, 20, 30, 40), RdpHelperMessage.Parse("DIRTY 10 20 30 40"));
        Assert.Equal(new RdpHelperMessage.Connected(1280, 800), RdpHelperMessage.Parse("CONNECTED 1280 800"));
        Assert.Equal(new RdpHelperMessage.Clipboard("héllo\r\nworld"), RdpHelperMessage.Parse($"CLIP {B64("héllo\r\nworld")}"));

        var cert = Assert.IsType<RdpHelperMessage.Certificate>(RdpHelperMessage.Parse(
            $"CERT 1 {B64("server01.example.com")} 3389 {B64("CN=server01")} {B64("CN=server01")} {B64("aa:bb")} {B64("cc:dd")}"));
        Assert.True(cert.Changed);
        Assert.Equal(3389, cert.Port);
        Assert.Equal("aa:bb", cert.Fingerprint);
        Assert.Equal("cc:dd", cert.OldFingerprint);

        var end = Assert.IsType<RdpHelperMessage.Ended>(RdpHelperMessage.Parse(
            $"END 131085 0 {B64("ERRCONNECT_LOGON_FAILURE")} {B64("Logon failed")} {B64("")}"));
        Assert.Equal("ERRCONNECT_LOGON_FAILURE", end.ErrorName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("SURFACE 0 800 5120 eA==")]
    [InlineData("SURFACE 99999 800 5120 eA==")]
    [InlineData("SURFACE 1280 800 100 eA==")]
    [InlineData("SURFACE 1280 800 5120 !!notbase64!!")]
    [InlineData("DIRTY 1 2 3")]
    [InlineData("DIRTY 1 2 0 4")]
    [InlineData("DIRTY a b c d")]
    [InlineData("CLIP")]
    [InlineData("SOMETHING-NEWER 1 2")]
    public void IgnoresMalformedMessages(string line) => Assert.Null(RdpHelperMessage.Parse(line));

    [Fact]
    public void FormatsCommands()
    {
        Assert.Equal("KEY 1 30 0", RdpHelperCommand.Key(true, 0x1E, false));
        Assert.Equal("MOUSE 2048 5 6", RdpHelperCommand.Mouse(RdpHelperCommand.PtrMove, 5, 6));
        Assert.Equal("MOUSE 0 0 65535", RdpHelperCommand.Mouse(0, -5, 70000));
        Assert.Equal("RESIZE 1280 800", RdpHelperCommand.Resize(1281, 800));
        Assert.Equal("RESIZE 200 200", RdpHelperCommand.Resize(10, 10));
        Assert.Equal("CERT 2", RdpHelperCommand.CertificateAnswer(2));
        Assert.Equal("CERT 0", RdpHelperCommand.CertificateAnswer(7));
    }

    [Fact]
    public void WheelUsesNineBitTwosComplement()
    {
        Assert.Equal($"MOUSE {0x0200 | 120} 1 1", RdpHelperCommand.Wheel(120, false, 1, 1));
        Assert.Equal($"MOUSE {0x0200 | 0x0100 | 0x88} 1 1", RdpHelperCommand.Wheel(-120, false, 1, 1));
        Assert.Equal($"MOUSE {0x0400 | 120} 1 1", RdpHelperCommand.Wheel(120, true, 1, 1));
    }

    [Theory]
    [InlineData("A", 0x1E, false)]
    [InlineData("KeyA", 0x1E, false)]
    [InlineData("Digit1", 0x02, false)]
    [InlineData("Digit0", 0x0B, false)]
    [InlineData("Enter", 0x1C, false)]
    [InlineData("NumPadEnter", 0x1C, true)]
    [InlineData("ControlRight", 0x1D, true)]
    [InlineData("ArrowLeft", 0x4B, true)]
    [InlineData("Delete", 0x53, true)]
    [InlineData("MetaLeft", 0x5B, true)]
    [InlineData("F1", 0x3B, false)]
    [InlineData("F10", 0x44, false)]
    [InlineData("F12", 0x58, false)]
    [InlineData("F13", 0x64, false)]
    [InlineData("IntlBackslash", 0x56, false)]
    public void MapsPhysicalKeysToScancodes(string key, int code, bool extended)
    {
        Assert.True(RdpScancodes.TryGet(key, out var c, out var e));
        Assert.Equal(code, c);
        Assert.Equal(extended, e);
    }

    [Fact]
    public void UnknownKeysAreNotSent() => Assert.False(RdpScancodes.TryGet("MediaPlayPause", out _, out _));

    [Theory]
    [InlineData("ERRCONNECT_LOGON_FAILURE", "rejected")]
    [InlineData("ERRCONNECT_PASSWORD_EXPIRED", "expired")]
    [InlineData("ERRCONNECT_DNS_NAME_NOT_FOUND", "not found")]
    [InlineData("ERRCONNECT_CONNECT_FAILED", "nothing answered")]
    public void DescribesFailures(string text, string expected) =>
        Assert.Contains(expected, FreeRdpErrors.Describe(text));

    [Fact]
    public void RecognisesNormalSignOut()
    {
        Assert.True(FreeRdpErrors.IsNormalEnd(0, 0xC));
        Assert.False(FreeRdpErrors.IsNormalEnd(0x2000C, 0));
        Assert.False(FreeRdpErrors.IsNormalEnd(0, 0x1801));
    }
}
