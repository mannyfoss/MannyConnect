using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarcusW.VncClient;
using Color = Avalonia.Media.Color;
using MarcusW.VncClient.Protocol.Implementation.Services.Transports;
using MarcusW.VncClient.Protocol.SecurityTypes;
using MarcusW.VncClient.Security;
using Microsoft.Extensions.Logging.Abstractions;
using MannyConnect.App.ViewModels;
using MannyConnect.App.Views;
using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;
using SvcSystems.UI.Terminal;

namespace MannyConnect.App.Sessions;

/// <summary>A tab in the main document area.</summary>
public abstract partial class DocumentTab : ObservableObject
{
    protected DocumentTab(MainViewModel owner) => Owner = owner;

    public MainViewModel Owner { get; }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private bool _isSelected;

    public virtual string Badge => "";
    public virtual bool IsHome => false;
    public virtual bool CanClose => true;
    public virtual bool IsLive => false;
    public virtual ConnectionNode? Node => null;

    /// <summary>The control shown when this tab is selected. Created once and reused.</summary>
    public abstract Control View { get; }

    [RelayCommand]
    private void Close() => Owner.CloseTab(this);

    [RelayCommand]
    private void CloseOthers() => Owner.CloseOtherTabs(this);

    public virtual void OnActivated() { }
    public virtual void OnClosed() { }
}

/// <summary>Always-present first tab with the connection details, sessions and log.</summary>
public sealed class HomeTab : DocumentTab
{
    private Control? _view;

    public HomeTab(MainViewModel owner) : base(owner) => Title = "Connections";

    public override bool IsHome => true;
    public override bool CanClose => false;
    public override Control View => _view ??= new HomeView { DataContext = Owner };
    public HomeView HomeView => (HomeView)View;
}

/// <summary>Returns each tab's own view so live sessions keep their state when switching tabs.</summary>
public sealed class TabViewTemplate : IDataTemplate
{
    public static readonly TabViewTemplate Instance = new();

    public Control? Build(object? param)
    {
        if (param is not DocumentTab tab) return null;
        var view = tab.View;
        view.Bind(Visual.IsVisibleProperty, new Avalonia.Data.Binding(nameof(DocumentTab.IsSelected)) { Source = tab });
        return view;
    }

    public bool Match(object? data) => data is DocumentTab;
}

public enum TabState { Connecting, Connected, Disconnected }

public enum PasteChoice { Cancel, Paste, OneLine }

/// <summary>A tab hosting a live connection (terminal or VNC).</summary>
public abstract partial class SessionTab : DocumentTab
{
    private readonly ConnectionNode _node;
    private Control? _view;
    private CancellationTokenSource? _cts;

    protected SessionTab(MainViewModel owner, ConnectionNode node) : base(owner)
    {
        _node = node;
        Title = node.Name;
    }

