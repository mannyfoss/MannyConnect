using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MannyConnect.Core.Security;
using MannyConnect.Core.Ssh;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace MannyConnect.App.Sessions;

/// <summary>What the built-in SSH client needs beyond host, port, user and password.</summary>
public sealed record SshOptions(
    string? KeyFile = null,
    bool UseAgent = true,
    string? JumpHosts = null,
    string? PortForwards = null,
    bool AllowPortForwarding = true,
    string? RemoteCommand = null)
{
    /// <summary>Writes a line to the Log tab: (level, message). Called on any thread.</summary>
    public Action<string, string> Log { get; init; } = (_, _) => { };
}

// ===================================================================================== keys

/// <summary>Finds the keys to offer: the connection's key file, the SSH agent's keys and ~/.ssh/id_*.</summary>
internal static class SshKeys
{
    private static readonly string[] DefaultNames = { "id_ed25519", "id_ecdsa", "id_rsa" };

    /// <summary>
    /// Keys unlocked with a passphrase during this run of MannyConnect, so the passphrase is asked once rather than
    /// for every tab, like adding a key to an agent. Kept in memory only.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (DateTime Written, PrivateKeyFile Key)> Unlocked = new();

    /// <summary>Default keys whose passphrase question the user cancelled; not asked again during this run.</summary>
    private static readonly ConcurrentDictionary<string, bool> Skipped = new();

    public static List<IPrivateKeySource> Load(SshOptions options, ISessionPrompter prompter, CancellationToken ct)
    {
        var keys = new List<IPrivateKeySource>();
        var agentBlobs = new HashSet<string>();

        var explicitPath = ExpandHome(options.KeyFile);
        if (explicitPath is not null)
        {
            if (!File.Exists(explicitPath))
                options.Log("Warning", $"The private key file \"{options.KeyFile}\" doesn't exist; trying other keys.");
            else if (LoadFile(explicitPath, isDefault: false, prompter, options, ct) is { } key)
                keys.Add(key);
        }

        if (options.UseAgent && SshAgentClient.DefaultLocation() is { } location)
        {
            try
            {
                var agent = SshAgentClient.ForLocation(location);
                foreach (var identity in agent.ListIdentities())
                {
                    if (AgentKeySource.Create(agent, identity) is not { } source) continue;
                    keys.Add(source);
                    agentBlobs.Add(Convert.ToBase64String(identity.PublicKeyBlob));
                }
            }
            catch (Exception ex)
            {
                options.Log("Warning", $"Couldn't use the SSH agent ({ex.Message}); trying key files instead.");
            }
        }

        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        foreach (var name in DefaultNames)
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path) || PathsEqual(path, explicitPath)) continue;
            // Already offered through the agent: don't ask for its passphrase.
            if (PublicBlob(path + ".pub") is { } blob && agentBlobs.Contains(blob)) continue;
            if (LoadFile(path, isDefault: true, prompter, options, ct) is { } key) keys.Add(key);
        }
        return keys;
    }

    private static PrivateKeyFile? LoadFile(string path, bool isDefault, ISessionPrompter prompter, SshOptions options, CancellationToken ct)
    {
        DateTime written;
        try { written = File.GetLastWriteTimeUtc(path); }
        catch (Exception) { return null; }
        if (Unlocked.TryGetValue(path, out var cached) && cached.Written == written) return cached.Key;

        try { return new PrivateKeyFile(path); }
        catch (SshPassPhraseNullOrEmptyException) { /* encrypted: ask below */ }
        catch (Exception ex)
        {
            if (!isDefault) options.Log("Warning", $"Couldn't read the private key \"{path}\": {ex.Message}");
            return null;
        }

        if (isDefault && Skipped.ContainsKey(path)) return null;
        var display = ShortPath(path);
        var message = $"Passphrase for the key {display}:";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var passphrase = prompter.AskTextAsync("SSH key passphrase", message, secret: true, ct).GetAwaiter().GetResult();
            if (string.IsNullOrEmpty(passphrase))
            {
                if (isDefault) Skipped[path] = true;
                options.Log("Info", $"Skipped the key {display} (no passphrase given).");
                return null;
            }
            try
            {
                var key = new PrivateKeyFile(path, passphrase);
                Unlocked[path] = (written, key);
                return key;
            }
            catch (Exception)
            {
                message = $"Wrong passphrase. Passphrase for the key {display}:";
            }
        }
        options.Log("Warning", $"Skipped the key {display}: wrong passphrase.");
        return null;
    }

    /// <summary>The base64 key blob from an OpenSSH .pub file ("type base64 comment"), or null.</summary>
    private static string? PublicBlob(string pubPath)
    {
        try
        {
            if (!File.Exists(pubPath)) return null;
            var parts = File.ReadAllText(pubPath).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 ? Convert.ToBase64String(Convert.FromBase64String(parts[1])) : null;
        }
        catch (Exception) { return null; }
    }

    internal static string? ExpandHome(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        path = path.Trim().Trim('"');
        if (path == "~" || path.StartsWith("~/") || path.StartsWith("~\\"))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Length > 2 ? path[2..] : "");
        return Path.GetFullPath(path);
    }

    private static string ShortPath(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path.StartsWith(home, StringComparison.Ordinal) ? "~" + path[home.Length..] : path;
    }

    private static bool PathsEqual(string a, string? b) =>
        b is not null && string.Equals(a, b, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}

