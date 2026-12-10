using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MannyConnect.Core.Security;
using MannyConnect.Core.Settings;
using Xunit;

namespace MannyConnect.Tests;

public class WebTests
{
    private static X509Certificate2 SelfSigned(string name)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(name);
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
        // Re-import so SslStream on every platform can use the private key.
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, "x"), "x");
    }

    /// <summary>Starts a one-shot TLS server on a free port; returns the port.</summary>
    private static int StartTlsServer(X509Certificate2 cert, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                await using var ssl = new SslStream(client.GetStream());
                await ssl.AuthenticateAsServerAsync(cert);
                await Task.Delay(200, ct);
            }
            catch (Exception) { }
            finally { listener.Stop(); }
        }, ct);
        return port;
    }

    [Fact]
    public async Task Probe_reports_self_signed_certificate_with_correct_fingerprint()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cert = SelfSigned("sw-01.lab.local");
        var port = StartTlsServer(cert, cts.Token);

        var probe = await WebCertificateProbe.ProbeAsync("127.0.0.1", port, cts.Token);

        Assert.True(probe.Reachable);
        Assert.False(probe.SystemTrusted);
        Assert.Equal("sw-01.lab.local", probe.Subject);
        Assert.Equal(WebCertificateProbe.Fingerprint(cert.RawData), probe.Fingerprint);
        Assert.Equal(95, probe.Fingerprint.Length); // 32 bytes as AA:BB:…
        Assert.Contains(probe.Problems, p => p.Contains("self-signed"));
    }

    [Fact]
    public async Task Probe_reports_unreachable_server()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // nothing listening now

        var probe = await WebCertificateProbe.ProbeAsync("127.0.0.1", port);

        Assert.False(probe.Reachable);
        Assert.Contains("refused", probe.Error);
    }

    [Fact]
    public void Trust_store_remembers_only_the_approved_certificate()
    {
        var path = Path.Combine(Path.GetTempPath(), "mc-webtrust-" + Guid.NewGuid());
        try
        {
            var trust = new WebCertificateTrust(path);
            Assert.Equal(HostKeyStatus.Unknown, trust.Check("Switch.Lab", 443, "AA:BB"));

            trust.Approve("Switch.Lab", 443, "AA:BB", remember: false);
            Assert.True(trust.IsApproved("switch.lab", 443, "AA:BB"));        // host is case-insensitive
            Assert.False(trust.IsApproved("switch.lab", 8443, "AA:BB"));      // other port
            Assert.False(new WebCertificateTrust(path).IsApproved("switch.lab", 443, "AA:BB")); // session only

            trust.Approve("switch.lab", 443, "AA:BB", remember: true);
            var reloaded = new WebCertificateTrust(path);
            Assert.True(reloaded.IsApproved("switch.lab", 443, "AA:BB"));
            Assert.Equal(HostKeyStatus.Changed, reloaded.Check("switch.lab", 443, "CC:DD"));
            Assert.True(reloaded.IsApproved("[::1]", 443, "AA:BB") == false);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Settings_folder_is_absolute_even_when_config_folder_is_missing()
    {
        if (OperatingSystem.IsWindows()) return; // %APPDATA% always exists
        var home = Environment.GetEnvironmentVariable("HOME");
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var empty = Directory.CreateTempSubdirectory("mc-home-").FullName;
        try
        {
            Environment.SetEnvironmentVariable("HOME", empty);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", null);
            Assert.True(Path.IsPathRooted(AppSettings.Folder), AppSettings.Folder);
            // On macOS .NET asks the system for Application Support, which ignores a HOME changed in-process.
            if (OperatingSystem.IsLinux()) Assert.StartsWith(empty, AppSettings.Folder);
            Assert.True(Path.IsPathRooted(AppSettings.WebDataFolder), AppSettings.WebDataFolder);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", xdg);
            Directory.Delete(empty, true);
        }
    }
}

public class UpdateCheckTests
{
    private static string Release(string tag, bool draft, bool pre, string url) =>
        $$"""{"tag_name":"{{tag}}","name":"MannyConnect {{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(pre ? "true" : "false")}},"html_url":"{{url}}"}""";

    private const string Repo = "https://github.com/mannyfoss/MannyConnect/releases/tag/";

    [Fact]
    public void Picks_newest_published_release_and_ignores_drafts()
    {
        var json = "[" + string.Join(",",
            Release("v0.5.0", draft: true, pre: false, Repo + "v0.5.0"),
            Release("v0.4.4", draft: false, pre: true, Repo + "v0.4.4"),
            Release("v0.4.3", draft: false, pre: true, Repo + "v0.4.3")) + "]";
        var u = MannyConnect.Core.Settings.UpdateChecker.Newest(json, new Version(0, 4, 3, 0));
        Assert.NotNull(u);
        Assert.Equal(new Version(0, 4, 4), u!.Version);
        Assert.True(u.IsPreRelease);
        Assert.Null(MannyConnect.Core.Settings.UpdateChecker.Newest(json, new Version(0, 4, 4)));
    }

    [Fact]
    public void Only_links_to_this_repository()
    {
        var json = "[" + Release("v9.9.9", draft: false, pre: false, "https://evil.example/download") + "]";
        var u = MannyConnect.Core.Settings.UpdateChecker.Newest(json, new Version(0, 4, 3));
        Assert.Equal(new Version(9, 9, 9), u!.Version);
        Assert.StartsWith("https://github.com/mannyfoss/MannyConnect/", u.Url);
    }

    [Theory]
    [InlineData("v0.4.4", "0.4.4")]
    [InlineData("0.5", "0.5.0")]
    [InlineData("MannyConnect-1.2.3-beta", "1.2.3")]
    public void Parses_tags(string tag, string expected) =>
        Assert.Equal(Version.Parse(expected), MannyConnect.Core.Settings.UpdateChecker.ParseVersion(tag));
}
