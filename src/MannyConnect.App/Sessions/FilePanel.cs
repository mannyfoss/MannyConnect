using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MannyConnect.App.ViewModels;

namespace MannyConnect.App.Sessions;

/// <summary>One row in the file list.</summary>
public sealed class FileRow
{
    public FileRow(RemoteEntry entry) => Entry = entry;

    public RemoteEntry Entry { get; }
    public string Name => Entry.Name;
    public string FullName => Entry.FullName;
    public bool IsDirectory => Entry.IsDirectory;
    public bool IsLink => Entry.IsLink;

    public string SizeText => IsDirectory ? "" : FilePanel.FormatSize(Entry.Size);
    public string ModifiedText => Entry.Modified == default ? "" : Entry.Modified.ToString("yyyy-MM-dd HH:mm");
    public Geometry? Icon => Application.Current?.FindResource(IsDirectory ? "IconFolder" : "IconFile") as Geometry;
    public double IconOpacity => IsDirectory ? 0.9 : 0.6;
    public string Tip => IsLink ? $"{FullName} (link)" : FullName;
}

/// <summary>
/// A file browser for a server: beside an SSH terminal (SFTP), or as a whole tab (FTP, SMB). It copies files and
/// folders both ways; the protocol is behind <see cref="IRemoteFiles"/>.
/// </summary>
public sealed class FilePanel : Border
{
    private readonly MainViewModel _owner;
    private readonly string _connectionName;
    private readonly Func<CancellationToken, IRemoteFiles> _open;
    private readonly Func<object?> _sessionKey;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly ObservableCollection<FileRow> _entries = new();

    private IRemoteFiles? _files;
    private object? _filesKey; // the session _files was opened for
    private string _path = "";
    private readonly string? _startFolder;
    private bool _showHidden;
    private CancellationTokenSource? _transfer;

    private readonly TextBox _pathBox;
    private readonly ListBox _list;
    private readonly TextBlock _status;
    private readonly ProgressBar _progress;
    private readonly Button _cancel;

