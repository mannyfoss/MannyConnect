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
    private readonly SshHop _target;
    private readonly SshOptions _options;
    private readonly ISessionPrompter _prompter;
    private readonly KnownHosts _knownHosts;
    private SshChain? _chain;
    private ShellStream? _stream;
    private int _closed;

    public SshBackend(string host, int port, string user, string password, ISessionPrompter prompter, KnownHosts knownHosts,
        SshOptions? options = null)
    {
        _target = new SshHop(host, port, user, password, isJump: false, prompter, knownHosts);
        _options = options ?? new SshOptions();
        _prompter = prompter;
        _knownHosts = knownHosts;
    }

    public event Action<byte[]>? DataReceived;
    public event Action<string?>? Closed;

    public string Description => _chain?.Description ?? "SSH";

    /// <summary>The logged-in connection, for the SFTP browser; null until connected.</summary>
    internal SshChain? Chain => _chain;

    public Task ConnectAsync(int cols, int rows, CancellationToken cancellationToken) =>
        Task.Run(() => ConnectCore(cols, rows, cancellationToken), cancellationToken);

    private void ConnectCore(int cols, int rows, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_target.User))
        {
            var user = _prompter.AskTextAsync("User name", $"Log in to {_target.Host} as:", secret: false, ct).GetAwaiter().GetResult()?.Trim();
            if (string.IsNullOrEmpty(user)) throw new OperationCanceledException();
            _target.User = user;
        }

        var chain = SshChain.Open(_target, _options, _prompter, _knownHosts, ct);
        _chain = chain;
        var client = chain.Client;
        client.ErrorOccurred += (_, e) => RaiseClosed(e.Exception.Message);
        uint c = (uint)Math.Max(cols, 20), r = (uint)Math.Max(rows, 5);

        if (!string.IsNullOrWhiteSpace(_options.RemoteCommand))
        {
            // A program such as PowerShell, run with a terminal instead of the login shell.
            var command = SshCommandChannel.TryOpen(client, _options.RemoteCommand, "xterm-256color", c, r);
            if (command is not null)
            {
                _command = command;
                command.DataReceived += data => DataReceived?.Invoke(data);
                command.Closed += () => RaiseClosed(null);
                chain.StartForwards();
                return;
            }
            _options.Log("Info", "Starting the program from the login shell (this SSH library version can't run it directly).");
        }

        var modes = new Dictionary<TerminalModes, uint>();
        _stream = client.CreateShellStream("xterm-256color", c, r, 0, 0, 1 << 16, modes);
        _stream.DataReceived += (_, e) => DataReceived?.Invoke(e.Data);
        _stream.Closed += (_, _) => RaiseClosed(null);
        if (!string.IsNullOrWhiteSpace(_options.RemoteCommand))
        {
            _stream.Write(_options.RemoteCommand + "\r");
            _stream.Flush();
        }
        chain.StartForwards();
    }

    private SshCommandChannel? _command;

    /// <summary>Upper bound on each SSH handshake step, longer than common server login grace times.</summary>
    internal static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(3);

    public void Send(ReadOnlySpan<byte> data)
    {
        if (_command is { } command)
        {
            try { command.Send(data); }
            catch (Exception ex) { RaiseClosed(ex.Message); }
            return;
        }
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
        try
        {
            _command?.Resize((uint)cols, (uint)rows);
            _stream?.ChangeWindowSize((uint)cols, (uint)rows, 0, 0);
        }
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
        _command?.Dispose();
        _chain?.Dispose();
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
