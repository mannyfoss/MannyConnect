using System.Diagnostics;
using System.Globalization;
using System.Text;
using MannyConnect.Core.Settings;

namespace MannyConnect.Core.Launching;

/// <summary>Which RDP engine a connection uses on macOS and Linux.</summary>
public enum RdpEngine { Builtin, External }

/// <summary>
/// The built-in RDP client for macOS and Linux: <c>mannyconnect-rdp</c>, a small helper program that links FreeRDP
/// (built from <c>native/</c>) and ships next to the MannyConnect executable.
/// <para>
/// It runs as a separate process: FreeRDP's licence (Apache 2.0) can't be combined with GPL v2 code in one program,
/// and a crash in the RDP stack can't take MannyConnect down. The helper draws the remote desktop into a shared
/// memory file that MannyConnect displays, and the two talk over the helper's standard input and output, one
/// command per line (see <see cref="RdpHelperMessage"/> and <see cref="RdpHelperCommand"/>).
/// </para>
/// </summary>
public static class RdpHelper
{
    public const string ExecutableName = "mannyconnect-rdp";
    /// <summary>Tells the helper that its FreeRDP arguments come first on standard input (see <see cref="BuildArgsInput"/>).</summary>
    public const string ArgsOnStdinFlag = "--args-on-stdin";
    /// <summary>The line that ends the arguments on the helper's standard input.</summary>
    public const string ArgsEnd = "ARGS-END";
    /// <summary>Private folder (0700) where the helper creates the shared screen buffers.</summary>
    public const string SurfaceDirVariable = "MANNYCONNECT_RDP_SHM_DIR";
    /// <summary>FreeRDP's configuration folder (its known server certificates), kept inside MannyConnect's own folder.</summary>
    public const string ConfigDirVariable = "MANNYCONNECT_RDP_CONFIG_DIR";
    /// <summary>Developers: path to a helper outside the app folder.</summary>
    public const string OverrideVariable = "MANNYCONNECT_RDP_HELPER";

    /// <summary>The helper's path, or null when this build doesn't include it (Windows never does).</summary>
    public static string? Find(string? baseDirectory = null)
    {
        if (OperatingSystem.IsWindows()) return null;
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable(OverrideVariable) is { Length: > 0 } custom) candidates.Add(custom);
        candidates.Add(Path.Combine(baseDirectory ?? AppContext.BaseDirectory, ExecutableName));
        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            EnsureExecutable(path);
            return path;
        }
        return null;
    }

    /// <summary>Downloaded build artefacts can lose the executable bit; put it back for the owner.</summary>
    private static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            if (!mode.HasFlag(UnixFileMode.UserExecute)) File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute);
        }
        catch (Exception) { }
    }

    public static RdpEngine Resolve(RdpClientChoice choice, bool helperAvailable) =>
        choice != RdpClientChoice.External && helperAvailable ? RdpEngine.Builtin : RdpEngine.External;

    /// <summary>FreeRDP's own settings folder for the helper (known server certificates).</summary>
    public static string ConfigDirectory => Path.Combine(AppSettings.Folder, "freerdp");

    /// <summary>
    /// Creates a folder only this user can open, for one session's screen buffers: in memory (/dev/shm) on Linux,
    /// in the per-user temporary folder on macOS.
    /// </summary>
    public static string CreateSurfaceDirectory()
    {
        var root = OperatingSystem.IsLinux() && Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath();
        var path = Path.Combine(root, $"mannyconnect-rdp-{Environment.ProcessId}-{Guid.NewGuid():N}");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary>
    /// How to start the helper. Nothing secret goes on its command line or in its environment, which other processes
    /// of the same user can read (<c>ps -E</c>, <c>/proc/&lt;pid&gt;/environ</c>): the arguments, including the
    /// password, are written first on its standard input (<see cref="BuildArgsInput"/>).
    /// </summary>
    public static ProcessStartInfo BuildStartInfo(string helper, string surfaceDirectory, string configDirectory)
    {
        var psi = new ProcessStartInfo(helper)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        psi.ArgumentList.Add(ArgsOnStdinFlag);
        psi.Environment[SurfaceDirVariable] = surfaceDirectory;
        psi.Environment[ConfigDirVariable] = configDirectory;
        return psi;
    }

    /// <summary>
    /// The FreeRDP arguments as the helper reads them from standard input: one per line, then <see cref="ArgsEnd"/>.
    /// Write this before any command.
    /// </summary>
    public static string BuildArgsInput(IEnumerable<string> args, string? password)
    {
        var all = new List<string>(args);
        if (all.Any(a => a.Contains('\n') || a.Contains('\r')))
            throw new LaunchException("A connection setting contains a line break.");
        if (all.Contains(ArgsEnd)) throw new LaunchException("A connection setting isn't allowed.");
        if (!string.IsNullOrEmpty(password))
        {
            if (password.Contains('\n') || password.Contains('\r')) throw new LaunchException("The password contains a line break.");
            all.Add("/p:" + password);
        }
        all.Add(ArgsEnd);
        return string.Join("\n", all) + "\n";
    }

    internal static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    internal static string? UnB64(string s)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch (FormatException) { return null; }
    }
}

