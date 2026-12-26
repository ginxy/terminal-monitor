using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PTerm.Shared;

namespace PTermCli;

internal static class Program
{
    private const int STD_INPUT_HANDLE = -10;
    private const int STD_OUTPUT_HANDLE = -11;

    private const uint ENABLE_PROCESSED_OUTPUT = 0x0001;
    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;
    private const uint DISABLE_NEWLINE_AUTO_RETURN = 0x0008;

    private const uint ENABLE_EXTENDED_FLAGS = 0x0080;
    private const uint ENABLE_VIRTUAL_TERMINAL_INPUT = 0x0200;

    private const uint CTRL_C_EVENT = 0;
    private const uint CTRL_BREAK_EVENT = 1;
    private const uint CTRL_CLOSE_EVENT = 2;
    private const uint CTRL_LOGOFF_EVENT = 5;
    private const uint CTRL_SHUTDOWN_EVENT = 6;

    private const byte FRAME_DATA = 0x01;
    private const byte FRAME_EXIT = 0x02;
    private const byte FRAME_RESIZE = 0x02;
    private const byte FRAME_DETACH = 0x03;

    private delegate bool ConsoleCtrlDelegate(uint ctrlType);
    private static ConsoleCtrlDelegate? _ctrlHandlerRef;

    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
                return LaunchOrFocusGui();

