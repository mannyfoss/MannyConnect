using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using MannyConnect.App.ViewModels;
using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;

namespace MannyConnect.App.Sessions;

/// <summary>
/// RDP inside a tab. Windows hosts Microsoft's Remote Desktop ActiveX control (the engine behind mstsc,
/// as in mRemoteNG); Linux embeds FreeRDP into the tab.
/// </summary>
public sealed class RdpTab : SessionTab
{
    private readonly Core.Settings.AppSettings _settings;
    private Control? _content;

    public RdpTab(MainViewModel owner, ConnectionNode node, Core.Settings.AppSettings settings) : base(owner, node)
    {
        _settings = settings;
    }

    /// <summary>True if RDP can be shown in a tab on this platform.</summary>
    public static bool IsSupported(Core.Settings.AppSettings settings)
    {
#if WINDOWS
        return true;
#else
        return OperatingSystem.IsLinux() && X11.IsAvailable && Launcher.FindFreeRdp(settings, embeddable: true) is not null;
#endif
    }

    protected override bool CapturesFromScreen => true;

#if WINDOWS
    private WindowsRdpHost? _win;
    protected override string ClientName => "Microsoft RDP";
#else
    private X11EmbedHost? _x11;
    private Process? _process;
    private readonly List<string> _errors = new();
    private IDisposable? _boundsSub;
    private DispatcherTimer? _resizeTimer;
    protected override string ClientName => "FreeRDP";
#endif

    protected override Control CreateContent()
    {
#if WINDOWS
        _win = new WindowsRdpHost { Log = Owner.AddLog };
        _content = new Border { Background = Brushes.Black, Child = _win };
#else
        _x11 = new X11EmbedHost();
        _content = new Border { Background = Brushes.Black, Child = _x11 };
#endif
        return _content;
    }

    private async Task<string> GetPasswordAsync()
    {
        var password = Node.Password;
        if (string.IsNullOrEmpty(password) && !string.IsNullOrEmpty(Node.Username))
            password = await Owner.AskTextAsync($"Password for {Node.Name}",
                $"Password for {(string.IsNullOrEmpty(Node.Domain) ? "" : Node.Domain + "\\")}{Node.Username} on {Node.Hostname}:", secret: true) ?? "";
        return password;
    }

#if WINDOWS
    // ============================================================================ Windows

    protected override async Task ConnectCoreAsync(CancellationToken ct)
    {
        var host = _win ?? throw new InvalidOperationException();
        var password = await GetPasswordAsync();
        await host.WhenCreated(ct);
        await host.ConnectAsync(Node, password, ct, reason => SetDisconnected(reason));
    }

    protected override void DisconnectCore() => _win?.Disconnect();

    public override void OnActivated() =>
        Dispatcher.UIThread.Post(() => _win?.FocusSession(), DispatcherPriority.Background);

    public override void OnClosed()
    {
        base.OnClosed();
        _win?.DisposeSession();
    }
#else
    // ============================================================================ Linux (FreeRDP)

