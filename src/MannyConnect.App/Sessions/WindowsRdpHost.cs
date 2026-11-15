#if WINDOWS
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using MannyConnect.Core.Model;
using RoyalApps.Community.Rdp.WinForms;
using RoyalApps.Community.Rdp.WinForms.Configuration;
using RoyalApps.Community.Rdp.WinForms.Configuration.Connection;
using RoyalApps.Community.Rdp.WinForms.Configuration.Display;
using RoyalApps.Community.Rdp.WinForms.Configuration.Performance;
using WinForms = System.Windows.Forms;

namespace MannyConnect.App.Sessions;

/// <summary>
/// Hosts Microsoft's Remote Desktop ActiveX control (via RoyalApps.Community.Rdp.WinForms) inside Avalonia.
/// The WinForms control is created once and re-parented into Avalonia's native child window.
/// </summary>
public sealed class WindowsRdpHost : NativeControlHost
{
    private readonly TaskCompletionSource _created = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RdpControl? _rdp;
    private TaskCompletionSource? _connecting;
    private Action<string>? _onDisconnected;
    private bool _connected;

    /// <summary>Where to write diagnostics (the Log tab).</summary>
    public Action<string, string>? Log { get; set; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr child, IntPtr newParent);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private RdpControl Rdp
    {
        get
        {
            if (_rdp is not null) return _rdp;
            _rdp = new RdpControl { Dock = WinForms.DockStyle.Fill };
            _rdp.Logger = new LogForwarder(this);
            _rdp.OnConnected += (_, _) =>
            {
                _connected = true;
                _connecting?.TrySetResult();
                // Make sure the remote screen matches the tab, whatever size it started at.
                Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = FitSessionToTabAsync(), Avalonia.Threading.DispatcherPriority.Background);
            };
            _rdp.OnDisconnected += (_, e) =>
            {
                var reason = string.IsNullOrWhiteSpace(e.Description) ? $"Disconnected (code {e.DisconnectCode})." : e.Description;
                if (!_connected)
                {
                    _connecting?.TrySetException(new InvalidOperationException(reason));
                    return;
                }
                _connected = false;
                // Codes 1–3 are normal ends of a session (local/remote disconnect or logoff).
                _onDisconnected?.Invoke(e.DisconnectCode is 1 or 2 or 3 ? "Disconnected." : $"Disconnected: {reason}");
            };
            return _rdp;
        }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var rdp = Rdp;
        var handle = rdp.Handle; // creates the window
        SetParent(handle, parent.Handle);
        _created.TrySetResult();
        return new PlatformHandle(handle, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        // Keep the session alive if Avalonia temporarily tears down the host window.
        if (_rdp is not null && !_rdp.IsDisposed)
        {
            ShowWindow(_rdp.Handle, 0 /* SW_HIDE */);
            SetParent(_rdp.Handle, IntPtr.Zero);
        }
    }

    public async Task WhenCreated(CancellationToken ct)
    {
        using (ct.Register(() => _created.TrySetCanceled()))
            await _created.Task;
    }

    /// <summary>
    /// The host's size in device pixels, rounded down to even numbers: Windows rejects some odd sizes when
    /// resizing a session (which made maximising the window fail while dragging it worked).
    /// </summary>
    private (int W, int H) PixelSize()
    {
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var w = (int)Math.Floor(Bounds.Width * scale);
        var h = (int)Math.Floor(Bounds.Height * scale);
        return (w - w % 2, h - h % 2);
    }

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Keep the WinForms control the same size as the tab (it isn't in a WinForms layout, so Dock does nothing).
        if (change.Property == BoundsProperty && _rdp is { IsDisposed: false } rdp)
        {
            var (w, h) = PixelSize();
            if (w > 0 && h > 0 && (rdp.Width != w || rdp.Height != h)) rdp.Size = new System.Drawing.Size(w, h);
        }
    }

