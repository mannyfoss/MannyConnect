using System.Net.Sockets;
using System.Text;
using MannyConnect.Core.Security;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace MannyConnect.App.Sessions;

public enum HostKeyDecision { Reject, Once, Remember }

/// <summary>Questions a connection may need to ask the user. Implementations must be thread-safe.</summary>
public interface ISessionPrompter
{
    /// <summary>
    /// Returns null if the user cancels. Cancelling <paramref name="cancellationToken"/> closes the question
    /// (for example when the server hangs up) and also returns null.
    /// </summary>
    Task<string?> AskTextAsync(string title, string message, bool secret, CancellationToken cancellationToken = default);

    /// <summary>Cancelling <paramref name="cancellationToken"/> closes the question and returns Reject.</summary>
    Task<HostKeyDecision> AskHostKeyAsync(string host, int port, string algorithm, string fingerprint, bool changed,
        CancellationToken cancellationToken = default);
}

/// <summary>A byte stream to a remote shell (SSH, Telnet or raw TCP).</summary>
public interface ITerminalBackend : IDisposable
{
    /// <summary>Raised on a background thread with data from the server.</summary>
    event Action<byte[]>? DataReceived;

    /// <summary>Raised once when the connection ends; the argument is an error message or null.</summary>
    event Action<string?>? Closed;

    string Description { get; }
    Task ConnectAsync(int cols, int rows, CancellationToken cancellationToken);
    void Send(ReadOnlySpan<byte> data);
    void Resize(int cols, int rows);
}

// ===================================================================================== SSH

public sealed class SshBackend : ITerminalBackend
{
    private readonly string _host;
    private readonly int _port;
    private string _user;
    private string _password;
    private readonly ISessionPrompter _prompter;
    private readonly KnownHosts _knownHosts;
    private SshClient? _client;
    private ShellStream? _stream;
    private int _closed;

    public SshBackend(string host, int port, string user, string password, ISessionPrompter prompter, KnownHosts knownHosts)
    {
        _host = host;
        _port = port;
        _user = user;
        _password = password;
        _prompter = prompter;
        _knownHosts = knownHosts;
    }

    public event Action<byte[]>? DataReceived;
    public event Action<string?>? Closed;

    public string Description => "SSH";

    public Task ConnectAsync(int cols, int rows, CancellationToken cancellationToken) =>
        Task.Run(() => ConnectCore(cols, rows, cancellationToken), cancellationToken);

    private static T Ask<T>(Func<Task<T>> question) => question().GetAwaiter().GetResult();

