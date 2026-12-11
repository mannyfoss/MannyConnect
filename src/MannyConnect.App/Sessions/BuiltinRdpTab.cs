using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using MannyConnect.App.ViewModels;
using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;

namespace MannyConnect.App.Sessions;

/// <summary>
/// RDP in a tab on macOS and Linux with the built-in client: the bundled <c>mannyconnect-rdp</c> helper (FreeRDP)
/// runs the session in its own process and shares the screen with MannyConnect, which draws it and sends keyboard,
/// mouse and clipboard input back. See <see cref="RdpHelper"/>.
/// </summary>
public sealed class BuiltinRdpTab : SessionTab
{
    private readonly Core.Settings.AppSettings _settings;
    private RdpFrameView? _view;
    private Process? _process;
    private string? _surfaceDir;
    private readonly object _stdinLock = new();
    private readonly List<string> _errors = new();
    private TaskCompletionSource<bool>? _connected;
    private bool _userRejectedCertificate;
    private string? _lastClipboard;
    private readonly bool _verbose = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WLOG_LEVEL"));

    public BuiltinRdpTab(MainViewModel owner, ConnectionNode node, Core.Settings.AppSettings settings) : base(owner, node)
    {
        _settings = settings;
    }

    protected override string ClientName => "FreeRDP, built-in";

    /// <summary>Drawn by MannyConnect, so screenshots are exact and need no screen-recording permission.</summary>
    protected override bool CapturesFromScreen => false;

    /// <summary>
    /// A fixed resolution, "smart size" or "Automatic resize" off scales the remote desktop to the tab; otherwise it
    /// follows the tab's size.
    /// </summary>
    private bool FixedSize => !Launcher.FollowsWindowSize(Node);

    protected override Control CreateContent()
    {
        _view = new RdpFrameView { ScaleToFit = FixedSize };
        _view.Command += Send;
        _view.ResizeRequested += (w, h) =>
        {
            if (!FixedSize && State == TabState.Connected) Send(RdpHelperCommand.Resize(w, h));
        };
        _view.GotFocus += (_, _) => _ = OfferLocalClipboardAsync();
        return new Border { Background = Brushes.Black, Child = _view };
    }

