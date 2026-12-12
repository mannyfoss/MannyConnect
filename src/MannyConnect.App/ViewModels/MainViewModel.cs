using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MannyConnect.App.Sessions;
using MannyConnect.App.Views;
using MannyConnect.Core.Security;
using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;
using MannyConnect.Core.Serialization;
using MannyConnect.Core.Settings;

namespace MannyConnect.App.ViewModels;

public sealed record LogEntry(string Time, string Level, string Message);

public partial class MainViewModel : ObservableObject, ISessionPrompter
{
    private readonly DispatcherTimer _autoSaveTimer;
    private readonly DispatcherTimer _tickTimer;
    private Window? _window;
    private bool _backupMade;

    public MainViewModel(AppSettings settings)
    {
        Settings = settings;
        Launcher = new Launcher(settings);
        Launcher.Log += msg => Dispatcher.UIThread.Post(() => AddLog("Info", msg));

        _file = new ConnectionFile();
        _file.Root.TreeChanged += OnTreeChanged;

        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _autoSaveTimer.Tick += (_, _) =>
        {
            _autoSaveTimer.Stop();
            if (Settings.AutoSave && IsDirty && File.FilePath is not null) SaveInternal(File.FilePath, quiet: true);
        };

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tickTimer.Tick += (_, _) =>
        {
            foreach (var s in Sessions.Where(s => s.IsRunning)) s.Tick();
        };
        _tickTimer.Start();

        QuickConnectProtocol = QuickConnectProtocols[0];
        KnownHosts = new KnownHosts(AppSettings.KnownHostsFile);
        WebCertificates = new WebCertificateTrust(AppSettings.TrustedWebCertificatesFile);
        Home = new HomeTab(this);
        Tabs.Add(Home);
        _selectedTab = Home;
        Home.IsSelected = true;
    }

    public KnownHosts KnownHosts { get; }

    /// <summary>Certificates the user chose to trust in web tabs.</summary>
    public WebCertificateTrust WebCertificates { get; }

    public AppSettings Settings { get; }
    public Launcher Launcher { get; }

    // =================================================================================== state

    [ObservableProperty] private ConnectionFile _file;
    [ObservableProperty] private ConnectionNode? _selectedNode;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _showAllProperties;
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private string _statusText = "Ready";
    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private string _quickConnectText = "";
    [ObservableProperty] private Choice _quickConnectProtocol;

    public ObservableCollection<ConnectionNode> Nodes => File.Root.Children;
    public ObservableCollection<PropertyGroup> PropertyGroups { get; } = new();
    public ObservableCollection<DocumentTab> Tabs { get; } = new();
    public HomeTab Home { get; }

    [ObservableProperty] private DocumentTab? _selectedTab;
    public ObservableCollection<Session> Sessions { get; } = new();
    public ObservableCollection<LogEntry> LogEntries { get; } = new();
    public ObservableCollection<string> RecentFiles { get; } = new();

    public IReadOnlyList<Choice> QuickConnectProtocols { get; } = new[]
    {
        ProtocolType.RDP, ProtocolType.SSH2, ProtocolType.VNC, ProtocolType.Telnet, ProtocolType.HTTPS, ProtocolType.HTTP,
    }.Select(p => new Choice(p.ToString(), ProtocolInfo.DisplayName(p))).ToArray();

    public bool HasSelection => SelectedNode is not null;
    public string PropertiesHeader => SelectedNode is null ? "Start" : SelectedNode.IsFolder ? "Folder" : "Properties";
    public bool HasSessions => Sessions.Count > 0;

    public string PropertiesHint => SelectedNode is { IsFolder: true }
        ? "Values set here are passed to anything inside that inherits them (link icon). Changes save automatically."
        : "Link icon = inherit the value from the parent folder. Changes save automatically.";
    public bool IsConnectionSelected => SelectedNode is { IsFolder: false };
    public bool ShowWelcome => SelectedNode is null;
    public bool HasNoConnections => Nodes.Count == 0;
    public bool MRemoteNgFileExists => System.IO.File.Exists(AppSettings.MRemoteNgConnectionsFile) &&
                                       !string.Equals(File.FilePath, AppSettings.MRemoteNgConnectionsFile, StringComparison.OrdinalIgnoreCase);
    public string MRemoteNgFilePath => AppSettings.MRemoteNgConnectionsFile;

    public int RunningSessionCount => Sessions.Count(s => s.IsRunning);
    public string SessionsHeader => RunningSessionCount > 0 ? $"Sessions ({RunningSessionCount})" : "Sessions";
    public int LogCount => Math.Min(LogEntries.Count(e => e.Level != "Info"), 99);
    public string LogHeader => LogEntries.Count > 0 ? $"Log ({LogEntries.Count})" : "Log";

    public string WindowTitle
    {
        get
        {
            var name = File.FilePath is null ? "Untitled" : Path.GetFileName(File.FilePath);
            return $"{(IsDirty && !Settings.AutoSave ? "• " : "")}{name} — MannyConnect";
        }
    }

    public string FileInfoText
    {
        get
        {
            var count = File.Root.CountConnections();
            var parts = new List<string> { File.FilePath ?? "Not saved yet", count == 1 ? "1 connection" : $"{count} connections" };
            parts.Add(File.Format == FileFormat.MannyConnect ? "MannyConnect format" : "mRemoteNG format");
            if (File.IsPasswordProtected) parts.Add("password protected");
            if (File.FullFileEncryption) parts.Add("fully encrypted");
            return string.Join("  ·  ", parts);
        }
    }

    public bool IsPasswordProtected => File.IsPasswordProtected;

    /// <summary>True when the file holds saved passwords but has no file password of its own.</summary>
    public bool PolicyActive => Policy.Current.IsActive;
    public string PolicyText => $"Managed by your organisation: {Policy.Current.Describe()}.";

    public bool ShowUnprotectedWarning => File.Format == FileFormat.MRemoteNG && !File.IsPasswordProtected && !Policy.Current.DisableSavingPasswords && File.Root.Descendants().Any(n =>
        !string.IsNullOrEmpty(n.GetOwn("Password")) || !string.IsNullOrEmpty(n.GetOwn("RDGatewayPassword")) ||
        !string.IsNullOrEmpty(n.GetOwn("VNCProxyPassword")));

    /// <summary>True for MannyConnect (.mcxml) files, which always need a password and are always fully encrypted.</summary>
    private bool IsMcxmlFile => File.Format == FileFormat.MannyConnect ||
                                (File.FilePath is { } p && McxmlSerializer.IsMcxmlPath(p));

