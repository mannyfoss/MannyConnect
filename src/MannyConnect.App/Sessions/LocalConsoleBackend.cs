using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MannyConnect.App.Sessions;

/// <summary>
/// A program on this computer running in a terminal tab, through a Windows pseudo console (ConPTY, Windows 10 1809
/// and later). Used for WinRM PowerShell sessions, which run in the local powershell.exe.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LocalConsoleBackend : ITerminalBackend
{
    private readonly string _exe;
    private readonly IReadOnlyList<string> _args;
    private readonly string _description;
    private IntPtr _console;
    private SafeFileHandle? _input;   // we write: the program's keyboard
    private SafeFileHandle? _output;  // we read: the program's screen
    private FileStream? _inputStream;
    private IntPtr _process;
    private IntPtr _thread;
    private int _closed;

    public LocalConsoleBackend(string exe, IReadOnlyList<string> args, string description)
    {
        _exe = exe;
        _args = args;
        _description = description;
    }

    public event Action<byte[]>? DataReceived;
    public event Action<string?>? Closed;

    public string Description => _description;

    /// <summary>ConPTY exists from Windows 10 1809 (build 17763).</summary>
    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);

    public Task ConnectAsync(int cols, int rows, CancellationToken cancellationToken) => Task.Run(() => Start(cols, rows), cancellationToken);

    private void Start(int cols, int rows)
    {
        if (!CreatePipe(out var inputRead, out var inputWrite, IntPtr.Zero, 0) ||
            !CreatePipe(out var outputRead, out var outputWrite, IntPtr.Zero, 0))
            throw new Win32Exception();

        var hr = CreatePseudoConsole(new Coord((short)Math.Max(cols, 20), (short)Math.Max(rows, 5)), inputRead, outputWrite, 0, out _console);
        // The console holds its own copies of these ends.
        inputRead.Dispose();
        outputWrite.Dispose();
        if (hr != 0) throw new Win32Exception(hr, "Couldn't create a pseudo console.");
        _input = inputWrite;
        _output = outputRead;
        _inputStream = new FileStream(_input, FileAccess.Write, 1);

        var size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var attributes = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) throw new Win32Exception();
            if (!UpdateProcThreadAttribute(attributes, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, _console, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();

            // STARTF_USESTDHANDLES with no handles: otherwise a child can inherit this process's redirected
            // stdout/stdin (when MannyConnect was started from a script) and write there instead of the tab.
            var startup = new StartupInfoEx
            {
                StartupInfo = { cb = Marshal.SizeOf<StartupInfoEx>(), dwFlags = STARTF_USESTDHANDLES },
                lpAttributeList = attributes,
            };
            var commandLine = new StringBuilder(Quote(_exe));
            foreach (var a in _args) commandLine.Append(' ').Append(Quote(a));
            if (!CreateProcessW(null, commandLine, IntPtr.Zero, IntPtr.Zero, false, EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT,
                    IntPtr.Zero, null, ref startup, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Couldn't start {Path.GetFileName(_exe)}.");
            _process = info.hProcess;
            _thread = info.hThread;
        }
        finally
        {
            DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
        }

        new Thread(ReadLoop) { IsBackground = true, Name = "ConPTY output" }.Start();
        new Thread(() =>
        {
            WaitForSingleObject(_process, uint.MaxValue);
            // Closing the console flushes the last output and ends the read loop.
            Close(null);
        }) { IsBackground = true, Name = "ConPTY wait" }.Start();
    }

    private void ReadLoop()
    {
        var output = _output;
        if (output is null) return;
        using var stream = new FileStream(output, FileAccess.Read, 1);
        var buffer = new byte[16384];
        try
        {
            int n;
            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                DataReceived?.Invoke(buffer.AsSpan(0, n).ToArray());
        }
        catch (Exception) { /* closed */ }
        Close(null);
    }

    public void Send(ReadOnlySpan<byte> data)
    {
        try
        {
            _inputStream?.Write(data);
            _inputStream?.Flush();
        }
        catch (Exception ex) { Close(ex.Message); }
    }

    public void Resize(int cols, int rows)
    {
        if (_console != IntPtr.Zero && _closed == 0)
            ResizePseudoConsole(_console, new Coord((short)Math.Max(cols, 20), (short)Math.Max(rows, 5)));
    }

    private void Close(string? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        ThreadPool.QueueUserWorkItem(_ => Closed?.Invoke(error));
    }

    public void Dispose()
    {
        _closed = 1;
        if (_process != IntPtr.Zero)
        {
            // The tab was closed with the program still running: end it, as closing a console window would.
            try { TerminateProcess(_process, 0); } catch (Exception) { }
        }
        if (_console != IntPtr.Zero) { ClosePseudoConsole(_console); _console = IntPtr.Zero; }
        try { _inputStream?.Dispose(); } catch (Exception) { }
        if (_process != IntPtr.Zero) { CloseHandle(_process); _process = IntPtr.Zero; }
        if (_thread != IntPtr.Zero) { CloseHandle(_thread); _thread = IntPtr.Zero; }
    }

    /// <summary>Quotes one argument for the Windows command line (CommandLineToArgvW rules).</summary>
    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
        var sb = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') sb.Append('\\', backslashes * 2 + 1).Append('"');
            else sb.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }

    // ------------------------------------------------------------------ Win32

    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coord(short x, short y)
    {
        public readonly short X = x;
        public readonly short Y = y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, int nSize);

    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(Coord size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll")]
    private static extern int ResizePseudoConsole(IntPtr hPC, Coord size);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref StartupInfoEx lpStartupInfo, out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);
}
