using System.Buffers.Binary;
using System.Text;
using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;
using MannyConnect.Core.Serialization;
using MannyConnect.Core.Settings;
using MannyConnect.Core.Ssh;
using Xunit;

namespace MannyConnect.Tests;

public class SshTests : IDisposable
{
    public void Dispose() => Policy.Set(new Policy());

    // ------------------------------------------------------------------ jump hosts

    [Theory]
    [InlineData("bastion", null, "bastion", 22)]
    [InlineData("admin@bastion.example.org", "admin", "bastion.example.org", 22)]
    [InlineData("admin@10.1.20.2:2222", "admin", "10.1.20.2", 2222)]
    [InlineData("ssh://ops@gw:2200", "ops", "gw", 2200)]
    [InlineData("root@[fe80::1]:2222", "root", "fe80::1", 2222)]
    [InlineData("fe80::1", null, "fe80::1", 22)]
    [InlineData("first.last@example.com@gw", "first.last@example.com", "gw", 22)]
    public void ParsesJumpHosts(string text, string? user, string host, int port)
    {
        var j = JumpHost.Parse(text);
        Assert.Equal(user, j.User);
        Assert.Equal(host, j.Host);
        Assert.Equal(port, j.Port);
    }

    [Fact]
    public void ParsesJumpHostChainInOrder()
    {
        var list = JumpHost.ParseList(" a@outer:2222 , inner ");
        Assert.Equal(new[] { "outer", "inner" }, list.Select(j => j.Host));
        Assert.Equal("a@outer:2222,inner", string.Join(",", list));
        Assert.Empty(JumpHost.ParseList("   "));
    }

    [Theory]
    [InlineData("@host")]
    [InlineData("host:0")]
    [InlineData("host:99999")]
    [InlineData("host:ssh")]
    [InlineData("[fe80::1")]
    [InlineData("bad host")]
    [InlineData("host;rm -rf")]
    [InlineData("-oProxyCommand=evil")]
    [InlineData("-oProxyCommand=evil@host")]
    [InlineData("host$(id)")]
    public void RejectsBadJumpHosts(string text) =>
        Assert.Throws<FormatException>(() => JumpHost.Parse(text));

    // ------------------------------------------------------------------ port forwards

    [Fact]
    public void ParsesPortForwards()
    {
        var list = PortForward.ParseList("L8080:intranet:80, -R9000:localhost:3000; D1080 L8443:[fe80::2]:443");
        Assert.Equal(4, list.Count);
        Assert.Equal(new PortForward(ForwardKind.Local, 8080, "intranet", 80), list[0]);
        Assert.Equal(new PortForward(ForwardKind.Remote, 9000, "localhost", 3000), list[1]);
        Assert.Equal(new PortForward(ForwardKind.Dynamic, 1080, null, 0), list[2]);
        Assert.Equal(new PortForward(ForwardKind.Local, 8443, "fe80::2", 443), list[3]);
        Assert.Equal("L8443:[fe80::2]:443", list[3].ToString());
        Assert.Contains("SOCKS", list[2].Describe());
    }

    [Theory]
    [InlineData("X8080:a:80")]
    [InlineData("L8080")]
    [InlineData("L8080:host")]
    [InlineData("L0:host:80")]
    [InlineData("L8080::80")]
    [InlineData("Dabc")]
    [InlineData("L8080:-oProxyCommand=x:80")]
    [InlineData("L8080:a:80 L8080:b:80")]
    public void RejectsBadPortForwards(string text) =>
        Assert.Throws<FormatException>(() => PortForward.ParseList(text));

    [Fact]
    public void LocalAndRemoteMayShareAPortNumber() =>
        Assert.Equal(2, PortForward.ParseList("L8080:a:80 R8080:b:80").Count);

    // ------------------------------------------------------------------ properties, validation, external ssh

