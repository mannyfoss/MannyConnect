using System.Diagnostics;
using System.Text;
using MannyConnect.Core.Model;
using MannyConnect.Core.Settings;

namespace MannyConnect.Core.Launching;

/// <summary>
/// Opens connections with the platform's native clients:
/// <list type="bullet">
/// <item>RDP – mstsc (Windows), FreeRDP (Linux), Windows App / Microsoft Remote Desktop (macOS)</item>
/// <item>SSH / Telnet / rlogin / raw – PuTTY or OpenSSH in a terminal</item>
/// <item>VNC – TigerVNC / RealVNC / TightVNC / UltraVNC, or Screen Sharing on macOS</item>
/// <item>HTTP(S) – default browser; ICA – Citrix Workspace via a generated .ica file</item>
/// </list>
/// </summary>
public sealed class Launcher
{
    private readonly AppSettings _settings;

    public Launcher(AppSettings settings) => _settings = settings;

    /// <summary>Messages for the log panel (info level).</summary>
    public event Action<string>? Log;

    public Session Connect(ConnectionNode node)
    {
        if (node.IsFolder) throw new LaunchException("Folders can't be connected to. Pick a connection.");
        var protocol = node.Protocol;
        if (protocol != ProtocolType.IntApp && string.IsNullOrWhiteSpace(node.Hostname))
            throw new LaunchException($"\"{node.Name}\" has no host name.");
        ConnectionSafety.Validate(node);
        if (!Policy.Current.IsProtocolAllowed(protocol))
            throw new LaunchException($"{ProtocolInfo.DisplayName(protocol)} connections are blocked by your organisation's policy.");

        RunToolByName(node.Get("PreExtApp"), node, waitIfRequested: true);

        var session = protocol switch
        {
            ProtocolType.RDP => LaunchRdp(node),
            ProtocolType.SSH1 or ProtocolType.SSH2 or ProtocolType.Telnet or ProtocolType.Rlogin or ProtocolType.RAW or ProtocolType.PowerShell
                => LaunchTerminal(node),
            ProtocolType.VNC => LaunchVnc(node),
            ProtocolType.HTTP or ProtocolType.HTTPS => LaunchWeb(node),
            ProtocolType.ICA => LaunchIca(node),
            ProtocolType.IntApp => LaunchExternalApp(node),
            _ => throw new LaunchException($"Protocol {protocol} is not supported."),
        };

        var post = node.Get("PostExtApp");
        if (!string.IsNullOrWhiteSpace(post))
        {
            if (session.IsRunning) session.OnEnded = () => RunToolByName(post, node, waitIfRequested: false);
            else Log?.Invoke($"\"{node.Name}\": post-connection tool skipped (session isn't tracked).");
        }
        return session;
    }

    // ===================================================================================== RDP

    private Session LaunchRdp(ConnectionNode node)
    {
        if (OperatingSystem.IsWindows()) return LaunchMstsc(node);
        if (OperatingSystem.IsMacOS())
        {
            var file = WriteTempFile(node, ".rdp", BuildRdpFile(node));
            ProcessUtil.Open(file);
            Log?.Invoke("macOS: opened the .rdp file with your default Remote Desktop app. Enter the password there if asked.");
            return new Session(node, "Windows App", (System.Diagnostics.Process?)null);
        }
        return LaunchFreeRdp(node);
    }