    public override ConnectionNode Node => _node;
    public override string Badge => _node.Badge;
    public override bool IsLive => State == TabState.Connected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnecting), nameof(IsDisconnected), nameof(IsLive))]
    private TabState _state = TabState.Connecting;

    [ObservableProperty] private string _message = "";

    partial void OnStateChanged(TabState value) => OnTabStateChanged(value);

    /// <summary>Called whenever the tab's state changes.</summary>
    protected virtual void OnTabStateChanged(TabState state) { }

    public bool IsConnecting => State == TabState.Connecting;
    public bool IsDisconnected => State == TabState.Disconnected;

    public Session? Session { get; private set; }

    protected abstract string ClientName { get; }
    protected abstract Control CreateContent();
    protected abstract Task ConnectCoreAsync(CancellationToken ct);
    protected abstract void DisconnectCore();

    /// <summary>Optional toolbar shown above the session content.</summary>
    protected virtual Control? CreateToolbar() => null;

    public override Control View => _view ??= BuildView();

    private Control? _content;

    private Control BuildView()
    {
        var content = CreateContent();
        _content = content;
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };

        if (CreateToolbar() is { } toolbar)
        {
            Grid.SetRow(toolbar, 0);
            grid.Children.Add(toolbar);
        }

        // Banner shown after a disconnect, keeping the last output visible.
        var banner = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#40F59E0B")),
            BorderBrush = new SolidColorBrush(Color.Parse("#80F59E0B")),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 6),
            [!Visual.IsVisibleProperty] = new Avalonia.Data.Binding(nameof(IsDisconnected)),
        };
        var bannerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        var bannerText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        bannerText.Bind(TextBlock.TextProperty, new Avalonia.Data.Binding(nameof(Message)));
        var reconnect = new Button { Content = "Reconnect", Margin = new Thickness(8, 0, 0, 0), Command = ReconnectCommand };
        reconnect.Classes.Add("accent");
        var close = new Button { Content = "Close tab", Margin = new Thickness(8, 0, 0, 0), Command = CloseCommand };
        Grid.SetColumn(reconnect, 1);
        Grid.SetColumn(close, 2);
        bannerGrid.Children.Add(bannerText);
        bannerGrid.Children.Add(reconnect);
        bannerGrid.Children.Add(close);
        banner.Child = bannerGrid;
        Grid.SetRow(banner, 1);
        grid.Children.Add(banner);

        var host = new Panel();
        host.Children.Add(content);

        // Card shown while connecting.
        var card = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(24, 18),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            [!Visual.IsVisibleProperty] = new Avalonia.Data.Binding(nameof(IsConnecting)),
        };
        var cardStack = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center };
        cardStack.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 220 });
        var cardText = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center };
        cardText.Bind(TextBlock.TextProperty, new Avalonia.Data.Binding(nameof(Message)));
        cardStack.Children.Add(cardText);
        var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Center, Command = CloseCommand };
        cardStack.Children.Add(cancel);
        card.Child = cardStack;
        host.Children.Add(card);

        Grid.SetRow(host, 2);
        grid.Children.Add(host);
        grid.DataContext = this;
        return grid;
    }

    public async Task ConnectAsync()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        State = TabState.Connecting;
        Message = $"Connecting to {_node.Hostname}:{_node.Port}…";

        var session = new Session(_node, ClientName, () => Owner.CloseTab(this));
        Session = session;
        Owner.TrackEmbedded(session);
        try
        {
            _ = View; // make sure the content exists before connecting
            await ConnectCoreAsync(ct);
            if (ct.IsCancellationRequested) return;
            State = TabState.Connected;
            Message = "";
            session.SetStatus("Connected");
            Owner.AddLog("Info", $"Connected to \"{_node.Name}\" ({ClientName}, built-in).");
            OnActivated();
        }
        catch (Exception ex) when (ex is OperationCanceledException || ct.IsCancellationRequested)
        {
            SetDisconnected("Connection cancelled.");
        }
        catch (Exception ex)
        {
            var msg = Friendly(ex);
            SetDisconnected($"Couldn't connect: {msg}");
            Owner.AddLog("Error", $"\"{_node.Name}\": {msg}");
        }
    }

    protected static string Friendly(Exception ex) => ex switch
    {
        System.Net.Sockets.SocketException se => se.SocketErrorCode switch
        {
            System.Net.Sockets.SocketError.ConnectionRefused => "the server refused the connection (is the service running on that port?)",
            System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData => "host name not found",
            System.Net.Sockets.SocketError.TimedOut => "timed out",
            System.Net.Sockets.SocketError.HostUnreachable or System.Net.Sockets.SocketError.NetworkUnreachable when OperatingSystem.IsMacOS()
                => se.Message + ". If macOS asked whether MannyConnect may find devices on your local network, choose Allow " +
                   "(System Settings → Privacy & Security → Local Network), then click Reconnect",
            _ => se.Message,
        },
        Renci.SshNet.Common.SshAuthenticationException => "authentication failed (check the user name and password)",
        Renci.SshNet.Common.SshConnectionException sc when sc.Message.Contains("host key", StringComparison.OrdinalIgnoreCase)
            => "the host key was not accepted",
        TimeoutException => "timed out",
        _ when ex.InnerException is not null && ex.Message.Contains("See inner") => Friendly(ex.InnerException),
        _ => ex.Message,
    };

    /// <summary>Called (on any thread) when the remote side goes away.</summary>
    protected void SetDisconnected(string? reason)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetDisconnected(reason));
            return;
        }
        if (State == TabState.Disconnected) return;
        State = TabState.Disconnected;
        Message = string.IsNullOrEmpty(reason) ? "Disconnected." : reason;
        Session?.MarkEnded();
    }

    // ------------------------------------------------------------------------------ save output / screenshots

    /// <summary>True for text sessions whose output can be saved as a text file.</summary>
    public virtual bool CanSaveOutput => false;

    /// <summary>The session's text output (scrollback), for text sessions.</summary>
    protected virtual string? GetOutputText() => null;

    /// <summary>True when the tab shows another program's window, so screenshots are taken from the screen.</summary>
    protected virtual bool CapturesFromScreen => false;

    private string FileStem => string.Concat($"{Node.Name} {DateTime.Now:yyyy-MM-dd HHmmss}".Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    [RelayCommand]
    private async Task SaveOutput()
    {
        var text = GetOutputText();
        if (text is null) return;
        var header = $"# {Node.Name} ({Node.Hostname}:{Node.Port}, {ProtocolInfo.DisplayName(Node.Protocol)}) - saved by MannyConnect {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}";
        var path = await Owner.PickSaveFileAsync("Save session output", FileStem + ".txt",
            new Avalonia.Platform.Storage.FilePickerFileType("Text file (*.txt)") { Patterns = new[] { "*.txt", "*.log" } });
        if (path is null) return;
        try
        {
            await File.WriteAllTextAsync(path, header + Environment.NewLine + text, new System.Text.UTF8Encoding(false));
            Owner.StatusText = $"Saved output to {Path.GetFileName(path)}";
            Owner.AddLog("Info", $"\"{Node.Name}\": saved session output to {path}.");
        }
        catch (Exception ex)
        {
            Owner.AddLog("Error", $"Couldn't save the output: {ex.Message}");
            Owner.StatusText = "Saving failed – see Log";
        }
    }

    private async Task<Avalonia.Media.Imaging.Bitmap?> CaptureAsync()
    {
        if (_content is null || !_content.IsVisible) return null;
        try
        {
            if (!CapturesFromScreen) return ScreenCapture.Render(_content);
            // A screen capture would include the menu or tooltip that started it: let those close first.
            await Task.Delay(350);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
            return await ScreenCapture.FromScreenAsync(_content);
        }
        catch (Exception ex)
        {
            Owner.AddLog("Error", $"Couldn't take a screenshot: {ex.Message}");
            return null;
        }
    }

    [RelayCommand]
    private async Task SaveScreenshot()
    {
        using var shot = await CaptureAsync();
        if (shot is null) { Owner.StatusText = "Couldn't take a screenshot – see Log"; return; }
        var path = await Owner.PickSaveFileAsync("Save screenshot", FileStem + ".png",
            new Avalonia.Platform.Storage.FilePickerFileType("PNG image (*.png)") { Patterns = new[] { "*.png" } });
        if (path is null) return;
        try
        {
            shot.Save(path, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            Owner.StatusText = $"Saved screenshot to {Path.GetFileName(path)}";
            Owner.AddLog("Info", $"\"{Node.Name}\": saved a screenshot to {path}.");
        }
        catch (Exception ex)
        {
            Owner.AddLog("Error", $"Couldn't save the screenshot: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task CopyScreenshot()
    {
        var shot = await CaptureAsync();
        if (shot is null) { Owner.StatusText = "Couldn't take a screenshot – see Log"; return; }
        if (TopLevel.GetTopLevel(_content)?.Clipboard is { } clipboard)
        {
            await Avalonia.Input.Platform.ClipboardExtensions.SetBitmapAsync(clipboard, shot);
            Owner.StatusText = "Screenshot copied";
        }
    }

    /// <summary>Save output (text sessions), copy screenshot and save screenshot buttons for a toolbar.</summary>
    protected Control ActionButtons()
    {
        Button IconButton(string key, string tip, System.Windows.Input.ICommand command)
        {
            var b = new Button
            {
                Content = new PathIcon { Data = Application.Current!.FindResource(key) as Geometry, Width = 14, Height = 14 },
                Padding = new Thickness(7, 5),
                Background = Brushes.Transparent,
                Command = command,
            };
            ToolTip.SetTip(b, tip);
            Avalonia.Automation.AutomationProperties.SetName(b, tip);
            return b;
        }
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right };
        if (CanSaveOutput) panel.Children.Add(IconButton("IconFileText", "Save output as a text file…", SaveOutputCommand));
        panel.Children.Add(IconButton("IconCopy", "Copy screenshot", CopyScreenshotCommand));
        panel.Children.Add(IconButton("IconCamera", "Save screenshot…", SaveScreenshotCommand));
        return panel;
    }

    [RelayCommand]
    private async Task Reconnect()
    {
        DisconnectCore();
        Session?.MarkEnded();
        await ConnectAsync();
    }

    public override void OnClosed()
    {
        _cts?.Cancel();
        try { DisconnectCore(); } catch (Exception) { }
        Session?.MarkEnded();
    }
}

// ===================================================================================== Terminal

public sealed class TerminalTab : SessionTab
{
    private readonly Func<ITerminalBackend> _factory;
    private readonly AppSettingsView _appearance;
    private TerminalControl? _terminal;
    private TerminalControlModel? _model;
    private ITerminalBackend? _backend;
    private FilePanel? _files;
    private ColumnDefinition? _filesColumn;
    private GridSplitter? _filesSplitter;
    private GridLength _filesWidth = new(380);

    /// <summary>SSH tabs get the SFTP file browser, unless policy turns file transfer off.</summary>
    private bool OffersFiles =>
        (Node.Protocol == ProtocolType.SSH2 || (Node.Protocol == ProtocolType.PowerShell && !MainViewModel.IsWinRm(Node))) &&
        !MannyConnect.Core.Settings.Policy.Current.DisableFileTransfer;

    public TerminalTab(MainViewModel owner, ConnectionNode node, Func<ITerminalBackend> factory, AppSettingsView appearance)
        : base(owner, node)
    {
        _factory = factory;
        _appearance = appearance;
    }

    protected override string ClientName => ProtocolInfo.DisplayName(Node.Protocol);

    public override bool CanSaveOutput => true;

    /// <summary>The scrollback as plain text: wrapped rows joined, trailing spaces and blank lines trimmed.</summary>
    protected override string? GetOutputText()
    {
        if (_model is null) return null;
        var lines = _model.Terminal.Buffer.Lines;
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line is null) continue;
            var next = i + 1 < lines.Length ? lines[i + 1] : null;
            var wrapsOn = next is not null && next.IsWrapped;
            sb.Append(line.TranslateToString(trimRight: !wrapsOn));
            if (!wrapsOn) sb.Append(Environment.NewLine);
        }
        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    protected override Control? CreateToolbar()
    {
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(6, 2) };
        var hint = new TextBlock
        {
            Text = "Right-click: copy selection or paste  ·  Ctrl+Shift+C / Ctrl+Shift+V",
            FontSize = 11,
            Opacity = 0.55,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0),
        };
        var actions = ActionButtons();
        if (OffersFiles && actions is StackPanel panel)
        {
            var files = new ToggleButton
            {
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new PathIcon { Data = Application.Current!.FindResource("IconFolder") as Geometry, Width = 14, Height = 14 },
                        new TextBlock { Text = "Files", FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    },
                },
                Padding = new Thickness(8, 4),
                Margin = new Thickness(0, 0, 6, 0),
            };
            ToolTip.SetTip(files, "Browse and copy files on the server (SFTP)");
            Avalonia.Automation.AutomationProperties.SetName(files, "Files");
            files.IsCheckedChanged += (_, _) => ShowFiles(files.IsChecked == true);
            panel.Children.Insert(0, files);
        }
        Grid.SetColumn(actions, 1);
        bar.Children.Add(hint);
        bar.Children.Add(actions);
        return bar;
    }

    private void ShowFiles(bool show)
    {
        if (_files is null || _filesColumn is null || _filesSplitter is null) return;
        if (show)
        {
            _filesColumn.Width = _filesWidth;
            _files.IsVisible = _filesSplitter.IsVisible = true;
            _files.EnsureLoaded();
        }
        else
        {
            if (_filesColumn.Width.Value > 0) _filesWidth = _filesColumn.Width;
            _filesColumn.Width = new GridLength(0);
            _files.IsVisible = _filesSplitter.IsVisible = false;
            _terminal?.Focus();
        }
    }

    /// <summary>Puts the SFTP panel to the right of the terminal, hidden until the Files button is pressed.</summary>
    private Control WithFilesPanel(Control terminal)
    {
        if (!OffersFiles) return terminal;
        _files = new FilePanel(Owner, Node.Name,
            ct => new SftpFiles(((_backend as SshBackend)?.Chain ?? throw new InvalidOperationException("The SSH session isn't connected.")).OpenSftp(ct)),
            () => (_backend as SshBackend)?.Chain) { IsVisible = false };
        _filesColumn = new ColumnDefinition(new GridLength(0)) { MinWidth = 0 };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 200 });
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.ColumnDefinitions.Add(_filesColumn);
        _filesSplitter = new GridSplitter { Width = 4, IsVisible = false, ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent };
        Grid.SetColumn(_filesSplitter, 1);
        Grid.SetColumn(_files, 2);
        grid.Children.Add(terminal);
        grid.Children.Add(_filesSplitter);
        grid.Children.Add(_files);
        return grid;
    }

    protected override Control CreateContent()
    {
        _model = new TerminalControlModel(new TerminalOptions
        {
            Scrollback = 10000,
            // A remote program must not read or silently overwrite the local clipboard (OSC 52).
            ClipboardReadEnabled = false,
            ClipboardWriteEnabled = false,
        });
        _terminal = new TerminalControl
        {
            Model = _model,
            FontFamily = new FontFamily(_appearance.FontFamily),
            FontSize = _appearance.FontSize,
            // We handle right-click ourselves (PuTTY style: copy selection, otherwise paste) so pastes go through the guard.
            RightClickAction = RightClickAction.ContextMenu,
            Focusable = true,
        };
        _model.UserInput += (_, e) => _backend?.Send(e.Data.Span);
        _model.SizeChanged += (_, e) => _backend?.Resize(e.Cols, e.Rows);

        _terminal.ContextRequested += async (_, e) =>
        {
            if (e.HasSelection) await CopyAsync();
            else await PasteAsync();
        };

        // "Right-click to copy" by the pointer once something is selected, and "Copied" after a copy.
        ToolTip.SetPlacement(_terminal, PlacementMode.Pointer);
        ToolTip.SetShowDelay(_terminal, 400);
        _terminal.AddHandler(InputElement.PointerReleasedEvent, (_, _) =>
            Dispatcher.UIThread.Post(UpdateCopyHint, DispatcherPriority.Background),
            Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        _terminal.AddHandler(InputElement.PointerPressedEvent, (_, _) =>
        {
            if (!_showingCopied) HideCopyHint();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        // Ctrl+Shift+C / Ctrl+Shift+V and Shift+Insert copy and paste (plain Ctrl+C goes to the remote shell).
        _terminal.AddHandler(InputElement.KeyDownEvent, async (_, e) =>
        {
            if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.C)
            {
                e.Handled = true;
                await CopyAsync();
            }
            else if ((e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.V) ||
                     (e.KeyModifiers == KeyModifiers.Shift && e.Key == Key.Insert))
            {
                e.Handled = true;
                await PasteAsync();
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        return WithFilesPanel(new Border { Background = Brushes.Black, Padding = new Thickness(6, 4, 0, 0), Child = _terminal });
    }

    protected override async Task ConnectCoreAsync(CancellationToken ct)
    {
        _backend?.Dispose();
        var backend = _factory();
        _backend = backend;
        backend.DataReceived += data => Dispatcher.UIThread.Post(() => _model?.Feed(data, data.Length));
        backend.Closed += error =>
        {
            if (!ReferenceEquals(_backend, backend)) return;
            Dispatcher.UIThread.Post(() => _model?.Feed("\r\n\u001b[2m[connection closed]\u001b[0m\r\n"));
            SetDisconnected(error is null ? "Disconnected." : $"Disconnected: {error}");
        };

        var cols = Math.Max(_model?.Terminal.Cols ?? 80, 20);
        var rows = Math.Max(_model?.Terminal.Rows ?? 24, 5);
        await backend.ConnectAsync(cols, rows, ct);
        // The view may have been resized while connecting.
        if (_model is not null) backend.Resize(_model.Terminal.Cols, _model.Terminal.Rows);
    }

    protected override void DisconnectCore()
    {
        _files?.Disconnect();
        var b = _backend;
        _backend = null;
        b?.Dispose();
    }

    public override void OnActivated() =>
        Dispatcher.UIThread.Post(() => _terminal?.Focus(), DispatcherPriority.Background);

    // ------------------------------------------------------------------ copy hint and "Copied" toast

    private bool _showingCopied;
    private DispatcherTimer? _copiedTimer;

    private static string CopyShortcut => OperatingSystem.IsMacOS() ? "⌃⇧C" : "Ctrl+Shift+C";

    private static Control HintContent(string text, bool success)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (success) panel.Children.Add(new TextBlock { Text = "✓", FontWeight = FontWeight.Bold, Foreground = Brushes.White });
        panel.Children.Add(new TextBlock { Text = text, Foreground = success ? Brushes.White : null, FontSize = 12 });
        return success
            ? new Border { Background = new SolidColorBrush(Color.Parse("#16A34A")), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3), Child = panel }
            : panel;
    }

    /// <summary>Shows the copy hint while text is selected, and removes it when the selection is gone.</summary>
    private void UpdateCopyHint()
    {
        if (_terminal is null || _showingCopied) return;
        if (_terminal.HasSelection)
        {
            ToolTip.SetTip(_terminal, HintContent($"Right-click to copy  ·  {CopyShortcut}", success: false));
            ToolTip.SetIsOpen(_terminal, true);
        }
        else HideCopyHint();
    }

    private void HideCopyHint()
    {
        if (_terminal is null) return;
        ToolTip.SetIsOpen(_terminal, false);
        ToolTip.SetTip(_terminal, null);
    }

    /// <summary>A brief "Copied" note by the pointer, gone after a second.</summary>
    private void ShowCopied()
    {
        if (_terminal is null) return;
        _showingCopied = true;
        ToolTip.SetIsOpen(_terminal, false);
        ToolTip.SetTip(_terminal, HintContent("Copied", success: true));
        ToolTip.SetIsOpen(_terminal, true);
        _copiedTimer?.Stop();
        _copiedTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(1100), DispatcherPriority.Normal, (_, _) =>
        {
            _copiedTimer?.Stop();
            _showingCopied = false;
            HideCopyHint();
        });
        _copiedTimer.Start();
    }

    /// <summary>Copies the selection (right-click, Ctrl+Shift+C or Edit › Copy) and confirms it.</summary>
    public async Task CopyAsync()
    {
        if (_terminal is null || _model is null) return;
        if (!_terminal.HasSelection)
        {
            Owner.StatusText = "Select text in the terminal to copy it.";
            return;
        }
        await _terminal.CopySelectionAsync();
        _model.ClearSelection();
        ShowCopied();
        Owner.StatusText = "Copied";
    }

    /// <summary>Pastes the clipboard, asking first when several lines would run one after another.</summary>
    public async Task PasteAsync()
    {
        if (_terminal is null || _model is null || State != TabState.Connected) return;
        var clipboard = TopLevel.GetTopLevel(_terminal)?.Clipboard;
        if (clipboard is null) return;
        string? text;
        try { text = await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard); }
        catch (Exception) { return; }
        if (string.IsNullOrEmpty(text)) return;
        text = await GuardPasteAsync(text, _model.Terminal.Engine.BracketedPasteMode);
        if (text is null) return;
        _terminal.Paste(text);
        _terminal.Focus();
    }

    /// <summary>Applies the paste policy. Returns the text to paste, or null to cancel.</summary>
    public async Task<string?> GuardPasteAsync(string text, bool bracketed)
    {
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var trimmed = normalized.TrimEnd('\n');
        var lines = trimmed.Split('\n');

        if (lines.Length <= 1)
        {
            // A single line with a newline at the end would run as soon as it lands.
            return _appearance.TrimTrailingNewline && !bracketed ? trimmed : text;
        }

        var ask = _appearance.PasteWarning switch
        {
            MannyConnect.Core.Settings.PasteWarning.Always => true,
            MannyConnect.Core.Settings.PasteWarning.Never => false,
            _ => !bracketed,
        };
        if (!ask) return text;

        var choice = await Owner.ConfirmPasteAsync(Node.Name, lines, bracketed);
        return choice switch
        {
            PasteChoice.Paste => text,
            PasteChoice.OneLine => string.Join(" ", lines.Select(l => l.Trim()).Where(l => l.Length > 0)),
            _ => null,
        };
    }

    /// <summary>Types text into the session as if the user had typed it.</summary>
    public void SendText(string text) => _backend?.Send(System.Text.Encoding.UTF8.GetBytes(text));
}