    public bool FullFileEncryption
    {
        get => File.FullFileEncryption || IsMcxmlFile;
        set
        {
            if (IsMcxmlFile)
            {
                if (!value) AddLog("Info", "MannyConnect (.mcxml) files are always fully encrypted.");
                OnPropertyChanged();
                return;
            }
            if (File.FullFileEncryption == value) return;
            File.FullFileEncryption = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FileInfoText));
            MarkDirty();
        }
    }

    public bool AutoSave
    {
        get => Settings.AutoSave;
        set
        {
            Settings.AutoSave = value;
            Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(WindowTitle));
            if (value && IsDirty) _autoSaveTimer.Start();
        }
    }

    // =================================================================================== startup

    public void Attach(Window window)
    {
        _window = window;
        RefreshRecent();
        window.Opened += async (_, _) => await StartupAsync();
    }

    private async Task StartupAsync()
    {
        AddLog("Info", $"MannyConnect started on {System.Runtime.InteropServices.RuntimeInformation.OSDescription}.");
        if (Policy.Current.IsActive)
            AddLog("Info", $"Organisation policy ({Policy.Current.Source}): {Policy.Current.Describe()}.");
        _ = AutoCheckForUpdatesAsync();
        if (Program.StartupFile is { } startupFile)
        {
            await OpenFileAsync(startupFile);
            await ConnectStartupConnectionsAsync();
            return;
        }
        if (Settings.OpenLastFileOnStartup && Settings.LastFile is { } last && System.IO.File.Exists(last))
        {
            await OpenFileAsync(last);
            await ConnectStartupConnectionsAsync();
            return;
        }

        if (System.IO.File.Exists(AppSettings.DefaultConnectionsFile))
        {
            await OpenFileAsync(AppSettings.DefaultConnectionsFile);
            return;
        }

        // Fresh start: an empty file in the app folder. The welcome page offers mRemoteNG import.
        File.FilePath = AppSettings.DefaultConnectionsFile;
        RaiseFileChanged();
    }

    private async Task ConnectStartupConnectionsAsync()
    {
        foreach (var name in Program.StartupConnections)
        {
            var node = File.Root.Descendants().FirstOrDefault(n => !n.IsFolder &&
                           (string.Equals(n.Path.Replace(" / ", "/"), name.Trim('/'), StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase)));
            if (node is null)
            {
                AddLog("Warning", $"--connect: no connection named \"{name}\".");
                continue;
            }
            SelectedNode = node;
            await Connect(node);
        }
    }

    // =================================================================================== file commands

    [RelayCommand]
    private async Task NewFile()
    {
        if (!await ConfirmDiscardAsync()) return;
        var path = await PickSaveFileAsync("Create connections file", "connections.mcxml");
        if (path is null) return;
        SetFile(new ConnectionFile { FilePath = path });
        SaveInternal(path, quiet: false);
    }

    [RelayCommand]
    private async Task OpenFile()
    {
        if (_window is null || !await ConfirmDiscardAsync()) return;
        var files = await _window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open connections file",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Connection files (*.mcxml, *.xml)") { Patterns = new[] { "*.mcxml", "*.xml" } },
                FilePickerFileTypes.All,
            },
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null) await OpenFileAsync(path);
    }

    [RelayCommand]
    private async Task OpenRecent(string path)
    {
        if (!await ConfirmDiscardAsync()) return;
        if (!System.IO.File.Exists(path))
        {
            Settings.RecentFiles.Remove(path);
            Settings.Save();
            RefreshRecent();
            AddLog("Warning", $"{path} no longer exists.");
            return;
        }
        await OpenFileAsync(path);
    }

    [RelayCommand]
    private async Task OpenMRemoteNg()
    {
        if (!await ConfirmDiscardAsync()) return;
        await OpenFileAsync(AppSettings.MRemoteNgConnectionsFile);
    }

    [RelayCommand]
    private async Task ImportFile()
    {
        if (_window is null) return;
        var files = await _window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import connections (adds them to the current file)",
            AllowMultiple = true,
            FileTypeFilter = new[] { new FilePickerFileType("mRemoteNG connection files (*.xml)") { Patterns = new[] { "*.xml" } } },
        });
        foreach (var f in files)
        {
            var path = f.TryGetLocalPath();
            if (path is null) continue;
            try
            {
                var imported = await Task.Run(() => ConfConsSerializer.Load(path, a => PromptPasswordBlocking(path, a)));
                var folder = new ConnectionNode($"Imported – {Path.GetFileNameWithoutExtension(path)}", isFolder: true) { IsExpanded = true };
                foreach (var child in imported.Root.Children.ToList()) folder.Add(child);
                File.Root.Add(folder);
                AddLog("Info", $"Imported {folder.CountConnections()} connections from {path}.");
            }
            catch (PasswordCancelledException) { AddLog("Warning", $"Import of {path} cancelled."); }
            catch (Exception ex) { await ShowErrorAsync("Import failed", ex.Message); }
        }
        OnPropertyChanged(nameof(HasNoConnections));
    }

    [RelayCommand]
    private void Save()
    {
        if (File.FilePath is null) { _ = SaveAs(); return; }
        SaveInternal(File.FilePath, quiet: false);
    }

    [RelayCommand]
    private async Task SaveAs()
    {
        var suggested = File.FilePath is null ? "connections.mcxml" : Path.GetFileName(File.FilePath);
        var path = await PickSaveFileAsync("Save connections as", suggested);
        if (path is null) return;
        _backupMade = false;
        SaveInternal(path, quiet: false);
        Settings.AddRecent(path);
        Settings.Save();
        RefreshRecent();
    }

    [RelayCommand]
    private void ToggleAutoSave() => AutoSave = !AutoSave;

    [RelayCommand]
    private void ToggleFullFileEncryption() => FullFileEncryption = !FullFileEncryption;

    [RelayCommand]
    private async Task SetFilePassword()
    {
        if (_window is null) return;
        var result = await Dialogs.SetFilePassword(_window, File.IsPasswordProtected, allowRemove: !IsMcxmlFile);
        if (result is { Length: 0 } && IsMcxmlFile) return; // .mcxml files can't be unprotected
        if (result is null) return;
        File.CustomPassword = result.Length == 0 ? null : result;
        // Everything is re-encrypted with the new key anyway, so bring older files up to the current strength.
        File.KdfIterations = Math.Max(File.KdfIterations, ConnectionFile.DefaultKdfIterations);
        AddLog("Info", result.Length == 0 ? "Password protection removed." : "Password protection set.");
        OnPropertyChanged(nameof(IsPasswordProtected));
        OnPropertyChanged(nameof(ShowUnprotectedWarning));
        OnPropertyChanged(nameof(FileInfoText));
        MarkDirty();
        var pending = _pendingPasswordSavePath;
        _pendingPasswordSavePath = null;
        if (pending is not null && File.IsPasswordProtected)
        {
            SaveInternal(pending, quiet: false);
            Settings.AddRecent(pending);
            Settings.Save();
            RefreshRecent();
            RaiseFileChanged();
        }
        else if (File.FilePath is not null) SaveInternal(File.FilePath, quiet: true);
    }

    private async Task OpenFileAsync(string path)
    {
        try
        {
            StatusText = $"Opening {Path.GetFileName(path)}…";
            var file = await Task.Run(() => ConfConsSerializer.Load(path, attempt => PromptPasswordBlocking(path, attempt)));
            SetFile(file);
            Settings.AddRecent(path);
            Settings.Save();
            RefreshRecent();
            AddLog("Info", $"Opened {path} ({file.Root.CountConnections()} connections, format {file.LoadedVersion:0.0}).");
            if (file.UnreadableSecrets > 0)
                AddLog("Warning", $"{file.UnreadableSecrets} saved password(s) in this file couldn't be decrypted (damaged or changed outside MannyConnect) and were left empty.");
            if (file.Format == FileFormat.MannyConnect && file.WasUnencrypted)
            {
                AddLog("Warning", "This MannyConnect file was saved by an older version without full encryption" +
                                  (file.IsPasswordProtected ? "" : " or a file password") +
                                  ". It will be fully encrypted the next time it's saved" +
                                  (file.IsPasswordProtected ? "." : "; set a file password to save it."));
                if (file.IsPasswordProtected) MarkDirty();
                else Dispatcher.UIThread.Post(() => SetFilePasswordCommand.Execute(null));
            }
            if (ShowUnprotectedWarning)
                AddLog("Warning", "This file contains saved passwords but has no file password. Without one, the passwords are " +
                                  "encrypted with mRemoteNG's publicly known default key. Convert the file to MannyConnect format (File → Convert…) or set a file password.");
            StatusText = "Ready";
        }
        catch (PasswordCancelledException)
        {
            StatusText = "Ready";
            AddLog("Warning", $"Opening {path} was cancelled.");
        }
        catch (Exception ex)
        {
            StatusText = "Ready";
            AddLog("Error", $"Could not open {path}: {ex.Message}");
            await ShowErrorAsync("Couldn't open the file", ex.Message);
        }
    }

    private string? PromptPasswordBlocking(string path, int attempt)
    {
        if (_window is null) return null;
        return Dispatcher.UIThread.InvokeAsync(() => Dialogs.PromptPassword(_window,
                "Password required",
                $"\"{Path.GetFileName(path)}\" is password protected. Enter its password to open it.",
                attempt > 1 ? "That password didn't work. Try again." : null))
            .GetAwaiter().GetResult();
    }

    private void SetFile(ConnectionFile file)
    {
        File.Root.TreeChanged -= OnTreeChanged;
        File = file;
        File.Root.TreeChanged += OnTreeChanged;
        _backupMade = false;
        SelectedNode = null;
        IsDirty = false;
        SearchText = "";
        RaiseFileChanged();
    }

    private void RaiseFileChanged()
    {
        OnPropertyChanged(nameof(Nodes));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(FileInfoText));
        OnPropertyChanged(nameof(IsPasswordProtected));
        OnPropertyChanged(nameof(ShowUnprotectedWarning));
        OnPropertyChanged(nameof(FullFileEncryption));
        OnPropertyChanged(nameof(HasNoConnections));
        OnPropertyChanged(nameof(MRemoteNgFileExists));
    }

    private bool _askedForRequiredPassword;

    private void SaveInternal(string path, bool quiet)
    {
        if (Policy.Current.RequireFilePassword && !File.IsPasswordProtected)
        {
            StatusText = "Not saved: your organisation requires a file password";
            if (!_askedForRequiredPassword)
            {
                _askedForRequiredPassword = true;
                AddLog("Warning", "Your organisation's policy requires connection files to have a password. Set one to save your changes.");
                Dispatcher.UIThread.Post(() => SetFilePasswordCommand.Execute(null));
            }
            return;
        }
        try
        {
            ConfConsSerializer.Save(File, path, makeBackup: !_backupMade);
            _backupMade = true;
            IsDirty = false;
            StatusText = $"Saved {DateTime.Now:HH:mm:ss}";
            if (!quiet) AddLog("Info", $"Saved {path}.");
            OnPropertyChanged(nameof(WindowTitle));
            OnPropertyChanged(nameof(FileInfoText));
        }
        catch (FilePasswordRequiredException ex)
        {
            StatusText = "Not saved: MannyConnect files need a file password";
            if (_pendingPasswordSavePath != path)
            {
                _pendingPasswordSavePath = path;
                AddLog("Warning", ex.Message);
                Dispatcher.UIThread.Post(() => SetFilePasswordCommand.Execute(null));
            }
        }
        catch (Exception ex)
        {
            AddLog("Error", $"Saving failed: {ex.Message}");
            StatusText = "Saving failed – see Log";
        }
    }

    /// <summary>An .mcxml save waiting for the user to set a file password.</summary>
    private string? _pendingPasswordSavePath;

    [RelayCommand]
    private async Task ConvertToMcxml()
    {
        if (_window is null) return;
        if (File.Format == FileFormat.MannyConnect && File.FilePath is not null)
        {
            await Dialogs.Message(_window, "MannyConnect format", "This file is already in MannyConnect's format.");
            return;
        }
        var ok = await Dialogs.Confirm(_window, "Convert to MannyConnect format",
            "MannyConnect's own format (.mcxml) protects saved passwords much more strongly than mRemoteNG's: " +
            "Argon2id key derivation and AES-256 encryption, with no publicly known default key. It needs a file password.\n\n" +
            "A copy is saved as .mcxml next to this file; the original stays as it is. mRemoteNG can't open .mcxml files, " +
            "so keep using the original (or File → Save as… an mRemoteNG file) for anyone still on mRemoteNG.",
            "Convert", "Cancel");
        if (ok != true) return;
        if (!File.IsPasswordProtected)
        {
            var pw = await Dialogs.SetFilePassword(_window, currentlyProtected: false);
            if (string.IsNullOrEmpty(pw)) return;
            File.CustomPassword = pw;
        }
        var target = File.FilePath is null ? null : Path.ChangeExtension(File.FilePath, ".mcxml");
        if (target is null || System.IO.File.Exists(target))
            target = await PickSaveFileAsync("Save as MannyConnect file", target is null ? "connections.mcxml" : Path.GetFileName(target));
        if (target is null) return;
        if (!McxmlSerializer.IsMcxmlPath(target)) target += McxmlSerializer.Extension;
        var original = File.FilePath;
        _backupMade = false;
        SaveInternal(target, quiet: true);
        if (File.Format != FileFormat.MannyConnect) return;
        Settings.AddRecent(target);
        Settings.Save();
        RefreshRecent();
        AddLog("Info", $"Converted to MannyConnect format: {target}" + (original is null ? "." : $" (the original {Path.GetFileName(original)} is unchanged)."));
        RaiseFileChanged();
        await Dialogs.Message(_window, "Converted", $"Saved as {Path.GetFileName(target)}. MannyConnect will open this file from now on.");
    }

    private static readonly FilePickerFileType McxmlFileType =
        new("MannyConnect file, stronger encryption (*.mcxml)") { Patterns = new[] { "*.mcxml" } };
    private static readonly FilePickerFileType MRemoteNgFileType =
        new("mRemoteNG connection file (*.xml)") { Patterns = new[] { "*.xml" } };

    /// <summary>A save dialog for other file types (session output, screenshots, the log).</summary>
    public async Task<string?> PickSaveFileAsync(string title, string suggestedName, FilePickerFileType type)
    {
        if (_window is null) return null;
        var file = await _window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = Path.GetExtension(suggestedName).TrimStart('.'),
            ShowOverwritePrompt = true,
            FileTypeChoices = new[] { type },
        });
        return file?.TryGetLocalPath();
    }

    /// <summary>True (and says so in the status bar) when policy turns SFTP file transfer off.</summary>
    public bool IsFileTransferBlocked()
    {
        if (!Policy.Current.DisableFileTransfer) return false;
        StatusText = "File transfer is turned off by your organisation's policy.";
        return true;
    }

    /// <summary>A save dialog with no file type filter (SFTP downloads).</summary>
    public async Task<string?> PickSaveAnyFileAsync(string title, string suggestedName)
    {
        if (_window is null) return null;
        var file = await _window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    /// <summary>An open dialog for one or more files of any type (SFTP uploads).</summary>
    public async Task<IReadOnlyList<string>> PickOpenFilesAsync(string title)
    {
        if (_window is null) return Array.Empty<string>();
        var files = await _window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = true });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    /// <summary>A folder picker (SFTP downloads of several items).</summary>
    public async Task<string?> PickFolderAsync(string title)
    {
        if (_window is null) return null;
        var folders = await _window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    /// <summary>Asks for a line of text, starting with <paramref name="initial"/>. Null if cancelled.</summary>
    public Task<string?> PromptTextAsync(string title, string label, string initial = "") =>
        _window is null ? Task.FromResult<string?>(null) : Dialogs.PromptText(_window, title, label, initial);

    [RelayCommand]
    private async Task SaveLog()
    {
        var path = await PickSaveFileAsync("Save log", $"MannyConnect log {DateTime.Now:yyyy-MM-dd HHmmss}.txt",
            new FilePickerFileType("Text file (*.txt)") { Patterns = new[] { "*.txt", "*.log" } });
        if (path is null) return;
        var lines = LogEntries.Reverse().Select(e => $"{e.Time}  {e.Level,-7}  {e.Message}");
        try
        {
            await System.IO.File.WriteAllLinesAsync(path, new[] { $"# MannyConnect {CurrentVersion.ToString(3)} log, saved {DateTime.Now:yyyy-MM-dd HH:mm:ss}", "" }.Concat(lines));
            StatusText = $"Saved log to {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Couldn't save the log", ex.Message);
        }
    }

    private async Task<string?> PickSaveFileAsync(string title, string suggestedName)
    {
        if (_window is null) return null;
        var file = await _window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = McxmlSerializer.IsMcxmlPath(suggestedName) ? "mcxml" : "xml",
            ShowOverwritePrompt = true,
            FileTypeChoices = McxmlSerializer.IsMcxmlPath(suggestedName)
                ? new[] { McxmlFileType, MRemoteNgFileType }
                : new[] { MRemoteNgFileType, McxmlFileType },
        });
        return file?.TryGetLocalPath();
    }

    /// <summary>When auto-save is off, asks whether to save unsaved changes. Returns false to abort.</summary>
    public async Task<bool> ConfirmDiscardAsync()
    {
        if (!IsDirty || _window is null) return true;
        if (Settings.AutoSave && File.FilePath is not null)
        {
            SaveInternal(File.FilePath, quiet: true);
            return true;
        }
        var answer = await Dialogs.Confirm(_window, "Save changes?",
            "Your connections have unsaved changes.", "Save", "Don't save", showCancel: true);
        if (answer is null) return false;
        if (answer == true)
        {
            if (File.FilePath is null)
            {
                await SaveAs();
                return !IsDirty;
            }
            SaveInternal(File.FilePath, quiet: true);
        }
        return true;
    }

    private void OnTreeChanged(object? sender, ConnectionNode e) => MarkDirty();

    private void MarkDirty()
    {
        IsDirty = true;
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(FileInfoText));
        OnPropertyChanged(nameof(HasNoConnections));
        OnPropertyChanged(nameof(ShowUnprotectedWarning));
        if (Settings.AutoSave)
        {
            _autoSaveTimer.Stop();
            _autoSaveTimer.Start();
        }
    }

    private void RefreshRecent()
    {
        RecentFiles.Clear();
        foreach (var r in Settings.RecentFiles) RecentFiles.Add(r);
    }

    // =================================================================================== tree editing

    private (ConnectionNode Parent, int Index) InsertionPoint()
    {
        var sel = SelectedNode;
        if (sel is null) return (File.Root, -1);
        if (sel.IsFolder) return (sel, -1);
        var parent = sel.Parent ?? File.Root;
        return (parent, parent.Children.IndexOf(sel) + 1);
    }

    [RelayCommand]
    private void NewConnection()
    {
        var (parent, index) = InsertionPoint();
        var node = new ConnectionNode(UniqueName(parent, "New connection"));
        if (!parent.IsRoot)
        {
            // If the folder carries credentials, new connections pick them up (toggle off per property).
            foreach (var key in new[] { "Username", "Password", "Domain" })
                if (!string.IsNullOrEmpty(parent.Get(key)))
                    node.SetInheritedRaw(key, true);
        }
        parent.Add(node, index);
        parent.IsExpanded = true;
        SelectedNode = node;
        SelectedTabIndex = 0;
        SelectedTab = Home;
        FocusNameRequested?.Invoke();
    }

    [RelayCommand]
    private void NewFolder()
    {
        var (parent, index) = InsertionPoint();
        var node = new ConnectionNode(UniqueName(parent, "New folder"), isFolder: true) { IsExpanded = true };
        parent.Add(node, index);
        parent.IsExpanded = true;
        SelectedNode = node;
        SelectedTab = Home;
        FocusNameRequested?.Invoke();
    }

    /// <summary>Raised when the view should focus the name box (after creating a node).</summary>
    public event Action? FocusNameRequested;

    private static string UniqueName(ConnectionNode parent, string baseName)
    {
        var name = baseName;
        for (var i = 2; parent.Children.Any(c => c.Name == name); i++) name = $"{baseName} {i}";
        return name;
    }

    [RelayCommand]
    private void Duplicate(ConnectionNode? node)
    {
        node ??= SelectedNode;
        if (node?.Parent is null) return;
        var parent = node.Parent;
        var copy = node.Clone(UniqueName(parent, node.Name + " (copy)"));
        parent.Add(copy, parent.Children.IndexOf(node) + 1);
        SelectedNode = copy;
    }

    [RelayCommand]
    private async Task Delete(ConnectionNode? node)
    {
        node ??= SelectedNode;
        if (node?.Parent is null || _window is null) return;
        var msg = node.IsFolder && node.Children.Count > 0
            ? $"Delete the folder \"{node.Name}\" and the {node.CountConnections()} connection(s) inside it?"
            : $"Delete \"{node.Name}\"?";
        var ok = await Dialogs.Confirm(_window, "Delete", msg, "Delete", "Cancel", destructive: true);
        if (ok != true) return;

        var parent = node.Parent;
        var index = parent.Children.IndexOf(node);
        parent.Remove(node);
        SelectedNode = parent.Children.Count > 0
            ? parent.Children[Math.Min(index, parent.Children.Count - 1)]
            : parent.IsRoot ? null : parent;
        AddLog("Info", $"Deleted \"{node.Name}\".");
    }

    [RelayCommand]
    private void MoveUp(ConnectionNode? node) => MoveBy(node ?? SelectedNode, -1);

    [RelayCommand]
    private void MoveDown(ConnectionNode? node) => MoveBy(node ?? SelectedNode, +1);

    private void MoveBy(ConnectionNode? node, int delta)
    {
        if (node?.Parent is null) return;
        var parent = node.Parent;
        var i = parent.Children.IndexOf(node);
        var j = i + delta;
        if (j < 0 || j >= parent.Children.Count) return;
        parent.Children.Move(i, j);
        parent.NotifyTreeChanged();
        SelectedNode = node;
    }

    [RelayCommand]
    private void SortFolder()
    {
        var folder = SelectedNode is { IsFolder: true } f ? f : SelectedNode?.Parent ?? File.Root;
        var sorted = folder.Children.OrderBy(c => c.IsFolder ? 0 : 1).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        for (var i = 0; i < sorted.Count; i++)
        {
            var cur = folder.Children.IndexOf(sorted[i]);
            if (cur != i) folder.Children.Move(cur, i);
        }
        folder.NotifyTreeChanged();
    }

    /// <summary>Drag and drop: move <paramref name="node"/> into a folder, or before/after a sibling.</summary>
    public bool MoveNode(ConnectionNode node, ConnectionNode? target, DropPosition position)
    {
        if (node.IsRoot || ReferenceEquals(node, target)) return false;
        ConnectionNode newParent;
        int index;
        if (target is null)
        {
            newParent = File.Root;
            index = -1;
        }
        else if (position == DropPosition.Inside && target.IsFolder)
        {
            newParent = target;
            index = -1;
        }
        else
        {
            newParent = target.Parent ?? File.Root;
            index = newParent.Children.IndexOf(target) + (position == DropPosition.After ? 1 : 0);
        }

        if (ReferenceEquals(node, newParent) || node.IsAncestorOf(newParent)) return false;

        if (ReferenceEquals(node.Parent, newParent))
        {
            var from = newParent.Children.IndexOf(node);
            if (index < 0) index = newParent.Children.Count;
            if (from < index) index--;
            if (from == index) return false;
            newParent.Children.Move(from, Math.Clamp(index, 0, newParent.Children.Count - 1));
            newParent.NotifyTreeChanged();
        }
        else
        {
            node.Parent?.Remove(node);
            newParent.Add(node, index);
            newParent.IsExpanded = true;
        }
        SelectedNode = node;
        return true;
    }

    [RelayCommand]
    private void ExpandAll() => SetExpanded(File.Root, true);

    [RelayCommand]
    private void CollapseAll() => SetExpanded(File.Root, false);

    private static void SetExpanded(ConnectionNode n, bool expanded)
    {
        foreach (var c in n.Children.Where(c => c.IsFolder))
        {
            c.IsExpanded = expanded;
            SetExpanded(c, expanded);
        }
    }

    // =================================================================================== selection & properties

    partial void OnSelectedNodeChanged(ConnectionNode? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsConnectionSelected));
        OnPropertyChanged(nameof(ShowWelcome));
        OnPropertyChanged(nameof(PropertiesHeader));
        OnPropertyChanged(nameof(PropertiesHint));
        RebuildProperties();
    }

    partial void OnShowAllPropertiesChanged(bool value) => RebuildProperties();

    private void RebuildProperties()
    {
        PropertyGroups.Clear();
        var node = SelectedNode;
        if (node is null) return;
        var protocol = node.Protocol;
        var showAll = ShowAllProperties || node.IsFolder;

        foreach (var category in Props.CategoryOrder)
        {
            var defs = Props.All.Where(p => p.Category == category && (showAll || p.AppliesTo(protocol))).ToList();
            if (defs.Count == 0) continue;
            var group = new PropertyGroup(category);
            foreach (var def in defs) group.Rows.Add(PropertyRow.Create(def, node, OnRowChanged));
            PropertyGroups.Add(group);
        }
    }

    private void OnRowChanged(PropertyRow row)
    {
        if (row.Def.Key == "Protocol")
        {
            Dispatcher.UIThread.Post(RebuildProperties);
            return;
        }
        foreach (var r in PropertyGroups.SelectMany(g => g.Rows))
            if (!ReferenceEquals(r, row)) r.Refresh();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var q = (SearchText ?? "").Trim();
        foreach (var c in File.Root.Children) Filter(c, q, parentMatched: false);
    }

    private static bool Filter(ConnectionNode node, string q, bool parentMatched)
    {
        var selfMatch = q.Length == 0 || parentMatched ||
                        node.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
                        node.GetOwn("Hostname").Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
                        node.GetOwn("Description").Contains(q, StringComparison.CurrentCultureIgnoreCase);
        var childMatch = false;
        foreach (var c in node.Children)
            if (Filter(c, q, selfMatch && q.Length > 0 && node.IsFolder)) childMatch = true;
        node.IsVisible = selfMatch || childMatch;
        if (q.Length > 0 && childMatch) node.IsExpanded = true;
        return node.IsVisible;
    }

    /// <summary>First visible connection, for Enter in the search box.</summary>
    public ConnectionNode? FirstSearchResult() =>
        File.Root.Descendants().FirstOrDefault(n => !n.IsFolder && n.IsVisible);

    // =================================================================================== connecting

    [RelayCommand]
    private async Task Connect(ConnectionNode? node)
    {
        node ??= SelectedNode;
        if (node is null) return;
        if (node.IsFolder)
        {
            var targets = node.Descendants().Where(n => !n.IsFolder).ToList();
            if (targets.Count == 0) return;
            if (targets.Count > 3 && _window is not null &&
                await Dialogs.Confirm(_window, "Connect to all?", $"Open {targets.Count} connections in \"{node.Name}\"?", "Connect", "Cancel") != true)
                return;
            foreach (var t in targets) await ConnectOne(t);
            return;
        }
        await ConnectOne(node);
    }

    /// <summary>True when this connection opens in a tab inside MannyConnect.</summary>
    public bool OpensInTab(ConnectionNode node)
    {
        // The built-in RDP client only runs in a tab, so choosing it means a tab.
        if (node.Protocol == ProtocolType.RDP && UsesBuiltinRdp) return true;
        if (node.Protocol == ProtocolType.FTP) return true; // no external client
        if (node.Protocol == ProtocolType.SMB) return false; // opened in the system's file manager
        if (!Settings.EmbedSessions) return false;
        switch (node.Protocol)
        {
            case ProtocolType.SSH2:
            case ProtocolType.Telnet:
            case ProtocolType.RAW:
                // A saved PuTTY session (keys, tunnels…) only works in PuTTY itself.
                var putty = node.Get("PuttySession");
                return OperatingSystem.IsWindows() is false || string.IsNullOrWhiteSpace(putty) || putty == "Default Settings";
            case ProtocolType.PowerShell:
                return !IsWinRm(node) || WinRmTab.IsSupported;
            case ProtocolType.FTP:
                return true; // only built in
            case ProtocolType.VNC:
                return node.Get("VNCProxyType") is "" or "ProxyNone";
            case ProtocolType.RDP:
                return Settings.EmbedRdp && RdpTab.IsSupported(Settings);
            case ProtocolType.HTTP:
            case ProtocolType.HTTPS:
                return Settings.EmbedWeb && WebTab.IsSupported;
            default:
                return false;
        }
    }

    public static bool IsWinRm(ConnectionNode node) =>
        node.Protocol == ProtocolType.PowerShell && node.Get("PowerShellTransport") == "WinRM";

    /// <summary>The program a PowerShell-over-SSH connection runs on the server.</summary>
    public static string PowerShellCommand(ConnectionNode node) =>
        node.Get("PowerShellEdition") == "pwsh" ? "pwsh -NoLogo" : "powershell.exe -NoLogo";

    /// <summary>macOS and Linux: RDP uses the bundled FreeRDP client (Settings → General, and whether this build includes it).</summary>
    public bool UsesBuiltinRdp =>
        !OperatingSystem.IsWindows() && RdpHelper.Resolve(Settings.RdpClient, RdpHelper.Find() is not null) == RdpEngine.Builtin;

    private async Task OpenTabAsync(ConnectionNode node)
    {
        SessionTab tab;
        if (node.Protocol == ProtocolType.VNC)
        {
            tab = new VncTab(this, node);
        }
        else if (node.Protocol == ProtocolType.RDP)
        {
            tab = UsesBuiltinRdp ? new BuiltinRdpTab(this, node, Settings) : new RdpTab(this, node, Settings);
        }
        else if (node.Protocol is ProtocolType.HTTP or ProtocolType.HTTPS)
        {
            tab = new WebTab(this, node);
        }
        else if (node.Protocol == ProtocolType.FTP)
        {
            tab = new FileTab(this, node, ct => FtpFiles.Connect(node, this, AskRdpCertificateAsync, WebCertificates, ct));
        }
        else
        {
            var host = node.Hostname.Trim();
            var port = node.Port;
            var protocol = node.Protocol;
            var user = node.Username;
            var password = node.Password;
            var name = node.Name;
            var sshOptions = new SshOptions(
                KeyFile: node.Get("SSHPrivateKeyFile"),
                UseAgent: !string.Equals(node.Get("SSHUseAgent"), "false", StringComparison.OrdinalIgnoreCase),
                JumpHosts: node.Get("SSHJumpHost"),
                PortForwards: node.Get("SSHPortForwards"),
                AllowPortForwarding: !Policy.Current.DisablePortForwarding,
                RemoteCommand: protocol == ProtocolType.PowerShell ? PowerShellCommand(node) : null)
            {
                Log = (level, message) => Dispatcher.UIThread.Post(() => AddLog(level, $"\"{name}\": {message}")),
            };
            var winRm = IsWinRm(node);
            tab = new TerminalTab(this, node, () => protocol switch
            {
                ProtocolType.PowerShell when winRm => WinRmTab.CreateBackend(node),
                ProtocolType.SSH2 or ProtocolType.PowerShell => new SshBackend(host, port, user, password, this, KnownHosts, sshOptions),
                ProtocolType.Telnet => new TelnetBackend(host, port, raw: false),
                _ => new TelnetBackend(host, port, raw: true),
            }, new AppSettingsView(Settings.TerminalFontFamily, Settings.TerminalFontSize,
                Policy.Current.ForcePasteWarning ? PasteWarning.Always : Settings.MultiLinePasteWarning, Settings.TrimTrailingNewlineOnPaste));
        }

        var same = Tabs.OfType<SessionTab>().Count(t => ReferenceEquals(t.Node, node));
        if (same > 0) tab.Title = $"{node.Name} ({same + 1})";
        Tabs.Add(tab);
        SelectedTab = tab;
        StatusText = $"Connecting to {node.Name}…";
        await tab.ConnectAsync();
        StatusText = tab.State == TabState.Connected ? $"Connected to {node.Name}" : "Ready";
    }

    private async Task ConnectOne(ConnectionNode node)
    {
        if (!Policy.Current.IsProtocolAllowed(node.Protocol))
        {
            var msg = $"{ProtocolInfo.DisplayName(node.Protocol)} connections are blocked by your organisation's policy.";
            AddLog("Warning", $"\"{node.Name}\": {msg}");
            await ShowErrorAsync($"Can't connect to {node.Name}", msg);
            return;
        }
        if (node.Protocol is ProtocolType.FTP or ProtocolType.SMB && Policy.Current.DisableFileTransfer)
        {
            const string blocked = "File transfer is turned off by your organisation's policy.";
            AddLog("Warning", $"\"{node.Name}\": {blocked}");
            await ShowErrorAsync($"Can't connect to {node.Name}", blocked);
            return;
        }
        if (node.Protocol == ProtocolType.FTP && node.Get("FtpEncryption") == "None")
            AddLog("Warning", $"\"{node.Name}\" uses plain FTP, which is not encrypted: the password and files can be read on the network.");
        if (node.Protocol is ProtocolType.Telnet or ProtocolType.RAW or ProtocolType.Rlogin or ProtocolType.HTTP or ProtocolType.VNC)
            AddLog("Warning", $"\"{node.Name}\" uses {ProtocolInfo.DisplayName(node.Protocol)}, which is not encrypted" +
                              (node.Protocol == ProtocolType.VNC ? " (beyond the password check)." : ": anything typed, including passwords, can be read on the network."));
        if (node.Protocol == ProtocolType.SMB)
        {
            await OpenFileShare(node);
            return;
        }
        if (OpensInTab(node))
        {
            try
            {
                if (node.Protocol is ProtocolType.HTTP or ProtocolType.HTTPS) Launcher.BuildUrl(node); // throws if not a web address
                else ConnectionSafety.Validate(node);
            }
            catch (LaunchException ex)
            {
                AddLog("Error", $"\"{node.Name}\": {ex.Message}");
                await ShowErrorAsync($"Couldn't connect to {node.Name}", ex.Message);
                return;
            }
            await OpenTabAsync(node);
            return;
        }
        try
        {
            var session = await Task.Run(() => Launcher.Connect(node));
            Track(session);
            AddLog("Info", $"Connecting to \"{node.Name}\" ({ProtocolInfo.DisplayName(node.Protocol)}, {node.Subtitle}) with {session.ClientName}.");
            StatusText = $"Opened {node.Name}";
        }
        catch (Exception ex)
        {
            AddLog("Error", $"\"{node.Name}\": {ex.Message}");
            await ShowErrorAsync($"Couldn't connect to {node.Name}", ex.Message);
        }
    }

    private void Track(Session session)
    {
        Sessions.Insert(0, session);
        session.Node.OpenSessions++;
        session.Ended += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            session.Node.OpenSessions = Math.Max(0, session.Node.OpenSessions - 1);
            AddLog("Info", $"Session to \"{session.Node.Name}\" ended after {session.Duration}.");
            RaiseSessionCounts();
        });
        if (!session.IsRunning)
        {
            // Launched through the OS (browser, .rdp handler…): we can't follow it.
            session.Node.OpenSessions = Math.Max(0, session.Node.OpenSessions - 1);
        }
        RaiseSessionCounts();
    }

    /// <summary>Adds a tab-hosted session to the Sessions list.</summary>
    public void TrackEmbedded(Session session) => Track(session);

    public void CloseTab(DocumentTab tab)
    {
        if (!tab.CanClose) return;
        var index = Tabs.IndexOf(tab);
        if (index < 0) return;
        tab.OnClosed();
        Tabs.Remove(tab);
        if (ReferenceEquals(SelectedTab, tab) || SelectedTab is null)
            SelectedTab = Tabs[Math.Clamp(index - 1, 0, Tabs.Count - 1)];
    }

    public void CloseOtherTabs(DocumentTab keep)
    {
        foreach (var t in Tabs.Where(t => t.CanClose && !ReferenceEquals(t, keep)).ToList()) CloseTab(t);
        SelectedTab = keep;
    }

    [RelayCommand]
    private void CloseCurrentTab()
    {
        if (SelectedTab is { CanClose: true } t) CloseTab(t);
    }

    [RelayCommand]
    private void NextTab() => MoveTab(+1);

    [RelayCommand]
    private void PreviousTab() => MoveTab(-1);

    private void MoveTab(int delta)
    {
        if (Tabs.Count < 2) return;
        var i = SelectedTab is null ? 0 : Tabs.IndexOf(SelectedTab);
        SelectedTab = Tabs[(i + delta + Tabs.Count) % Tabs.Count];
    }

    [RelayCommand]
    private void ShowProperties()
    {
        SelectedTab = Home;
        SelectedTabIndex = 0;
    }

    partial void OnSelectedTabChanged(DocumentTab? oldValue, DocumentTab? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        var value = newValue;
        if (value is null) return;
        value.IsSelected = true;
        if (value.Node is { } node && node.Parent is not null) SelectedNode = node;
        value.OnActivated();
    }

    /// <summary>Closes every session tab (on exit).</summary>
    public void CloseAllTabs()
    {
        foreach (var t in Tabs.Where(t => t.CanClose).ToList()) CloseTab(t);
    }

    // ----------------------------------------------------------------- ISessionPrompter

    public Task<string?> AskTextAsync(string title, string message, bool secret, CancellationToken cancellationToken = default)
    {
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_window is null || cancellationToken.IsCancellationRequested) return null;
            return secret
                ? await Dialogs.PromptSecret(_window, title, message, cancellationToken)
                : await Dialogs.PromptText(_window, title, message, cancellationToken: cancellationToken);
        });
    }

    public async Task<PasteChoice> ConfirmPasteAsync(string target, IReadOnlyList<string> lines, bool bracketed)
    {
        if (_window is null) return PasteChoice.Cancel;
        var r = await Dialogs.ConfirmPaste(_window, target, lines, bracketed);
        return r switch { 1 => PasteChoice.Paste, 2 => PasteChoice.OneLine, _ => PasteChoice.Cancel };
    }

    /// <summary>0 = cancel, 1 = continue once, 2 = trust and remember, 3 = open in the default browser.</summary>
    public Task<int> AskWebCertificateAsync(CertificateProbe probe, bool changed) =>
        Dispatcher.UIThread.InvokeAsync(async () => _window is null ? 0 : await Dialogs.WebCertificate(_window, probe, changed));

    /// <summary>An RDP server certificate the built-in client doesn't trust: 0 = cancel, 1 = connect once, 2 = trust and remember.</summary>
    public Task<int> AskRdpCertificateAsync(string host, int port, string label, string fingerprint, bool changed) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
            _window is null ? 0 : await Dialogs.HostKey(_window, host, port, label, fingerprint, changed));

    /// <summary>Opens a page from a web tab (a pop-up or "open in new window" link) in another tab.</summary>
    public void OpenWebTab(ConnectionNode node, Uri uri)
    {
        var tab = new WebTab(this, node, uri) { Title = $"{node.Name} ({uri.Host})" };
        Tabs.Add(tab);
        SelectedTab = tab;
        _ = tab.ConnectAsync();
    }

    public Task<bool?> ConfirmAsync(string title, string message, string yes, string no) =>
        _window is null ? Task.FromResult<bool?>(null) : Dialogs.Confirm(_window, title, message, yes, no);

    public Task ShowInfoAsync(string title, string message) =>
        _window is null ? Task.CompletedTask : Dialogs.Message(_window, title, message);

    public Task<HostKeyDecision> AskHostKeyAsync(string host, int port, string algorithm, string fingerprint, bool changed,
        CancellationToken cancellationToken = default)
    {
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_window is null || cancellationToken.IsCancellationRequested) return HostKeyDecision.Reject;
            var r = await Dialogs.HostKey(_window, host, port, algorithm, fingerprint, changed, cancellationToken);
            return r switch { 2 => HostKeyDecision.Remember, 1 => HostKeyDecision.Once, _ => HostKeyDecision.Reject };
        });
    }

    private void RaiseSessionCounts()
    {
        OnPropertyChanged(nameof(HasSessions));
        OnPropertyChanged(nameof(RunningSessionCount));
        OnPropertyChanged(nameof(SessionsHeader));
    }

    [RelayCommand]
    private async Task QuickConnect()
    {
        var text = (QuickConnectText ?? "").Trim();
        if (text.Length == 0) return;
        var protocol = ProtocolInfo.Parse(QuickConnectProtocol?.Value);
        var node = new ConnectionNode(text);
        node.Set("Protocol", protocol.ToString());

        // Accept user@host:port, and full URLs for web.
        var host = text;
        if (protocol is ProtocolType.HTTP or ProtocolType.HTTPS && text.Contains("://"))
        {
            node.Set("Hostname", text);
        }
        else
        {
            var at = host.LastIndexOf('@');
            if (at > 0)
            {
                node.Set("Username", host[..at]);
                host = host[(at + 1)..];
            }
            var colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(':') == colon && int.TryParse(host[(colon + 1)..], out var port))
            {
                node.Set("Port", port.ToString());
                host = host[..colon];
            }
            node.Set("Hostname", host);
        }
        await ConnectOne(node);
    }

    [RelayCommand]
    private async Task SaveQuickConnect()
    {
        var text = (QuickConnectText ?? "").Trim();
        if (text.Length == 0) return;
        var protocol = ProtocolInfo.Parse(QuickConnectProtocol?.Value);
        var (parent, index) = InsertionPoint();
        var node = new ConnectionNode(text);
        node.Set("Protocol", protocol.ToString());
        node.Set("Hostname", text);
        parent.Add(node, index);
        SelectedNode = node;
        await Task.CompletedTask;
    }

    [RelayCommand]
    private void CloseSession(Session? session) => session?.Close();

    [RelayCommand]
    private async Task Reconnect(Session? session)
    {
        if (session is null) return;
        await ConnectOne(session.Node);
    }

    [RelayCommand]
    private void ClearEndedSessions()
    {
        foreach (var s in Sessions.Where(s => !s.IsRunning).ToList()) Sessions.Remove(s);
        RaiseSessionCounts();
    }

    [RelayCommand]
    private async Task CopyFromTerminal()
    {
        if (SelectedTab is TerminalTab t) await t.CopyAsync();
        else StatusText = "Copy and paste here work in terminal tabs (SSH, PowerShell, Telnet).";
    }

    [RelayCommand]
    private async Task PasteToTerminal()
    {
        if (SelectedTab is TerminalTab t) await t.PasteAsync();
        else StatusText = "Copy and paste here work in terminal tabs (SSH, PowerShell, Telnet).";
    }

    /// <summary>Opens the connection's computer as a Windows file share in Explorer, Finder or the Linux file manager.</summary>
    [RelayCommand]
    private async Task OpenFileShare(ConnectionNode? node)
    {
        node ??= SelectedNode;
        if (node is null || node.IsFolder) return;
        if (Policy.Current.DisableFileTransfer)
        {
            await ShowErrorAsync("Couldn't open the file share", "File transfer is turned off by your organisation's policy.");
            return;
        }
        try
        {
            var target = FileShares.Target(node, OperatingSystem.IsWindows());
            ProcessUtil.Open(target);
            AddLog("Info", $"Opened the file share {target} ({node.Name}).");
            StatusText = $"Opening {target}…";
        }
        catch (LaunchException ex)
        {
            await ShowErrorAsync("Couldn't open the file share", ex.Message);
        }
    }

    [RelayCommand]
    private async Task WakeOnLan(ConnectionNode? node)
    {
        node ??= SelectedNode;
        if (node is null) return;
        var mac = node.Get("MacAddress");
        if (string.IsNullOrWhiteSpace(mac))
        {
            await ShowErrorAsync("No MAC address", $"Set a MAC address for \"{node.Name}\" (Miscellaneous section) to use Wake-on-LAN.");
            return;
        }
        try
        {
            ProcessUtil.WakeOnLan(mac);
            AddLog("Info", $"Sent Wake-on-LAN packet to {mac} ({node.Name}).");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Wake-on-LAN failed", ex.Message);
        }
    }

    [RelayCommand]
    private async Task CopyHostname(ConnectionNode? node) => await CopyAsync((node ?? SelectedNode)?.Hostname, "Host name");

    [RelayCommand]
    private async Task CopyUsername(ConnectionNode? node) => await CopyAsync((node ?? SelectedNode)?.Username, "User name");

    [RelayCommand]
    private async Task CopyPassword(ConnectionNode? node)
    {
        await CopyAsync((node ?? SelectedNode)?.Password, "Password");
        // Clear the clipboard after 30 seconds if it still holds the password.
        var pw = (node ?? SelectedNode)?.Password;
        if (string.IsNullOrEmpty(pw) || _window?.Clipboard is not { } clip) return;
        _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => Dispatcher.UIThread.Post(async () =>
        {
            try { if (await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clip) == pw) await clip.ClearAsync(); } catch (Exception) { }
        }));
    }

    private async Task CopyAsync(string? text, string what)
    {
        if (string.IsNullOrEmpty(text) || _window?.Clipboard is null)
        {
            StatusText = $"{what} is empty";
            return;
        }
        await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(_window.Clipboard, text);
        StatusText = what == "Password" ? "Password copied (clears in 30 s)" : $"{what} copied";
    }

    [RelayCommand]
    private async Task RunTool(ExternalTool? tool)
    {
        if (tool is null) return;
        try { Launcher.RunTool(tool, SelectedNode is { IsFolder: false } n ? n : null, waitIfRequested: false); }
        catch (Exception ex) { await ShowErrorAsync($"Couldn't run {tool.DisplayName}", ex.Message); }
    }

    public IEnumerable<ExternalTool> ExternalTools => Settings.ExternalTools;

    // =================================================================================== misc

    [RelayCommand]
    private void SetTheme(string theme)
    {
        Settings.Theme = Enum.TryParse<ThemeChoice>(theme, out var t) ? t : ThemeChoice.System;
        App.ApplyTheme(Settings.Theme);
        Settings.Save();
    }

    [RelayCommand]
    private void SetTreeStyle(string style)
    {
        Settings.TreeStyle = Enum.TryParse<TreeStyle>(style, out var t) ? t : TreeStyle.Compact;
        if (_window is not null) App.ApplyTreeStyle(_window, Settings.TreeStyle);
        Settings.Save();
    }

    [RelayCommand]
    private async Task OpenSettings()
    {
        if (_window is null) return;
        var window = new SettingsWindow(Settings);
        await window.ShowDialog(_window);
        App.ApplyTheme(Settings.Theme);
        App.ApplyDensity(_window, Settings.InterfaceSize);
        App.ApplyTreeStyle(_window, Settings.TreeStyle);
        Settings.Save();
        OnPropertyChanged(nameof(ExternalTools));
        OnPropertyChanged(nameof(AutoSave));
    }

    private static Version CurrentVersion => typeof(MainViewModel).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>At most once a day, a few seconds after start-up, unless turned off by the user or by policy.</summary>
    private async Task AutoCheckForUpdatesAsync()
    {
        if (Policy.Current.DisableUpdateCheck || !Settings.CheckForUpdates) return;
        if (Settings.LastUpdateCheckUtc is { } last && DateTime.UtcNow - last < TimeSpan.FromDays(1)) return;
        await Task.Delay(TimeSpan.FromSeconds(5));
        AvailableUpdate? update;
        try { update = await UpdateChecker.CheckAsync(CurrentVersion); }
        catch (Exception ex)
        {
            AddLog("Info", $"Couldn't check for updates ({ex.Message}).");
            return;
        }
        Settings.LastUpdateCheckUtc = DateTime.UtcNow;
        Settings.Save();
        if (update is null || update.Tag == Settings.SkippedUpdateVersion) return;
        await OfferUpdateAsync(update, automatic: true);
    }

    [RelayCommand]
    private async Task CheckForUpdates()
    {
        if (_window is null) return;
        if (Policy.Current.DisableUpdateCheck)
        {
            await Dialogs.Message(_window, "Check for updates", "Update checks are turned off by your organisation's policy.");
            return;
        }
        StatusText = "Checking for updates…";
        AvailableUpdate? update;
        try { update = await UpdateChecker.CheckAsync(CurrentVersion); }
        catch (Exception ex)
        {
            StatusText = "Ready";
            await Dialogs.Message(_window, "Check for updates", $"Couldn't reach GitHub to check for updates ({ex.Message}).");
            return;
        }
        StatusText = "Ready";
        Settings.LastUpdateCheckUtc = DateTime.UtcNow;
        Settings.Save();
        if (update is null)
            await Dialogs.Message(_window, "Check for updates", $"You have the latest version of MannyConnect ({CurrentVersion.ToString(3)}).");
        else
            await OfferUpdateAsync(update, automatic: false);
    }

    private async Task OfferUpdateAsync(AvailableUpdate update, bool automatic)
    {
        if (_window is null) return;
        AddLog("Info", $"MannyConnect {update.Version.ToString(3)} is available ({update.Url}).");
        var answer = await Dialogs.Confirm(_window, "Update available",
            $"MannyConnect {update.Version.ToString(3)}{(update.IsPreRelease ? " (pre-release)" : "")} is available. " +
            $"You have {CurrentVersion.ToString(3)}.\n\nOpen the download page to see what's new and get the installer.",
            "Open download page", automatic ? "Skip this version" : "Close", showCancel: automatic, cancel: "Later");
        if (answer == true)
        {
            try { ProcessUtil.Open(update.Url); } catch (Exception ex) { AddLog("Error", ex.Message); }
        }
        else if (answer == false && automatic)
        {
            Settings.SkippedUpdateVersion = update.Tag;
            Settings.Save();
        }
    }

    [RelayCommand]
    private async Task ViewLicense()
    {
        if (_window is null) return;
        await new LicenseWindow().ShowDialog(_window);
    }

    [RelayCommand]
    private async Task About()
    {
        if (_window is null) return;
        var version = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.1";
        await Dialogs.Message(_window, "About MannyConnect",
            $"MannyConnect {version}\n" +
            "Many connections, many protocols, one window.\n\n" +
            "A cross-platform remote connections manager built with .NET and Avalonia, " +
            "derived from mRemoteNG and compatible with its confCons.xml files.\n\n" +
            "Credits: Manny (project lead), the mRemoteNG developers (the original application), " +
            "and Claude by Anthropic (development of this version).\n\n" +
            "Licensed under the GNU GPL v2, like mRemoteNG.\n\n" +
            (Policy.Current.IsActive ? $"Organisation policy ({Policy.Current.Source}): {Policy.Current.Describe()}.\n\n" : "") +
            $"Settings: {AppSettings.FilePath}");
    }

    [RelayCommand]
    private void ClearLog()
    {
        LogEntries.Clear();
        OnPropertyChanged(nameof(LogHeader));
        OnPropertyChanged(nameof(LogCount));
    }

    public void AddLog(string level, string message)
    {
        LogEntries.Insert(0, new LogEntry(DateTime.Now.ToString("HH:mm:ss"), level, message));
        if (LogEntries.Count > 500) LogEntries.RemoveAt(LogEntries.Count - 1);
        OnPropertyChanged(nameof(LogHeader));
        OnPropertyChanged(nameof(LogCount));
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        if (_window is not null) await Dialogs.Message(_window, title, message);
    }

    /// <summary>Called by the window when it is closing.</summary>
    public void Shutdown()
    {
        CloseAllTabs();
        if (IsDirty && File.FilePath is not null && Settings.AutoSave) SaveInternal(File.FilePath, quiet: true);
        Settings.Save();
    }
}

public enum DropPosition { Before, Inside, After }