/// <summary>A key held by the SSH agent, offered to SSH.NET; signing is done by the agent.</summary>
internal sealed class AgentKeySource : IPrivateKeySource
{
    private AgentKeySource(IReadOnlyCollection<HostAlgorithm> algorithms) => HostKeyAlgorithms = algorithms;

    public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; }

    public static AgentKeySource? Create(SshAgentClient agent, AgentIdentity identity)
    {
        var type = identity.Algorithm;
        if (type.Length == 0) return null;
        HostAlgorithm[] algorithms = type == "ssh-rsa"
            ? new HostAlgorithm[]
            {
                // Same order as SSH.NET uses for RSA key files: SHA-2 first, SHA-1 only for old servers.
                new AgentHostAlgorithm("rsa-sha2-512", agent, identity.PublicKeyBlob, SshAgentClient.FlagRsaSha512),
                new AgentHostAlgorithm("rsa-sha2-256", agent, identity.PublicKeyBlob, SshAgentClient.FlagRsaSha256),
                new AgentHostAlgorithm("ssh-rsa", agent, identity.PublicKeyBlob, 0),
            }
            : new HostAlgorithm[] { new AgentHostAlgorithm(type, agent, identity.PublicKeyBlob, 0) };
        return new AgentKeySource(algorithms);
    }
}

internal sealed class AgentHostAlgorithm : HostAlgorithm
{
    private readonly SshAgentClient _agent;
    private readonly byte[] _blob;
    private readonly uint _flags;

    public AgentHostAlgorithm(string name, SshAgentClient agent, byte[] blob, uint flags) : base(name)
    {
        _agent = agent;
        _blob = blob;
        _flags = flags;
    }

    public override byte[] Data => _blob;

    public override byte[] Sign(byte[] data) => _agent.Sign(_blob, data, _flags);

    // Only used for server host keys, never for a client key.
    public override bool VerifySignature(byte[] data, byte[] signature) => throw new NotSupportedException();
}

// ===================================================================================== one login

/// <summary>Logs in to one SSH server (the target or a jump host), asking for whatever is missing.</summary>
internal sealed class SshHop
{
    private readonly ISessionPrompter _prompter;
    private readonly KnownHosts _knownHosts;
    private string? _approvedKey; // "algorithm fingerprint" the user accepted for this connection