    protected override Control? CreateToolbar()
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 4) };
        var cad = new Button { Content = "Ctrl+Alt+Del", Padding = new Thickness(10, 3), FontSize = 12 };
        cad.Click += (_, _) => _view?.SendCtrlAltDel();
        bar.Children.Add(cad);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var actions = ActionButtons();
        actions.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(bar);
        grid.Children.Add(actions);
        return grid;
    }

    /// <summary>A short summary of the display settings used, for the log.</summary>
    private static string DescribeDisplay(IEnumerable<string> args)
    {
        string? size = null, scale = null;
        var dynamic = false;
        foreach (var a in args)
        {
            if (a.StartsWith("/size:", StringComparison.Ordinal)) size = a[6..];
            else if (a.StartsWith("/scale-desktop:", StringComparison.Ordinal)) scale = a[15..] + " %";
            else if (a is "+dynamic-resolution" or "/dynamic-resolution") dynamic = true;
        }
        return $"desktop {size ?? "default"}{(dynamic ? " (follows the tab size)" : " (scaled to fit)")}, scaling {scale ?? "100 %"}";
    }

    private async Task<string> GetPasswordAsync()
    {
        var password = Node.Password;
        if (string.IsNullOrEmpty(password) && !string.IsNullOrEmpty(Node.Username))
            password = await Owner.AskTextAsync($"Password for {Node.Name}",
                $"Password for {(string.IsNullOrEmpty(Node.Domain) ? "" : Node.Domain + "\\")}{Node.Username} on {Node.Hostname}:", secret: true)
                       // Cancel means don't connect: an empty password would only be refused (and can count
                       // towards locking the account on servers that see the attempt).
                       ?? throw new OperationCanceledException();
        return password;
    }

    protected override async Task ConnectCoreAsync(CancellationToken ct)
    {
        DisconnectCore();
        var view = _view ?? throw new InvalidOperationException();
        var helper = RdpHelper.Find()
                     ?? throw new LaunchException("The built-in RDP client isn't included in this copy of MannyConnect. " +
                                                  "Choose \"External client\" for RDP in Settings → General.");
        if (Node.Get("RedirectPrinters") == "true" || Node.Get("RedirectSmartCards") == "true")
            Owner.AddLog("Info", $"\"{Node.Name}\": the built-in RDP client doesn't redirect printers or smart cards yet.");

        var password = await GetPasswordAsync();

        // Wait (briefly) for the tab to be laid out, so the session starts at the tab's size.
        for (var i = 0; i < 20 && view.Bounds.Width < 1; i++) await Task.Delay(50, ct);
        var (w, h) = view.PixelSize();

        // The connection's resolution, colours and scaling: "Fit to window" starts at the tab's size and follows it;
        // a fixed resolution is used as is and scaled to fit. "Match this screen" scaling uses this display's scale.
        view.ScaleToFit = FixedSize;
        var displayScale = TopLevel.GetTopLevel(view)?.RenderScaling ?? 1;
        var args = Launcher.BuildFreeRdpArgs(Node, v3: true, (w, h), builtin: true, displayScale: displayScale);
        Owner.AddLog("Info", $"\"{Node.Name}\": {DescribeDisplay(args)}.");
        _surfaceDir = RdpHelper.CreateSurfaceDirectory();
        Directory.CreateDirectory(RdpHelper.ConfigDirectory);
        var argsInput = RdpHelper.BuildArgsInput(args, password);
        var psi = RdpHelper.BuildStartInfo(helper, _surfaceDir, RdpHelper.ConfigDirectory);

        _errors.Clear();
        _userRejectedCertificate = false;
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connected = connected;
        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new LaunchException("Could not start the built-in RDP client.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new LaunchException($"Could not start the built-in RDP client: {ex.Message}", ex);
        }
        ChildProcesses.Track(process);
        try
        {
            // The connection settings (with the password) go first, before _process lets any command through.
            lock (_stdinLock)
            {
                process.StandardInput.Write(argsInput);
                process.StandardInput.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        _process = process;
        process.ErrorDataReceived += (_, e) => Collect(e.Data);
        process.BeginErrorReadLine();
        _ = Task.Run(() => ReadMessagesAsync(process));

        using (ct.Register(() => connected.TrySetCanceled()))
            await connected.Task;
    }

    // ------------------------------------------------------------------------------ helper → MannyConnect

    private async Task ReadMessagesAsync(Process process)
    {
        var ended = false;
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (!ReferenceEquals(_process, process)) return;
                switch (RdpHelperMessage.Parse(line))
                {
                    case RdpHelperMessage.Surface s when IsInSurfaceDirectory(s.Path):
                        _view?.SetSurface(s.Path, s.Width, s.Height, s.Stride);
                        break;
                    case RdpHelperMessage.Dirty d:
                        _view?.MarkDirty(d.X, d.Y, d.Width, d.Height);
                        break;
                    case RdpHelperMessage.Connected:
                        _connected?.TrySetResult(true);
                        break;
                    case RdpHelperMessage.Certificate c:
                        Send(RdpHelperCommand.CertificateAnswer(await AskCertificateAsync(c)));
                        break;
                    case RdpHelperMessage.Clipboard c:
                        await SetLocalClipboardAsync(c.Text);
                        break;
                    case RdpHelperMessage.Ended e:
                        ended = true;
                        OnEnded(e);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }

        if (!ended && ReferenceEquals(_process, process))
            OnEnded(new RdpHelperMessage.Ended(uint.MaxValue, 0, "", "The built-in RDP client stopped unexpectedly.", ""));
    }

    /// <summary>Screen buffers are only accepted from this session's private folder.</summary>
    private bool IsInSurfaceDirectory(string path)
    {
        var dir = _surfaceDir;
        if (dir is null) return false;
        var full = Path.GetFullPath(path);
        return string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(dir), StringComparison.Ordinal);
    }

    private void OnEnded(RdpHelperMessage.Ended e)
    {
        ReportErrorsToLog();
        string reason;
        if (_userRejectedCertificate)
            reason = "the server's certificate wasn't trusted.";
        else
        {
            string collected;
            lock (_errors) collected = string.Join("\n", _errors);
            reason = FreeRdpErrors.Describe($"{e.ErrorName}\n{e.ErrorText}\n{collected}")
                     ?? (e.InfoText is { Length: > 0 } ? e.InfoText : e.ErrorText is { Length: > 0 } ? e.ErrorText : "the session ended.");
        }

        var connecting = _connected;
        if (connecting is not null && !connecting.Task.IsCompleted)
        {
            connecting.TrySetException(new LaunchException(reason));
            return;
        }
        SetDisconnected(FreeRdpErrors.IsNormalEnd(e.Error, e.Info) ? "Disconnected." : $"Disconnected: {reason}");
    }

    /// <summary>Returns FreeRDP's answer: 0 = reject, 1 = trust and remember, 2 = this session only.</summary>
    private async Task<int> AskCertificateAsync(RdpHelperMessage.Certificate c)
    {
        if (Node.Get("RDPAuthenticationLevel") == "AuthRequired")
        {
            Owner.AddLog("Error", $"\"{Node.Name}\": the server's certificate isn't trusted, and this connection requires server authentication.");
            _userRejectedCertificate = true;
            return 0;
        }
        var label = string.IsNullOrEmpty(c.Subject) ? "RDP certificate (SHA-256)" : $"{c.Subject}\nRDP certificate (SHA-256)";
        var choice = await Owner.AskRdpCertificateAsync(c.Host, c.Port, label, c.Fingerprint, c.Changed);
        if (choice == 0) _userRejectedCertificate = true;
        return choice switch { 2 => 1, 1 => 2, _ => 0 };
    }

    private void Collect(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (_verbose) Owner.AddLog("Debug", $"FreeRDP ({Node.Name}): {line}");
        if (!line.Contains("[ERROR]")) return;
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

    // ------------------------------------------------------------------------------ MannyConnect → helper

    private void Send(string command)
    {
        var p = _process;
        if (p is null) return;
        try
        {
            lock (_stdinLock)
            {
                p.StandardInput.WriteLine(command);
                p.StandardInput.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
    }

    // ------------------------------------------------------------------------------ clipboard

    private async Task SetLocalClipboardAsync(string text)
    {
        text = text.Replace("\r\n", "\n");
        _lastClipboard = text;
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (TopLevel.GetTopLevel(_view)?.Clipboard is { } clipboard)
                try { await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text); } catch (Exception) { }
        });
    }

    /// <summary>
    /// Offers this computer's clipboard text to the remote session. The local clipboard has no change notification,
    /// so this happens when the session gets the keyboard focus (copy here, then click into the RDP tab).
    /// </summary>
    private async Task OfferLocalClipboardAsync()
    {
        if (State != TabState.Connected || TopLevel.GetTopLevel(_view)?.Clipboard is not { } clipboard) return;
        string? text;
        try { text = await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard); }
        catch (Exception) { return; }
        if (string.IsNullOrEmpty(text)) return;
        text = text.Replace("\r\n", "\n");
        if (text == _lastClipboard) return;
        _lastClipboard = text;
        Send(RdpHelperCommand.Clipboard(text.Replace("\n", "\r\n")));
    }

    // ------------------------------------------------------------------------------ lifetime

    protected override void DisconnectCore()
    {
        var p = _process;
        _process = null;
        _connected?.TrySetCanceled();
        _view?.ClearSurface();
        if (p is not null)
        {
            try
            {
                lock (_stdinLock) p.StandardInput.WriteLine(RdpHelperCommand.Quit);
                p.StandardInput.Close();
            }
            catch (Exception) { }
            _ = Task.Run(async () =>
            {
                // Give FreeRDP a moment to sign out of the channel cleanly, then make sure it's gone.
                try { await p.WaitForExitAsync(new CancellationTokenSource(3000).Token); } catch (Exception) { }
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (Exception) { }
            });
        }
        var dir = _surfaceDir;
        _surfaceDir = null;
        if (dir is not null)
            try { Directory.Delete(dir, recursive: true); } catch (Exception) { }
    }

    public override void OnActivated() =>
        Dispatcher.UIThread.Post(() => _view?.Focus(), DispatcherPriority.Background);
}