/// <summary>A line the helper writes on its standard output.</summary>
public abstract record RdpHelperMessage
{
    /// <summary>A new screen buffer: <paramref name="Path"/> holds Height rows of Stride bytes, 32-bit BGRX.</summary>
    public sealed record Surface(int Width, int Height, int Stride, string Path) : RdpHelperMessage;
    /// <summary>This part of the screen buffer changed.</summary>
    public sealed record Dirty(int X, int Y, int Width, int Height) : RdpHelperMessage;
    /// <summary>The session is up.</summary>
    public sealed record Connected(int Width, int Height) : RdpHelperMessage;
    /// <summary>The server's certificate isn't trusted (or changed). Answer with <see cref="RdpHelperCommand.CertificateAnswer"/>.</summary>
    public sealed record Certificate(bool Changed, string Host, int Port, string Subject, string Issuer,
        string Fingerprint, string OldFingerprint) : RdpHelperMessage;
    /// <summary>Text copied in the remote session.</summary>
    public sealed record Clipboard(string Text) : RdpHelperMessage;
    /// <summary>The session ended. Error is FreeRDP's last error, Info the server's disconnect reason (MS-RDPBCGR 2.2.5.1.1).</summary>
    public sealed record Ended(uint Error, uint Info, string ErrorName, string ErrorText, string InfoText) : RdpHelperMessage;

    /// <summary>Parses one line; null for anything malformed or unknown (the helper may be newer than the app).</summary>
    public static RdpHelperMessage? Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var p = line.Split(' ');
        static bool I(string s, out int v) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
        static bool U(string s, out uint v) => uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
        try
        {
            switch (p[0])
            {
                case "SURFACE" when p.Length == 5 && I(p[1], out var w) && I(p[2], out var h) && I(p[3], out var stride)
                                    && w > 0 && h > 0 && w <= 16384 && h <= 16384 && stride >= w * 4:
                    return RdpHelper.UnB64(p[4]) is { Length: > 0 } path ? new Surface(w, h, stride, path) : null;
                case "DIRTY" when p.Length == 5 && I(p[1], out var x) && I(p[2], out var y) && I(p[3], out var dw) && I(p[4], out var dh):
                    return dw > 0 && dh > 0 ? new Dirty(x, y, dw, dh) : null;
                case "CONNECTED" when p.Length == 3 && I(p[1], out var cw) && I(p[2], out var ch):
                    return new Connected(cw, ch);
                case "CERT" when p.Length == 8 && I(p[3], out var port):
                    return new Certificate(p[1] == "1", RdpHelper.UnB64(p[2]) ?? "", port, RdpHelper.UnB64(p[4]) ?? "",
                        RdpHelper.UnB64(p[5]) ?? "", RdpHelper.UnB64(p[6]) ?? "", RdpHelper.UnB64(p[7]) ?? "");
                case "CLIP" when p.Length == 2:
                    return RdpHelper.UnB64(p[1]) is { } text ? new Clipboard(text) : null;
                case "END" when p.Length == 6 && U(p[1], out var err) && U(p[2], out var info):
                    return new Ended(err, info, RdpHelper.UnB64(p[3]) ?? "", RdpHelper.UnB64(p[4]) ?? "", RdpHelper.UnB64(p[5]) ?? "");
                default:
                    return null;
            }
        }
        catch (Exception)
        {
            return null;
        }
    }
}

/// <summary>Lines MannyConnect writes to the helper's standard input.</summary>
public static class RdpHelperCommand
{
    public const ushort PtrMove = 0x0800, PtrDown = 0x8000, PtrButton1 = 0x1000, PtrButton2 = 0x2000, PtrButton3 = 0x4000;
    public const ushort PtrWheel = 0x0200, PtrHWheel = 0x0400, PtrWheelNegative = 0x0100;
    public const ushort PtrXDown = 0x8000, PtrXButton1 = 0x0001, PtrXButton2 = 0x0002;

