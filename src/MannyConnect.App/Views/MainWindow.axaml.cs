using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MannyConnect.App.ViewModels;
using MannyConnect.Core.Model;

namespace MannyConnect.App.Views;

public partial class MainWindow : Window
{
    private static readonly DataFormat<ConnectionNode> NodeFormat =
        DataFormat.CreateInProcessFormat<ConnectionNode>("mannyconnect-node");
    private PointerPressedEventArgs? _dragPress;
    private Point? _dragStart;
    private ConnectionNode? _dragNode;
    private bool _closeConfirmed;

    public MainWindow()
    {
        InitializeComponent();

        Tree.AddHandler(DoubleTappedEvent, OnTreeDoubleTapped, RoutingStrategies.Bubble, handledEventsToo: true);
        Tree.AddHandler(KeyDownEvent, OnTreeKeyDown, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerMovedEvent, OnTreePointerMoved, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerReleasedEvent, (_, _) => { _dragStart = null; _dragNode = null; }, RoutingStrategies.Tunnel);
        Tree.AddHandler(DragDrop.DragOverEvent, OnTreeDragOver);
        Tree.AddHandler(DragDrop.DropEvent, OnTreeDrop);

        SearchBox.KeyDown += OnSearchKeyDown;
        QuickConnectBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Vm is { } vm) vm.QuickConnectCommand.Execute(null);
        };
        DocTabs.AddHandler(PointerReleasedEvent, OnDocTabsPointerReleased, RoutingStrategies.Tunnel);

        KeyDown += OnWindowKeyDown;