            string cmd = args[0].ToLowerInvariant();
            return cmd switch
            {
                "gui" or "monitor" => LaunchOrFocusGui(),
                "list" or "ls" => await RunListAsync(),
                "new" or "create" or "run" => await RunCreateAsync(args.Skip(1).ToArray()),
                "attach" or "a" => await RunAttachAsync(args.Skip(1).ToArray()),
                "kill" or "rm" => await RunKillAsync(args.Skip(1).ToArray()),
                "help" or "-h" or "--help" => PrintHelp(),
                _ => PrintHelp($"Unknown command: {args[0]}")
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"pterm error: {ex.Message}");
            return 1;
        }
    }

    private static int PrintHelp(string? error = null)
    {
        if (!string.IsNullOrEmpty(error))
            Console.Error.WriteLine(error);

        Console.WriteLine("""
            PTerm — Persistent Windows Terminal CLI

            Usage:
              pterm                              Open or focus the Terminal Monitor tray GUI
              pterm gui                          Open or focus the Terminal Monitor tray GUI
              pterm new [options]                Create a persistent session (default: git-bash)
                --shell <git-bash|powershell|wsl>
                --name  <label>
                --cwd   <directory>
                --cmd   <initial command>
                --bg                             Start detached in background (do not open window)
              pterm list                         List all persistent sessions
              pterm attach <id-or-name>          Attach current terminal directly to a session
              pterm kill <id-or-name>            Terminate a session and its entire process tree
            """);
        return string.IsNullOrEmpty(error) ? 0 : 1;
    }

    private static int LaunchOrFocusGui()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(DaemonClient.ShowEventName, out var showEvt))
            {
                using (showEvt)
                {
                    showEvt.Set();
                }
                return 0;
            }
        }
        catch
        {
            // Fall through and start executable
        }

        var guiExe = DaemonClient.ResolveTrayExecutable();
        if (!File.Exists(guiExe))
        {
            Console.Error.WriteLine($"TerminalMonitor.exe not found at {guiExe}");
            return 1;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = guiExe,
            UseShellExecute = true
        });
        return 0;
    }

    private static async Task<int> RunListAsync()
    {
        await DaemonClient.EnsureDaemonRunningAsync();
        var resp = await DaemonClient.ListSessionsAsync();
        if (!resp.Ok)
        {
            Console.Error.WriteLine(resp.Error ?? "Failed to list sessions.");
            return 1;
        }

        if (resp.Sessions.Count == 0)
        {
            Console.WriteLine("No persistent sessions currently registered.");
            return 0;
        }

        Console.WriteLine($"{"ID",-10} {"NAME",-20} {"SHELL",-12} {"STATE",-14} {"PID",-8} {"UPTIME",-12} CWD");
        Console.WriteLine(new string('-', 95));
        foreach (var s in resp.Sessions)
        {
            string state = s.IsRunning
                ? (s.AttachedCount > 0 ? $"Attached({s.AttachedCount})" : "Background")
                : $"Exited({s.ExitCode ?? 0})";
            string uptime = SessionSummary.FormatUptime(s.GetUptime());
            Console.WriteLine($"{s.Id,-10} {Truncate(s.Name, 19),-20} {s.ShellDisplayName,-12} {state,-14} {s.Pid,-8} {uptime,-12} {s.Cwd}");
        }
        return 0;
    }

    private static async Task<int> RunCreateAsync(string[] args)
    {
        string shell = "git-bash";
        string? name = null;
        string cwd = Directory.GetCurrentDirectory();
        string? command = null;
        bool background = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--shell" or "-s" when i + 1 < args.Length:
                    shell = args[++i];
                    break;
                case "--name" or "-n" when i + 1 < args.Length:
                    name = args[++i];
                    break;
                case "--cwd" or "-d" when i + 1 < args.Length:
                    cwd = args[++i];
                    break;
                case "--cmd" or "-c" when i + 1 < args.Length:
                    command = args[++i];
                    break;
                case "--bg" or "--background":
                    background = true;
                    break;
            }
        }

        await DaemonClient.EnsureDaemonRunningAsync();
        var resp = await DaemonClient.CreateSessionAsync(shell, name, cwd, command);
        if (!resp.Ok || resp.Session == null)
        {
            Console.Error.WriteLine(resp.Error ?? "Failed to create session.");
            return 1;
        }

        Console.WriteLine($"Started persistent session {resp.Session.Id} ({resp.Session.Name}) [{resp.Session.ShellDisplayName}] PID={resp.Session.Pid}");
        if (!background)
        {
            await DaemonClient.OpenTerminalWindowAsync(resp.Session);
        }
        return 0;
    }

    private static async Task<int> RunKillAsync(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: pterm kill <id-or-name>");
            return 1;
        }

        await DaemonClient.EnsureDaemonRunningAsync();
        var resp = await DaemonClient.KillSessionAsync(args[0]);
        if (!resp.Ok)
        {
            Console.Error.WriteLine(resp.Error ?? "Failed to kill session.");
            return 1;
        }
        Console.WriteLine($"Terminated session {args[0]}.");
        return 0;
    }

    private static async Task<int> RunAttachAsync(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: pterm attach <id-or-name>");
            return 1;
        }

        string target = args[0];
        await DaemonClient.EnsureDaemonRunningAsync();

        IntPtr hIn = GetStdHandle(STD_INPUT_HANDLE);
        IntPtr hOut = GetStdHandle(STD_OUTPUT_HANDLE);

        bool hasInMode = GetConsoleMode(hIn, out uint origInMode);
        bool hasOutMode = GetConsoleMode(hOut, out uint origOutMode);

        using var cts = new CancellationTokenSource();
        using var writeLock = new SemaphoreSlim(1, 1);
        using var pipe = new NamedPipeClientStream(".", DaemonClient.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            SetConsoleCP(65001);
            SetConsoleOutputCP(65001);

            if (hasOutMode)
            {
                SetConsoleMode(hOut, ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING | DISABLE_NEWLINE_AUTO_RETURN);
            }
            if (hasInMode)
            {
                // Raw VT input: clears LINE_INPUT, ECHO_INPUT, PROCESSED_INPUT, QUICK_EDIT_MODE
                SetConsoleMode(hIn, ENABLE_VIRTUAL_TERMINAL_INPUT | ENABLE_EXTENDED_FLAGS);
            }

            _ctrlHandlerRef = ctrlType =>
            {
                if (ctrlType == CTRL_C_EVENT || ctrlType == CTRL_BREAK_EVENT)
                {
                    // Ctrl+C passes as raw 0x03 over VT input; never kill the attach bridge
                    return true;
                }
                if (ctrlType == CTRL_CLOSE_EVENT || ctrlType == CTRL_LOGOFF_EVENT || ctrlType == CTRL_SHUTDOWN_EVENT)
                {
                    try { cts.Cancel(); } catch { }
                    try { pipe.Dispose(); } catch { }
                    return false;
                }
                return false;
            };
            SetConsoleCtrlHandler(_ctrlHandlerRef, true);

            var (cols, rows) = GetConsoleSize(hOut);
            await pipe.ConnectAsync(4000, cts.Token);

            var handshakeJson = JsonSerializer.Serialize(new
            {
                op = "attach",
                id = target,
                cols,
                rows
            }) + "\n";
            var handshakeBytes = Encoding.UTF8.GetBytes(handshakeJson);
            await pipe.WriteAsync(handshakeBytes, cts.Token);
            await pipe.FlushAsync(cts.Token);

            // Read 1-line JSON handshake byte-by-byte so we never steal trailing binary frame bytes
            var respLine = await DaemonClient.ReadLineUtf8Async(pipe, cts.Token);
            var resp = JsonSerializer.Deserialize<SessionActionResponse>(respLine, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (resp == null || !resp.Ok || resp.Session == null)
            {
                Console.Error.WriteLine(resp?.Error ?? "Failed to attach to session.");
                return 1;
            }

            using var registration = hasOutMode ? WindowFocuser.RegisterViewer(resp.Session.Id) : null;
            var stdout = Console.OpenStandardOutput();
            var clearSeq = Encoding.UTF8.GetBytes("\x1b[2J\x1b[3J\x1b[H");
            await stdout.WriteAsync(clearSeq, cts.Token);
            await stdout.FlushAsync(cts.Token);

            var pipeReadTask = Task.Run(() => PumpPipeToStdoutAsync(pipe, stdout, resp.Session.Id, cts), cts.Token);
            var stdinReadTask = Task.Run(() => PumpStdinToPipeAsync(pipe, writeLock, cts), cts.Token);
            var resizeTask = Task.Run(() => WatchResizeAsync(hOut, cols, rows, pipe, writeLock, cts), cts.Token);

            await Task.WhenAny(pipeReadTask, stdinReadTask, resizeTask);
            cts.Cancel();

            try { await pipeReadTask.WaitAsync(TimeSpan.FromMilliseconds(250)); } catch { }
            return 0;
        }
        finally
        {
            if (_ctrlHandlerRef != null)
            {
                SetConsoleCtrlHandler(_ctrlHandlerRef, false);
            }
            if (hasInMode) SetConsoleMode(hIn, origInMode);
            if (hasOutMode) SetConsoleMode(hOut, origOutMode);
        }
    }

    private static async Task PumpPipeToStdoutAsync(
        NamedPipeClientStream pipe,
        Stream stdout,
        string sessionId,
        CancellationTokenSource cts)
    {
        var titles = new WindowTitleFilter(sessionId);
        var header = new byte[5];
        try
        {
            while (!cts.IsCancellationRequested)
            {
                if (!await ReadExactAsync(pipe, header, 5, cts.Token))
                    break;

                byte frameType = header[0];
                int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1, 4));
                byte[] payload = len > 0 ? new byte[len] : Array.Empty<byte>();
                if (len > 0 && !await ReadExactAsync(pipe, payload, len, cts.Token))
                    break;

                if (frameType == FRAME_DATA)
                {
                    if (payload.Length > 0)
                    {
                        await stdout.WriteAsync(titles.Filter(payload), cts.Token);
                        await stdout.FlushAsync(cts.Token);
                    }
                }
                else if (frameType == FRAME_EXIT)
                {
                    int exitCode = 0;
                    try
                    {
                        using var doc = JsonDocument.Parse(payload);
                        if (doc.RootElement.TryGetProperty("exitCode", out var prop) && prop.TryGetInt32(out int ec))
                            exitCode = ec;
                    }
                    catch { }

                    var msg = Encoding.UTF8.GetBytes($"\r\n\x1b[90m[PTerm: Session exited with code {exitCode}. Close window or press any key.]\x1b[0m\r\n");
                    await stdout.WriteAsync(msg, cts.Token);
                    await stdout.FlushAsync(cts.Token);
                    cts.Cancel();
                    break;
                }
                else if (frameType == FRAME_DETACH)
                {
                    cts.Cancel();
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            cts.Cancel();
        }
    }

    private static async Task PumpStdinToPipeAsync(
        NamedPipeClientStream pipe,
        SemaphoreSlim writeLock,
        CancellationTokenSource cts)
    {
        var stdin = Console.OpenStandardInput();
        var buf = new byte[4096];
        try
        {
            while (!cts.IsCancellationRequested)
            {
                int n = await stdin.ReadAsync(buf.AsMemory(0, buf.Length), cts.Token);
                if (n <= 0) break;

                await SendFrameAsync(pipe, writeLock, FRAME_DATA, buf.AsMemory(0, n), cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            cts.Cancel();
        }
    }

    private static async Task WatchResizeAsync(
        IntPtr hOut,
        int initCols,
        int initRows,
        NamedPipeClientStream pipe,
        SemaphoreSlim writeLock,
        CancellationTokenSource cts)
    {
        int lastCols = initCols;
        int lastRows = initRows;
        var payload = new byte[4];
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(cts.Token))
            {
                var (cols, rows) = GetConsoleSize(hOut);
                if (cols >= 10 && rows >= 3 && (cols != lastCols || rows != lastRows))
                {
                    lastCols = cols;
                    lastRows = rows;
                    BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(0, 2), (ushort)cols);
                    BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2, 2), (ushort)rows);
                    await SendFrameAsync(pipe, writeLock, FRAME_RESIZE, payload, cts.Token);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    private static async Task SendFrameAsync(
        NamedPipeClientStream pipe,
        SemaphoreSlim writeLock,
        byte frameType,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        var frame = new byte[5 + payload.Length];
        frame[0] = frameType;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(1, 4), (uint)payload.Length);
        if (payload.Length > 0)
            payload.Span.CopyTo(frame.AsSpan(5));

        await writeLock.WaitAsync(ct);
        try
        {
            await pipe.WriteAsync(frame, ct);
            await pipe.FlushAsync(ct);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private static (int Cols, int Rows) GetConsoleSize(IntPtr hOut)
    {
        if (GetConsoleScreenBufferInfo(hOut, out var csbi))
        {
            int cols = csbi.srWindow.Right - csbi.srWindow.Left + 1;
            int rows = csbi.srWindow.Bottom - csbi.srWindow.Top + 1;
            if (cols >= 10 && rows >= 3)
                return (cols, rows);
        }
        return (120, 32);
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD { public short X; public short Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SMALL_RECT { public short Left; public short Top; public short Right; public short Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CONSOLE_SCREEN_BUFFER_INFO
    {
        public COORD dwSize;
        public COORD dwCursorPosition;
        public ushort wAttributes;
        public SMALL_RECT srWindow;
        public COORD dwMaximumWindowSize;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCP(uint wCodePageID);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleOutputCP(uint wCodePageID);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleScreenBufferInfo(IntPtr hConsoleOutput, out CONSOLE_SCREEN_BUFFER_INFO lpConsoleScreenBufferInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handlerRoutine, bool add);
}
