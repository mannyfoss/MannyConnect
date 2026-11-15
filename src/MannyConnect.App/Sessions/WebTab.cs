using System.Net.Sockets;
using ProtocolType = MannyConnect.Core.Model.ProtocolType;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using MannyConnect.App.ViewModels;
using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;
using MannyConnect.Core.Security;
using MannyConnect.Core.Settings;

namespace MannyConnect.App.Sessions;

/// <summary>
/// HTTP/HTTPS connections in a tab, using the system's own web engine (Edge WebView2 on Windows,
/// WebKit on macOS, WebKitGTK on Linux), so it is patched by OS updates rather than by MannyConnect.
/// </summary>
public sealed class WebTab : SessionTab
{
    private readonly Uri? _startUri;
    private Uri? _requestedUri; // typed into the address bar while the tab wasn't connected
    private NativeWebView? _web;
    private TextBox? _address;
    private Button? _back, _forward;
    private PathIcon? _securityIcon;
    private TextBlock? _securityText;
    private Border? _security;

    // host:port pairs whose certificate has been checked (and accepted) in this tab.
    private readonly HashSet<string> _checked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CertificateProbe> _userTrusted = new(StringComparer.OrdinalIgnoreCase);
    private bool _checking;
    private bool _connecting;
    private Uri? _lastRequested;
    private bool _loaded;
    private object? _engineHook; // keeps the engine's certificate hook alive with the view

    public WebTab(MainViewModel owner, ConnectionNode node, Uri? startUri = null) : base(owner, node)
    {
        _startUri = startUri;
    }

    protected override string ClientName => "built-in browser";

    protected override bool CapturesFromScreen => true;

    /// <summary>True when this computer has a web engine MannyConnect can embed.</summary>
    public static bool IsSupported
    {
        get
        {
            try
            {
                var type = OperatingSystem.IsWindows() ? WebViewAdapterType.WebView2
                    : OperatingSystem.IsMacOS() ? WebViewAdapterType.WkWebView
                    : OperatingSystem.IsLinux() ? WebViewAdapterType.WebKitGtk
                    : WebViewAdapterType.Unknown;
                if (type == WebViewAdapterType.Unknown) return false;
                var info = WebViewAdapterInfo.GetAdapterInfo(type);
                return info.IsSupported && info.IsInstalled;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    private static string SiteKey(Uri uri) => $"{WebCertificateTrust.NormaliseHost(uri.Host)}:{uri.Port}";

    private static bool IsWeb(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

    // ------------------------------------------------------------------------------------- view

    protected override Control CreateContent()
    {
        var web = new NativeWebView { IsVisible = false };
        web.EnvironmentRequested += (_, e) =>
        {
            e.EnableDevTools = false;
            var data = AppSettings.WebDataFolder;
            switch (e)
            {
                case WindowsWebView2EnvironmentRequestedEventArgs w:
                    // The default is next to the .exe, which isn't writable under Program Files.
                    w.UserDataFolder = Path.Combine(data, "WebView2");
                    break;
                case GtkWebViewEnvironmentRequestedEventArgs g:
                    g.BaseDataDirectory = Path.Combine(data, "data");
                    g.BaseCacheDirectory = Path.Combine(data, "cache");
                    g.ForceX11GdkBackend = true; // MannyConnect's own window is X11, so the page must be too.
                    break;
            }
        };
        web.AdapterCreated += (_, e) => _engineHook = WebEngineHooks.Attach(e.TryGetPlatformHandle(), Owner);
        web.NavigationStarted += OnNavigationStarted;
        web.NavigationCompleted += OnNavigationCompleted;
        web.NewWindowRequested += (_, e) =>
        {
            // Pop-ups (e.g. a device's remote console) open in another MannyConnect tab.
            e.Handled = true;
            if (e.Request is { } uri && IsWeb(uri)) Owner.OpenWebTab(Node, uri);
        };
        web.ProcessTerminated += (_, e) =>
            SetDisconnected($"The page stopped working because the web engine closed{(string.IsNullOrEmpty(e.Reason) ? "" : $" ({e.Reason})")}.");
        _web = web;
        return web;
    }

    protected override Control? CreateToolbar()
    {
        static PathIcon Icon(string key, double size = 14) => new()
        {
            Data = Application.Current!.FindResource(key) as Geometry,
            Width = size,
            Height = size,
        };
        Button IconButton(string key, string tip, Action click)
        {
            var b = new Button { Content = Icon(key), Padding = new Thickness(7, 5), Background = Brushes.Transparent };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => click();
            return b;
        }

        _back = IconButton("IconArrowLeft", "Back", () => _web?.GoBack());
        _forward = IconButton("IconArrowRight", "Forward", () => _web?.GoForward());
        var reload = IconButton("IconRefresh", "Reload (F5)", Reload);
        _back.IsEnabled = _forward.IsEnabled = false;

        _securityIcon = Icon("IconLock", 12);
        _securityText = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        _security = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2),
            Margin = new Thickness(4, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false, // shown once the page's security is known
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { _securityIcon, _securityText } },
        };
        _security.PointerPressed += async (_, _) => await ShowCertificateInfoAsync();

        _address = new TextBox { VerticalAlignment = VerticalAlignment.Center, FontSize = 13, MinHeight = 28, Padding = new Thickness(8, 3) };
        _address.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { GoToAddress(); e.Handled = true; }
            else if (e.Key == Key.Escape && _web?.Source is { } s) { _address.Text = s.AbsoluteUri; e.Handled = true; }
        };

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(6, 0, 0, 0) };
        if (!string.IsNullOrEmpty(Node.Username))
            right.Children.Add(IconButton("IconAccount", $"Copy user name ({Node.Username})", () => Owner.CopyUsernameCommand.Execute(Node)));
        if (!string.IsNullOrEmpty(Node.Password))
            right.Children.Add(IconButton("IconKey", "Copy password (clears from the clipboard after 30 seconds)", () => Owner.CopyPasswordCommand.Execute(Node)));
        right.Children.Add(IconButton("IconOpenExternal", "Open in your default browser", OpenExternally));
        right.Children.Add(ActionButtons());

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,*,Auto"), Margin = new Thickness(6, 4) };
        Control[] cells = [_back, _forward, reload, _security, _address, right];
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        grid.KeyDown += (_, e) => { if (e.Key == Key.F5) { Reload(); e.Handled = true; } };
        return grid;
    }