    public SshHop(string host, int port, string user, string password, bool isJump, ISessionPrompter prompter, KnownHosts knownHosts)
    {
        Host = host;
        Port = port;
        User = user;
        Password = password;
        IsJump = isJump;
        _prompter = prompter;
        _knownHosts = knownHosts;
    }

    public string Host { get; }
    public int Port { get; }
    public string User { get; set; }
    public string Password { get; private set; }
    public bool IsJump { get; }

    private string Label => IsJump ? $"{User}@{Host} (jump host)" : $"{User}@{Host}";

    private static T Ask<T>(Func<Task<T>> question) => question().GetAwaiter().GetResult();

    /// <summary>
    /// Connects to <paramref name="connectHost"/>:<paramref name="connectPort"/> (the server itself, or a tunnel
    /// to it through a jump host) and logs in. The host key is checked against this hop's real host and port.
    /// </summary>
    public T Connect<T>(string connectHost, int connectPort, IReadOnlyList<IPrivateKeySource> keys,
        Func<ConnectionInfo, T> create, CancellationToken ct) where T : BaseClient
    {
        var hostKeyQuestions = 0;
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // Closes a password or one-time-code question that is still open when this attempt fails,
            // for example because the server's login grace time ran out while the user was typing.
            using var prompts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var methods = new List<AuthenticationMethod>();
            if (keys.Count > 0) methods.Add(new PrivateKeyAuthenticationMethod(User, keys.ToArray()));
            if (!string.IsNullOrEmpty(Password)) methods.Add(new PasswordAuthenticationMethod(User, Password));

            var kbd = new KeyboardInteractiveAuthenticationMethod(User);
            kbd.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts)
                {
                    if (!prompt.IsEchoed && !string.IsNullOrEmpty(Password))
                    {
                        prompt.Response = Password;
                        continue;
                    }
                    var answer = Ask(() => _prompter.AskTextAsync(Label,
                        string.IsNullOrWhiteSpace(prompt.Request) ? "Response:" : prompt.Request.Trim(), secret: !prompt.IsEchoed,
                        prompts.Token));
                    prompt.Response = answer ?? "";
                    if (!prompt.IsEchoed && answer is not null) Password = answer;
                }
            };
            methods.Add(kbd);

            // SSH.NET applies ConnectionInfo.Timeout to every wait in the handshake, including the
            // wait for keyboard-interactive authentication while the user is typing a password or
            // one-time code, and the key exchange while the host key question is open. Like PuTTY,
            // leave the login grace period to the server (OpenSSH LoginGraceTime defaults to 120 s);
            // only reaching the host is held to a short limit, by the probe below.
            ProbeReachable(connectHost, connectPort, ct);
            var info = new ConnectionInfo(connectHost, connectPort, User, methods.ToArray()) { Timeout = SshBackend.LoginTimeout };
            var client = create(info);
            client.KeepAliveInterval = TimeSpan.FromSeconds(30);
            (string Algorithm, string Fingerprint, bool Changed)? unknownKey = null;
            client.HostKeyReceived += (_, e) =>
            {
                var status = _knownHosts.Check(Host, Port, e.HostKeyName, e.FingerPrintSHA256);
                e.CanTrust = status == HostKeyStatus.Trusted || _approvedKey == $"{e.HostKeyName} {e.FingerPrintSHA256}";
                // Don't ask while this connection is open: the server's login grace time would run out while the
                // user reads the fingerprint, and SSH.NET can't notice the server hanging up until the handler
                // returns. Refuse this connection, ask with none open, then connect again.
                if (!e.CanTrust) unknownKey = (e.HostKeyName, e.FingerPrintSHA256, status == HostKeyStatus.Changed);
            };

            try
            {
                client.Connect();
                return client;
            }
            catch (Exception) when (unknownKey is { } key && hostKeyQuestions++ < 3)
            {
                client.Dispose();
                var decision = Ask(() => _prompter.AskHostKeyAsync(Host, Port, key.Algorithm, key.Fingerprint, key.Changed, ct));
                ct.ThrowIfCancellationRequested();
                if (decision == HostKeyDecision.Reject) throw new SshConnectionException("The host key was not accepted.");
                if (decision == HostKeyDecision.Remember) _knownHosts.Remember(Host, Port, key.Algorithm, key.Fingerprint);
                _approvedKey = $"{key.Algorithm} {key.Fingerprint}";
                attempt--; // not a password attempt
            }
            catch (SshAuthenticationException) when (attempt < 3)
            {
                prompts.Cancel();
                client.Dispose();
                // Wrong or missing password: ask (again).
                var pw = Ask(() => _prompter.AskTextAsync(Label,
                    attempt == 0 && string.IsNullOrEmpty(Password) ? "Password:" : "Access denied. Password:", secret: true, ct));
                if (pw is null) throw new OperationCanceledException();
                Password = pw;
            }
            catch
            {
                prompts.Cancel();
                client.Dispose();
                throw;
            }
        }
    }

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Fails fast when the host can't be reached, since the SSH timeout itself is long.</summary>
    private static void ProbeReachable(string host, int port, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        using var tcp = new TcpClient();
        try { tcp.ConnectAsync(host, port, timeout.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(); }
    }
}

