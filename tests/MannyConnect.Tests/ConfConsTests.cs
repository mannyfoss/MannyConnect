using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;
using MannyConnect.Core.Security;
using MannyConnect.Core.Serialization;
using Xunit;

namespace MannyConnect.Tests;

/// <summary>
/// Mirrors mRemoteNG's own XmlConnectionsDeserializerTests, using the same fixture files
/// that mRemoteNG 1.76 ships with its test suite.
/// </summary>
public class ConfConsTests
{
    public static IEnumerable<object[]> Fixtures() => new[]
    {
        new object[] { "confCons_v2_5.xml", "mR3m" },
        new object[] { "confCons_v2_5_fullencryption.xml", "mR3m" },
        new object[] { "confCons_v2_5_passwordis_Password_fullencryption.xml", "Password" },
        new object[] { "confCons_v2_6.xml", "mR3m" },
        new object[] { "confCons_v2_6_5k-iterations.xml", "mR3m" },
        new object[] { "confCons_v2_6_fullencryption.xml", "mR3m" },
        new object[] { "confCons_v2_6_passwordis_Password.xml", "Password" },
        new object[] { "confCons_v2_6_passwordis_Password_fullencryption.xml", "Password" },
    };

    private static ConnectionFile Load(string name, string password, Action<int>? onPrompt = null) =>
        ConfConsSerializer.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", name), attempt =>
        {
            onPrompt?.Invoke(attempt);
            return password;
        });

    private static ConnectionNode Find(ConnectionNode parent, string name) =>
        parent.Descendants().First(n => n.Name == name);

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void LoadsTreeLikeMRemoteNG(string fixture, string password)
    {
        var file = Load(fixture, password);
        var root = file.Root;

        Assert.Equal(3, root.Children.Count);
        var folder1 = Find(root, "Folder1");
        Assert.True(folder1.IsFolder);
        Assert.True(folder1.IsExpanded);
        Assert.Equal(3, folder1.Children.Count(n => !n.IsFolder));

        var folder2 = Find(root, "Folder2");
        Assert.Equal(3, folder2.Children.Count);
        var folder21 = Find(folder2, "Folder2.1");
        Assert.Equal(2, folder21.Children.Count);
        Assert.Single(Find(folder21, "Folder2.1.1").Children, n => !n.IsFolder);

        Assert.True(Find(folder2, "Folder2.2").IsInherited("Username"));
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void PromptsOnlyForCustomPasswords(string fixture, string password)
    {
        var prompted = false;
        var file = Load(fixture, password, _ => prompted = true);
        Assert.Equal(password != "mR3m", prompted);
        Assert.Equal(password != "mR3m", file.IsPasswordProtected);
    }

    [Fact]
    public void WrongPasswordIsRetriedUntilCorrect()
    {
        var attempts = 0;
        var file = ConfConsSerializer.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "confCons_v2_6_passwordis_Password.xml"),
            attempt => { attempts = attempt; return attempt < 3 ? "wrong" : "Password"; });
        Assert.Equal(3, attempts);
        Assert.Equal("Password", file.CustomPassword);
    }

    [Fact]
    public void CancellingThePromptThrows()
    {
        Assert.Throws<PasswordCancelledException>(() =>
            ConfConsSerializer.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "confCons_v2_6_passwordis_Password.xml"), _ => null));
    }

    [Fact]
    public void DecryptsConnectionPassword()
    {
        var file = Load("confCons_v2_6.xml", "mR3m");
        var c = Find(file.Root, "Connection1.1");
        Assert.False(string.IsNullOrEmpty(c.GetOwn("Password")));
        // Same value whether or not the file uses full-file encryption / a custom password.
        foreach (var (fixture, pw) in new[] { ("confCons_v2_6_fullencryption.xml", "mR3m"), ("confCons_v2_6_passwordis_Password.xml", "Password") })
            Assert.Equal(c.GetOwn("Password"), Find(Load(fixture, pw).Root, "Connection1.1").GetOwn("Password"));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "s3cret!")]
    [InlineData(true, "s3cret!")]
    public void RoundTripPreservesEverything(bool fullFileEncryption, string? customPassword)
    {
        var original = Load("confCons_v2_6.xml", "mR3m");
        original.FullFileEncryption = fullFileEncryption;
        original.CustomPassword = customPassword;

        var xml = ConfConsSerializer.Serialize(original);
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", xml);

        var reloaded = ConfConsSerializer.Parse(xml, _ => customPassword);
        Assert.Equal(fullFileEncryption, reloaded.FullFileEncryption);
        Assert.Equal(customPassword, reloaded.CustomPassword);

        var a = original.Root.Descendants().ToList();
        var b = reloaded.Root.Descendants().ToList();
        Assert.Equal(a.Count, b.Count);
        for (var i = 0; i < a.Count; i++)
        {
            Assert.Equal(a[i].Name, b[i].Name);
            Assert.Equal(a[i].Id, b[i].Id);
            Assert.Equal(a[i].IsFolder, b[i].IsFolder);
            Assert.Equal(a[i].IsExpanded, b[i].IsExpanded);
            foreach (var p in Props.All)
            {
                Assert.Equal(a[i].IsInherited(p.Key), b[i].IsInherited(p.Key));
                if (p.Key == "Password" && a[i].IsInherited("Password")) continue; // not stored, same as mRemoteNG
                Assert.Equal(a[i].GetOwn(p.Key), b[i].GetOwn(p.Key));
            }
        }
    }

    [Fact]
    public void InheritanceFollowsParentFolders()
    {
        var file = new ConnectionFile();
        var folder = new ConnectionNode("Servers", isFolder: true);
        folder.Set("Username", "admin");
        folder.Set("Protocol", "SSH2");
        file.Root.Add(folder);

        var sub = new ConnectionNode("Linux", isFolder: true);
        sub.SetInherited("Username", true);
        folder.Add(sub);

        var conn = new ConnectionNode("web01");
        conn.Set("Hostname", "web01.example.com");
        conn.SetInherited("Username", true);
        conn.SetInherited("Protocol", true);
        sub.Add(conn);

        Assert.Equal("admin", conn.Username);
        // sub doesn't inherit Protocol, so conn gets sub's own (default) value: RDP.
        Assert.Equal(ProtocolType.RDP, conn.Protocol);
        Assert.Equal(3389, conn.Port);

        sub.SetInherited("Protocol", true);
        Assert.Equal(ProtocolType.SSH2, conn.Protocol);
        Assert.Equal(22, conn.Port);

        // Top-level nodes inheriting from the root get the defaults.
        folder.SetInherited("Username", true);
        Assert.Equal("", conn.Username);
    }

    [Fact]
    public void ChangingProtocolMovesDefaultPort()
    {
        var n = new ConnectionNode("x");
        Assert.Equal(3389, n.Port);
        n.Set("Protocol", "SSH2");
        Assert.Equal(22, n.Port);
        n.Set("Port", "2222");
        n.Set("Protocol", "Telnet");
        Assert.Equal(2222, n.Port);
    }

    [Fact]
    public void UnknownAttributesAreKept()
    {
        var xml = ConfConsSerializer.Serialize(Load("confCons_v2_6.xml", "mR3m"))
            .Replace("Name=\"Connection1.1\"", "Name=\"Connection1.1\" FutureSetting=\"42\"");
        var reloaded = ConfConsSerializer.Parse(xml, _ => null);
        var again = ConfConsSerializer.Serialize(reloaded);
        Assert.Contains("FutureSetting=\"42\"", again);
    }

    [Fact]
    public void AeadRoundTripAndTamperDetection()
    {
        var crypto = new AeadCryptoProvider();
        var ct = crypto.Encrypt("hello wörld", "pw");
        Assert.Equal("hello wörld", crypto.Decrypt(ct, "pw"));
        Assert.Throws<DecryptionException>(() => crypto.Decrypt(ct, "nope"));
        var bytes = Convert.FromBase64String(ct);
        bytes[^1] ^= 1;
        Assert.Throws<DecryptionException>(() => crypto.Decrypt(Convert.ToBase64String(bytes), "pw"));
    }

    [Theory]
    [InlineData("AES", "CCM")]
    [InlineData("Serpent", "EAX")]
    [InlineData("Twofish", "GCM")]
    public void OtherEnginesAndModesWork(string engine, string mode)
    {
        var crypto = new AeadCryptoProvider(engine, mode, 2000);
        Assert.Equal("abc", crypto.Decrypt(crypto.Encrypt("abc", "k"), "k"));
    }

    [Fact]
    public void LegacyRoundTrip()
    {
        var crypto = new LegacyRijndaelCryptoProvider();
        Assert.Equal("secret", crypto.Decrypt(crypto.Encrypt("secret", "mR3m"), "mR3m"));
    }

    [Fact]
    public void BuildsUrlsAndCommands()
    {
        var n = new ConnectionNode("site");
        n.Set("Protocol", "HTTPS");
        n.Set("Hostname", "intranet.local/app");
        Assert.Equal("https://intranet.local/app", Launcher.BuildUrl(n));
        n.Set("Port", "8443");
        Assert.Equal("https://intranet.local:8443/app", Launcher.BuildUrl(n));

        var s = new ConnectionNode("box");
        s.Set("Protocol", "SSH2");
        s.Set("Hostname", "10.0.0.5");
        s.Set("Username", "root");
        Assert.Equal(new[] { "ssh", "--", "root@10.0.0.5" }, Launcher.BuildTerminalCommand(s));
        s.Set("Port", "2200");
        Assert.Equal(new[] { "ssh", "-p", "2200", "--", "root@10.0.0.5" }, Launcher.BuildTerminalCommand(s));

        var r = new ConnectionNode("rdp");
        r.Set("Hostname", "dc01");
        r.Set("Username", "bob");
        r.Set("Resolution", "Res1920x1080");
        var rdp = Launcher.BuildRdpFile(r);
        Assert.Contains("full address:s:dc01:3389", rdp);
        Assert.Contains("desktopwidth:i:1920", rdp);
        Assert.Contains("username:s:bob", rdp);

        Assert.Equal("ping dc01 -p 3389", Launcher.ExpandVariables("ping %HOSTNAME% -p %port%", r));
    }
}