    private static ConnectionNode SshNode()
    {
        var n = new ConnectionNode("web-01");
        n.Set("Protocol", "SSH2");
        n.Set("Hostname", "web-01.lab");
        n.Set("Username", "manny");
        n.Set("Port", "22");
        return n;
    }

    [Fact]
    public void SshPropertiesRoundTripThroughConfCons()
    {
        var folder = new ConnectionNode("Lab", true);
        folder.Set("SSHJumpHost", "admin@bastion:2222");
        var n = SshNode();
        n.Set("SSHPortForwards", "L8080:intranet:80 D1080");
        n.Set("SSHPrivateKeyFile", "~/.ssh/lab_ed25519");
        n.Set("SSHUseAgent", "false");
        folder.Add(n);
        n.SetInherited("SSHJumpHost", true);
        var file = new ConnectionFile("Test");
        file.Root.Add(folder);

        var xml = ConfConsSerializer.Serialize(file);
        Assert.Contains("SSHJumpHost=\"admin@bastion:2222\"", xml);
        var back = ConfConsSerializer.Parse(xml, _ => null);
        var n2 = back.Root.Children[0].Children[0];
        Assert.Equal("admin@bastion:2222", n2.Get("SSHJumpHost"));
        Assert.Equal("L8080:intranet:80 D1080", n2.Get("SSHPortForwards"));
        Assert.Equal("~/.ssh/lab_ed25519", n2.Get("SSHPrivateKeyFile"));
        Assert.Equal("false", n2.Get("SSHUseAgent"));
    }

    [Fact]
    public void ValidationReportsBadSshSettings()
    {
        var n = SshNode();
        n.Set("SSHPortForwards", "L8080:intranet");
        var ex = Assert.Throws<LaunchException>(() => ConnectionSafety.Validate(n));
        Assert.Contains("L8080:intranet", ex.Message);

        n.Set("SSHPortForwards", "");
        n.Set("SSHJumpHost", "bad host");
        Assert.Throws<LaunchException>(() => ConnectionSafety.Validate(n));
    }

    [Fact]
    public void ExternalSshGetsKeyJumpAndTunnels()
    {
        var n = SshNode();
        n.Set("SSHPrivateKeyFile", "~/.ssh/lab key");
        n.Set("SSHJumpHost", "admin@bastion:2222, inner");
        n.Set("SSHPortForwards", "L8080:intranet:80 R9000:[::1]:3000 D1080");
        var cmd = Launcher.BuildTerminalCommand(n);
        Assert.Equal(new[]
        {
            "ssh", "-i", "~/.ssh/lab key", "-J", "admin@bastion:2222,inner",
            "-L", "localhost:8080:intranet:80", "-R", "localhost:9000:[::1]:3000", "-D", "localhost:1080",
            "--", "manny@web-01.lab",
        }, cmd);
    }

    [Fact]
    public void PolicyTurnsOffTunnelsForExternalSsh()
    {
        Policy.Set(new Policy { DisablePortForwarding = true });
        var n = SshNode();
        n.Set("SSHPortForwards", "L8080:intranet:80");
        Assert.DoesNotContain("-L", Launcher.BuildTerminalCommand(n));
    }

