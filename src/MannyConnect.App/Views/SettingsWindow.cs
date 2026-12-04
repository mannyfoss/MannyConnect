using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MannyConnect.Core.Settings;

namespace MannyConnect.App.Views;

/// <summary>Settings dialog. Changes apply to the <see cref="AppSettings"/> instance when OK is pressed.</summary>
public sealed class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly List<ExternalTool> _tools;

    private readonly ComboBox _theme = new() { ItemsSource = new[] { "Follow system", "Light", "Dark" }, Width = 200 };
    private readonly ComboBox _treeStyle = new()
    {
        ItemsSource = new[] { "Detailed (name and host on two lines)", "Compact (one line with protocol badge)", "Names only (smallest)" },
        Width = 360,
    };
    private readonly ComboBox _size = new() { ItemsSource = new[] { "Automatic (compact on small or high-DPI screens)", "Compact", "Standard" }, Width = 360 };
    private readonly CheckBox _autoSave = new() { Content = "Save changes automatically" };
    private readonly CheckBox _openLast = new() { Content = "Open the last connections file on startup" };
    private readonly CheckBox _embed = new() { Content = "Open SSH, Telnet and VNC connections in tabs (built-in clients)" };
    private readonly CheckBox _embedRdp = new() { Content = "Open RDP connections in tabs (Windows and Linux)" };
    private readonly CheckBox _embedWeb = new() { Content = "Open web pages (HTTP/HTTPS) in tabs" };
    private readonly ComboBox _rdpClient = new()
    {
        ItemsSource = new[]
        {
            "Automatic: built-in when included (recommended)",
            "Built-in (FreeRDP included with MannyConnect, in a tab)",
            OperatingSystem.IsMacOS() ? "External: Windows App, in its own window" : "External: xfreerdp installed on this computer",
        },
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };
    private readonly CheckBox _checkUpdates = new() { Content = "Check GitHub for new versions (once a day; never downloads anything)" };
    private readonly TextBox _termFont = new();
    private readonly ComboBox _pasteWarning = new()
    {
        ItemsSource = new[] { "When the server doesn't protect pastes (recommended)", "Always", "Never" },
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };
    private readonly CheckBox _trimNewline = new() { Content = "Don't run single-line pastes that end with a newline" };
    private readonly NumericUpDown _termSize = new() { Minimum = 8, Maximum = 32, Increment = 1, FormatString = "0", Width = 140, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox _putty = new() { PlaceholderText = "Auto-detect" };
    private readonly CheckBox _preferPutty = new() { Content = "Use PuTTY for SSH when it's installed (otherwise Windows OpenSSH)" };
    private readonly CheckBox _cleanupCreds = new() { Content = "Remove saved RDP credentials from Windows Credential Manager after connecting" };
    private readonly TextBox _vnc = new() { PlaceholderText = "Auto-detect" };
    private readonly TextBox _freerdp = new() { PlaceholderText = "Auto-detect (xfreerdp3, xfreerdp, wlfreerdp)" };
    private readonly TextBox _terminal = new() { PlaceholderText = "Auto-detect, e.g.  gnome-terminal --wait -- {cmd}" };

    private readonly ListBox _toolList = new() { Height = 220 };
    private readonly TextBox _toolName = new();
    private readonly TextBox _toolFile = new();
    private readonly TextBox _toolArgs = new();
    private readonly CheckBox _toolWait = new() { Content = "Wait for it to exit (when run before connecting)" };
    private ExternalTool? _editing;

    public SettingsWindow(AppSettings settings)
    {
        _settings = settings;
        _tools = settings.ExternalTools.Select(t => new ExternalTool
        {
            DisplayName = t.DisplayName, FileName = t.FileName, Arguments = t.Arguments, WaitForExit = t.WaitForExit,
        }).ToList();

        Title = "Settings";
        Width = 720;
        Height = 620;
        MinWidth = 600;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        _theme.SelectedIndex = (int)settings.Theme;
        _size.SelectedIndex = (int)settings.InterfaceSize;
        _treeStyle.SelectedIndex = (int)settings.TreeStyle;
        _autoSave.IsChecked = settings.AutoSave;
        _openLast.IsChecked = settings.OpenLastFileOnStartup;
        _embed.IsChecked = settings.EmbedSessions;
        _embedRdp.IsChecked = settings.EmbedRdp;
        _embedWeb.IsChecked = settings.EmbedWeb;
        _rdpClient.SelectedIndex = (int)settings.RdpClient;
        _checkUpdates.IsChecked = settings.CheckForUpdates && !Policy.Current.DisableUpdateCheck;
        _checkUpdates.IsEnabled = !Policy.Current.DisableUpdateCheck;
        _termFont.Text = settings.TerminalFontFamily;
        _pasteWarning.SelectedIndex = (int)settings.MultiLinePasteWarning;
        if (Policy.Current.ForcePasteWarning) { _pasteWarning.SelectedIndex = 1; _pasteWarning.IsEnabled = false; }
        _trimNewline.IsChecked = settings.TrimTrailingNewlineOnPaste;
        _termSize.Value = (decimal)settings.TerminalFontSize;
        _putty.Text = settings.PuttyPath;
        _preferPutty.IsChecked = settings.PreferPutty;
        _cleanupCreds.IsChecked = settings.CleanupRdpCredentials;
        _vnc.Text = settings.VncViewerPath;
        _freerdp.Text = settings.FreeRdpPath;
        _terminal.Text = settings.TerminalCommand;

        var tabs = new TabControl { Margin = new Thickness(16, 8, 16, 0) };
        tabs.Classes.Add("panel");
        tabs.Items.Add(new TabItem { Header = "General", Content = Scroll(GeneralPage()) });
        tabs.Items.Add(new TabItem { Header = "Clients", Content = Scroll(ClientsPage()) });
        tabs.Items.Add(new TabItem { Header = "External tools", Content = Scroll(ToolsPage()) });

        var ok = new Button { Content = "Save", IsDefault = true, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Classes.Add("accent");
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => { Apply(); Close(); };
        cancel.Click += (_, _) => Close();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(16, 12, 16, 16),
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);

        var root = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(tabs);
        Content = root;
    }

    private static ScrollViewer Scroll(Control c) => new() { Content = c, Padding = new Thickness(0, 8, 8, 8) };

    private static TextBlock Label(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) };

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12 };

    private Control GeneralPage()
    {
        var p = new StackPanel { Spacing = 8 };
        if (Policy.Current.IsActive)
            p.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse("#302F6FEB")),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6),
                Child = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"Some settings are managed by your organisation ({Policy.Current.Source}): {Policy.Current.Describe()}.",
                },
            });
        p.Children.Add(Label("Theme"));
        p.Children.Add(_theme);
        p.Children.Add(Label("Interface size"));
        p.Children.Add(_size);
        p.Children.Add(Label("Connection tree"));
        p.Children.Add(_treeStyle);
        p.Children.Add(Note("Compact and names-only fit far more connections on screen; the host is shown when you hover over an entry. Also in View → Connection tree."));
        p.Children.Add(Label("Files"));
        p.Children.Add(_autoSave);
        p.Children.Add(_openLast);
        p.Children.Add(_checkUpdates);
        p.Children.Add(Label("Sessions"));
        p.Children.Add(_embed);
        p.Children.Add(_embedRdp);
        p.Children.Add(_embedWeb);
        p.Children.Add(Note("When off, connections open in their own client window. RDP tabs use Microsoft's Remote Desktop control on Windows. " +
                            "Web tabs use the system's browser engine (Edge WebView2, Safari's WebKit or WebKitGTK); without it, pages " +
                            "open in your default browser. SSH connections that name a saved PuTTY session still open in PuTTY on Windows."));
        if (!OperatingSystem.IsWindows())
        {
            p.Children.Add(Label("RDP client"));
            p.Children.Add(_rdpClient);
            var included = Core.Launching.RdpHelper.Find() is not null;
            p.Children.Add(Note((included
                                    ? "This copy of MannyConnect includes the built-in client. "
                                    : "This copy of MannyConnect doesn't include the built-in client, so the external one is used. ") +
                                "The built-in client always opens in a tab and needs nothing else installed. " +
                                (OperatingSystem.IsMacOS()
                                    ? "The external client is Microsoft's Windows App, in its own window."
                                    : "The external client is xfreerdp (sudo apt install freerdp3-x11), in a tab when \"Open RDP connections in tabs\" is on.")));
        }
        p.Children.Add(Label("Pasting into terminals"));
        p.Children.Add(Note("Ask before pasting several lines:"));
        p.Children.Add(_pasteWarning);
        p.Children.Add(_trimNewline);
        p.Children.Add(Note("Modern shells (bash 5.1+, zsh, fish) protect pastes themselves (bracketed paste): nothing runs until you press Enter. " +
                            "Network devices and older servers don't, so each pasted line runs immediately."));
        p.Children.Add(Label("Terminal font"));
        p.Children.Add(_termFont);
        p.Children.Add(_termSize);
        p.Children.Add(Note("Applies to newly opened terminal tabs. List several fonts separated by commas; the first one installed is used."));
        p.Children.Add(Note($"Settings are stored in {AppSettings.FilePath}"));
        return p;
    }

    private Control PathRow(TextBox box, string title)
    {
        var browse = new Button { Content = "Browse…", Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) box.Text = path;
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(box);
        Grid.SetColumn(browse, 1);
        grid.Children.Add(browse);
        return grid;
    }

    private Control ClientsPage()
    {
        var p = new StackPanel { Spacing = 8 };
        p.Children.Add(Note("Leave paths empty to auto-detect. Each connection opens in the protocol's native client."));

        p.Children.Add(Label("Windows"));
        p.Children.Add(Note("RDP uses the built-in Remote Desktop client (mstsc). SSH, Telnet and rlogin use PuTTY if found, otherwise OpenSSH / telnet."));
        p.Children.Add(PathRow(_putty, "Locate putty.exe"));
        p.Children.Add(_preferPutty);
        p.Children.Add(_cleanupCreds);

        p.Children.Add(Label("Linux"));
        p.Children.Add(Note("RDP uses FreeRDP; SSH and Telnet open in your terminal. Use {cmd} where the command should go."));
        p.Children.Add(PathRow(_freerdp, "Locate FreeRDP"));
        p.Children.Add(_terminal);

        p.Children.Add(Label("VNC viewer (all platforms)"));
        p.Children.Add(Note("TigerVNC, RealVNC, TightVNC and UltraVNC are detected automatically. On macOS, Screen Sharing is used when this is empty."));
        p.Children.Add(PathRow(_vnc, "Locate VNC viewer"));

        p.Children.Add(Label("macOS"));
        p.Children.Add(Note("With the external RDP client, a .rdp file opens in Windows App (Microsoft Remote Desktop); SSH and Telnet open in Terminal."));
        return p;
    }

    private Control ToolsPage()
    {
        var p = new StackPanel { Spacing = 8 };
        p.Children.Add(Note("External tools can be run from the Tools menu, used as a connection's protocol (External App), " +
                            "or run before/after connecting. Variables: %HOSTNAME% %PORT% %USERNAME% %PASSWORD% %DOMAIN% " +
                            "%DESCRIPTION% %MACADDRESS% %USERFIELD% %NAME%, plus environment variables."));

        var add = new Button { Content = "Add" };
        var remove = new Button { Content = "Remove" };
        var import = new Button { Content = "Import from mRemoteNG" };
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        bar.Children.Add(add);
        bar.Children.Add(remove);
        bar.Children.Add(import);
        p.Children.Add(bar);

        _toolList.ItemsSource = _tools.ToList();
        p.Children.Add(_toolList);

        var form = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("120,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto"),
            RowSpacing = 6,
        };
        void AddRow(int row, string label, Control editor)
        {
            var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(l, row);
            Grid.SetRow(editor, row);
            Grid.SetColumn(editor, 1);
            form.Children.Add(l);
            form.Children.Add(editor);
        }
        AddRow(0, "Name", _toolName);
        AddRow(1, "Program", PathRow(_toolFile, "Choose program"));
        AddRow(2, "Arguments", _toolArgs);
        AddRow(3, "", _toolWait);
        p.Children.Add(form);
        SetToolEditorEnabled(false);

        _toolList.SelectionChanged += (_, _) =>
        {
            CommitTool();
            _editing = _toolList.SelectedItem as ExternalTool;
            SetToolEditorEnabled(_editing is not null);
            _toolName.Text = _editing?.DisplayName ?? "";
            _toolFile.Text = _editing?.FileName ?? "";
            _toolArgs.Text = _editing?.Arguments ?? "";
            _toolWait.IsChecked = _editing?.WaitForExit ?? false;
        };
        _toolName.LostFocus += (_, _) => { CommitTool(); RefreshToolList(); };

        add.Click += (_, _) =>
        {
            CommitTool();
            var t = new ExternalTool { DisplayName = "New tool" };
            _tools.Add(t);
            RefreshToolList(t);
        };
        remove.Click += (_, _) =>
        {
            if (_toolList.SelectedItem is ExternalTool t)
            {
                _editing = null;
                _tools.Remove(t);
                RefreshToolList();
            }
        };
        import.Click += (_, _) =>
        {
            CommitTool();
            var imported = AppSettings.ImportMRemoteNgExternalTools().ToList();
            foreach (var t in imported.Where(t => _tools.All(x => x.DisplayName != t.DisplayName))) _tools.Add(t);
            RefreshToolList();
        };
        return p;
    }

    private void SetToolEditorEnabled(bool enabled)
    {
        _toolName.IsEnabled = _toolFile.IsEnabled = _toolArgs.IsEnabled = _toolWait.IsEnabled = enabled;
    }

    private void CommitTool()
    {
        if (_editing is null) return;
        _editing.DisplayName = string.IsNullOrWhiteSpace(_toolName.Text) ? "Tool" : _toolName.Text.Trim();
        _editing.FileName = _toolFile.Text ?? "";
        _editing.Arguments = _toolArgs.Text ?? "";
        _editing.WaitForExit = _toolWait.IsChecked == true;
    }

    private void RefreshToolList(ExternalTool? select = null)
    {
        var keep = select ?? _editing;
        _toolList.ItemsSource = _tools.ToList();
        _toolList.SelectedItem = keep;
    }

    private void Apply()
    {
        CommitTool();
        _settings.Theme = (ThemeChoice)Math.Max(0, _theme.SelectedIndex);
        _settings.InterfaceSize = (InterfaceSize)Math.Max(0, _size.SelectedIndex);
        _settings.TreeStyle = (TreeStyle)Math.Max(0, _treeStyle.SelectedIndex);
        _settings.AutoSave = _autoSave.IsChecked == true;
        _settings.OpenLastFileOnStartup = _openLast.IsChecked == true;
        _settings.EmbedSessions = _embed.IsChecked == true;
        _settings.EmbedRdp = _embedRdp.IsChecked == true;
        _settings.EmbedWeb = _embedWeb.IsChecked == true;
        _settings.RdpClient = (RdpClientChoice)Math.Max(0, _rdpClient.SelectedIndex);
        if (!Policy.Current.DisableUpdateCheck) _settings.CheckForUpdates = _checkUpdates.IsChecked == true;
        if (!string.IsNullOrWhiteSpace(_termFont.Text)) _settings.TerminalFontFamily = _termFont.Text.Trim();
        _settings.TerminalFontSize = (double)(_termSize.Value ?? 14);
        _settings.MultiLinePasteWarning = (PasteWarning)Math.Max(0, _pasteWarning.SelectedIndex);
        _settings.TrimTrailingNewlineOnPaste = _trimNewline.IsChecked == true;
        _settings.PuttyPath = _putty.Text?.Trim() ?? "";
        _settings.PreferPutty = _preferPutty.IsChecked == true;
        _settings.CleanupRdpCredentials = _cleanupCreds.IsChecked == true;
        _settings.VncViewerPath = _vnc.Text?.Trim() ?? "";
        _settings.FreeRdpPath = _freerdp.Text?.Trim() ?? "";
        _settings.TerminalCommand = _terminal.Text?.Trim() ?? "";
        _settings.ExternalTools.Clear();
        _settings.ExternalTools.AddRange(_tools);
        _settings.Save();
    }
}