// ===================================================================================== jump hosts and tunnels

/// <summary>
/// An SSH connection to the target, through any jump hosts, with its port forwards. Further connections to the
/// same server (the SFTP browser) reuse the jump hosts and the answers already given.
/// </summary>
internal sealed class SshChain : IDisposable
{
    private readonly List<(SshClient Client, ForwardedPortLocal Tunnel)> _jumps = new();
    private readonly List<ForwardedPort> _forwards = new();
    private readonly SshHop _target;
    private readonly IReadOnlyList<IPrivateKeySource> _keys;
    private readonly SshOptions _options;
    private string _connectHost;
    private int _connectPort;

    public SshClient Client { get; }

    private SshChain(SshHop target, IReadOnlyList<IPrivateKeySource> keys, SshOptions options, string connectHost, int connectPort,
        List<(SshClient, ForwardedPortLocal)> jumps, CancellationToken ct)
    {
        _target = target;
        _keys = keys;
        _options = options;
        _connectHost = connectHost;
        _connectPort = connectPort;
        _jumps = jumps;
        Client = target.Connect(connectHost, connectPort, keys, info => new SshClient(info), ct);
    }

    public string Description => _jumps.Count == 0 ? "SSH" : $"SSH via {_jumps.Count} jump host{(_jumps.Count == 1 ? "" : "s")}";

    /// <summary>Connects and logs in, asking the user for anything missing. Runs on a background thread.</summary>
    public static SshChain Open(SshHop target, SshOptions options, ISessionPrompter prompter, KnownHosts knownHosts, CancellationToken ct)
    {
        var keys = SshKeys.Load(options, prompter, ct);
        var jumpSpecs = JumpHost.ParseList(options.JumpHosts);
        var jumps = new List<(SshClient, ForwardedPortLocal)>();
        try
        {
            string connectHost = target.Host;
            var connectPort = target.Port;
            if (jumpSpecs.Count > 0)
            {
                // Each hop is reached through a tunnel on the previous one, which listens on this computer's
                // loopback address only.
                connectHost = jumpSpecs[0].Host;
                connectPort = jumpSpecs[0].Port;
                for (var i = 0; i < jumpSpecs.Count; i++)
                {
                    var spec = jumpSpecs[i];
                    var hop = new SshHop(spec.Host, spec.Port, spec.User ?? target.User, "", isJump: true, prompter, knownHosts);
                    var client = hop.Connect(connectHost, connectPort, keys, info => new SshClient(info), ct);
                    var (nextHost, nextPort) = i + 1 < jumpSpecs.Count ? (jumpSpecs[i + 1].Host, jumpSpecs[i + 1].Port) : (target.Host, target.Port);
                    var tunnel = new ForwardedPortLocal(IPAddress.Loopback.ToString(), 0, nextHost, (uint)nextPort);
                    jumps.Add((client, tunnel));
                    client.AddForwardedPort(tunnel);
                    tunnel.Start();
                    options.Log("Info", $"Connected to jump host {spec}; continuing to {nextHost}:{nextPort}.");
                    connectHost = IPAddress.Loopback.ToString();
                    connectPort = (int)tunnel.BoundPort;
                }
            }
            return new SshChain(target, keys, options, connectHost, connectPort, jumps, ct);
        }
        catch
        {
            DisposeJumps(jumps);
            throw;
        }
    }