    protected override async Task ConnectCoreAsync(CancellationToken ct)
    {
        DisconnectCore();
        var host = _x11 ?? throw new InvalidOperationException();
        var exe = Launcher.FindFreeRdp(_settings, embeddable: true)
                  ?? throw new LaunchException("FreeRDP (xfreerdp) was not found. Install it, e.g. sudo apt install freerdp3-x11.");
        var password = await GetPasswordAsync();
        var xid = await host.WhenCreated(ct);
        var (w, h) = host.PixelSize();

        var args = Launcher.BuildFreeRdpArgs(Node, Launcher.IsFreeRdp3(exe), (w, h));
        args.Add($"/parent-window:{xid}");
        _errors.Clear();
        var process = Launcher.StartFreeRdp(exe, args, password);
        _process = process;
        process.ErrorDataReceived += (_, e) => Collect(e.Data);
        process.OutputDataReceived += (_, e) => Collect(e.Data);
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        process.EnableRaisingEvents = true;

        // Connected once FreeRDP has created its window inside ours.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!X11.HasChildren(xid))
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                ReportErrorsToLog();
                throw new LaunchException(DescribeFailure(process.ExitCode));
            }
            if (DateTime.UtcNow > deadline) throw new TimeoutException();
            await Task.Delay(150, ct);
        }

        process.Exited += (_, _) =>
        {
            if (!ReferenceEquals(_process, process)) return;
            var code = SafeExitCode(process);
            SetDisconnected(code is 0 or 1 or 2 or 11 or 12 ? "Disconnected." : $"Disconnected: {DescribeFailure(code)}");
        };
        if (process.HasExited) throw new LaunchException(DescribeFailure(process.ExitCode));
        ReportErrorsToLog();

        // Keep the remote desktop the size of the tab.
        _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer!.Stop();
            var (pw, ph) = host.PixelSize();
            X11.ResizeChildren(xid, pw, ph);
        };
        _boundsSub = host.GetObservable(Visual.BoundsProperty).Subscribe(new Observer(() =>
        {
            _resizeTimer.Stop();
            _resizeTimer.Start();
        }));
        X11.ResizeChildren(xid, w, h);
    }

    private sealed class Observer(Action onNext) : IObserver<Rect>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(Rect value) => onNext();
    }

    private static int SafeExitCode(Process p)
    {
        try { return p.ExitCode; } catch (Exception) { return -1; }
    }

    private void Collect(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.Contains("[ERROR]")) return;
        lock (_errors)
        {
            _errors.Add(line);
            if (_errors.Count > 20) _errors.RemoveAt(0);
        }
    }

    private void ReportErrorsToLog()
    {
        string[] lines;
        lock (_errors) lines = _errors.ToArray();
        foreach (var l in lines.Where(l => !l.Contains("Kerberos")).TakeLast(4))
            Owner.AddLog("Warning", $"FreeRDP ({Node.Name}): {l[(l.IndexOf("]: ", StringComparison.Ordinal) is var i and >= 0 ? i + 3 : 0)..]}");
    }

    private string DescribeFailure(int exitCode)
    {
        string? last;
        lock (_errors) last = _errors.LastOrDefault(l => !l.Contains("WTSVirtualChannel") && !l.Contains("rdpdr"));
        var text = string.Join("\n", _errors).ToLowerInvariant();
        if (text.Contains("logon_failure") || text.Contains("authentication_failed") || text.Contains("authentication failure"))
            return "the user name or password was rejected.";
        if (text.Contains("connection refused") || text.Contains("errconnect_connect_failed") || text.Contains("no route to host"))
            return "nothing answered on that address and port.";
        if (text.Contains("connect_transport_failed") || text.Contains("bio_read"))
            return "the server closed the connection. This can mean the user name or password was rejected, or the server " +
                   "only accepts other security settings (try toggling \"Use CredSSP (NLA)\").";
        if (text.Contains("dns") || text.Contains("name or service not known"))
            return "host name not found.";
        if (text.Contains("security negotiation") || text.Contains("nego"))
            return "security negotiation failed (try turning \"Use CredSSP (NLA)\" on or off).";
        if (last is not null)
        {
            var i = last.IndexOf("]: ", StringComparison.Ordinal);
            return $"{(i >= 0 ? last[(i + 3)..] : last)} (FreeRDP exit code {exitCode})";
        }
        return $"FreeRDP stopped (exit code {exitCode}).";
    }

    protected override void DisconnectCore()
    {
        _boundsSub?.Dispose();
        _boundsSub = null;
        _resizeTimer?.Stop();
        var p = _process;
        _process = null;
        if (p is null) return;
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch (Exception) { }
    }

    public override void OnActivated()
    {
        if (_x11?.Xid is { } xid && xid != 0)
            Dispatcher.UIThread.Post(() => X11.FocusFirstChild(xid), DispatcherPriority.Background);
    }
#endif
}

#if !WINDOWS
/// <summary>An X11 child window that another process (FreeRDP) can draw into.</summary>
public sealed class X11EmbedHost : NativeControlHost
{
    private readonly TaskCompletionSource<nint> _created = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public nint Xid { get; private set; }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var handle = base.CreateNativeControlCore(parent);
        Xid = handle.Handle;
        _created.TrySetResult(Xid);
        return handle;
    }

    public async Task<nint> WhenCreated(CancellationToken ct)
    {
        using (ct.Register(() => _created.TrySetCanceled()))
            return await _created.Task;
    }

    public (int W, int H) PixelSize()
    {
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        return ((int)Math.Max(320, Bounds.Width * scale), (int)Math.Max(240, Bounds.Height * scale));
    }
}

/// <summary>The few Xlib calls needed to size and focus FreeRDP's embedded window.</summary>
public static class X11
{
    private const string Lib = "libX11.so.6";
    private static readonly object Lock = new();
    private static nint _display;