/// <summary>Terminal appearance taken from settings.</summary>
public sealed record AppSettingsView(string FontFamily, double FontSize, MannyConnect.Core.Settings.PasteWarning PasteWarning, bool TrimTrailingNewline);

// ===================================================================================== VNC

public sealed class VncTab : SessionTab, IAuthenticationHandler
{
    private VncView? _vnc;
    private RfbConnection? _connection;
    private Viewbox? _viewbox;
    private ScrollViewer? _scroller;
    private Border? _host;
    private bool _fit;

    public VncTab(MainViewModel owner, ConnectionNode node) : base(owner, node)
    {
        _fit = node.Get("VNCSmartSizeMode") != "SmartSNo";
    }

    protected override string ClientName => "VNC";

    protected override Control CreateContent()
    {
        _vnc = new VncView { ViewOnly = Node.Get("VNCViewOnly") == "true" };
        _viewbox = new Viewbox
        {
            Stretch = Node.Get("VNCSmartSizeMode") == "SmartSFree" ? Stretch.Fill : Stretch.Uniform,
            StretchDirection = StretchDirection.Both,
        };
        _scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        _host = new Border { Background = new SolidColorBrush(Color.Parse("#0B0C0F")) };
        ApplyScaling();
        return _host;
    }

    private void ApplyScaling()
    {
        if (_vnc is null || _viewbox is null || _scroller is null || _host is null) return;
        var host = _host;
        host.Child = null;
        _viewbox.Child = null;
        _scroller.Content = null;
        if (_fit)
        {
            _viewbox.Child = _vnc;
            host.Child = _viewbox;
        }
        else
        {
            _scroller.Content = _vnc;
            host.Child = _scroller;
        }
    }