    private void Reload()
    {
        if (State == TabState.Disconnected) ReconnectCommand.Execute(null);
        else if (!_loaded && _lastRequested is { } uri) _web?.Navigate(uri); // nothing loaded yet: try the address again
        else _web?.Refresh();
    }

    private void OpenExternally()
    {
        var uri = _web?.Source is { } s && IsWeb(s) ? s : StartUri();
        try { ProcessUtil.Open(uri.AbsoluteUri); } catch (Exception ex) { Owner.AddLog("Error", ex.Message); }
    }

    private void GoToAddress()
    {
        var text = _address?.Text?.Trim() ?? "";
        if (text.Length == 0) return;
        if (!text.Contains("://")) text = (Node.Protocol == ProtocolType.HTTPS ? "https://" : "http://") + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !IsWeb(uri))
        {
            Owner.StatusText = "Only http:// and https:// addresses can be opened here.";
            return;
        }
        if (State != TabState.Connected)
        {
            // After a failed connection, start over properly with the typed address.
            _requestedUri = uri;
            ReconnectCommand.Execute(null);
            return;
        }
        _web?.Focus();
        _lastRequested = uri;
        _ = NavigateCheckedAsync(uri);
    }

    // ---------------------------------------------------------------------------------- navigation

    private Uri StartUri() => _requestedUri ?? _startUri ?? new Uri(Launcher.BuildUrl(Node));

    protected override async Task ConnectCoreAsync(CancellationToken ct)
    {
        var uri = StartUri();
        if (_address is not null) _address.Text = uri.AbsoluteUri;

        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            var ok = await CheckCertificateAsync(uri, firstLoad: true, ct);
            if (!ok) throw new OperationCanceledException();
        }
        else
        {
            // Plain HTTP: check the device answers, so a typo or offline device gets a clear message.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var tcp = new TcpClient();
            try { await tcp.ConnectAsync(uri.Host, uri.Port, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(); }
        }
        ct.ThrowIfCancellationRequested();

        UpdateSecurity(uri);
        if (_web is not null)
        {
            _connecting = true; // let this first navigation through before the tab is marked connected
            _lastRequested = uri;
            _loaded = false;
            _web.IsVisible = true;
            if (_web.Source is null) _web.Source = uri;
            else _web.Navigate(uri);
        }
    }

    protected override void OnTabStateChanged(TabState state)
    {
        if (state != TabState.Connecting) _connecting = false;
        if (state == TabState.Disconnected && _web is not null) _web.IsVisible = false;
    }

    protected override void DisconnectCore() { }

    private async Task NavigateCheckedAsync(Uri uri)
    {
        if (uri.Scheme == Uri.UriSchemeHttps && !_checked.Contains(SiteKey(uri)))
            if (!await CheckCertificateAsync(uri, firstLoad: false, CancellationToken.None)) return;
        _lastRequested = uri;
        _loaded = false;
        _web?.Navigate(uri);
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (e.Request is not { } uri) return;
        if (uri.Scheme == "about") return;
        if (State != TabState.Connected && !_connecting)
        {
            e.Cancel = true;
            return;
        }
        if (!IsWeb(uri))
        {
            // No file://, javascript:, custom app handlers etc. from a web page.
            e.Cancel = true;
            Owner.AddLog("Warning", $"\"{Node.Name}\": blocked a link to {uri.Scheme}: (only web addresses open in a browser tab).");
            return;
        }
        if (uri.Scheme == Uri.UriSchemeHttps && !_checked.Contains(SiteKey(uri)))
        {
            // A new HTTPS site: check its certificate first, then come back to it.
            e.Cancel = true;
            if (!_checking) _ = NavigateCheckedAsync(uri);
            return;
        }
        _lastRequested = uri;
        _loaded = false;
        if (_address is not null && !_address.IsFocused) _address.Text = uri.AbsoluteUri;
    }

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (_web is null) return;
        if (_back is not null) _back.IsEnabled = _web.CanGoBack;
        if (_forward is not null) _forward.IsEnabled = _web.CanGoForward;
        var uri = _web.Source ?? e.Request;
        if (uri is null || uri.Scheme == "about") return;
        _loaded = e.IsSuccess;
        if (_address is not null && !_address.IsFocused) _address.Text = uri.AbsoluteUri;
        UpdateSecurity(uri);
        _ = UpdateTitleAsync();
        if (e.IsSuccess && !OperatingSystem.IsWindows()) _ = CheckForDownloadAsync(uri);
    }

    // ----------------------------------------------------------------------------------- downloads

    // Content the web engine shows itself; anything else (config backups, firmware…) is a download.
    private static readonly string[] Viewable =
        ["text/html", "application/xhtml+xml", "text/plain", "text/xml", "application/xml", "application/json", "application/pdf", "image/", "video/", "audio/"];

    /// <summary>
    /// WebKit (macOS) and WebKitGTK (Linux) don't save downloads in an embedded view; WebKitGTK even shows the
    /// file's bytes as text. When a page turns out to be a file, go back and download it with the tab's sign-in
    /// cookies and the certificate trust the user already gave. (Edge WebView2 on Windows downloads on its own.)
    /// </summary>
    private async Task CheckForDownloadAsync(Uri uri)
    {
        if (_web is null || !IsWeb(uri)) return;
        string? type;
        try { type = (await _web.InvokeScript("document.contentType"))?.Trim().Trim('"').ToLowerInvariant(); }
        catch (Exception) { return; }
        if (string.IsNullOrEmpty(type) || Viewable.Any(v => type.StartsWith(v, StringComparison.Ordinal))) return;

        if (_web.CanGoBack) _web.GoBack();
        else _web.Navigate(new Uri("about:blank"));
        await DownloadAsync(uri);
    }

    private async Task DownloadAsync(Uri uri)
    {
        Owner.StatusText = $"Downloading {uri.Segments.LastOrDefault()}…";
        try
        {
            var cookies = new System.Net.CookieContainer();
            if (_web?.TryGetCookieManager() is { } manager)
                foreach (var c in await manager.GetCookiesAsync())
                    try { cookies.Add(c); } catch (Exception) { }

            using var handler = new HttpClientHandler
            {
                CookieContainer = cookies,
                // Same rule as the page: the system trusts the certificate, or the user trusted this exact one.
                ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                    errors == System.Net.Security.SslPolicyErrors.None ||
                    cert is not null && Owner.WebCertificates.IsApproved(uri.Host, uri.Port, WebCertificateProbe.Fingerprint(cert.RawData)),
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            var name = response.Content.Headers.ContentDisposition?.FileNameStar?.Trim('"')
                       ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                       ?? Uri.UnescapeDataString(uri.Segments.LastOrDefault() ?? "download");
            name = string.Concat(Path.GetFileName(name).Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
            if (string.IsNullOrWhiteSpace(name) || name == "/") name = "download";

            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, name);
            for (var i = 2; File.Exists(path); i++)
                path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");

            await using (var output = File.Create(path))
                await response.Content.CopyToAsync(output);

            Owner.StatusText = $"Downloaded {Path.GetFileName(path)} to Downloads";
            Owner.AddLog("Info", $"\"{Node.Name}\": downloaded {uri.AbsoluteUri} to {path}.");
            if (await Owner.ConfirmAsync("Download saved", $"Saved {Path.GetFileName(path)} to your Downloads folder.", "Show in folder", "Close") == true)
                ProcessUtil.Open(folder);
        }
        catch (Exception ex)
        {
            Owner.StatusText = "Download failed";
            Owner.AddLog("Error", $"\"{Node.Name}\": couldn't download {uri.AbsoluteUri}: {ex.Message}");
            if (await Owner.ConfirmAsync("Download failed",
                    $"MannyConnect couldn't download this file ({ex.Message}). Open it in your default browser instead?", "Open in browser", "Cancel") == true)
                try { ProcessUtil.Open(uri.AbsoluteUri); } catch (Exception) { }
        }
    }

    private async Task UpdateTitleAsync()
    {
        try
        {
            var title = await _web!.InvokeScript("document.title");
            title = title?.Trim().Trim('"');
            if (_address is not null) ToolTip.SetTip(_address, string.IsNullOrWhiteSpace(title) ? null : title);
        }
        catch (Exception) { }
    }

    // --------------------------------------------------------------------------------- certificates

    /// <summary>Returns true when the page may load (trusted by the system or by the user).</summary>
    private async Task<bool> CheckCertificateAsync(Uri uri, bool firstLoad, CancellationToken ct)
    {
        _checking = true;
        try
        {
            if (!firstLoad) Owner.StatusText = $"Checking the certificate for {uri.Host}…";
            var probe = await WebCertificateProbe.ProbeAsync(uri.Host, uri.Port, ct);
            if (!probe.Reachable)
            {
                if (firstLoad) throw new InvalidOperationException(probe.Error ?? "couldn't reach the server");
                // Let the engine show its own error page for later navigations.
                _checked.Add(SiteKey(uri));
                return true;
            }
            if (probe.SystemTrusted)
            {
                _checked.Add(SiteKey(uri));
                return true;
            }

            var status = Owner.WebCertificates.Check(uri.Host, uri.Port, probe.Fingerprint);
            if (status != HostKeyStatus.Trusted)
            {
                var choice = await Owner.AskWebCertificateAsync(probe, status == HostKeyStatus.Changed);
                switch (choice)
                {
                    case 1:
                    case 2:
                        Owner.WebCertificates.Approve(uri.Host, uri.Port, probe.Fingerprint, remember: choice == 2);
                        Owner.AddLog("Info", $"\"{Node.Name}\": trusted the certificate for {probe.HostAndPort} " +
                                             $"({(choice == 2 ? "remembered" : "this session")}), SHA-256 {probe.Fingerprint}.");
                        break;
                    case 3:
                        try { ProcessUtil.Open(uri.AbsoluteUri); } catch (Exception ex) { Owner.AddLog("Error", ex.Message); }
                        if (firstLoad) Dispatcher.UIThread.Post(() => Owner.CloseTab(this));
                        return false;
                    default:
                        if (firstLoad) throw new InvalidOperationException($"the certificate for {probe.HostAndPort} wasn't trusted");
                        Owner.StatusText = "Cancelled: the certificate wasn't trusted.";
                        return false;
                }
            }
            _userTrusted[SiteKey(uri)] = probe;
            _checked.Add(SiteKey(uri));
            return true;
        }
        finally
        {
            _checking = false;
            if (!firstLoad && Owner.StatusText.StartsWith("Checking the certificate", StringComparison.Ordinal))
                Owner.StatusText = "Ready";
        }
    }

    private void UpdateSecurity(Uri uri)
    {
        if (_security is null || _securityText is null || _securityIcon is null) return;
        string text, tip, icon, colour;
        if (uri.Scheme == Uri.UriSchemeHttp)
            (text, tip, icon, colour) = ("Not secure", "This page isn't encrypted: anything you type, including passwords, can be read on the network.", "IconAlert", "#D97706");
        else if (_userTrusted.ContainsKey(SiteKey(uri)))
            (text, tip, icon, colour) = ("Trusted by you", "Encrypted. The certificate isn't trusted by your computer, but you chose to trust it. Click for details.", "IconLock", "#2563EB");
        else
            (text, tip, icon, colour) = ("Secure", "Encrypted, with a certificate your computer trusts.", "IconLock", "#16A34A");
        _securityText.Text = text;
        _securityIcon.Data = Application.Current!.FindResource(icon) as Geometry;
        var brush = new SolidColorBrush(Color.Parse(colour));
        _securityText.Foreground = brush;
        _securityIcon.Foreground = brush;
        _security.Background = new SolidColorBrush(Color.Parse(colour), 0.12);
        _security.IsVisible = true;
        ToolTip.SetTip(_security, tip);
    }

    private async Task ShowCertificateInfoAsync()
    {
        if (_web?.Source is not { } uri || !_userTrusted.TryGetValue(SiteKey(uri), out var p)) return;
        await Owner.ShowInfoAsync($"Certificate for {p.HostAndPort}",
            $"You chose to trust this certificate.\n\nIssued to: {p.Subject}\nIssued by: {p.Issuer}\n" +
            $"Valid: {p.NotBefore:d MMM yyyy} to {p.NotAfter:d MMM yyyy}\nSHA-256: {p.Fingerprint}" +
            (p.Problems.Count > 0 ? "\n\n" + string.Join("\n", p.Problems) : ""));
    }

    public override void OnActivated() => Dispatcher.UIThread.Post(() => _web?.Focus(), DispatcherPriority.Background);
}
