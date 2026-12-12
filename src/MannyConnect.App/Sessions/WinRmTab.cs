using MannyConnect.Core.Launching;
using MannyConnect.Core.Model;

namespace MannyConnect.App.Sessions;

/// <summary>
/// PowerShell over WinRM (Enter-PSSession). On Windows it opens in a tab: the local PowerShell runs in a pseudo
/// console inside the terminal. On macOS and Linux it opens pwsh in a terminal window (see Launcher), or explains
/// that pwsh is needed.
/// </summary>
public static class WinRmTab
{
    public static bool IsSupported => OperatingSystem.IsWindows() && LocalConsoleBackend.IsSupported;

    /// <summary>The backend for a WinRM tab: the local PowerShell running Enter-PSSession.</summary>
    public static ITerminalBackend CreateBackend(ConnectionNode node)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var exe = PowerShellRemoting.FindLocal() ?? "powershell.exe";
        return new LocalConsoleBackend(exe, PowerShellRemoting.Arguments(node), "WinRM");
    }
}