    private Session LaunchMstsc(ConnectionNode node)
    {
        var host = node.Hostname.Trim();
        var user = node.Username;
        var domain = node.Domain;
        var password = node.Password;
        var target = "TERMSRV/" + host;

        var addedCredential = false;
        if (!string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(password) && OperatingSystem.IsWindows())
        {
            var fullUser = string.IsNullOrEmpty(domain) || user.Contains('\\') || user.Contains('@') ? user : $"{domain}\\{user}";
            try
            {
                var existed = WindowsCredentials.Exists(target);
                addedCredential = WindowsCredentials.Write(target, fullUser, password) && !existed;
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Could not store credentials for mstsc ({ex.Message}); you'll be asked for the password.");
            }
        }

        var file = WriteTempFile(node, ".rdp", BuildRdpFile(node));
        var process = ProcessUtil.Start(Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\mstsc.exe"), new[] { file });

        // Remove the credential and the temp file once mstsc has had time to read them.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20));
            if (addedCredential && _settings.CleanupRdpCredentials && OperatingSystem.IsWindows())
            {
                try { WindowsCredentials.Delete(target); } catch (Exception) { }
            }
        });
        return new Session(node, "mstsc", process);
    }

    public static (int W, int H)? ParseResolution(string resolution)
    {
        if (!resolution.StartsWith("Res", StringComparison.Ordinal)) return null;
        var parts = resolution[3..].Split('x');
        return parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h) ? (w, h) : null;
    }

    public static int ColorDepth(string colors) => colors switch
    {
        "Colors256" => 8,
        "Colors15Bit" => 15,
        "Colors24Bit" => 24,
        "Colors32Bit" => 32,
        _ => 16,
    };

    private static bool B(ConnectionNode n, string key) => n.Get(key) == "true";

    /// <summary>
    /// True when the remote desktop should follow the size of its tab or window (dynamic resolution): "Fit to window"
    /// or full screen with "Automatic resize" on. A fixed resolution or "Smart size" keeps its size and is scaled.
    /// </summary>
    public static bool FollowsWindowSize(ConnectionNode node)
    {
        var resolution = node.Get("Resolution");
        return resolution != "SmartSize" && ParseResolution(resolution) is null && B(node, "AutomaticResize");
    }

    /// <summary>
    /// The remote desktop's scale factor in percent (100–500). "Auto" uses <paramref name="displayScale"/> (this
    /// screen's scaling, e.g. 2 on a Retina display) when the desktop follows the window size, and 100 for a fixed
    /// resolution, which is scaled to fit instead.
    /// </summary>
    public static int DesktopScalePercent(ConnectionNode node, double displayScale = 1)
    {
        var value = node.Get("DesktopScale");
        if (int.TryParse(value, out var pct)) return Math.Clamp(pct, 100, 500);
        if (ParseResolution(node.Get("Resolution")) is not null || double.IsNaN(displayScale)) return 100;
        return Math.Clamp((int)Math.Round(displayScale * 100 / 25) * 25, 100, 500);
    }

    /// <summary>RDP's device scale factor only allows 100, 140 or 180.</summary>
    public static int DeviceScalePercent(int desktopScale) => desktopScale switch
    {
        < 130 => 100,
        < 170 => 140,
        _ => 180,
    };

    public static string BuildRdpFile(ConnectionNode node)
    {
        var sb = new StringBuilder();
        // Values come from the connections file: strip line breaks so a value can't add extra .rdp settings.
        void L(string line) => sb.Append(ConnectionSafety.SingleLine(line)).Append("\r\n");

        L($"full address:s:{node.Hostname.Trim()}:{node.Port}");
        if (!string.IsNullOrEmpty(node.Username)) L($"username:s:{node.Username}");
        if (!string.IsNullOrEmpty(node.Domain)) L($"domain:s:{node.Domain}");

        var resolution = node.Get("Resolution");
        var size = ParseResolution(resolution);
        L($"screen mode id:i:{(resolution == "Fullscreen" ? 2 : 1)}");
        if (size is { } s)
        {
            L($"desktopwidth:i:{s.W}");
            L($"desktopheight:i:{s.H}");
        }
        L($"smart sizing:i:{(resolution == "SmartSize" ? 1 : 0)}");
        L($"dynamic resolution:i:{(FollowsWindowSize(node) ? 1 : 0)}");
        L($"session bpp:i:{ColorDepth(node.Get("Colors"))}");
        if (int.TryParse(node.Get("DesktopScale"), out _))
        {
            var pct = DesktopScalePercent(node);
            L($"desktopscalefactor:i:{pct}");
            L($"devicescalefactor:i:{DeviceScalePercent(pct)}");
        }
        L($"administrative session:i:{(B(node, "UseConsoleSession") ? 1 : 0)}");
        L($"enablecredsspsupport:i:{(B(node, "UseCredSsp") ? 1 : 0)}");
        L($"authentication level:i:{node.Get("RDPAuthenticationLevel") switch { "AuthRequired" => 1, "WarnOnFailedAuth" => 2, _ => 0 }}");
        L("prompt for credentials:i:0");

        L($"redirectdrives:i:{(B(node, "RedirectDiskDrives") ? 1 : 0)}");
        if (B(node, "RedirectDiskDrives")) L("drivestoredirect:s:*");
        L($"redirectprinters:i:{(B(node, "RedirectPrinters") ? 1 : 0)}");
        L($"redirectcomports:i:{(B(node, "RedirectPorts") ? 1 : 0)}");
        L($"redirectsmartcards:i:{(B(node, "RedirectSmartCards") ? 1 : 0)}");
        L($"keyboardhook:i:{(B(node, "RedirectKeys") ? 1 : 2)}");
        L($"audiomode:i:{node.Get("RedirectSound") switch { "BringToThisComputer" => 0, "LeaveAtRemoteComputer" => 1, _ => 2 }}");
        L($"audioqualitymode:i:{node.Get("SoundQuality") switch { "Medium" => 1, "High" => 2, _ => 0 }}");
        L("redirectclipboard:i:1");

        L($"disable wallpaper:i:{(B(node, "DisplayWallpaper") ? 0 : 1)}");
        L($"disable themes:i:{(B(node, "DisplayThemes") ? 0 : 1)}");
        L($"allow font smoothing:i:{(B(node, "EnableFontSmoothing") ? 1 : 0)}");
        L($"allow desktop composition:i:{(B(node, "EnableDesktopComposition") ? 1 : 0)}");
        L($"bitmapcachepersistenable:i:{(B(node, "CacheBitmaps") ? 1 : 0)}");

        var lb = node.Get("LoadBalanceInfo");
        if (!string.IsNullOrEmpty(lb)) L($"loadbalanceinfo:s:{lb}");

        var gwMethod = node.Get("RDGatewayUsageMethod");
        var gwHost = node.Get("RDGatewayHostname");
        if (gwMethod != "Never" && !string.IsNullOrEmpty(gwHost))
        {
            L($"gatewayhostname:s:{gwHost}");
            L($"gatewayusagemethod:i:{(gwMethod == "Always" ? 1 : 2)}");
            L("gatewayprofileusagemethod:i:1");
            var creds = node.Get("RDGatewayUseConnectionCredentials");
            L($"gatewaycredentialssource:i:{(creds == "SmartCard" ? 1 : 0)}");
            L($"promptcredentialonce:i:{(creds == "Yes" ? 1 : 0)}");
        }
        else
        {
            L("gatewayusagemethod:i:0");
        }
        return sb.ToString();
    }

    /// <summary>The FreeRDP client to use (settings path, else xfreerdp3 / xfreerdp / …), or null.</summary>
    public static string? FindFreeRdp(AppSettings settings, bool embeddable = false) => embeddable
        ? ProcessUtil.FindFirst(settings.FreeRdpPath, "xfreerdp3", "xfreerdp")
        : ProcessUtil.FindFirst(settings.FreeRdpPath, "xfreerdp3", "sdl-freerdp3", "xfreerdp", "wlfreerdp", "sdl-freerdp");

    public static bool IsFreeRdp3(string exe) => Path.GetFileName(exe).Contains('3');

    /// <summary>
    /// FreeRDP command-line arguments for a connection (everything except the password, which goes via stdin).
    /// When <paramref name="embedSize"/> is set the session is sized for a tab instead of its own window.
    /// <paramref name="builtin"/> builds arguments for the bundled helper (mannyconnect-rdp), which asks
    /// MannyConnect about unknown certificates instead of trusting them on first use, and has no printer or
    /// smart card support.
    /// </summary>
    public static List<string> BuildFreeRdpArgs(ConnectionNode node, bool v3, (int W, int H)? embedSize = null, bool builtin = false,
        double displayScale = 1)
    {
        var args = new List<string> { $"/v:{node.Hostname.Trim()}:{node.Port}" };
        if (!builtin) args.Add($"/t:{node.Name}");
        if (!string.IsNullOrEmpty(node.Username)) args.Add($"/u:{node.Username}");
        if (!string.IsNullOrEmpty(node.Domain)) args.Add($"/d:{node.Domain}");

        var resolution = node.Get("Resolution");
        var fixedSize = ParseResolution(resolution);
        var dynamic = FollowsWindowSize(node);
        if (embedSize is { } e)
        {
            // In a tab: a chosen resolution is used as is and scaled to fit the tab; otherwise the session starts
            // at the tab's size and (with "Automatic resize") follows it.
            if (fixedSize is { } f) args.Add($"/size:{f.W}x{f.H}");
            else args.Add($"/size:{Math.Max(e.W, 320)}x{Math.Max(e.H, 240)}");
            if (dynamic) args.Add(v3 ? "+dynamic-resolution" : "/dynamic-resolution");
            else args.Add("/smart-sizing");
        }
        else
        {
            if (resolution == "Fullscreen") args.Add("/f");
            else if (fixedSize is { } s) args.Add($"/size:{s.W}x{s.H}");
            if (dynamic) args.Add(v3 ? "+dynamic-resolution" : "/dynamic-resolution");
            if (resolution == "SmartSize") args.Add("/smart-sizing");
        }
        if (DesktopScalePercent(node, embedSize is not null ? displayScale : 1) is var pct && pct != 100)
        {
            args.Add($"/scale-desktop:{pct}");
            args.Add($"/scale:{DeviceScalePercent(pct)}");
        }

        args.Add($"/bpp:{ColorDepth(node.Get("Colors"))}");
        if (B(node, "UseConsoleSession")) args.Add("/admin");
        // Without CredSSP/NLA: TLS security ("/sec:nla:off" does not reliably disable NLA in FreeRDP 3).
        if (!B(node, "UseCredSsp")) args.Add("/sec:tls");

        var auth = node.Get("RDPAuthenticationLevel");
        if (auth == "NoAuth") args.Add(v3 ? "/cert:ignore" : "/cert-ignore");
        else if (!builtin) args.Add(v3 ? "/cert:tofu" : "/cert-tofu");

        args.Add("+clipboard");
        if (B(node, "RedirectDiskDrives")) args.Add("+home-drive");
        if (B(node, "RedirectPrinters") && !builtin) args.Add("/printer");
        if (B(node, "RedirectSmartCards") && !builtin) args.Add("/smartcard");
        if (node.Get("RedirectSound") == "BringToThisComputer") args.Add("/sound");
        args.Add(B(node, "DisplayWallpaper") ? "+wallpaper" : "-wallpaper");
        args.Add(B(node, "DisplayThemes") ? "+themes" : "-themes");
        if (B(node, "EnableFontSmoothing")) args.Add("+fonts");
        if (B(node, "EnableDesktopComposition")) args.Add("+aero");
        var lb = node.Get("LoadBalanceInfo");
        if (!string.IsNullOrEmpty(lb)) args.Add($"/load-balance-info:{lb}");

        var gwHost = node.Get("RDGatewayHostname");
        if (node.Get("RDGatewayUsageMethod") != "Never" && !string.IsNullOrEmpty(gwHost))
        {
            var sameCreds = node.Get("RDGatewayUseConnectionCredentials") == "Yes";
            var gu = sameCreds ? node.Username : node.Get("RDGatewayUsername");
            var gd = sameCreds ? node.Domain : node.Get("RDGatewayDomain");
            var gp = sameCreds ? node.Password : node.Get("RDGatewayPassword");
            if (v3)
            {
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(gu)) parts.Add(GatewaySubOption("u", gu));
                if (!string.IsNullOrEmpty(gd)) parts.Add(GatewaySubOption("d", gd));
                if (!string.IsNullOrEmpty(gp)) parts.Add(GatewaySubOption("p", gp));
                parts.Add(GatewaySubOption("g", gwHost));
                args.Add("/gateway:" + string.Join(",", parts));
            }
            else
            {
                args.Add($"/g:{gwHost}");
                if (!string.IsNullOrEmpty(gu)) args.Add($"/gu:{gu}");
                if (!string.IsNullOrEmpty(gd)) args.Add($"/gd:{gd}");
                if (!string.IsNullOrEmpty(gp)) args.Add($"/gp:{gp}");
            }
        }
        return args;
    }

    /// <summary>
    /// One <c>key:value</c> element of FreeRDP 3's comma-separated <c>/gateway:</c> option. FreeRDP splits the list at
    /// commas that aren't escaped or inside quotes, then removes backslash escapes from each element, so a backslash
    /// goes before every comma, quote and backslash in the value. (Without it a comma or quote in a password broke
    /// the option, and FreeRDP then connected without the gateway; a backslash, as in DOMAIN\user, was dropped.)
    /// </summary>
    public static string GatewaySubOption(string key, string value)
    {
        var sb = new System.Text.StringBuilder(key.Length + 1 + value.Length * 2).Append(key).Append(':');
        foreach (var c in value)
        {
            if (c is '\\' or ',' or '"' or '\'') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Starts FreeRDP without exposing secrets on its command line or in its environment (both readable by other
    /// processes, <c>ps -E</c> and <c>/proc/&lt;pid&gt;/environ</c>): FreeRDP 3 reads all arguments (including
    /// passwords) from stdin with <c>/args-from:stdin</c>; FreeRDP 2 gets the password on stdin.
    /// </summary>
    public static Process StartFreeRdp(string exe, List<string> args, string password)
    {
        var v3 = IsFreeRdp3(exe);
        string? stdinText = null;
        if (v3)
        {
            if (args.Any(a => a.Contains('\n') || a.Contains('\r')))
                throw new LaunchException("A connection setting contains a line break.");
            var all = new List<string>(args);
            if (!string.IsNullOrEmpty(password))
            {
                if (password.Contains('\n') || password.Contains('\r')) throw new LaunchException("The password contains a line break.");
                all.Add("/p:" + password);
            }
            stdinText = string.Join("\n", all) + "\n";
            args = new List<string> { "/args-from:stdin" };
        }
        else if (!string.IsNullOrEmpty(password))
        {
            stdinText = password + "\n";
            args.Add("/from-stdin:force");
        }

        // On Linux, have the kernel kill FreeRDP if MannyConnect dies (otherwise an embedded session can be orphaned).
        if (OperatingSystem.IsLinux() && ProcessUtil.Which("setpriv") is { } setpriv)
        {
            args.InsertRange(0, new[] { "--pdeathsig", "KILL", "--", exe });
            exe = setpriv;
        }
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdinText is not null,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new LaunchException($"Could not start {exe}.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new LaunchException($"Could not start \"{exe}\": {ex.Message}", ex);
        }
        ChildProcesses.Track(process);
        if (stdinText is not null)
        {
            try
            {
                process.StandardInput.Write(stdinText);
                process.StandardInput.Flush();
                process.StandardInput.Close();
            }
            catch (IOException) { }
        }
        return process;
    }

    private Session LaunchFreeRdp(ConnectionNode node)
    {
        var exe = FindFreeRdp(_settings)
                  ?? throw new LaunchException(
                      "FreeRDP was not found. Install it (for example: sudo apt install freerdp3-x11, or freerdp2-x11) " +
                      "or set its path in Settings.");
        var args = BuildFreeRdpArgs(node, IsFreeRdp3(exe));
        var process = StartFreeRdp(exe, args, node.Password);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new Session(node, Path.GetFileName(exe), process);
    }

    // ===================================================================================== Terminal protocols

    private Session LaunchTerminal(ConnectionNode node)
    {
        if (OperatingSystem.IsWindows())
        {
            var putty = FindPutty();
            if (putty is not null && node.Protocol != ProtocolType.PowerShell &&
                (_settings.PreferPutty || node.Protocol is not (ProtocolType.SSH2 or ProtocolType.SSH1)))
                return LaunchPutty(node, putty);
        }

        var command = BuildTerminalCommand(node);

        if (OperatingSystem.IsWindows())
        {
            var exe = ProcessUtil.Which(command[0])
                      ?? throw new LaunchException(
                          $"Neither PuTTY nor \"{command[0]}\" was found. Install PuTTY, or enable the Windows " +
                          (node.Protocol == ProtocolType.Telnet ? "Telnet Client feature." : "OpenSSH Client feature."));
            var p = ProcessUtil.Start(exe, command.Skip(1), newConsole: true);
            return new Session(node, Path.GetFileName(exe), p);
        }

        if (OperatingSystem.IsMacOS())
        {
            var line = string.Join(" ", command.Select(ShellQuote));
            var script = $"tell application \"Terminal\"\nactivate\ndo script \"{line.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"\nend tell";
            ProcessUtil.Start("osascript", new[] { "-e", script });
            return new Session(node, "Terminal", (System.Diagnostics.Process?)null);
        }

        // Linux / BSD
        var (terminal, termArgs) = ResolveLinuxTerminal(command);
        var process = ProcessUtil.Start(terminal, termArgs);
        return new Session(node, Path.GetFileName(terminal), process);
    }

    private string? FindPutty() => ProcessUtil.FindFirst(
        _settings.PuttyPath,
        "putty.exe",
        @"%ProgramFiles%\PuTTY\putty.exe",
        @"%ProgramFiles(x86)%\PuTTY\putty.exe",
        @"%LOCALAPPDATA%\Programs\PuTTY\putty.exe");

    /// <summary>PuTTY 0.77+ can read the password from a file (-pwfile), keeping it off the command line.</summary>
    private static bool PuttySupportsPwFile(string putty)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(putty);
            return v.FileMajorPart > 0 || v.FileMinorPart >= 77;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static Session LaunchPutty(ConnectionNode node, string putty)
    {
        var args = new List<string>();
        switch (node.Protocol)
        {
            case ProtocolType.SSH1: args.Add("-ssh"); args.Add("-1"); break;
            case ProtocolType.SSH2: args.Add("-ssh"); args.Add("-2"); break;
            case ProtocolType.Telnet: args.Add("-telnet"); break;
            case ProtocolType.Rlogin: args.Add("-rlogin"); break;
            case ProtocolType.RAW: args.Add("-raw"); break;
        }

        var session = node.Get("PuttySession");
        if (!string.IsNullOrWhiteSpace(session) && session != "Default Settings")
        {
            args.Add("-load");
            args.Add(session);
        }

        args.Add("-P");
        args.Add(node.Port.ToString());
        if (!string.IsNullOrEmpty(node.Username) && node.Protocol != ProtocolType.RAW)
        {
            args.Add("-l");
            args.Add(node.Username);
        }
        string? pwFile = null;
        if (!string.IsNullOrEmpty(node.Password) && node.Protocol is ProtocolType.SSH1 or ProtocolType.SSH2)
        {
            if (PuttySupportsPwFile(putty))
            {
                pwFile = WritePrivateTempFile(".pw", node.Password);
                args.Add("-pwfile");
                args.Add(pwFile);
            }
            else
            {
                // Old PuTTY: only -pw exists (visible in the process list). Updating PuTTY is recommended.
                args.Add("-pw");
                args.Add(node.Password);
            }
        }
        args.Add(node.Hostname.Trim());

        var p = ProcessUtil.Start(putty, args);
        if (pwFile is not null)
            _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(15)); TryDelete(pwFile); });
        return new Session(node, "PuTTY", p);
    }

    /// <summary>The command (argv) to run inside a terminal for SSH/Telnet/rlogin/raw.</summary>
    public static List<string> BuildTerminalCommand(ConnectionNode node)
    {
        var host = node.Hostname.Trim();
        var port = node.Port.ToString();
        var user = node.Username;
        return node.Protocol switch
        {
            ProtocolType.SSH1 => BuildSsh(host, port, user, null),
            ProtocolType.SSH2 => BuildSsh(host, port, user, node),
            ProtocolType.PowerShell when node.Get("PowerShellTransport") == "WinRM" => BuildWinRm(node),
            ProtocolType.PowerShell => BuildPowerShellOverSsh(node, host, port, user),
            ProtocolType.Telnet => new List<string> { "telnet", host, port },
            ProtocolType.Rlogin => string.IsNullOrEmpty(user)
                ? new List<string> { "rlogin", host }
                : new List<string> { "rlogin", "-l", user, host },
            ProtocolType.RAW => new List<string> { OperatingSystem.IsWindows() ? "telnet" : "nc", host, port },
            _ => throw new LaunchException("Not a terminal protocol."),
        };

        static List<string> BuildWinRm(ConnectionNode node)
        {
            var exe = PowerShellRemoting.FindLocal() ?? throw new LaunchException(PowerShellRemoting.MissingPwshMessage);
            var cmd = new List<string> { exe };
            cmd.AddRange(PowerShellRemoting.Arguments(node));
            return cmd;
        }

        static List<string> BuildPowerShellOverSsh(ConnectionNode node, string host, string port, string user)
        {
            var cmd = BuildSsh(host, port, user, node);
            cmd.Insert(1, "-t"); // a terminal for the remote PowerShell
            cmd.Add(node.Get("PowerShellEdition") == "pwsh" ? "pwsh -NoLogo" : "powershell.exe -NoLogo");
            return cmd;
        }

        static List<string> BuildSsh(string host, string port, string user, ConnectionNode? ssh2)
        {
            var cmd = new List<string> { "ssh" };
            if (port != "22") { cmd.Add("-p"); cmd.Add(port); }
            if (ssh2 is not null)
            {
                // The same settings the built-in client uses; ConnectionSafety.Validate has already parsed them.
                var key = ssh2.Get("SSHPrivateKeyFile").Trim().Trim('"');
                if (key.Length > 0) { cmd.Add("-i"); cmd.Add(key); }
                if (string.Equals(ssh2.Get("SSHUseAgent"), "false", StringComparison.OrdinalIgnoreCase))
                    cmd.Add("-oIdentityAgent=none");
                var jumps = Ssh.JumpHost.ParseList(ssh2.Get("SSHJumpHost"));
                if (jumps.Count > 0) { cmd.Add("-J"); cmd.Add(string.Join(",", jumps)); }
                if (!Settings.Policy.Current.DisablePortForwarding)
                {
                    foreach (var f in Ssh.PortForward.ParseList(ssh2.Get("SSHPortForwards")))
                    {
                        cmd.Add(f.Kind switch { Ssh.ForwardKind.Local => "-L", Ssh.ForwardKind.Remote => "-R", _ => "-D" });
                        var target = f.TargetHost is { } t && t.Contains(':') ? $"[{t}]" : f.TargetHost;
                        cmd.Add(f.Kind == Ssh.ForwardKind.Dynamic
                            ? $"localhost:{f.ListenPort}"
                            : $"localhost:{f.ListenPort}:{target}:{f.TargetPort}");
                    }
                }
            }
            cmd.Add("--"); // nothing after this can be read as an ssh option
            cmd.Add(string.IsNullOrEmpty(user) ? host : $"{user}@{host}");
            return cmd;
        }
    }

    private (string Exe, List<string> Args) ResolveLinuxTerminal(List<string> command)
    {
        if (!string.IsNullOrWhiteSpace(_settings.TerminalCommand))
        {
            var parts = SplitCommandLine(_settings.TerminalCommand);
            var result = new List<string>();
            var placed = false;
            foreach (var p in parts.Skip(1))
            {
                if (p == "{cmd}") { result.AddRange(command); placed = true; }
                else result.Add(p);
            }
            if (!placed) result.AddRange(command);
            return (parts[0], result);
        }

        // name, arguments that precede the command
        (string Name, string[] Prefix)[] terminals =
        {
            ("gnome-terminal", new[] { "--wait", "--" }),
            ("konsole", new[] { "-e" }),
            ("xfce4-terminal", new[] { "--disable-server", "-x" }),
            ("tilix", new[] { "-e" }),
            ("alacritty", new[] { "-e" }),
            ("kitty", Array.Empty<string>()),
            ("wezterm", new[] { "start", "--" }),
            ("foot", Array.Empty<string>()),
            ("terminator", new[] { "-x" }),
            ("mate-terminal", new[] { "-x" }),
            ("lxterminal", new[] { "-e" }),
            ("x-terminal-emulator", new[] { "-e" }),
            ("xterm", new[] { "-e" }),
        };

        foreach (var (name, prefix) in terminals)
        {
            if (ProcessUtil.Which(name) is { } path)
            {
                var args = prefix.ToList();
                args.AddRange(command);
                return (path, args);
            }
        }
        throw new LaunchException("No terminal emulator was found. Set one in Settings → Terminal command, e.g. \"gnome-terminal -- {cmd}\".");
    }

    // ===================================================================================== VNC

    private Session LaunchVnc(ConnectionNode node)
    {
        var host = node.Hostname.Trim();
        var port = node.Port;

        if (OperatingSystem.IsMacOS() && string.IsNullOrWhiteSpace(_settings.VncViewerPath))
        {
            ProcessUtil.Open($"vnc://{host}:{port}");
            return new Session(node, "Screen Sharing", (System.Diagnostics.Process?)null);
        }

        var exe = OperatingSystem.IsWindows()
            ? ProcessUtil.FindFirst(_settings.VncViewerPath, "vncviewer.exe", "tvnviewer.exe",
                @"%ProgramFiles%\TigerVNC\vncviewer.exe", @"%ProgramFiles%\RealVNC\VNC Viewer\vncviewer.exe",
                @"%ProgramFiles%\TightVNC\tvnviewer.exe", @"%ProgramFiles%\uvnc bvba\UltraVNC\vncviewer.exe",
                @"%ProgramFiles(x86)%\uvnc bvba\UltraVNC\vncviewer.exe")
            : ProcessUtil.FindFirst(_settings.VncViewerPath, "vncviewer", "xtigervncviewer", "tigervnc", "gvncviewer");

        if (exe is null)
        {
            if (!OperatingSystem.IsWindows())
            {
                // Remmina, KRDC, Vinagre etc. register for vnc:// links.
                ProcessUtil.Open($"vnc://{host}:{port}");
                return new Session(node, "default VNC app", (System.Diagnostics.Process?)null);
            }
            throw new LaunchException("No VNC viewer was found. Install TigerVNC, RealVNC, TightVNC or UltraVNC, or set the path in Settings.");
        }

        var args = new List<string>();
        var name = Path.GetFileName(exe).ToLowerInvariant();
        if (B(node, "VNCViewOnly"))
            args.Add(name.StartsWith("tvnviewer") ? "-viewonly=yes" : "-ViewOnly");
        args.Add($"{host}::{port}");
        var p = ProcessUtil.Start(exe, args);
        return new Session(node, Path.GetFileName(exe), p);
    }

    // ===================================================================================== Web / ICA / external

    public static string BuildUrl(ConnectionNode node)
    {
        var host = node.Hostname.Trim();
        if (host.Contains("://"))
        {
            // Only web addresses: a connections file must not be able to open file://, ms-…: or other handlers.
            if (Uri.TryCreate(host, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                return uri.AbsoluteUri;
            throw new LaunchException($"\"{host}\" is not an http:// or https:// address.");
        }
        var scheme = node.Protocol == ProtocolType.HTTPS ? "https" : "http";
        var slash = host.IndexOf('/');
        var authority = slash >= 0 ? host[..slash] : host;
        var path = slash >= 0 ? host[slash..] : "";
        var port = node.Port;
        var portPart = port == ProtocolInfo.DefaultPort(node.Protocol) || port <= 0 ? "" : ":" + port;
        var url = $"{scheme}://{authority}{portPart}{path}";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var built) || built.Scheme != scheme)
            throw new LaunchException($"\"{host}\" is not a valid web address.");
        return built.AbsoluteUri;
    }

    private static Session LaunchWeb(ConnectionNode node)
    {
        ProcessUtil.Open(BuildUrl(node));
        return new Session(node, "browser", (System.Diagnostics.Process?)null);
    }

    private Session LaunchIca(ConnectionNode node)
    {
        var encryption = node.Get("ICAEncryptionStrength") switch
        {
            "Encr128BitLogonOnly" => "EncRC5-0",
            "Encr40Bit" => "EncRC5-40",
            "Encr56Bit" => "EncRC5-56",
            "Encr128Bit" => "EncRC5-128",
            _ => "Basic",
        };
        var ica = new StringBuilder()
            .Append("[WFClient]\r\nVersion=2\r\n\r\n")
            .Append("[ApplicationServers]\r\nMannyConnect=\r\n\r\n")
            .Append("[MannyConnect]\r\n")
            .Append($"Address={ConnectionSafety.SingleLine(node.Hostname.Trim())}:{node.Port}\r\n")
            .Append("TransportDriver=TCP/IP\r\nWinStationDriver=ICA 3.0\r\n")
            .Append($"EncryptionLevelSession={encryption}\r\n")
            .Append($"Username={ConnectionSafety.SingleLine(node.Username)}\r\nDomain={ConnectionSafety.SingleLine(node.Domain)}\r\n")
            .ToString();
        var file = WriteTempFile(node, ".ica", ica);
        ProcessUtil.Open(file);
        return new Session(node, "Citrix Workspace", (System.Diagnostics.Process?)null);
    }

    private Session LaunchExternalApp(ConnectionNode node)
    {
        var toolName = node.Get("ExtApp");
        if (string.IsNullOrWhiteSpace(toolName))
            throw new LaunchException($"\"{node.Name}\" uses the External App protocol but no external tool is set.");
        var p = RunToolByName(toolName, node, waitIfRequested: false)
                ?? throw new LaunchException($"External tool \"{toolName}\" was not found. Add it under Tools → External tools.");
        return new Session(node, toolName, p);
    }

    public ExternalTool? FindTool(string name) =>
        _settings.ExternalTools.FirstOrDefault(t => string.Equals(t.DisplayName, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Runs an external tool for a connection. Returns null if no tool by that name exists.</summary>
    public Process? RunToolByName(string? name, ConnectionNode? node, bool waitIfRequested)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (Policy.Current.DisableExternalTools)
        {
            Log?.Invoke($"External tool \"{name}\" was not run: external tools are disabled by your organisation's policy.");
            return null;
        }
        var tool = FindTool(name);
        if (tool is null)
        {
            Log?.Invoke($"External tool \"{name}\" is not defined.");
            return null;
        }
        return RunTool(tool, node, waitIfRequested);
    }

    public Process RunTool(ExternalTool tool, ConnectionNode? node, bool waitIfRequested)
    {
        if (Policy.Current.DisableExternalTools)
            throw new LaunchException("External tools are disabled by your organisation's policy.");
        var file = ExpandVariables(tool.FileName, node);
        var args = ExpandVariables(tool.Arguments, node);
        var psi = new ProcessStartInfo(file, args) { UseShellExecute = true };
        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new LaunchException($"Could not start {tool.DisplayName}.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new LaunchException($"Could not start external tool \"{tool.DisplayName}\" ({file}): {ex.Message}", ex);
        }
        Log?.Invoke($"Started external tool \"{tool.DisplayName}\".");
        if (waitIfRequested && tool.WaitForExit) process.WaitForExit();
        return process;
    }

    /// <summary>
    /// Expands mRemoteNG-style variables: %HOSTNAME%, %PORT%, %USERNAME%, %PASSWORD%, %DOMAIN%,
    /// %DESCRIPTION%, %MACADDRESS%, %USERFIELD%, %NAME%, %PROTOCOL%, plus environment variables.
    /// Escaping follows mRemoteNG: %VAR% escapes quotes/backslashes and shell metacharacters,
    /// %-VAR% escapes shell metacharacters only, %!VAR% inserts the value unchanged.
    /// </summary>
    public static string ExpandVariables(string text, ConnectionNode? node)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (node is not null)
        {
            map["HOSTNAME"] = node.Hostname;
            map["PORT"] = node.Port.ToString();
            map["USERNAME"] = node.Username;
            map["PASSWORD"] = node.Password;
            map["DOMAIN"] = node.Domain;
            map["DESCRIPTION"] = node.Description;
            map["MACADDRESS"] = node.Get("MacAddress");
            map["USERFIELD"] = node.Get("UserField");
            map["NAME"] = node.Name;
            map["PROTOCOL"] = node.Protocol.ToString();
        }
        return System.Text.RegularExpressions.Regex.Replace(text, @"%([-!]?)([A-Za-z_][A-Za-z0-9_]*)%", m =>
        {
            var name = m.Groups[2].Value;
            if (!map.TryGetValue(name, out var value))
            {
                value = Environment.GetEnvironmentVariable(name);
                if (value is null) return m.Value;
            }
            return m.Groups[1].Value switch
            {
                "!" => value,
                "-" => ConnectionSafety.EscapeShellMetacharacters(value),
                _ => ConnectionSafety.EscapeShellMetacharacters(ConnectionSafety.EscapeBackslashesAndQuotes(value)),
            };
        });
    }

    // ===================================================================================== helpers

    private static string WriteTempFile(ConnectionNode node, string extension, string content)
    {
        var dir = Path.Combine(Path.GetTempPath(), "MannyConnect");
        Directory.CreateDirectory(dir);
        var safe = new string(node.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ' ' ? '_' : c).ToArray());
        if (safe.Length > 40) safe = safe[..40];
        var path = Path.Combine(dir, $"{safe}-{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, content, extension == ".rdp" ? Encoding.Unicode : Encoding.UTF8);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch (Exception) { }
        }
        // Give the client a minute to read it, then clean up.
        _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromMinutes(1)); TryDelete(path); });
        return path;
    }

    /// <summary>A file only the current user can read, in the per-user temp folder.</summary>
    private static string WritePrivateTempFile(string extension, string content)
    {
        var dir = Path.Combine(Path.GetTempPath(), "MannyConnect");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + extension);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, content);
        }
        else
        {
            using var fs = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            using var w = new StreamWriter(fs);
            w.Write(content);
        }
        return path;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
    }

    private static string ShellQuote(string s) =>
        s.All(c => char.IsLetterOrDigit(c) || "@%_-+=:,./".Contains(c)) ? s : "'" + s.Replace("'", "'\\''") + "'";

    private static List<string> SplitCommandLine(string commandLine)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var c in commandLine)
        {
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }
}
