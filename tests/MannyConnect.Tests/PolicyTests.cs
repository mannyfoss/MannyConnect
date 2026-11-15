using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;
using MannyConnect.Core.Serialization;
using MannyConnect.Core.Settings;
using Xunit;

// Policy.Current is process-wide, so run tests one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace MannyConnect.Tests;

public class PolicyTests : IDisposable
{
    public void Dispose() => Policy.Set(new Policy());

    [Fact]
    public void ReadsPolicyFile()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, """
            // MannyConnect policy
            { "DisabledProtocols": ["Telnet", "RAW", "SSH"], "DisableSavingPasswords": true, "RequireFilePassword": true, }
            """);
        var p = Policy.LoadFromFile(path);
        Assert.True(p.IsActive);
        Assert.False(p.IsProtocolAllowed(ProtocolType.Telnet));
        Assert.False(p.IsProtocolAllowed(ProtocolType.SSH2));
        Assert.True(p.IsProtocolAllowed(ProtocolType.RDP));
        Assert.True(p.DisableSavingPasswords && p.RequireFilePassword && !p.DisableExternalTools);
    }

    [Fact]
    public void BlockedProtocolsCannotConnect()
    {
        Policy.Set(new Policy { DisabledProtocols = new() { ProtocolType.Telnet }, Source = "test" });
        var n = new ConnectionNode("sw");
        n.Set("Protocol", "Telnet");
        n.Set("Hostname", "10.0.0.2");
        var ex = Assert.Throws<LaunchException>(() => new Launcher(new AppSettings()).Connect(n));
        Assert.Contains("policy", ex.Message);
    }

    [Fact]
    public void PasswordsAreNotSavedWhenDisabled()
    {
        var file = new ConnectionFile();
        var n = new ConnectionNode("srv");
        n.Set("Hostname", "srv");
        n.Set("Password", "hunter2");
        file.Root.Add(n);

        Policy.Set(new Policy { DisableSavingPasswords = true, Source = "test" });
        var reloaded = ConfConsSerializer.Parse(ConfConsSerializer.Serialize(file), _ => null);
        Assert.Equal("", reloaded.Root.Children[0].GetOwn("Password"));

        Policy.Set(new Policy());
        reloaded = ConfConsSerializer.Parse(ConfConsSerializer.Serialize(file), _ => null);
        Assert.Equal("hunter2", reloaded.Root.Children[0].GetOwn("Password"));
    }

    [Fact]
    public void ExternalToolsCanBeDisabled()
    {
        Policy.Set(new Policy { DisableExternalTools = true, Source = "test" });
        var launcher = new Launcher(new AppSettings());
        Assert.Throws<LaunchException>(() => launcher.RunTool(new ExternalTool { DisplayName = "x", FileName = "echo" }, null, false));
        Assert.Null(launcher.RunToolByName("x", null, false));
    }
}
