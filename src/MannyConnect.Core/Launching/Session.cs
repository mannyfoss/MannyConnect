using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using MannyConnect.Core.Model;

namespace MannyConnect.Core.Launching;

public class LaunchException : Exception
{
    public LaunchException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>A running (or launched) remote session.</summary>
public sealed class Session : INotifyPropertyChanged
{
    private string _status;
    private bool _isRunning;

    public Session(ConnectionNode node, string clientName, Process? process)
    {
        Node = node;
        ClientName = clientName;
        Process = process;
        StartedAt = DateTime.Now;
        _isRunning = process is not null;
        _status = process is not null ? "Connected" : "Launched";

        if (process is not null)
        {
            try
            {
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) => MarkEnded();
                if (process.HasExited) MarkEnded();
            }
            catch (InvalidOperationException)
            {
                MarkEnded();
            }
        }
    }

    /// <summary>A session hosted inside the app (terminal / VNC tab). <paramref name="close"/> disconnects it.</summary>
    public Session(ConnectionNode node, string clientName, Action close)
    {
        Node = node;
        ClientName = clientName;
        StartedAt = DateTime.Now;
        _closeAction = close;
        _isRunning = true;
        _status = "Connecting";
        IsEmbedded = true;
    }

    private readonly Action? _closeAction;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? Ended;

    /// <summary>True for sessions shown in a tab inside MannyConnect.</summary>
    public bool IsEmbedded { get; }

    public void SetStatus(string status) => Status = status;

    public ConnectionNode Node { get; }
    public string Title => Node.Name;
    public string ClientName { get; }
    public Process? Process { get; }
    public DateTime StartedAt { get; }
    public string Protocol => ProtocolInfo.DisplayName(Node.Protocol);
    public string Badge => Node.Badge;
    public string Target => Node.Subtitle;

    /// <summary>Optional action run once the session ends (post-connection external tool).</summary>
    public Action? OnEnded { get; set; }

    public bool IsRunning
    {
        get => _isRunning;
        private set { _isRunning = value; OnPropertyChanged(); }
    }

    public string Status
    {
        get => _status;
        private set { _status = value; OnPropertyChanged(); }
    }

    public string Duration
    {
        get
        {
            var d = DateTime.Now - StartedAt;
            return d.TotalHours >= 1 ? $"{(int)d.TotalHours}h {d.Minutes:00}m" : $"{d.Minutes}m {d.Seconds:00}s";
        }
    }

    public void Tick() => OnPropertyChanged(nameof(Duration));

    public bool CanClose => (Process is not null || _closeAction is not null) && IsRunning;

    public void Close()
    {
        if (_closeAction is not null)
        {
            _closeAction();
            return;
        }
        try
        {
            if (Process is { HasExited: false })
            {
                if (!Process.CloseMainWindow()) Process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // Process may already be gone.
        }
    }

    public void MarkEnded()
    {
        if (!_isRunning && _status == "Disconnected") return;
        IsRunning = false;
        Status = "Disconnected";
        OnPropertyChanged(nameof(CanClose));
        try { OnEnded?.Invoke(); } catch (Exception) { }
        OnEnded = null;
        Ended?.Invoke(this, EventArgs.Empty);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