    private void ConnectCore(int cols, int rows, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_user))
        {
            _user = Ask(() => _prompter.AskTextAsync("User name", $"Log in to {_host} as:", secret: false, ct))?.Trim()
                    ?? throw new OperationCanceledException();
            if (_user.Length == 0) throw new OperationCanceledException();
        }

        var keys = LoadDefaultKeys();
        string? approvedKey = null; // "algorithm fingerprint" the user accepted for this connection
        var hostKeyQuestions = 0;
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // Closes a password or one-time-code question that is still open when this attempt fails,
            // for example because the server's login grace time ran out while the user was typing.
            using var prompts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var methods = new List<AuthenticationMethod>();
            if (keys.Count > 0) methods.Add(new PrivateKeyAuthenticationMethod(_user, keys.ToArray()));
            if (!string.IsNullOrEmpty(_password)) methods.Add(new PasswordAuthenticationMethod(_user, _password));

            var kbd = new KeyboardInteractiveAuthenticationMethod(_user);
            kbd.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts)
                {
                    if (!prompt.IsEchoed && !string.IsNullOrEmpty(_password))
                    {
                        prompt.Response = _password;
                        continue;
                    }
                    var answer = Ask(() => _prompter.AskTextAsync($"{_user}@{_host}",
                        string.IsNullOrWhiteSpace(prompt.Request) ? "Response:" : prompt.Request.Trim(), secret: !prompt.IsEchoed,
                        prompts.Token));
                    prompt.Response = answer ?? "";
                    if (!prompt.IsEchoed && answer is not null) _password = answer;
                }
            };
            methods.Add(kbd);

            // SSH.NET applies ConnectionInfo.Timeout to every wait in the handshake, including the
            // wait for keyboard-interactive authentication while the user is typing a password or
            // one-time code, and the key exchange while the host key question is open. Like PuTTY,
            // leave the login grace period to the server (OpenSSH LoginGraceTime defaults to 120 s);
            // only reaching the host is held to a short limit, by the probe below.
            ProbeReachable(ct);
            var info = new ConnectionInfo(_host, _port, _user, methods.ToArray()) { Timeout = LoginTimeout };
            var client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
            (string Algorithm, string Fingerprint, bool Changed)? unknownKey = null;
            client.HostKeyReceived += (_, e) =>
            {
                var status = _knownHosts.Check(_host, _port, e.HostKeyName, e.FingerPrintSHA256);
                e.CanTrust = status == HostKeyStatus.Trusted || approvedKey == $"{e.HostKeyName} {e.FingerPrintSHA256}";
                // Don't ask while this connection is open: the server's login grace time would run out while the
                // user reads the fingerprint, and SSH.NET can't notice the server hanging up until the handler
                // returns. Refuse this connection, ask with none open, then connect again.
                if (!e.CanTrust) unknownKey = (e.HostKeyName, e.FingerPrintSHA256, status == HostKeyStatus.Changed);
            };

            try
            {
                client.Connect();
                _client = client;
                break;
            }
            catch (Exception) when (unknownKey is { } key && hostKeyQuestions++ < 3)
            {
                client.Dispose();
                var decision = Ask(() => _prompter.AskHostKeyAsync(_host, _port, key.Algorithm, key.Fingerprint, key.Changed, ct));
                ct.ThrowIfCancellationRequested();
                if (decision == HostKeyDecision.Reject) throw new SshConnectionException("The host key was not accepted.");
                if (decision == HostKeyDecision.Remember) _knownHosts.Remember(_host, _port, key.Algorithm, key.Fingerprint);
                approvedKey = $"{key.Algorithm} {key.Fingerprint}";
                attempt--; // not a password attempt
            }
            catch (SshAuthenticationException) when (attempt < 3)
            {
                prompts.Cancel();
                client.Dispose();
                // Wrong or missing password: ask (again).
                var pw = Ask(() => _prompter.AskTextAsync($"{_user}@{_host}",
                    attempt == 0 && string.IsNullOrEmpty(_password) ? "Password:" : "Access denied. Password:", secret: true, ct));
                if (pw is null) throw new OperationCanceledException();
                _password = pw;
            }
            catch
            {
                prompts.Cancel();
                client.Dispose();
                throw;
            }
        }

        _client.ErrorOccurred += (_, e) => RaiseClosed(e.Exception.Message);
        var modes = new Dictionary<TerminalModes, uint>();
        _stream = _client.CreateShellStream("xterm-256color", (uint)Math.Max(cols, 20), (uint)Math.Max(rows, 5), 0, 0, 1 << 16, modes);
        _stream.DataReceived += (_, e) => DataReceived?.Invoke(e.Data);
        _stream.Closed += (_, _) => RaiseClosed(null);
    }

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Upper bound on each SSH handshake step, longer than common server login grace times.</summary>
    internal static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(3);

    /// <summary>Fails fast when the host can't be reached, since the SSH timeout itself is long.</summary>
    private void ProbeReachable(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        using var tcp = new TcpClient();
        try { tcp.ConnectAsync(_host, _port, timeout.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(); }
    }

    /// <summary>Unencrypted keys from ~/.ssh, like the OpenSSH client uses by default.</summary>
    private static List<IPrivateKeySource> LoadDefaultKeys()
    {
        var keys = new List<IPrivateKeySource>();
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        foreach (var name in new[] { "id_ed25519", "id_ecdsa", "id_rsa" })
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) continue;
            try { keys.Add(new PrivateKeyFile(path)); }
            catch (Exception) { /* passphrase-protected or unsupported: skip */ }
        }
        return keys;
    }

    public void Send(ReadOnlySpan<byte> data)
    {
        var s = _stream;
        if (s is null) return;
        try
        {
            s.Write(data);
            s.Flush();
        }
        catch (Exception ex)
        {
            RaiseClosed(ex.Message);
        }
    }

    public void Resize(int cols, int rows)
    {
        try { _stream?.ChangeWindowSize((uint)cols, (uint)rows, 0, 0); }
        catch (Exception) { }
    }

    private void RaiseClosed(string? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) Closed?.Invoke(error);
    }

    public void Dispose()
    {
        _closed = 1;
        try { _stream?.Dispose(); } catch (Exception) { }
        try { _client?.Disconnect(); } catch (Exception) { }
        try { _client?.Dispose(); } catch (Exception) { }
    }
}

// ===================================================================================== Telnet / raw TCP

/// <summary>Telnet (RFC 854) with terminal type and window size negotiation, or a plain TCP stream.</summary>
public sealed class TelnetBackend : ITerminalBackend
{
    private const byte IAC = 255, DONT = 254, DO = 253, WONT = 252, WILL = 251, SB = 250, SE = 240;
    private const byte OptEcho = 1, OptSga = 3, OptTtype = 24, OptNaws = 31, OptBinary = 0;

    private readonly string _host;
    private readonly int _port;
    private readonly bool _raw;
    private TcpClient? _tcp;
    private NetworkStream? _net;
    private readonly object _writeLock = new();
    private int _cols = 80, _rows = 24;
    private bool _nawsAgreed;
    private int _closed;
    private CancellationTokenSource? _cts;

    public TelnetBackend(string host, int port, bool raw)
    {
        _host = host;
        _port = port;
        _raw = raw;
    }

    public event Action<byte[]>? DataReceived;
    public event Action<string?>? Closed;

    public string Description => _raw ? "Raw TCP" : "Telnet";

