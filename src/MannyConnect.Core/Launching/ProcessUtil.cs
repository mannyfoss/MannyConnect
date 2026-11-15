using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace MannyConnect.Core.Launching;

public static class ProcessUtil
{
    /// <summary>Finds an executable on PATH (and adds .exe on Windows). Returns null if not found.</summary>
    public static string? Which(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (Path.IsPathRooted(name)) return File.Exists(name) ? name : null;

        var candidates = OperatingSystem.IsWindows() && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? new[] { name + ".exe", name }
            : new[] { name };

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var c in candidates)
            {
                try
                {
                    var full = Path.Combine(dir.Trim('"'), c);
                    if (File.Exists(full)) return full;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }

    /// <summary>Returns the first candidate that exists, either as a full path or on PATH.</summary>
    public static string? FindFirst(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            var expanded = Environment.ExpandEnvironmentVariables(c);
            if (Path.IsPathRooted(expanded))
            {
                if (File.Exists(expanded)) return expanded;
            }
            else if (Which(expanded) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    public static Process Start(string fileName, IEnumerable<string> args, bool newConsole = false,
        IDictionary<string, string>? env = null, bool redirectStdin = false)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            RedirectStandardInput = redirectStdin,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env is not null)
            foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

        if (newConsole && OperatingSystem.IsWindows())
        {
            // A console program started with ShellExecute gets its own console window.
            psi.UseShellExecute = true;
            psi.RedirectStandardInput = false;
            if (env is not null && env.Count > 0)
                throw new LaunchException("Internal error: environment variables can't be combined with a new console.");
        }

        try
        {
            return Process.Start(psi) ?? throw new LaunchException($"Could not start {fileName}.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new LaunchException($"Could not start \"{fileName}\": {ex.Message}", ex);
        }
    }

    /// <summary>Runs a short command and returns its exit code and standard output.</summary>
    public static (int ExitCode, string Output) Run(string fileName, params string[] args)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(15000);
        return (p.HasExited ? p.ExitCode : -1, output);
    }

    /// <summary>Opens a URL or file with the system's default handler.</summary>
    public static Process? Open(string target)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            if (OperatingSystem.IsMacOS())
                return Process.Start("open", new[] { target });
            return Process.Start("xdg-open", new[] { target });
        }
        catch (Exception ex)
        {
            throw new LaunchException($"Could not open {target}: {ex.Message}", ex);
        }
    }

    /// <summary>Sends a Wake-on-LAN magic packet to the given MAC address.</summary>
    public static void WakeOnLan(string macAddress)
    {
        var hex = new string(macAddress.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length != 12) throw new LaunchException($"\"{macAddress}\" is not a valid MAC address.");
        var mac = Convert.FromHexString(hex);

        var packet = new byte[6 + 16 * 6];
        for (var i = 0; i < 6; i++) packet[i] = 0xFF;
        for (var i = 0; i < 16; i++) Buffer.BlockCopy(mac, 0, packet, 6 + i * 6, 6);

        using var client = new UdpClient();
        client.EnableBroadcast = true;
        client.Send(packet, packet.Length, new IPEndPoint(IPAddress.Broadcast, 9));
        client.Send(packet, packet.Length, new IPEndPoint(IPAddress.Broadcast, 7));
    }
}

/// <summary>Child processes that must not outlive MannyConnect (embedded RDP sessions).</summary>
public static class ChildProcesses
{
    private static readonly List<Process> Processes = new();
    private static bool _hooked;

    public static void Track(Process p)
    {
        lock (Processes)
        {
            Processes.RemoveAll(x => { try { return x.HasExited; } catch (Exception) { return true; } });
            Processes.Add(p);
            if (_hooked) return;
            _hooked = true;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAll();
        }
    }

    public static void KillAll()
    {
        lock (Processes)
        {
            foreach (var p in Processes)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (Exception) { }
            }
            Processes.Clear();
        }
    }
}