    /// <param name="open">Connects (on a background thread); may ask the user for credentials.</param>
    /// <param name="sessionKey">Changes when the underlying session is replaced (a reconnect), so the panel reconnects too.</param>
    public FilePanel(MainViewModel owner, string connectionName, Func<CancellationToken, IRemoteFiles> open, Func<object?>? sessionKey = null,
        string? startFolder = null, bool sideBySide = true)
    {
        _owner = owner;
        _connectionName = connectionName;
        _open = open;
        _sessionKey = sessionKey ?? (() => this);
        _startFolder = startFolder;

        BorderBrush = new SolidColorBrush(Color.Parse("#30808080"));
        BorderThickness = sideBySide ? new Thickness(1, 0, 0, 0) : new Thickness(0);

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto") };

        // ---- toolbar
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(6, 4) };
        bar.Children.Add(new TextBlock { Text = "Files", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 8, 0) });
        bar.Children.Add(IconButton("IconArrowUp", "Up one folder", () => _ = NavigateAsync(Parent(_path))));
        bar.Children.Add(IconButton("IconRefresh", "Refresh", () => _ = NavigateAsync(_path)));
        bar.Children.Add(IconButton("IconUpload", "Upload files…", () => _ = UploadPickedAsync()));
        bar.Children.Add(IconButton("IconDownload", "Download the selected items…", () => _ = DownloadSelectedAsync()));
        bar.Children.Add(IconButton("IconFolderPlus", "New folder…", () => _ = NewFolderAsync()));
        bar.Children.Add(IconButton("IconDelete", "Delete the selected items", () => _ = DeleteSelectedAsync()));
        grid.Children.Add(bar);

        _pathBox = new TextBox { Margin = new Thickness(6, 0, 6, 4), FontSize = 12, Watermark = "Folder on the server" };
        _pathBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; _ = NavigateAsync(_pathBox.Text?.Trim() ?? ""); }
        };
        Grid.SetRow(_pathBox, 1);
        grid.Children.Add(_pathBox);

        // ---- list
        _list = new ListBox
        {
            ItemsSource = _entries,
            SelectionMode = SelectionMode.Multiple,
            ItemTemplate = new FuncDataTemplate<FileRow>((_, _) => Row(), supportsRecycling: true),
            Background = Brushes.Transparent,
        };
        _list.DoubleTapped += (_, _) =>
        {
            if (_list.SelectedItem is FileRow entry) _ = OpenAsync(entry);
        };
        _list.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _list.SelectedItem is FileRow entry) { e.Handled = true; _ = OpenAsync(entry); }
            else if (e.Key == Key.Back) { e.Handled = true; _ = NavigateAsync(Parent(_path)); }
            else if (e.Key == Key.Delete) { e.Handled = true; _ = DeleteSelectedAsync(); }
            else if (e.Key == Key.F2) { e.Handled = true; _ = RenameSelectedAsync(); }
            else if (e.Key == Key.F5) { e.Handled = true; _ = NavigateAsync(_path); }
        };
        _list.ContextMenu = BuildContextMenu();
        DragDrop.SetAllowDrop(_list, true);
        _list.AddHandler(DragDrop.DragOverEvent, (_, e) =>
            e.DragEffects = e.DataTransfer.TryGetFiles() is { Length: > 0 } ? DragDropEffects.Copy : DragDropEffects.None);
        _list.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            if (paths is { Count: > 0 }) _ = UploadAsync(paths);
            e.Handled = true;
        });
        Grid.SetRow(_list, 2);
        grid.Children.Add(_list);

        // ---- status
        var statusRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(6, 4) };
        var statusStack = new StackPanel { Spacing = 3 };
        _status = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Text = "Drop files here to upload them." };
        _progress = new ProgressBar { Minimum = 0, Maximum = 1, Height = 4, MinHeight = 4, IsVisible = false };
        statusStack.Children.Add(_status);
        statusStack.Children.Add(_progress);
        _cancel = new Button { Content = "Cancel", FontSize = 11, Padding = new Thickness(8, 2), IsVisible = false, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _cancel.Click += (_, _) => _transfer?.Cancel();
        Grid.SetColumn(_cancel, 1);
        statusRow.Children.Add(statusStack);
        statusRow.Children.Add(_cancel);
        Grid.SetRow(statusRow, 3);
        grid.Children.Add(statusRow);

        Child = grid;
    }

    private static Control Row()
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), Margin = new Thickness(0, 1) };
        var icon = new PathIcon { Width = 14, Height = 14, Margin = new Thickness(0, 0, 8, 0), [!PathIcon.DataProperty] = new Avalonia.Data.Binding(nameof(FileRow.Icon)), [!OpacityProperty] = new Avalonia.Data.Binding(nameof(FileRow.IconOpacity)) };
        var name = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, [!TextBlock.TextProperty] = new Avalonia.Data.Binding(nameof(FileRow.Name)) };
        var size = new TextBlock { FontSize = 11, Opacity = 0.6, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, [!TextBlock.TextProperty] = new Avalonia.Data.Binding(nameof(FileRow.SizeText)) };
        var date = new TextBlock { FontSize = 11, Opacity = 0.6, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, [!TextBlock.TextProperty] = new Avalonia.Data.Binding(nameof(FileRow.ModifiedText)) };
        Grid.SetColumn(name, 1);
        Grid.SetColumn(size, 2);
        Grid.SetColumn(date, 3);
        g.Children.Add(icon);
        g.Children.Add(name);
        g.Children.Add(size);
        g.Children.Add(date);
        g.Bind(ToolTip.TipProperty, new Avalonia.Data.Binding(nameof(FileRow.Tip)));
        return g;
    }

    private static Button IconButton(string key, string tip, Action click)
    {
        var b = new Button
        {
            Content = new PathIcon { Data = Application.Current!.FindResource(key) as Geometry, Width = 14, Height = 14 },
            Padding = new Thickness(7, 5),
            Background = Brushes.Transparent,
        };
        b.Click += (_, _) => click();
        ToolTip.SetTip(b, tip);
        Avalonia.Automation.AutomationProperties.SetName(b, tip);
        return b;
    }

    private ContextMenu BuildContextMenu()
    {
        MenuItem Item(string header, Action click)
        {
            var m = new MenuItem { Header = header };
            m.Click += (_, _) => click();
            return m;
        }
        var hidden = new MenuItem { Header = "Show hidden files", ToggleType = MenuItemToggleType.CheckBox };
        hidden.Click += (_, _) =>
        {
            _showHidden = !_showHidden;
            hidden.IsChecked = _showHidden;
            _ = NavigateAsync(_path);
        };
        var menu = new ContextMenu();
        menu.Items.Add(Item("Open", () => { if (_list.SelectedItem is FileRow e) _ = OpenAsync(e); }));
        menu.Items.Add(Item("Download…", () => _ = DownloadSelectedAsync()));
        menu.Items.Add(Item("Upload files…", () => _ = UploadPickedAsync()));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Rename…", () => _ = RenameSelectedAsync()));
        menu.Items.Add(Item("Delete", () => _ = DeleteSelectedAsync()));
        menu.Items.Add(Item("New folder…", () => _ = NewFolderAsync()));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Copy path", () => _ = CopyPathAsync()));
        menu.Items.Add(hidden);
        return menu;
    }

    // ------------------------------------------------------------------ connection

    /// <summary>Shows the panel's starting folder (the user's home folder on the server) the first time.</summary>
    public void EnsureLoaded()
    {
        if (_entries.Count == 0 && _path.Length == 0) _ = NavigateAsync("");
    }

    /// <summary>Called when the session ends: the file connection goes with it.</summary>
    public void Disconnect()
    {
        _transfer?.Cancel();
        var f = _files;
        _files = null;
        _filesKey = null;
        if (f is null) return;
        _ = Task.Run(() => { try { f.Dispose(); } catch (Exception) { } });
    }

    /// <summary>The file connection, opened (or reopened after a reconnect) as needed. Runs on a background thread.</summary>
    private IRemoteFiles Client(CancellationToken ct)
    {
        var key = _sessionKey() ?? throw new InvalidOperationException("The session isn't connected.");
        if (_files is { IsConnected: true } f && ReferenceEquals(_filesKey, key)) return f;
        try { _files?.Dispose(); } catch (Exception) { }
        _files = null;
        var opened = _open(ct);
        _files = opened;
        _filesKey = key;
        return opened;
    }

    /// <summary>Connects now and shows the start folder (for tabs that are only a file browser).</summary>
    public async Task<bool> ConnectAsync(CancellationToken ct)
    {
        try
        {
            await Task.Run(() => Client(ct), ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        await NavigateAsync(_startFolder ?? "");
        return true;
    }

    /// <summary>Runs <paramref name="work"/> on a background thread, one operation at a time, reporting errors.</summary>
    private async Task<bool> RunAsync(string what, Action<IRemoteFiles, CancellationToken> work, CancellationToken ct = default)
    {
        if (!await _busy.WaitAsync(0))
        {
            SetStatus("Wait for the current operation to finish.");
            return false;
        }
        try
        {
            await Task.Run(() => work(Client(ct), ct), ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            SetStatus($"{what}: cancelled.");
            return false;
        }
        catch (Exception ex)
        {
            var msg = ex is Renci.SshNet.Common.SftpPermissionDeniedException or UnauthorizedAccessException ? "permission denied"
                : ex is Renci.SshNet.Common.SftpPathNotFoundException or FileNotFoundException or DirectoryNotFoundException ? "not found"
                : ex.InnerException is { } inner && ex.Message.Contains("See inner") ? inner.Message
                : ex.Message;
            SetStatus($"{what}: {msg}");
            _owner.AddLog("Error", $"\"{_connectionName}\" ({_files?.Kind ?? "files"}): {what}: {msg}");
            return false;
        }
        finally
        {
            _busy.Release();
        }
    }

    private void SetStatus(string text)
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetStatus(text)); return; }
        _status.Text = text;
    }

    // ------------------------------------------------------------------ browsing

    private async Task NavigateAsync(string path)
    {
        List<FileRow>? items = null;
        string? resolved = null;
        var ok = await RunAsync("Open folder", (files, ct) =>
        {
            var target = path.Length == 0 ? files.Home : path;
            items = files.List(target, ct)
                .Where(e => _showHidden || !e.Name.StartsWith('.'))
                .OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Select(e => new FileRow(e)).ToList();
            resolved = target;
        });
        if (!ok || items is null || resolved is null) return;
        _path = resolved;
        _pathBox.Text = resolved;
        _entries.Clear();
        foreach (var e in items) _entries.Add(e);
        SetStatus($"{items.Count(e => e.IsDirectory)} folders, {items.Count(e => !e.IsDirectory)} files");
    }

    private async Task OpenAsync(FileRow entry)
    {
        if (entry.IsDirectory) { await NavigateAsync(entry.FullName); return; }
        if (!SafeLocalName(entry.Name, out var name)) return;
        var target = await _owner.PickSaveAnyFileAsync("Download file", name);
        if (target is null) return;
        await TransferAsync($"Download {entry.Name}", (files, progress, ct) => DownloadFile(files, entry.FullName, target, progress, ct));
    }

    // ------------------------------------------------------------------ transfers

    private delegate void TransferWork(IRemoteFiles files, Action<long> progress, CancellationToken ct);

    /// <summary>Runs a transfer with a progress bar and a Cancel button.</summary>
    private async Task<bool> TransferAsync(string what, TransferWork work, long total = 0)
    {
        if (_owner.IsFileTransferBlocked()) return false;
        using var cts = new CancellationTokenSource();
        _transfer = cts;
        _progress.IsVisible = true;
        _progress.IsIndeterminate = total <= 0;
        _progress.Value = 0;
        _cancel.IsVisible = true;
        SetStatus($"{what}…");
        long done = 0;
        var lastUpdate = DateTime.MinValue;
        void Progress(long bytes)
        {
            done += bytes;
            if ((DateTime.UtcNow - lastUpdate).TotalMilliseconds < 150) return;
            lastUpdate = DateTime.UtcNow;
            var d = done;
            Dispatcher.UIThread.Post(() =>
            {
                if (total > 0) { _progress.IsIndeterminate = false; _progress.Value = Math.Min(1, (double)d / total); }
                _status.Text = total > 0 ? $"{what}… {FormatSize(d)} of {FormatSize(total)}" : $"{what}… {FormatSize(d)}";
            });
        }
        try
        {
            var ok = await RunAsync(what, (sftp, ct) => work(sftp, Progress, ct), cts.Token);
            if (ok)
            {
                SetStatus($"{what}: done ({FormatSize(done)}).");
                _owner.AddLog("Info", $"\"{_connectionName}\" ({_files?.Kind ?? "files"}): {what} ({FormatSize(done)}).");
            }
            return ok;
        }
        finally
        {
            _transfer = null;
            _progress.IsVisible = false;
            _cancel.IsVisible = false;
        }
    }

    private static void DownloadFile(IRemoteFiles files, string remote, string local, Action<long> progress, CancellationToken ct)
    {
        // Written to a .part file first, so a cancelled or failed download doesn't leave a truncated file behind.
        var part = local + ".part";
        try
        {
            using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var guarded = new CancellableStream(file, ct, progress))
                files.Download(remote, guarded, ct);
            File.Move(part, local, overwrite: true);
        }
        catch
        {
            try { File.Delete(part); } catch (Exception) { }
            throw;
        }
    }

    private static void UploadFile(IRemoteFiles files, string local, string remote, Action<long> progress, CancellationToken ct)
    {
        try
        {
            using var file = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var guarded = new CancellableStream(file, ct, progress);
            files.Upload(guarded, remote, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            try { files.DeleteFile(remote); } catch (Exception) { }
            throw new OperationCanceledException(ct);
        }
    }

    private async Task UploadPickedAsync()
    {
        if (_owner.IsFileTransferBlocked()) return;
        var files = await _owner.PickOpenFilesAsync("Upload files to " + _path);
        if (files.Count > 0) await UploadAsync(files);
    }

    /// <summary>Uploads local files and folders (folders with everything in them) into the current folder.</summary>
    private async Task UploadAsync(IReadOnlyList<string> paths)
    {
        if (_owner.IsFileTransferBlocked() || _path.Length == 0) return;
        if (_files is { } current && !current.CanWriteIn(_path)) { SetStatus("Open a share or folder first, then upload into it."); return; }
        var into = _path;

        // Work out everything to copy first, so the progress bar has a total and existing names can be checked once.
        var plan = new List<(string Local, string Remote, bool IsDir)>();
        long total = 0;
        foreach (var p in paths)
        {
            var name = Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var remoteRoot = Join(into, name);
            if (Directory.Exists(p))
            {
                plan.Add((p, remoteRoot, true));
                foreach (var entry in Directory.EnumerateFileSystemEntries(p, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    var rel = Path.GetRelativePath(p, entry).Replace(Path.DirectorySeparatorChar, '/');
                    var isDir = Directory.Exists(entry);
                    plan.Add((entry, Join(remoteRoot, rel), isDir));
                    if (!isDir) total += new FileInfo(entry).Length;
                }
            }
            else if (File.Exists(p))
            {
                plan.Add((p, remoteRoot, false));
                total += new FileInfo(p).Length;
            }
        }
        if (plan.Count == 0) return;

        var topNames = paths.Select(p => Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))).ToHashSet();
        var clashes = _entries.Where(e => topNames.Contains(e.Name)).Select(e => e.Name).ToList();
        if (clashes.Count > 0)
        {
            var list = string.Join(", ", clashes.Take(5)) + (clashes.Count > 5 ? $" and {clashes.Count - 5} more" : "");
            var replace = await _owner.ConfirmAsync("Replace files?", $"{list} already exist{(clashes.Count == 1 ? "s" : "")} in {into}. Replace?", "Replace", "Cancel");
            if (replace != true) return;
        }

        var what = paths.Count == 1 ? $"Upload {topNames.First()}" : $"Upload {paths.Count} items";
        await TransferAsync(what, (files, progress, ct) =>
        {
            foreach (var item in plan)
            {
                ct.ThrowIfCancellationRequested();
                if (item.IsDir)
                {
                    if (!files.Exists(item.Remote)) files.CreateDirectory(item.Remote);
                }
                else UploadFile(files, item.Local, item.Remote, progress, ct);
            }
        }, total);
        await NavigateAsync(into);
    }

    private async Task DownloadSelectedAsync()
    {
        if (_owner.IsFileTransferBlocked()) return;
        var selected = _list.SelectedItems?.OfType<FileRow>().ToList() ?? new List<FileRow>();
        if (selected.Count == 0) { SetStatus("Select files or folders to download."); return; }
        if (selected.Count == 1 && !selected[0].IsDirectory) { await OpenAsync(selected[0]); return; }

        var folder = await _owner.PickFolderAsync("Download to folder");
        if (folder is null) return;
        var what = selected.Count == 1 ? $"Download {selected[0].Name}" : $"Download {selected.Count} items";
        await TransferAsync(what, (files, progress, ct) =>
        {
            foreach (var entry in selected)
            {
                if (!SafeLocalName(entry.Name, out var name)) continue;
                DownloadTree(files, entry.FullName, entry.IsDirectory, Path.Combine(folder, name), progress, ct, depth: 0);
            }
        });
    }

    private void DownloadTree(IRemoteFiles files, string remote, bool isDir, string local, Action<long> progress, CancellationToken ct, int depth)
    {
        ct.ThrowIfCancellationRequested();
        if (!isDir) { DownloadFile(files, remote, local, progress, ct); return; }
        if (depth > 32) throw new IOException($"{remote} is nested too deeply.");
        Directory.CreateDirectory(local);
        foreach (var f in files.List(remote, ct))
        {
            // A server could send names with path separators; never let one write outside the chosen folder.
            if (!SafeLocalName(f.Name, out var name, report: false)) { SetStatus($"Skipped \"{f.Name}\": not a valid file name here."); continue; }
            if (f.IsLink) continue; // links could loop or point outside the folder
            DownloadTree(files, f.FullName, f.IsDirectory, Path.Combine(local, name), progress, ct, depth + 1);
        }
    }

    // ------------------------------------------------------------------ changes

    private async Task NewFolderAsync()
    {
        if (_path.Length == 0) return;
        var name = await _owner.PromptTextAsync("New folder", $"Name of the new folder in {_path}:");
        if (string.IsNullOrWhiteSpace(name)) return;
        if (name.Contains('/')) { SetStatus("A folder name can't contain /."); return; }
        if (await RunAsync("New folder", (files, _) => files.CreateDirectory(Join(_path, name.Trim()))))
            await NavigateAsync(_path);
    }

    private async Task RenameSelectedAsync()
    {
        if (_list.SelectedItem is not FileRow entry) return;
        var name = await _owner.PromptTextAsync("Rename", $"New name for {entry.Name}:", entry.Name);
        if (string.IsNullOrWhiteSpace(name) || name == entry.Name) return;
        if (name.Contains('/')) { SetStatus("A name can't contain /."); return; }
        if (await RunAsync("Rename", (files, _) => files.Rename(entry.FullName, Join(Parent(entry.FullName), name.Trim()))))
            await NavigateAsync(_path);
    }

    private async Task DeleteSelectedAsync()
    {
        var selected = _list.SelectedItems?.OfType<FileRow>().ToList() ?? new List<FileRow>();
        if (selected.Count == 0) return;
        var folders = selected.Count(e => e.IsDirectory && !e.IsLink);
        var what = selected.Count == 1 ? $"\"{selected[0].Name}\"" : $"{selected.Count} items";
        var message = $"Delete {what} from {_connectionName}?" +
                      (folders > 0 ? " Folders are deleted with everything in them." : "") + " This can't be undone.";
        if (await _owner.ConfirmAsync("Delete on the server", message, "Delete", "Cancel") != true) return;
        if (await RunAsync("Delete", (files, ct) =>
            {
                foreach (var e in selected) DeleteTree(files, e.FullName, e.IsDirectory && !e.IsLink, ct, 0);
            }))
        {
            _owner.AddLog("Info", $"\"{_connectionName}\" ({_files?.Kind ?? "files"}): deleted {string.Join(", ", selected.Select(e => e.FullName))}.");
            await NavigateAsync(_path);
        }
    }

    private static void DeleteTree(IRemoteFiles files, string path, bool isDir, CancellationToken ct, int depth)
    {
        ct.ThrowIfCancellationRequested();
        if (!isDir) { files.DeleteFile(path); return; }
        if (depth > 32) throw new IOException($"{path} is nested too deeply.");
        foreach (var f in files.List(path, ct))
        {
            // A link to a folder is removed itself; what it points to is left alone.
            DeleteTree(files, f.FullName, f.IsDirectory && !f.IsLink, ct, depth + 1);
        }
        files.DeleteDirectory(path);
    }

    private async Task CopyPathAsync()
    {
        var text = _list.SelectedItem is FileRow e ? e.FullName : _path;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
    }

    // ------------------------------------------------------------------ helpers

    private bool SafeLocalName(string remoteName, out string name, bool report = true)
    {
        name = remoteName;
        var bad = remoteName is "" or "." or ".." || remoteName.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0 ||
                  (OperatingSystem.IsWindows() && remoteName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0);
        if (bad && report) SetStatus($"\"{remoteName}\" can't be saved under that name on this computer.");
        return !bad;
    }

    internal static string Join(string dir, string name) => dir.EndsWith('/') ? dir + name : dir + "/" + name;

    internal static string Parent(string path)
    {
        if (path.Length <= 1) return path.Length == 0 ? "" : "/";
        var trimmed = path.TrimEnd('/');
        var i = trimmed.LastIndexOf('/');
        return i <= 0 ? "/" : trimmed[..i];
    }

    internal static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        var u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes} B" : $"{v:0.#} {units[u]}";
    }

    /// <summary>Passes reads and writes through, reporting progress and stopping when cancelled.</summary>
    private sealed class CancellableStream : Stream
    {
        private readonly Stream _inner;
        private readonly CancellationToken _ct;
        private readonly Action<long> _progress;

        public CancellableStream(Stream inner, CancellationToken ct, Action<long> progress)
        {
            _inner = inner;
            _ct = ct;
            _progress = progress;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _ct.ThrowIfCancellationRequested();
            var n = _inner.Read(buffer, offset, count);
            _progress(n);
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _ct.ThrowIfCancellationRequested();
            _inner.Write(buffer, offset, count);
            _progress(count);
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