    public async Task ConnectAsync(int cols, int rows, CancellationToken cancellationToken)
    {
        _cols = cols;
        _rows = rows;
        _tcp = new TcpClient { NoDelay = true };
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await _tcp.ConnectAsync(_host, _port, timeout.Token);
        }
        _net = _tcp.GetStream();
        _cts = new CancellationTokenSource();
        if (!_raw)
        {
            // Offer what we support up front; servers that don't care just ignore it.
            Write(new byte[] { IAC, WILL, OptTtype, IAC, WILL, OptNaws, IAC, DO, OptSga, IAC, DO, OptEcho });
        }
        _ = Task.Run(() => ReadLoop(_cts.Token));
    }

    private async Task ReadLoop(CancellationToken ct)
    {
        var buffer = new byte[16384];
        var parser = new List<byte>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var n = await _net!.ReadAsync(buffer, ct);
                if (n <= 0) break;
                if (_raw)
                {
                    DataReceived?.Invoke(buffer.AsSpan(0, n).ToArray());
                    continue;
                }
                var data = ProcessTelnet(buffer.AsSpan(0, n));
                if (data.Length > 0) DataReceived?.Invoke(data);
            }
            RaiseClosed(null);
        }
        catch (OperationCanceledException) { RaiseClosed(null); }
        catch (Exception ex) { RaiseClosed(ex.Message); }
    }

    // Telnet parser state
    private int _state; // 0 data, 1 IAC, 2 option verb, 3 subnegotiation, 4 SB IAC
    private byte _verb;
    private readonly List<byte> _sb = new();

    private byte[] ProcessTelnet(ReadOnlySpan<byte> input)
    {
        var output = new List<byte>(input.Length);
        foreach (var b in input)
        {
            switch (_state)
            {
                case 0:
                    if (b == IAC) _state = 1;
                    else output.Add(b);
                    break;
                case 1:
                    if (b == IAC) { output.Add(IAC); _state = 0; }
                    else if (b is DO or DONT or WILL or WONT) { _verb = b; _state = 2; }
                    else if (b == SB) { _sb.Clear(); _state = 3; }
                    else _state = 0; // NOP, GA, etc.
                    break;
                case 2:
                    HandleOption(_verb, b);
                    _state = 0;
                    break;
                case 3:
                    if (b == IAC) _state = 4;
                    else _sb.Add(b);
                    break;
                case 4:
                    if (b == SE) { HandleSubnegotiation(); _state = 0; }
                    else { _sb.Add(b); _state = 3; }
                    break;
            }
        }
        return output.ToArray();
    }

    private void HandleOption(byte verb, byte option)
    {
        switch (verb)
        {
            case DO when option == OptNaws:
                _nawsAgreed = true;
                SendWindowSize();
                break;
            case DO when option is OptTtype or OptSga or OptBinary:
                Write(new[] { IAC, WILL, option });
                break;
            case DO:
                Write(new[] { IAC, WONT, option });
                break;
            case WILL when option is OptEcho or OptSga or OptBinary:
                Write(new[] { IAC, DO, option });
                break;
            case WILL:
                Write(new[] { IAC, DONT, option });
                break;
        }
    }

    private void HandleSubnegotiation()
    {
        // TTYPE SEND → TTYPE IS "XTERM-256COLOR"
        if (_sb.Count >= 2 && _sb[0] == OptTtype && _sb[1] == 1)
        {
            var reply = new List<byte> { IAC, SB, OptTtype, 0 };
            reply.AddRange(Encoding.ASCII.GetBytes("XTERM-256COLOR"));
            reply.AddRange(new[] { IAC, SE });
            Write(reply.ToArray());
        }
    }

    private void SendWindowSize()
    {
        if (_raw || !_nawsAgreed) return;
        var msg = new List<byte> { IAC, SB, OptNaws };
        foreach (var v in new[] { _cols, _rows })
        {
            var hi = (byte)(v >> 8);
            var lo = (byte)(v & 0xFF);
            msg.Add(hi);
            if (hi == IAC) msg.Add(IAC);
            msg.Add(lo);
            if (lo == IAC) msg.Add(IAC);
        }
        msg.AddRange(new[] { IAC, SE });
        Write(msg.ToArray());
    }

    public void Send(ReadOnlySpan<byte> data)
    {
        if (_raw)
        {
            Write(data.ToArray());
            return;
        }
        var escaped = new List<byte>(data.Length + 4);
        for (var i = 0; i < data.Length; i++)
        {
            var b = data[i];
            escaped.Add(b);
            if (b == IAC) escaped.Add(IAC);
            else if (b == (byte)'\r' && (i + 1 >= data.Length || data[i + 1] != (byte)'\n')) escaped.Add(0); // CR NUL
        }
        Write(escaped.ToArray());
    }

    public void Resize(int cols, int rows)
    {
        _cols = cols;
        _rows = rows;
        SendWindowSize();
    }

    private void Write(byte[] data)
    {
        try
        {
            lock (_writeLock) _net?.Write(data, 0, data.Length);
        }
        catch (Exception ex)
        {
            RaiseClosed(ex.Message);
        }
    }

    private void RaiseClosed(string? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) Closed?.Invoke(error);
    }

    public void Dispose()
    {
        _closed = 1;
        try { _cts?.Cancel(); } catch (Exception) { }
        try { _tcp?.Dispose(); } catch (Exception) { }
    }
}