    public static string Key(bool down, ushort scancode, bool extended) =>
        FormattableString.Invariant($"KEY {(down ? 1 : 0)} {scancode} {(extended ? 1 : 0)}");

    public static string Mouse(ushort flags, int x, int y) => FormattableString.Invariant($"MOUSE {flags} {Clamp(x)} {Clamp(y)}");

    /// <summary>Back/forward mouse buttons.</summary>
    public static string ExtendedMouse(ushort flags, int x, int y) => FormattableString.Invariant($"XMOUSE {flags} {Clamp(x)} {Clamp(y)}");

    /// <summary>
    /// A wheel turn of <paramref name="delta"/> (120 = one notch, positive = away from the user / right), as the
    /// 9-bit two's complement value RDP expects.
    /// </summary>
    public static string Wheel(int delta, bool horizontal, int x, int y)
    {
        delta = Math.Clamp(delta, -255, 255);
        var flags = (ushort)((horizontal ? PtrHWheel : PtrWheel) | (delta < 0 ? (PtrWheelNegative | ((delta + 256) & 0xFF)) : delta));
        return Mouse(flags, x, y);
    }

    /// <summary>Asks the server to change the desktop size (dynamic resolution). Width is made even, as Windows requires.</summary>
    public static string Resize(int width, int height) =>
        FormattableString.Invariant($"RESIZE {Math.Clamp(width & ~1, 200, 8192)} {Math.Clamp(height, 200, 8192)}");

    /// <summary>Text copied on this computer, offered to the remote session.</summary>
    public static string Clipboard(string text) => "CLIP " + RdpHelper.B64(text);

    /// <summary>The user's answer to a <see cref="RdpHelperMessage.Certificate"/>: 0 = reject, 1 = trust and remember, 2 = this session only.</summary>
    /// Anything else rejects, so a mistake can never trust a certificate.
    public static string CertificateAnswer(int answer) => FormattableString.Invariant($"CERT {(answer is 1 or 2 ? answer : 0)}");

    public const string Quit = "QUIT";

    private static int Clamp(int v) => Math.Clamp(v, 0, 65535);
}

/// <summary>
/// RDP keyboard scancodes (scan code set 1, as MS-RDPBCGR uses) for physical keys, by the name of Avalonia's
/// PhysicalKey value, which follows the W3C UI Events "code" names. Scancodes describe key positions, so the remote
/// computer's keyboard layout decides which character a key types.
/// </summary>
public static class RdpScancodes
{
    private static readonly Dictionary<string, (ushort Code, bool Extended)> Map = Build();

    public static bool TryGet(string physicalKey, out ushort code, out bool extended)
    {
        if (Map.TryGetValue(physicalKey, out var v)) { code = v.Code; extended = v.Extended; return true; }
        code = 0;
        extended = false;
        return false;
    }