/// <summary>
/// Shows the screen buffer the built-in RDP client shares with MannyConnect and turns keyboard and mouse input
/// into helper commands.
/// </summary>
public sealed class RdpFrameView : Control
{
    private readonly object _gate = new();
    private MemoryMappedFile? _file;
    private MemoryMappedViewAccessor? _view;
    private int _width, _height, _stride;
    private WriteableBitmap? _bitmap;
    private PixelRect? _dirty;
    private bool _flushPending;
    private Rect _dest;
    private readonly HashSet<(ushort, bool)> _pressed = new();
    private readonly DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };

    public RdpFrameView()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Arrow);
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            var (w, h) = PixelSize();
            ResizeRequested?.Invoke(w, h);
        };
    }

    /// <summary>Scale the remote desktop to fit (fixed resolution / smart sizing) instead of showing it 1:1.</summary>
    public bool ScaleToFit { get; set; }

    /// <summary>A command line for the helper (keyboard and mouse).</summary>
    public event Action<string>? Command;

    /// <summary>The view's size in device pixels changed and has settled.</summary>
    public event Action<int, int>? ResizeRequested;

    /// <summary>The view's size in device pixels, as a remote desktop size (even width, at least 320×240).</summary>
    public (int W, int H) PixelSize()
    {
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var w = (int)Math.Clamp(Bounds.Width * scale, 320, 8192) & ~1;
        var h = (int)Math.Clamp(Bounds.Height * scale, 240, 8192);
        return (w, h);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty)
        {
            _resizeTimer.Stop();
            _resizeTimer.Start();
            InvalidateVisual();
        }
    }

    // ----------------------------------------------------------------- shared screen buffer

    /// <summary>Maps a new screen buffer file from the helper (any thread), then deletes the file: the mapping stays valid.</summary>
    public void SetSurface(string path, int width, int height, int stride)
    {
        MemoryMappedFile? file = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            var expected = (long)stride * height;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < expected) return;
            file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            view = file.CreateViewAccessor(0, expected, MemoryMappedFileAccess.Read);
        }
        catch (Exception)
        {
            view?.Dispose();
            file?.Dispose();
            return;
        }
        finally
        {
            try { File.Delete(path); } catch (Exception) { }
        }

        MemoryMappedViewAccessor? oldView;
        MemoryMappedFile? oldFile;
        lock (_gate)
        {
            oldView = _view;
            oldFile = _file;
            _file = file;
            _view = view;
            _width = width;
            _height = height;
            _stride = stride;
            _dirty = new PixelRect(0, 0, width, height);
        }
        oldView?.Dispose();
        oldFile?.Dispose();
        ScheduleFlush();
    }

    public void ClearSurface()
    {
        lock (_gate)
        {
            _view?.Dispose();
            _file?.Dispose();
            _view = null;
            _file = null;
            _dirty = null;
        }
    }

    public void MarkDirty(int x, int y, int w, int h)
    {
        lock (_gate)
        {
            var r = new PixelRect(x, y, w, h);
            _dirty = _dirty is { } d ? d.Union(r) : r;
        }
        ScheduleFlush();
    }

    private void ScheduleFlush()
    {
        lock (_gate)
        {
            if (_flushPending) return;
            _flushPending = true;
        }
        Dispatcher.UIThread.Post(Flush, DispatcherPriority.Render);
    }

    /// <summary>Copies the changed part of the shared buffer into the bitmap that's drawn (UI thread).</summary>
    private unsafe void Flush()
    {
        lock (_gate)
        {
            _flushPending = false;
            if (_view is null || _dirty is not { } dirty) return;
            _dirty = null;

            if (_bitmap is null || _bitmap.PixelSize.Width != _width || _bitmap.PixelSize.Height != _height)
            {
                _bitmap?.Dispose();
                _bitmap = new WriteableBitmap(new Avalonia.PixelSize(_width, _height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                dirty = new PixelRect(0, 0, _width, _height);
            }

            var area = dirty.Intersect(new PixelRect(0, 0, _width, _height));
            if (area.Width <= 0 || area.Height <= 0) return;

            byte* source = null;
            var handle = _view.SafeMemoryMappedViewHandle;
            handle.AcquirePointer(ref source);
            try
            {
                source += _view.PointerOffset;
                using var fb = _bitmap.Lock();
                var target = (byte*)fb.Address;
                var bytes = area.Width * 4;
                for (var y = area.Y; y < area.Bottom; y++)
                    Buffer.MemoryCopy(source + (long)y * _stride + area.X * 4, target + (long)y * fb.RowBytes + area.X * 4, bytes, bytes);
            }
            finally
            {
                handle.ReleasePointer();
            }
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bitmap = _bitmap;
        if (bitmap is null) return;
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var w = bitmap.PixelSize.Width / scaling;
        var h = bitmap.PixelSize.Height / scaling;
        var scale = Math.Min(Bounds.Width / w, Bounds.Height / h);
        if (!ScaleToFit) scale = Math.Min(scale, 1);
        if (scale <= 0 || double.IsNaN(scale)) return;
        _dest = new Rect(0, 0, w * scale, h * scale);
        context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height), _dest);
    }

    // ----------------------------------------------------------------- mouse

    private (int X, int Y) Remote(Point p)
    {
        var bitmap = _bitmap;
        if (bitmap is null || _dest.Width <= 0 || _dest.Height <= 0) return (0, 0);
        var x = (p.X - _dest.X) / _dest.Width * bitmap.PixelSize.Width;
        var y = (p.Y - _dest.Y) / _dest.Height * bitmap.PixelSize.Height;
        return ((int)Math.Clamp(x, 0, bitmap.PixelSize.Width - 1), (int)Math.Clamp(y, 0, bitmap.PixelSize.Height - 1));
    }

    /// <summary>Buttons the remote session has been told are down.</summary>
    private readonly HashSet<MouseButton> _buttonsDown = new();

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetCurrentPoint(this);
        var (x, y) = Remote(point.Position);
        Command?.Invoke(RdpHelperCommand.Mouse(RdpHelperCommand.PtrMove, x, y));
        _lastRemote = (x, y);
        // A release can get lost (the button let go outside the window, a system dialog, screen sharing). Then the
        // view would keep the pointer and the rest of the window would stop responding to the mouse: notice that the
        // button is up after all, tell the server, and let go of the pointer.
        if (_buttonsDown.Count > 0)
        {
            foreach (var button in _buttonsDown.ToArray())
                if (!IsPressed(point.Properties, button)) ReleaseButton(button, x, y);
            if (_buttonsDown.Count == 0) e.Pointer.Capture(null);
        }
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        // Another control or the system took the pointer: no release will come, so end any press now.
        foreach (var button in _buttonsDown.ToArray()) ReleaseButton(button, null, null);
    }

    private static bool IsPressed(PointerPointProperties p, MouseButton button) => button switch
    {
        MouseButton.Left => p.IsLeftButtonPressed,
        MouseButton.Right => p.IsRightButtonPressed,
        MouseButton.Middle => p.IsMiddleButtonPressed,
        MouseButton.XButton1 => p.IsXButton1Pressed,
        MouseButton.XButton2 => p.IsXButton2Pressed,
        _ => false,
    };

    private (int X, int Y) _lastRemote;

    private void ReleaseButton(MouseButton button, int? x, int? y)
    {
        if (!_buttonsDown.Remove(button)) return;
        var (rx, ry) = x is { } px && y is { } py ? (px, py) : _lastRemote;
        SendButton(button, down: false, rx, ry);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        e.Pointer.Capture(this);
        SendButton(e.GetCurrentPoint(this), down: true);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        SendButton(e.GetCurrentPoint(this), down: false);
        // Keep the pointer while another button is still held (letting go would end that press too).
        if (_buttonsDown.Count == 0) e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void SendButton(PointerPoint point, bool down)
    {
        var button = point.Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => MouseButton.Left,
            PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => MouseButton.Right,
            PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => MouseButton.Middle,
            PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton1Released => MouseButton.XButton1,
            PointerUpdateKind.XButton2Pressed or PointerUpdateKind.XButton2Released => MouseButton.XButton2,
            _ => MouseButton.None,
        };
        if (button == MouseButton.None) return;
        var (x, y) = Remote(point.Position);
        if (down) _buttonsDown.Add(button);
        else if (!_buttonsDown.Remove(button)) return; // already released (see OnPointerMoved)
        SendButton(button, down, x, y);
    }

    private void SendButton(MouseButton button, bool down, int x, int y)
    {
        _lastRemote = (x, y);
        var d = down ? RdpHelperCommand.PtrDown : (ushort)0;
        var x2 = down ? RdpHelperCommand.PtrXDown : (ushort)0;
        var command = button switch
        {
            MouseButton.Left => RdpHelperCommand.Mouse((ushort)(d | RdpHelperCommand.PtrButton1), x, y),
            MouseButton.Right => RdpHelperCommand.Mouse((ushort)(d | RdpHelperCommand.PtrButton2), x, y),
            MouseButton.Middle => RdpHelperCommand.Mouse((ushort)(d | RdpHelperCommand.PtrButton3), x, y),
            MouseButton.XButton1 => RdpHelperCommand.ExtendedMouse((ushort)(x2 | RdpHelperCommand.PtrXButton1), x, y),
            MouseButton.XButton2 => RdpHelperCommand.ExtendedMouse((ushort)(x2 | RdpHelperCommand.PtrXButton2), x, y),
            _ => null,
        };
        if (command is not null) Command?.Invoke(command);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var (x, y) = Remote(e.GetPosition(this));
        if (Math.Abs(e.Delta.Y) > 0.01) Command?.Invoke(RdpHelperCommand.Wheel((int)Math.Round(e.Delta.Y * 120), horizontal: false, x, y));
        // RDP's horizontal wheel counts towards the left as positive.
        if (Math.Abs(e.Delta.X) > 0.01) Command?.Invoke(RdpHelperCommand.Wheel((int)Math.Round(-e.Delta.X * 120), horizontal: true, x, y));
        e.Handled = true;
    }

    // ----------------------------------------------------------------- keyboard

    /// <summary>MannyConnect's own tab shortcuts keep working inside an RDP tab.</summary>
    private static bool IsAppShortcut(KeyEventArgs e) =>
        (e.Key == Key.Tab && e.KeyModifiers.HasFlag(KeyModifiers.Control)) ||
        (e.Key == Key.F4 && e.KeyModifiers == KeyModifiers.Control);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || IsAppShortcut(e)) return;
        if (RdpScancodes.TryGet(e.PhysicalKey.ToString(), out var code, out var extended))
        {
            Command?.Invoke(RdpHelperCommand.Key(true, code, extended));
            _pressed.Add((code, extended));
        }
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.Handled || IsAppShortcut(e)) return;
        if (RdpScancodes.TryGet(e.PhysicalKey.ToString(), out var code, out var extended))
        {
            Command?.Invoke(RdpHelperCommand.Key(false, code, extended));
            _pressed.Remove((code, extended));
        }
        e.Handled = true;
    }

    /// <summary>Keys are sent as scancodes in KeyDown/KeyUp, so the text they produce must not be handled again.</summary>
    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        e.Handled = true;
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        // Otherwise a key held while switching away (Alt, Ctrl…) stays down in the remote session.
        foreach (var (code, extended) in _pressed) Command?.Invoke(RdpHelperCommand.Key(false, code, extended));
        _pressed.Clear();
    }

    public void SendCtrlAltDel()
    {
        Command?.Invoke(RdpHelperCommand.Key(true, 0x1D, false));
        Command?.Invoke(RdpHelperCommand.Key(true, 0x38, false));
        Command?.Invoke(RdpHelperCommand.Key(true, 0x53, true));
        Command?.Invoke(RdpHelperCommand.Key(false, 0x53, true));
        Command?.Invoke(RdpHelperCommand.Key(false, 0x38, false));
        Command?.Invoke(RdpHelperCommand.Key(false, 0x1D, false));
    }
}