    protected override Control? CreateToolbar()
    {
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(8, 4),
        };
        var cad = new Button { Content = "Ctrl+Alt+Del", Padding = new Thickness(10, 3), FontSize = 12 };
        cad.Click += (_, _) => _vnc?.SendCtrlAltDel();
        var fit = new ToggleButton { Content = "Fit to window", IsChecked = _fit, Padding = new Thickness(10, 3), FontSize = 12 };
        fit.IsCheckedChanged += (_, _) =>
        {
            _fit = fit.IsChecked == true;
            ApplyScaling();
        };
        bar.Children.Add(cad);
        bar.Children.Add(fit);
        if (Node.Get("VNCViewOnly") == "true")
            bar.Children.Add(new TextBlock { Text = "View only", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7, Margin = new Thickness(6, 0) });
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var actions = ActionButtons();
        actions.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(bar);
        grid.Children.Add(actions);
        return grid;
    }

    protected override async Task ConnectCoreAsync(CancellationToken ct)
    {
        DisconnectCore();
        var client = new VncClient(NullLoggerFactory.Instance);
        var parameters = new ConnectParameters
        {
            TransportParameters = new TcpTransportParameters { Host = Node.Hostname.Trim(), Port = Node.Port },
            AuthenticationHandler = this,
            InitialRenderTarget = _vnc,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            MaxReconnectAttempts = 0,
        };
        var connection = await client.ConnectAsync(parameters, ct);
        _connection = connection;
        if (_vnc is not null) _vnc.Connection = connection;
        connection.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(RfbConnection.ConnectionState)) return;
            if (connection.ConnectionState is ConnectionState.Closed or ConnectionState.Interrupted or ConnectionState.ReconnectFailed)
                SetDisconnected(connection.InterruptionCause is { } cause ? $"Disconnected: {Friendly(cause)}" : "Disconnected.");
        };
    }

    public async Task<TInput> ProvideAuthenticationInputAsync<TInput>(RfbConnection connection, ISecurityType securityType,
        IAuthenticationInputRequest<TInput> request) where TInput : class, IAuthenticationInput
    {
        if (typeof(TInput) == typeof(PasswordAuthenticationInput))
        {
            var password = Node.Password;
            if (string.IsNullOrEmpty(password))
            {
                password = await Dispatcher.UIThread.InvokeAsync(() =>
                    Owner.AskTextAsync($"VNC password for {Node.Name}", $"{Node.Hostname} requires a password:", secret: true));
                if (password is null) throw new OperationCanceledException();
            }
            return (TInput)(IAuthenticationInput)new PasswordAuthenticationInput(password);
        }
        throw new InvalidOperationException("This VNC server needs an authentication method that isn't supported.");
    }

    protected override void DisconnectCore()
    {
        var c = _connection;
        _connection = null;
        if (_vnc is not null) _vnc.Connection = null;
        if (c is not null) _ = Task.Run(async () =>
        {
            try { await c.CloseAsync(); } catch (Exception) { }
            c.Dispose();
        });
    }

    public override void OnActivated() =>
        Dispatcher.UIThread.Post(() => _vnc?.Focus(), DispatcherPriority.Background);
}