#if !WINDOWS
        if (OperatingSystem.IsLinux())
        {
            // Clicking anywhere in MannyConnect takes the keyboard back from an embedded RDP session.
            AddHandler(PointerPressedEvent, (_, _) =>
            {
                if (TryGetPlatformHandle()?.Handle is { } xid) MannyConnect.App.Sessions.X11.ReclaimFocus(xid);
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
        }
#endif
        RecentMenu.SubmenuOpened += (_, _) => BuildRecentMenu();
        ToolsMenu.SubmenuOpened += (_, _) => BuildToolsMenu();
        BuildRecentMenu();
        BuildToolsMenu();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (Vm is { } vm)
        {
            vm.FocusNameRequested += () => Dispatcher.UIThread.Post(() => vm.Home.HomeView.FocusName(), DispatcherPriority.Background);
            vm.Home.HomeView.NameEditFinished += () => Tree.Focus();

            Width = vm.Settings.WindowWidth;
            Height = vm.Settings.WindowHeight;
            Opened += (_, _) =>
            {
                App.ApplyDensity(this, vm.Settings.InterfaceSize);
                App.ApplyTreeStyle(this, vm.Settings.TreeStyle);
                if (Classes.Contains("compact") && Math.Abs(vm.Settings.TreeWidth - 320) < 1)
                    MainGrid.ColumnDefinitions[0].Width = new GridLength(270);
                // Never open bigger than the screen.
                if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen)
                {
                    var maxW = screen.WorkingArea.Width / screen.Scaling;
                    var maxH = screen.WorkingArea.Height / screen.Scaling;
                    if (Width > maxW || Height > maxH)
                    {
                        Width = Math.Min(Width, maxW);
                        Height = Math.Min(Height, maxH);
                        WindowState = WindowState.Maximized;
                    }
                }
            };
            MainGrid.ColumnDefinitions[0].Width = new GridLength(Math.Clamp(vm.Settings.TreeWidth, 220, 700));
            BuildRecentMenu();
            BuildToolsMenu();
        }
    }

    // ----------------------------------------------------------------- menus

    private void BuildRecentMenu()
    {
        if (Vm is not { } vm) return;
        var items = new List<MenuItem>();
        foreach (var path in vm.Settings.RecentFiles)
        {
            items.Add(new MenuItem
            {
                Header = path.Replace("_", "__"),
                Command = vm.OpenRecentCommand,
                CommandParameter = path,
            });
        }
        if (items.Count == 0) items.Add(new MenuItem { Header = "(none)", IsEnabled = false });
        RecentMenu.ItemsSource = items;
    }

    private void BuildToolsMenu()
    {
        if (Vm is not { } vm) return;
        var items = new List<object>();
        if (MannyConnect.Core.Settings.Policy.Current.DisableExternalTools)
        {
            ToolsMenu.ItemsSource = new[] { new MenuItem { Header = "(disabled by your organisation)", IsEnabled = false } };
            return;
        }
        foreach (var tool in vm.Settings.ExternalTools)
            items.Add(new MenuItem { Header = tool.DisplayName.Replace("_", "__"), Command = vm.RunToolCommand, CommandParameter = tool });
        if (items.Count == 0) items.Add(new MenuItem { Header = "(none – add some in Settings)", IsEnabled = false });
        ToolsMenu.ItemsSource = items;
    }

    private void OnExitClick(object? sender, RoutedEventArgs e) => Close();

    private void OnRenameClick(object? sender, RoutedEventArgs e) => FocusName();

    private void FocusName()
    {
        if (Vm is not { SelectedNode: not null } vm) return;
        vm.SelectedTab = vm.Home;
        Dispatcher.UIThread.Post(() => vm.Home.HomeView.FocusName(), DispatcherPriority.Background);
    }

    private void OnDocTabsPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Middle || Vm is not { } vm) return;
        if ((e.Source as Visual)?.FindAncestorOfType<Avalonia.Controls.Primitives.TabStripItem>(includeSelf: true)?.DataContext is MannyConnect.App.Sessions.DocumentTab tab
            && tab.CanClose)
        {
            vm.CloseTab(tab);
            e.Handled = true;
        }
    }

    // ----------------------------------------------------------------- keyboard

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.F2)
        {
            FocusName();
            e.Handled = true;
        }
    }

    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        switch (e.Key)
        {
            case Key.Enter:
                vm.ConnectCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Delete:
                vm.DeleteCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Escape)
        {
            vm.SearchText = "";
            Tree.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            var first = vm.FirstSearchResult();
            if (first is not null)
            {
                vm.SelectedNode = first;
                vm.ConnectCommand.Execute(first);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            var first = vm.FirstSearchResult();
            if (first is not null) vm.SelectedNode = first;
            Tree.Focus();
            e.Handled = true;
        }
    }

    // ----------------------------------------------------------------- tree mouse

    private static ConnectionNode? NodeFrom(object? source) =>
        (source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.DataContext as ConnectionNode;

    private void OnTreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Double-clicking a folder just expands it (the TreeView handles that).
        if (NodeFrom(e.Source) is { IsFolder: false } node && Vm is { } vm)
            vm.ConnectCommand.Execute(node);
    }

    private void OnTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var node = NodeFrom(e.Source);
        var props = e.GetCurrentPoint(Tree).Properties;
        if (props.IsRightButtonPressed)
        {
            // Make right-click select the item so the context menu acts on it.
            if (node is not null && Vm is { } vm) vm.SelectedNode = node;
            return;
        }
        if (props.IsLeftButtonPressed && node is not null && e.ClickCount == 1)
        {
            _dragStart = e.GetPosition(Tree);
            _dragNode = node;
            _dragPress = e;
        }
    }

    private async void OnTreePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragStart is not { } start || _dragNode is null) return;
        var p = e.GetPosition(Tree);
        if (Math.Abs(p.X - start.X) < 6 && Math.Abs(p.Y - start.Y) < 6) return;

        var node = _dragNode;
        _dragStart = null;
        _dragNode = null;
        if (_dragPress is not { } press) return;
        _dragPress = null;
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(NodeFormat, node));
        await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
    }

    private (ConnectionNode? Target, DropPosition Position) DropTarget(DragEventArgs e)
    {
        var item = (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true);
        if (item?.DataContext is not ConnectionNode target) return (null, DropPosition.After);

        // Measure against the item's own row, not its expanded children.
        Visual header = item.GetVisualDescendants().OfType<ContentPresenter>()
            .FirstOrDefault(c => c.Name == "PART_HeaderPresenter") as Visual ?? item;
        var y = e.GetPosition(header).Y;
        var h = Math.Max(1, header.Bounds.Height);

        if (target.IsFolder)
        {
            if (y < h * 0.25) return (target, DropPosition.Before);
            if (y > h * 0.75 && !target.IsExpanded) return (target, DropPosition.After);
            return (target, DropPosition.Inside);
        }
        return (target, y < h / 2 ? DropPosition.Before : DropPosition.After);
    }

    private static ConnectionNode? DraggedNode(DragEventArgs e) => e.DataTransfer.TryGetValue(NodeFormat);

    private void OnTreeDragOver(object? sender, DragEventArgs e)
    {
        var node = DraggedNode(e);
        if (node is null) { e.DragEffects = DragDropEffects.None; return; }
        var (target, position) = DropTarget(e);
        var invalid = target is not null && (ReferenceEquals(target, node) || node.IsAncestorOf(target));
        e.DragEffects = invalid ? DragDropEffects.None : DragDropEffects.Move;
        if (Vm is { } vm && !invalid)
        {
            vm.StatusText = target is null
                ? $"Move \"{node.Name}\" to the top level"
                : position == DropPosition.Inside
                    ? $"Move \"{node.Name}\" into \"{target.Name}\""
                    : $"Move \"{node.Name}\" {(position == DropPosition.Before ? "above" : "below")} \"{target.Name}\"";
        }
        e.Handled = true;
    }

    private void OnTreeDrop(object? sender, DragEventArgs e)
    {
        var node = DraggedNode(e);
        if (node is null || Vm is not { } vm) return;
        var (target, position) = DropTarget(e);
        if (vm.MoveNode(node, target, position)) vm.StatusText = $"Moved \"{node.Name}\"";
        e.Handled = true;
    }

    // ----------------------------------------------------------------- closing

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        if (Vm is { } vm)
        {
            var autoSaves = vm.Settings.AutoSave && vm.File.FilePath is not null;
            if (!_closeConfirmed && vm.IsDirty && !autoSaves)
            {
                e.Cancel = true;
                if (await vm.ConfirmDiscardAsync())
                {
                    _closeConfirmed = true;
                    Close();
                }
                return;
            }

            if (WindowState == WindowState.Normal)
            {
                vm.Settings.WindowWidth = Width;
                vm.Settings.WindowHeight = Height;
            }
            vm.Settings.TreeWidth = MainGrid.ColumnDefinitions[0].ActualWidth;
            vm.Shutdown();
        }
        base.OnClosing(e);
    }
}