    public async Task ConnectAsync(ConnectionNode node, string password, CancellationToken ct, Action<string> onDisconnected)
    {
        _onDisconnected = onDisconnected;
        _connected = false;
        _connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rdp = Rdp;

        // The control picks the session's resolution when it connects, so wait until the tab has been laid out
        // (otherwise it connects at the control's tiny default size).
        var (w, h) = PixelSize();
        for (var i = 0; i < 100 && (w < 200 || h < 200); i++)
        {
            await Task.Delay(50, ct);
            (w, h) = PixelSize();
        }
        if (w < 200 || h < 200)
        {
            // Never let the control pick its own size: its default is 150×150, which Windows turns into a
            // 200×200 desktop. Use the window's size instead; FitSessionToTab corrects it once connected.
            var top = TopLevel.GetTopLevel(this);
            var scale = top?.RenderScaling ?? 1.0;
            (w, h) = top is null ? (1280, 800) : ((int)(top.ClientSize.Width * scale), (int)(top.ClientSize.Height * scale));
            w = Math.Max(w, 800);
            h = Math.Max(h, 600);
            w -= w % 2;
            h -= h % 2;
            Log?.Invoke("Warning", $"RDP: the tab hadn't been laid out before connecting; starting at {w}×{h} and resizing once connected.");
        }
        rdp.Size = new System.Drawing.Size(w, h);

        Configure(rdp.RdpConfiguration, node, password, (w, h));
        try
        {
            rdp.Connect();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or DllNotFoundException)
        {
            throw new InvalidOperationException(
                "Windows' Remote Desktop control couldn't start (" + ex.Message + "). You can turn off " +
                "\"Open RDP connections in tabs\" in Settings to use mstsc in its own window instead.", ex);
        }
        using (ct.Register(() => _connecting.TrySetCanceled()))
            await _connecting.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    /// <summary>
    /// After connecting, resize the remote desktop to the tab if they differ (e.g. the session started before
    /// the window was maximised). The RDP library only sends a new size when the control's size has settled
    /// (it waits a second) and differs from the last one it sent, so the nudges are spaced out.
    /// </summary>
    private async Task FitSessionToTabAsync()
    {
        await Task.Delay(1500); // let the session's display channel come up
        if (_rdp is not { IsDisposed: false } rdp || !_connected) return;
        var (w, h) = PixelSize();
        if (w < 200 || h < 200) return;
        var client = rdp.RdpClient;
        var dw = client?.DesktopWidth ?? 0;
        var dh = client?.DesktopHeight ?? 0;
        Log?.Invoke("Info", $"RDP: connected with a {dw}×{dh} desktop in a {w}×{h} tab.");
        if (rdp.RdpConfiguration.Display.ResizeBehavior is not (ResizeBehavior.UpdateDesktopSize or ResizeBehavior.SmartReconnect)) return;
        if (Math.Abs(dw - w) <= 8 && Math.Abs(dh - h) <= 8) return;
        rdp.Size = new System.Drawing.Size(w, h - 2);
        await Task.Delay(1600);
        if (_rdp is not { IsDisposed: false } || !_connected) return;
        (w, h) = PixelSize();
        rdp.Size = new System.Drawing.Size(w, h);
    }

    /// <summary>Passes the RDP library's sizing and warning messages to the Log tab.</summary>
    private sealed class LogForwarder(WindowsRdpHost host) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => host.Log is not null;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state,
            Exception? ex, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, ex);
            var interesting = level >= Microsoft.Extensions.Logging.LogLevel.Warning ||
                              text.StartsWith("RDP control sizing", StringComparison.Ordinal) ||
                              text.Contains("ClientSize", StringComparison.Ordinal) ||
                              text.Contains("UpdateSessionDisplaySettings", StringComparison.Ordinal) ||
                              text.Contains("Reconnect", StringComparison.Ordinal);
            if (!interesting || host.Log is not { } log) return;
            var kind = level >= Microsoft.Extensions.Logging.LogLevel.Warning ? "Warning" : "Info";
            Avalonia.Threading.Dispatcher.UIThread.Post(() => log(kind, "RDP: " + text + (ex is null ? "" : $" ({ex.Message})")));
        }
    }

    private static bool B(ConnectionNode n, string key) => n.Get(key) == "true";

    private static void Configure(RdpClientConfiguration c, ConnectionNode node, string password, (int W, int H) tabSize)
    {
        c.SessionMode = RdpSessionMode.Embedded;
        c.Server = node.Hostname.Trim();
        c.Port = node.Port;

        c.Credentials.Username = string.IsNullOrEmpty(node.Username) ? null : node.Username;
        c.Credentials.Domain = string.IsNullOrEmpty(node.Domain) ? null : node.Domain;
        c.Credentials.Password = string.IsNullOrEmpty(password) ? null : new SensitiveString(password);
        c.Credentials.NetworkLevelAuthentication = B(node, "UseCredSsp");

        c.Security.ConnectToAdministerServer = B(node, "UseConsoleSession");
        c.Security.AuthenticationLevel = node.Get("RDPAuthenticationLevel") switch
        {
            "AuthRequired" => AuthenticationLevel.ServerAuthenticationRequired,
            "WarnOnFailedAuth" => AuthenticationLevel.PromptIfAuthenticationFails,
            _ => AuthenticationLevel.NoAuthenticationOfServer,
        };

        var resolution = node.Get("Resolution");
        if (MannyConnect.Core.Launching.Launcher.ParseResolution(resolution) is { } size)
        {
            c.Display.DesktopWidth = size.W;
            c.Display.DesktopHeight = size.H;
            c.Display.ResizeBehavior = ResizeBehavior.Scrollbars;
        }
        else
        {
            // "Fit to window" (and smart size): start at the tab's size. RDP needs 200–8192 pixels, width a multiple of 4.
            if (tabSize.W >= 200 && tabSize.H >= 200)
            {
                c.Display.DesktopWidth = Math.Min(8192, tabSize.W - tabSize.W % 4);
                c.Display.DesktopHeight = Math.Min(8192, tabSize.H);
            }
            c.Display.ResizeBehavior = resolution == "SmartSize" ? ResizeBehavior.SmartSizing
                : B(node, "AutomaticResize") ? ResizeBehavior.UpdateDesktopSize : ResizeBehavior.Scrollbars;
        }
        c.Display.ColorDepth = node.Get("Colors") switch
        {
            "Colors256" => ColorDepth.ColorDepth8Bpp,
            "Colors15Bit" => ColorDepth.ColorDepth15Bpp,
            "Colors16Bit" => ColorDepth.ColorDepth16Bpp,
            "Colors24Bit" => ColorDepth.ColorDepth24Bpp,
            _ => ColorDepth.ColorDepth32Bpp,
        };

        c.Redirection.RedirectDrives = B(node, "RedirectDiskDrives");
        c.Redirection.RedirectPrinters = B(node, "RedirectPrinters");
        c.Redirection.RedirectPorts = B(node, "RedirectPorts");
        c.Redirection.RedirectSmartCards = B(node, "RedirectSmartCards");
        c.Redirection.RedirectClipboard = true;
        c.Redirection.AudioRedirectionMode = node.Get("RedirectSound") switch
        {
            "BringToThisComputer" => AudioRedirectionMode.RedirectToClient,
            "LeaveAtRemoteComputer" => AudioRedirectionMode.PlayRemote,
            _ => AudioRedirectionMode.DisableSound,
        };
        c.Redirection.AudioQualityMode = node.Get("SoundQuality") switch
        {
            "Medium" => AudioQualityMode.Medium,
            "High" => AudioQualityMode.High,
            _ => AudioQualityMode.Dynamic,
        };
        c.Input.KeyboardHookMode = B(node, "RedirectKeys");

        c.Performance.BitmapCaching = B(node, "CacheBitmaps");
        c.Performance.DisableWallpaper = !B(node, "DisplayWallpaper");
        c.Performance.DisableTheming = !B(node, "DisplayThemes");
        c.Performance.EnableFontSmoothing = B(node, "EnableFontSmoothing");
        c.Performance.EnableDesktopComposition = B(node, "EnableDesktopComposition");

        var lb = node.Get("LoadBalanceInfo");
        if (!string.IsNullOrEmpty(lb)) c.Connection.LoadBalanceInfo = lb;

        var gwHost = node.Get("RDGatewayHostname");
        var gwMethod = node.Get("RDGatewayUsageMethod");
        if (gwMethod != "Never" && !string.IsNullOrEmpty(gwHost))
        {
            c.Gateway.GatewayHostname = gwHost;
            c.Gateway.GatewayUsageMethod = gwMethod == "Always" ? GatewayUsageMethod.Always : GatewayUsageMethod.OnDemand;
            var creds = node.Get("RDGatewayUseConnectionCredentials");
            if (creds == "SmartCard")
            {
                c.Gateway.GatewayCredsSource = GatewayCredentialSource.SmartCard;
            }
            else if (creds == "Yes")
            {
                c.Gateway.GatewayCredSharing = true;
            }
            else
            {
                c.Gateway.GatewayUsername = node.Get("RDGatewayUsername");
                c.Gateway.GatewayDomain = node.Get("RDGatewayDomain");
                var gp = node.Get("RDGatewayPassword");
                if (!string.IsNullOrEmpty(gp)) c.Gateway.GatewayPassword = new SensitiveString(gp);
            }
        }
        else
        {
            c.Gateway.GatewayUsageMethod = GatewayUsageMethod.Never;
        }
    }

    public void FocusSession()
    {
        try { _rdp?.FocusRdpClient(); } catch (Exception) { }
    }

    public void Disconnect()
    {
        _connected = false;
        try { _rdp?.Disconnect(); } catch (Exception) { }
    }

    public void DisposeSession()
    {
        Disconnect();
        try { _rdp?.Dispose(); } catch (Exception) { }
        _rdp = null;
    }
}
#endif