    [Fact]
    public void ReadsSshPolicies()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, """{ "DisablePortForwarding": true, "DisableFileTransfer": true }""");
        var p = Policy.LoadFromFile(path);
        Assert.True(p.DisablePortForwarding);
        Assert.True(p.DisableFileTransfer);
        Assert.Contains("port forwarding", p.Describe());
        Assert.Contains("SFTP", p.Describe());
    }

    // ------------------------------------------------------------------ SSH agent protocol

    /// <summary>Answers one agent request with a canned reply and records the request.</summary>
    private sealed class FakeAgent : Stream
    {
        private readonly MemoryStream _request = new();
        private readonly MemoryStream _reply;

        public FakeAgent(byte[] replyBody)
        {
            var framed = new byte[4 + replyBody.Length];
            BinaryPrimitives.WriteUInt32BigEndian(framed, (uint)replyBody.Length);
            replyBody.CopyTo(framed, 4);
            _reply = new MemoryStream(framed);
        }

        public byte[] Request => _request.ToArray();
        public override int Read(byte[] buffer, int offset, int count) => _reply.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => _request.Write(buffer, offset, count);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static byte[] Message(byte type, Action<Stream> body)
    {
        var m = new MemoryStream();
        m.WriteByte(type);
        body(m);
        return m.ToArray();
    }

    private static byte[] KeyBlob(string type)
    {
        var m = new MemoryStream();
        SshAgentClient.WriteString(m, Encoding.ASCII.GetBytes(type));
        SshAgentClient.WriteString(m, new byte[32]);
        return m.ToArray();
    }

    [Fact]
    public void AgentListsIdentities()
    {
        var ed = KeyBlob("ssh-ed25519");
        var rsa = KeyBlob("ssh-rsa");
        var fake = new FakeAgent(Message(12, m =>
        {
            SshAgentClient.WriteUInt32(m, 2);
            SshAgentClient.WriteString(m, ed);
            SshAgentClient.WriteString(m, Encoding.UTF8.GetBytes("manny@mac"));
            SshAgentClient.WriteString(m, rsa);
            SshAgentClient.WriteString(m, Encoding.UTF8.GetBytes("old key"));
        }));
        var ids = new SshAgentClient(() => fake).ListIdentities();

        Assert.Equal(new byte[] { 0, 0, 0, 1, 11 }, fake.Request); // length 1, SSH_AGENTC_REQUEST_IDENTITIES
        Assert.Equal(2, ids.Count);
        Assert.Equal("ssh-ed25519", ids[0].Algorithm);
        Assert.Equal("manny@mac", ids[0].Comment);
        Assert.Equal("ssh-rsa", ids[1].Algorithm);
        Assert.StartsWith("SHA256:", ids[0].Fingerprint);
    }

    [Fact]
    public void AgentSignsWithFlags()
    {
        var blob = KeyBlob("ssh-rsa");
        var signature = new byte[] { 1, 2, 3 };
        var fake = new FakeAgent(Message(14, m => SshAgentClient.WriteString(m, signature)));
        var result = new SshAgentClient(() => fake).Sign(blob, new byte[] { 9, 9 }, SshAgentClient.FlagRsaSha512);
        Assert.Equal(signature, result);

        var expected = new MemoryStream();
        var body = Message(13, m =>
        {
            SshAgentClient.WriteString(m, blob);
            SshAgentClient.WriteString(m, new byte[] { 9, 9 });
            SshAgentClient.WriteUInt32(m, 4);
        });
        SshAgentClient.WriteUInt32(expected, (uint)body.Length);
        expected.Write(body);
        Assert.Equal(expected.ToArray(), fake.Request);
    }

    [Fact]
    public void AgentRefusalIsAnError()
    {
        var fake = new FakeAgent(new byte[] { 5 });
        var ex = Assert.Throws<IOException>(() => new SshAgentClient(() => fake).Sign(KeyBlob("ssh-ed25519"), new byte[1], 0));
        Assert.Contains("refused", ex.Message);
    }

    [Fact]
    public void AgentRejectsMalformedAnswers()
    {
        // Claims 1 key but the blob length runs past the end.
        var fake = new FakeAgent(new byte[] { 12, 0, 0, 0, 1, 0, 0, 0, 200, 1, 2 });
        Assert.Throws<IOException>(() => new SshAgentClient(() => fake).ListIdentities());

        // Absurd message length.
        var huge = new MemoryStream(new byte[] { 0x7F, 0xFF, 0xFF, 0xFF });
        Assert.Throws<IOException>(() => new SshAgentClient(() => new DuplexStub(huge)).ListIdentities());
    }

    private sealed class DuplexStub(Stream read) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) { }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