    [DllImport(Lib)] private static extern nint XOpenDisplay(nint name);
    [DllImport(Lib)] private static extern int XQueryTree(nint display, nint w, out nint root, out nint parent, out nint children, out uint count);
    [DllImport(Lib)] private static extern int XMoveResizeWindow(nint display, nint w, int x, int y, uint width, uint height);
    [DllImport(Lib)] private static extern int XSetInputFocus(nint display, nint w, int revertTo, nint time);
    [DllImport(Lib)] private static extern int XFree(nint data);
    [DllImport(Lib)] private static extern int XFlush(nint display);
    [DllImport(Lib)] private static extern int XSync(nint display, bool discard);
    [DllImport(Lib)] private static extern int XGetInputFocus(nint display, out nint focus, out int revertTo);
    [DllImport(Lib)] private static extern nint XDefaultRootWindow(nint display);
    [DllImport(Lib)] private static extern nint XGetImage(nint display, nint drawable, int x, int y, uint width, uint height, nuint planeMask, int format);
    [DllImport(Lib)] private static extern int XDestroyImage(nint image);

    /// <summary>
    /// Copies a screen area (device pixels) as 32-bit BGRA rows. Used for screenshots of tabs showing another
    /// program's window (embedded FreeRDP, the web engine), which Avalonia can't render itself.
    /// </summary>
    public static byte[]? CaptureScreen(int x, int y, int width, int height, out int stride)
    {
        stride = 0;
        lock (Lock)
        {
            var d = Display;
            if (d == 0) return null;
            var image = XGetImage(d, XDefaultRootWindow(d), x, y, (uint)width, (uint)height, nuint.MaxValue, 2 /* ZPixmap */);
            if (image == 0) return null;
            try
            {
                // struct XImage (64-bit): width, height, xoffset, format (4 ints), char *data, byte_order, bitmap_unit,
                // bitmap_bit_order, bitmap_pad, depth, bytes_per_line, bits_per_pixel, ...
                var data = Marshal.ReadIntPtr(image, 16);
                var bytesPerLine = Marshal.ReadInt32(image, 44);
                var bitsPerPixel = Marshal.ReadInt32(image, 48);
                if (bitsPerPixel != 32 || data == 0) return null;
                var bytes = new byte[bytesPerLine * height];
                Marshal.Copy(data, bytes, 0, bytes.Length);
                stride = bytesPerLine;
                return bytes;
            }
            finally
            {
                XDestroyImage(image);
            }
        }
    }

    public static bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsLinux()) return false;
            try { return Display != 0; }
            catch (Exception) { return false; }
        }
    }

    private static nint Display
    {
        get
        {
            lock (Lock)
            {
                if (_display == 0 && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
                    _display = XOpenDisplay(0);
                return _display;
            }
        }
    }

    private static nint[] Children(nint window)
    {
        var d = Display;
        if (d == 0) return Array.Empty<nint>();
        lock (Lock)
        {
            XSync(d, false);
            if (XQueryTree(d, window, out _, out _, out var list, out var count) == 0 || list == 0) return Array.Empty<nint>();
            var result = new nint[count];
            Marshal.Copy(list, result, 0, (int)count);
            XFree(list);
            return result;
        }
    }

    public static bool HasChildren(nint window) => Children(window).Length > 0;

    public static void ResizeChildren(nint window, int width, int height)
    {
        var d = Display;
        if (d == 0) return;
        foreach (var child in Children(window))
            lock (Lock) XMoveResizeWindow(d, child, 0, 0, (uint)width, (uint)height);
        lock (Lock) XFlush(d);
    }

    /// <summary>
    /// Gives the keyboard back to MannyConnect's own window. X11 leaves focus on the embedded FreeRDP
    /// window after it has been clicked, so clicks elsewhere in the app must reclaim it.
    /// </summary>
    public static void ReclaimFocus(nint topLevel)
    {
        var d = _display; // only if we've embedded something already
        if (d == 0 || topLevel == 0) return;
        lock (Lock)
        {
            XGetInputFocus(d, out var focus, out _);
            if (focus == topLevel) return;
            XSetInputFocus(d, topLevel, 1 /* RevertToPointerRoot */, 0);
            XFlush(d);
        }
    }

    public static void FocusFirstChild(nint window)
    {
        var d = Display;
        var child = Children(window).FirstOrDefault();
        if (d == 0 || child == 0) return;
        lock (Lock)
        {
            XSetInputFocus(d, child, 1 /* RevertToPointerRoot */, 0);
            XFlush(d);
        }
    }
}
#endif
