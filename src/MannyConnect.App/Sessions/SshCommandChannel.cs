using System.Reflection;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace MannyConnect.App.Sessions;

/// <summary>
/// Runs one command on the server with a terminal attached (like <c>ssh -t host command</c>), so an interactive
/// program such as PowerShell gets a real prompt, colours and line editing.
/// </summary>
/// <remarks>
/// SSH.NET only offers a terminal for the login shell, so this opens the session channel through SSH.NET's
/// internal channel API (pinned to the SSH.NET version in the project file). If that API isn't there,
/// <see cref="TryOpen"/> returns null and the caller starts the command from the login shell instead.
/// </remarks>
internal sealed class SshCommandChannel : IDisposable
{
    private static readonly BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private readonly object _channel;
    private readonly Type _channelType;
    private readonly List<(EventInfo Event, Delegate Handler)> _subscriptions = new();
    private MethodInfo? _sendData;
    private int _closed;

    /// <summary>Raised with each block of output (stdout and stderr), on a background thread.</summary>
    public event Action<byte[]>? DataReceived;

    /// <summary>Raised once when the command ends or the channel closes.</summary>
    public event Action? Closed;

    private SshCommandChannel(object channel, Type channelType)
    {
        _channel = channel;
        _channelType = channelType;
    }

    /// <summary>
    /// Opens a channel, asks for a terminal and runs <paramref name="command"/>. Returns null if SSH.NET's internal
    /// API isn't available; throws if the server refuses.
    /// </summary>
    public static SshCommandChannel? TryOpen(SshClient client, string command, string terminal, uint cols, uint rows)
    {
        var asm = typeof(SshClient).Assembly;
        var channelType = asm.GetType("Renci.SshNet.Channels.IChannelSession");
        var channelBase = asm.GetType("Renci.SshNet.Channels.IChannel");
        var session = typeof(BaseClient).GetProperty("Session", Any)?.GetValue(client);
        var create = session?.GetType().GetInterfaces().Select(i => i.GetMethod("CreateChannelSession")).FirstOrDefault(m => m is not null);
        if (channelType is null || channelBase is null || session is null || create is null) return null;

        MethodInfo? Method(string name, params Type[] args) =>
            channelType.GetMethod(name, args) ?? channelBase.GetMethod(name, args);
        var open = Method("Open");
        var pty = Method("SendPseudoTerminalRequest", typeof(string), typeof(uint), typeof(uint), typeof(uint), typeof(uint), typeof(IDictionary<TerminalModes, uint>));
        var exec = Method("SendExecRequest", typeof(string));
        if (open is null || pty is null || exec is null || Method("SendData", typeof(byte[])) is null) return null;

        object channel;
        try { channel = create.Invoke(session, null)!; }
        catch (TargetInvocationException) { return null; }

        var result = new SshCommandChannel(channel, channelType);
        try
        {
            if (!result.Subscribe(channelBase)) { result.Dispose(); return null; }
            Invoke(() => open.Invoke(channel, null));
            if (!(bool)Invoke(() => pty.Invoke(channel, new object[] { terminal, cols, rows, 0u, 0u, new Dictionary<TerminalModes, uint>() }))!)
                throw new SshException("The server refused to open a terminal for the command.");
            if (!(bool)Invoke(() => exec.Invoke(channel, new object[] { command }))!)
                throw new SshException($"The server refused to run \"{command}\".");
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>Unwraps exceptions thrown inside a reflected call.</summary>
    private static object? Invoke(Func<object?> call)
    {
        try { return call(); }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    private bool Subscribe(Type channelBase)
    {
        var data = channelBase.GetEvent("DataReceived");
        var extended = channelBase.GetEvent("ExtendedDataReceived");
        var closed = channelBase.GetEvent("Closed");
        if (data is null || closed is null) return false;
        if (!Add(data, nameof(OnData))) return false;
        if (extended is not null) Add(extended, nameof(OnData));
        return Add(closed, nameof(OnClosed));
    }

    /// <summary>Subscribes a generic handler to an event whose argument type is internal to SSH.NET.</summary>
    private bool Add(EventInfo e, string handlerName)
    {
        var argType = e.EventHandlerType?.GetGenericArguments().FirstOrDefault();
        if (e.EventHandlerType is null || argType is null) return false;
        var method = typeof(SshCommandChannel).GetMethod(handlerName, Any)!.MakeGenericMethod(argType);
        var handler = Delegate.CreateDelegate(e.EventHandlerType, this, method);
        e.AddEventHandler(_channel, handler);
        _subscriptions.Add((e, handler));
        return true;
    }

    private void OnData<T>(object? sender, T args)
    {
        var value = typeof(T).GetProperty("Data")?.GetValue(args);
        var bytes = value switch
        {
            ArraySegment<byte> seg => seg.ToArray(),
            byte[] b => b,
            _ => null,
        };
        if (bytes is { Length: > 0 }) DataReceived?.Invoke(bytes);
    }

    private void OnClosed<T>(object? sender, T args)
    {
        // Not on SSH.NET's receive thread: a handler that disconnects would wait for that thread to finish.
        if (Interlocked.Exchange(ref _closed, 1) == 0) ThreadPool.QueueUserWorkItem(_ => Closed?.Invoke());
    }

    public void Send(ReadOnlySpan<byte> data)
    {
        _sendData ??= _channelType.GetInterfaces().Append(_channelType)
            .Select(i => i.GetMethod("SendData", new[] { typeof(byte[]) })).First(m => m is not null);
        var bytes = data.ToArray();
        Invoke(() => _sendData!.Invoke(_channel, new object[] { bytes }));
    }

    public void Resize(uint cols, uint rows)
    {
        try { _channelType.GetMethod("SendWindowChangeRequest")?.Invoke(_channel, new object[] { cols, rows, 0u, 0u }); }
        catch (Exception) { }
    }

    public void Dispose()
    {
        _closed = 1;
        foreach (var (e, h) in _subscriptions)
        {
            try { e.RemoveEventHandler(_channel, h); } catch (Exception) { }
        }
        _subscriptions.Clear();
        // Closing the channel waits for the server's answer (up to the connection's long timeout) when the server
        // has already closed it, so never do it on the caller's thread: closing the connection ends that wait.
        if (_channel is IDisposable d)
            _ = Task.Run(() => { try { d.Dispose(); } catch (Exception) { } });
    }
}
