using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace PTerm.Shared;

public static class DaemonClient
{
    public const string PipeName = "terminal-monitor-v1";
    public const string ShowEventName = "Global\\TerminalMonitorShowEvent_v1";
    public const string MutexName = "Global\\TerminalMonitorTrayApp_v1";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string ResolveRootDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "daemon", "server.js")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "terminal-monitor");
    }

    public static string? ResolveNodeExecutable()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var entry in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(entry.Trim(), "node.exe");
            if (File.Exists(candidate))
                return candidate;
        }

        var localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        if (Directory.Exists(localPrograms))
        {
            var directNode = Path.Combine(localPrograms, "nodejs", "node.exe");
            if (File.Exists(directNode)) return directNode;

            foreach (var dir in Directory.EnumerateDirectories(localPrograms, "node*"))
            {
                var candidate = Path.Combine(dir, "node.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }

        string[] fallbacks =
        {
            @"C:\Program Files\nodejs\node.exe",
            @"C:\Program Files (x86)\nodejs\node.exe"
        };
        return fallbacks.FirstOrDefault(File.Exists);
    }

    public static string? ResolveWindowsTerminal()
    {
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appAlias = Path.Combine(localApp, "Microsoft", "WindowsApps", "wt.exe");
        if (File.Exists(appAlias))
            return appAlias;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var entry in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(entry.Trim(), "wt.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    public static string ResolvePTermCliExecutable()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "pterm.exe");
        if (File.Exists(local)) return local;

        var rootBin = Path.Combine(ResolveRootDirectory(), "bin", "pterm.exe");
        return rootBin;
    }

    public static string ResolveTrayExecutable()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "TerminalMonitor.exe");
        if (File.Exists(local)) return local;

        return Path.Combine(ResolveRootDirectory(), "bin", "TerminalMonitor.exe");
    }

    public static async Task<PingResponse?> PingAsync(int timeoutMs = 400, CancellationToken ct = default)
    {
        try
        {
            return await SendControlRequestAsync<PingResponse>(new { op = "ping" }, timeoutMs, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<bool> EnsureDaemonRunningAsync(CancellationToken ct = default)
    {
        var ping = await PingAsync(400, ct).ConfigureAwait(false);
        if (ping?.Ok == true) return true;

        var nodeExe = ResolveNodeExecutable()
            ?? throw new InvalidOperationException("node.exe was not found on PATH or standard install locations.");
        var root = ResolveRootDirectory();
        var daemonDir = Path.Combine(root, "daemon");
        var serverJs = Path.Combine(daemonDir, "server.js");
        if (!File.Exists(serverJs))
            throw new FileNotFoundException($"Daemon entry script not found at {serverJs}");

        // Never redirect stdout/stderr when launching a daemon that outlives its parent (avoids EPIPE).
        var psi = new ProcessStartInfo
        {
            FileName = nodeExe,
            Arguments = $"\"{serverJs}\"",
            WorkingDirectory = daemonDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };
        Process.Start(psi);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(120, ct).ConfigureAwait(false);
            ping = await PingAsync(350, ct).ConfigureAwait(false);
            if (ping?.Ok == true) return true;
        }
        return false;
    }

    public static async Task<T> SendControlRequestAsync<T>(object payload, int timeoutMs = 4000, CancellationToken ct = default)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(payload) + "\n";
        var reqBytes = Encoding.UTF8.GetBytes(json);
        await pipe.WriteAsync(reqBytes, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);

        var line = await ReadLineUtf8Async(pipe, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line))
            throw new IOException("Empty response from Terminal Monitor daemon.");

        var parsed = JsonSerializer.Deserialize<T>(line, JsonOpts);
        if (parsed == null)
            throw new InvalidOperationException("Failed to deserialize response from Terminal Monitor daemon.");
        return parsed;
    }

    public static async Task<string> ReadLineUtf8Async(Stream stream, CancellationToken ct = default)
    {
        using var ms = new MemoryStream(256);
        var buf = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(buf.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0) break;
            if (buf[0] == (byte)'\n') break;
            if (buf[0] != (byte)'\r')
                ms.WriteByte(buf[0]);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static Task<DaemonListResponse> ListSessionsAsync(CancellationToken ct = default) =>
        SendControlRequestAsync<DaemonListResponse>(new { op = "list" }, 3000, ct);

    public static Task<SessionActionResponse> CreateSessionAsync(
        string shell = "git-bash",
        string? name = null,
        string? cwd = null,
        string? command = null,
        int cols = 120,
        int rows = 32,
        CancellationToken ct = default) =>
        SendControlRequestAsync<SessionActionResponse>(
            new { op = "create", shell, name, cwd, command, cols, rows }, 6000, ct);

    public static Task<PeekResponse> PeekSessionAsync(string id, int lines = 14, CancellationToken ct = default) =>
        SendControlRequestAsync<PeekResponse>(new { op = "peek", id, lines }, 3000, ct);

    public static Task<SessionActionResponse> RenameSessionAsync(string id, string name, CancellationToken ct = default) =>
        SendControlRequestAsync<SessionActionResponse>(new { op = "rename", id, name }, 3000, ct);

    public static Task<SimpleResponse> DetachClientsAsync(string id, CancellationToken ct = default) =>
        SendControlRequestAsync<SimpleResponse>(new { op = "detach_clients", id }, 3000, ct);

    public static Task<SimpleResponse> KillSessionAsync(string id, CancellationToken ct = default) =>
        SendControlRequestAsync<SimpleResponse>(new { op = "kill", id }, 6000, ct);

    public static Task<ClearExitedResponse> ClearExitedAsync(CancellationToken ct = default) =>
        SendControlRequestAsync<ClearExitedResponse>(new { op = "clear_exited" }, 3000, ct);

    public static Task<SimpleResponse> ShutdownAllAsync(CancellationToken ct = default) =>
        SendControlRequestAsync<SimpleResponse>(new { op = "shutdown_all" }, 6000, ct);

    private static readonly ConcurrentDictionary<string, byte> Opening = new(StringComparer.OrdinalIgnoreCase);

    public static async Task OpenTerminalWindowAsync(SessionSummary session, bool forceNewWindow = false)
    {
        if (forceNewWindow)
        {
            StartViewer(session);
            return;
        }

        if (!Opening.TryAdd(session.Id, 0)) return;
        try
        {
            // The grid and tray can both have stale attachment counts.
            if (WindowFocuser.TryFocusSessionWindow(session.Id)) return;
            var list = await ListSessionsAsync();
            if (!list.Ok) throw new IOException(list.Error ?? "Could not check open viewers.");
            var current = list.Sessions.FirstOrDefault(s => s.Id == session.Id)
                ?? throw new InvalidOperationException("This session no longer exists.");
            if (current.AttachedCount > 0)
            {
                var legacy = await Task.Run(() => WindowFocuser.FindLegacyViewer(session.Id));
                if (legacy != IntPtr.Zero)
                {
                    WindowFocuser.BringToFront(legacy);
                    return;
                }
                if (WindowFocuser.TryFocusSessionWindow(session.Id)) return;
                throw new InvalidOperationException(
                    "A viewer is attached, but Windows could not locate its window. Use New Viewer to open another one.");
            }

            StartViewer(current);
            // wt.exe can return before the terminal window exists. Coalesce
            // further opens until the viewer is discoverable or startup times out.
            for (int i = 0; i < 50; i++)
            {
                await Task.Delay(100);
                if (WindowFocuser.FindSessionWindow(session.Id) != IntPtr.Zero) break;
            }
        }
        finally
        {
            Opening.TryRemove(session.Id, out _);
        }
    }

    private static void StartViewer(SessionSummary session)
    {
        var ptermExe = ResolvePTermCliExecutable();
        if (!File.Exists(ptermExe))
            throw new FileNotFoundException($"pterm.exe not found at {ptermExe}");

        var title = string.IsNullOrWhiteSpace(session.WindowTitle)
            ? $"[PTerm] {session.Name} ({session.Id})"
            : session.WindowTitle;

        var wtExe = ResolveWindowsTerminal();
        if (!string.IsNullOrEmpty(wtExe))
        {
            var psi = new ProcessStartInfo
            {
                FileName = wtExe,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-w");
            psi.ArgumentList.Add("new");
            psi.ArgumentList.Add("--title");
            // wt parses semicolons as command separators. The attach snapshot
            // supplies the full title once the viewer connects.
            psi.ArgumentList.Add(title.Contains(';') ? $"[PTerm] ({session.Id})" : title);
            psi.ArgumentList.Add(ptermExe);
            psi.ArgumentList.Add("attach");
            psi.ArgumentList.Add(session.Id);
            Process.Start(psi);
        }
        else
        {
            var psi = new ProcessStartInfo
            {
                FileName = ptermExe,
                Arguments = $"attach {session.Id}",
                UseShellExecute = true
            };
            Process.Start(psi);
        }
    }
}
