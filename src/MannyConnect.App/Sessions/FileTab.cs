using Avalonia.Controls;
using MannyConnect.App.ViewModels;
using MannyConnect.Core.Model;

namespace MannyConnect.App.Sessions;

/// <summary>A tab that is a file browser for the whole connection (FTP/FTPS, SMB).</summary>
public sealed class FileTab : SessionTab
{
    private readonly Func<CancellationToken, IRemoteFiles> _open;
    private FilePanel? _panel;

    public FileTab(MainViewModel owner, ConnectionNode node, Func<CancellationToken, IRemoteFiles> open) : base(owner, node) => _open = open;

    protected override string ClientName => ProtocolInfo.DisplayName(Node.Protocol);

    protected override Control CreateContent()
    {
        var start = Node.Get("RemotePath").Trim();
        if (start.Length > 0 && !start.StartsWith('/')) start = "/" + start;
        _panel = new FilePanel(Owner, Node.Name, _open, startFolder: start.Length > 0 ? start.Replace('\\', '/') : null, sideBySide: false);
        return _panel;
    }

    protected override async Task ConnectCoreAsync(CancellationToken ct)
    {
        _ = View;
        await _panel!.ConnectAsync(ct);
    }

    protected override void DisconnectCore() => _panel?.Disconnect();
}