    /// <summary>Opens the connection's port forwards. A forward that can't be opened is logged and skipped.</summary>
    public void StartForwards()
    {
        var specs = PortForward.ParseList(_options.PortForwards);
        if (specs.Count == 0) return;
        if (!_options.AllowPortForwarding)
        {
            _options.Log("Warning", "Port forwarding is turned off by your organisation's policy; the connection's tunnels weren't opened.");
            return;
        }
        foreach (var spec in specs)
        {
            ForwardedPort port = spec.Kind switch
            {
                ForwardKind.Local => new ForwardedPortLocal(IPAddress.Loopback.ToString(), (uint)spec.ListenPort, spec.TargetHost!, (uint)spec.TargetPort),
                // Listens on the server's own loopback address; the target is resolved on this computer.
                ForwardKind.Remote => new ForwardedPortRemote(IPAddress.Loopback, (uint)spec.ListenPort, ResolveLocal(spec.TargetHost!), (uint)spec.TargetPort),
                _ => new ForwardedPortDynamic(IPAddress.Loopback.ToString(), (uint)spec.ListenPort),
            };
            port.Exception += (_, e) => _options.Log("Warning", $"Tunnel {spec}: {e.Exception.Message}");
            try
            {
                Client.AddForwardedPort(port);
                port.Start();
                _forwards.Add(port);
                _options.Log("Info", $"Tunnel open: {spec.Describe()}.");
            }
            catch (Exception ex)
            {
                try { Client.RemoveForwardedPort(port); } catch (Exception) { }
                port.Dispose();
                _options.Log("Error", $"Couldn't open the tunnel {spec}: {ex.Message}");
            }
        }
    }

    private static IPAddress ResolveLocal(string host) =>
        IPAddress.TryParse(host, out var ip) ? ip
        : host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? IPAddress.Loopback
        : Dns.GetHostAddresses(host).First();

    /// <summary>A separate SFTP connection to the same server, through the same jump hosts.</summary>
    public SftpClient OpenSftp(CancellationToken ct)
    {
        var sftp = _target.Connect(_connectHost, _connectPort, _keys, info => new SftpClient(info), ct);
        sftp.OperationTimeout = TimeSpan.FromSeconds(60);
        return sftp;
    }

    private static void DisposeJumps(List<(SshClient Client, ForwardedPortLocal Tunnel)> jumps)
    {
        for (var i = jumps.Count - 1; i >= 0; i--)
        {
            try { jumps[i].Tunnel.Stop(); } catch (Exception) { }
            try { jumps[i].Tunnel.Dispose(); } catch (Exception) { }
            try { jumps[i].Client.Disconnect(); } catch (Exception) { }
            try { jumps[i].Client.Dispose(); } catch (Exception) { }
        }
        jumps.Clear();
    }

    public void Dispose()
    {
        foreach (var f in _forwards)
        {
            try { f.Stop(); } catch (Exception) { }
            try { f.Dispose(); } catch (Exception) { }
        }
        _forwards.Clear();
        try { Client.Disconnect(); } catch (Exception) { }
        try { Client.Dispose(); } catch (Exception) { }
        DisposeJumps(_jumps);
    }
}