    private static Dictionary<string, (ushort, bool)> Build()
    {
        var m = new Dictionary<string, (ushort, bool)>(StringComparer.Ordinal);
        void N(string name, ushort code) => m[name] = (code, false);
        void E(string name, ushort code) => m[name] = (code, true);

        // Letters: accept both "A" (Avalonia) and "KeyA" (W3C) spellings.
        var letters = new (char, ushort)[]
        {
            ('Q', 0x10), ('W', 0x11), ('E', 0x12), ('R', 0x13), ('T', 0x14), ('Y', 0x15), ('U', 0x16), ('I', 0x17), ('O', 0x18), ('P', 0x19),
            ('A', 0x1E), ('S', 0x1F), ('D', 0x20), ('F', 0x21), ('G', 0x22), ('H', 0x23), ('J', 0x24), ('K', 0x25), ('L', 0x26),
            ('Z', 0x2C), ('X', 0x2D), ('C', 0x2E), ('V', 0x2F), ('B', 0x30), ('N', 0x31), ('M', 0x32),
        };
        foreach (var (c, code) in letters)
        {
            N(c.ToString(), code);
            N("Key" + c, code);
        }
        for (var d = 1; d <= 9; d++) N("Digit" + d, (ushort)(0x01 + d));
        N("Digit0", 0x0B);

        N("Escape", 0x01); N("Minus", 0x0C); N("Equal", 0x0D); N("Backspace", 0x0E); N("Tab", 0x0F);
        N("BracketLeft", 0x1A); N("BracketRight", 0x1B); N("Enter", 0x1C); N("ControlLeft", 0x1D);
        N("Semicolon", 0x27); N("Quote", 0x28); N("Backquote", 0x29); N("ShiftLeft", 0x2A); N("Backslash", 0x2B);
        N("Comma", 0x33); N("Period", 0x34); N("Slash", 0x35); N("ShiftRight", 0x36); N("NumPadMultiply", 0x37);
        N("AltLeft", 0x38); N("Space", 0x39); N("CapsLock", 0x3A);
        for (var f = 1; f <= 10; f++) N("F" + f, (ushort)(0x3A + f));
        N("F11", 0x57); N("F12", 0x58);
        for (var f = 13; f <= 23; f++) N("F" + f, (ushort)(0x64 + f - 13));
        N("F24", 0x76);
        N("NumLock", 0x45); N("ScrollLock", 0x46);
        N("NumPad7", 0x47); N("NumPad8", 0x48); N("NumPad9", 0x49); N("NumPadSubtract", 0x4A);
        N("NumPad4", 0x4B); N("NumPad5", 0x4C); N("NumPad6", 0x4D); N("NumPadAdd", 0x4E);
        N("NumPad1", 0x4F); N("NumPad2", 0x50); N("NumPad3", 0x51); N("NumPad0", 0x52); N("NumPadDecimal", 0x53);
        N("IntlBackslash", 0x56); N("NumPadEqual", 0x59); N("KanaMode", 0x70); N("IntlRo", 0x73);
        N("Convert", 0x79); N("NonConvert", 0x7B); N("IntlYen", 0x7D); N("NumPadComma", 0x7E);

        E("NumPadEnter", 0x1C); E("ControlRight", 0x1D); E("NumPadDivide", 0x35); E("PrintScreen", 0x37);
        E("AltRight", 0x38); E("Pause", 0x46); E("Home", 0x47); E("ArrowUp", 0x48); E("PageUp", 0x49);
        E("ArrowLeft", 0x4B); E("ArrowRight", 0x4D); E("End", 0x4F); E("ArrowDown", 0x50); E("PageDown", 0x51);
        E("Insert", 0x52); E("Delete", 0x53); E("MetaLeft", 0x5B); E("MetaRight", 0x5C); E("ContextMenu", 0x5D);
        return m;
    }
}

/// <summary>Turns FreeRDP error output into a sentence for the user.</summary>
public static class FreeRdpErrors
{
    /// <summary>A plain-language reason, or null when the text doesn't match a known failure.</summary>
    public static string? Describe(string errorText)
    {
        var text = errorText.ToLowerInvariant();
        if (text.Contains("password_expired") || text.Contains("password_must_change"))
            return "the password has expired and must be changed (sign in once with Windows App or mstsc to change it).";
        if (text.Contains("account_locked_out")) return "the account is locked out.";
        if (text.Contains("account_disabled")) return "the account is disabled.";
        if (text.Contains("logon_failure") || text.Contains("authentication_failed") || text.Contains("authentication failure"))
            return "the user name or password was rejected.";
        if (text.Contains("connection refused") || text.Contains("errconnect_connect_failed") || text.Contains("no route to host"))
            return OperatingSystem.IsMacOS()
                // The first connection to a local address fails while macOS still asks about Local Network access.
                ? "nothing answered on that address and port. If macOS asked whether MannyConnect may find devices on " +
                  "your local network, choose Allow (System Settings → Privacy & Security → Local Network), then click Reconnect."
                : "nothing answered on that address and port.";
        if (text.Contains("dns_name_not_found") || text.Contains("dns") || text.Contains("name or service not known"))
            return "host name not found.";
        if (text.Contains("connect_transport_failed") || text.Contains("bio_read"))
            return "the server closed the connection. This can mean the user name or password was rejected, or the server " +
                   "only accepts other security settings (try toggling \"Use CredSSP (NLA)\").";
        if (text.Contains("security negotiation") || text.Contains("nego"))
            return "security negotiation failed (try turning \"Use CredSSP (NLA)\" on or off).";
        if (text.Contains("tls_connect_failed")) return "the secure (TLS) connection failed.";
        if (text.Contains("connect_cancelled")) return "the connection was cancelled.";
        return null;
    }

    /// <summary>
    /// True when the session ended normally: the user signed out or disconnected, or an administrator ended it.
    /// <paramref name="info"/> is the server's reason (ERRINFO_*), <paramref name="error"/> FreeRDP's last error.
    /// </summary>
    public static bool IsNormalEnd(uint error, uint info) =>
        error == 0 && info is 0 or 0x1 or 0x2 or 0x3 or 0xB or 0xC;
}
