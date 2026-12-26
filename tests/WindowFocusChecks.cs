using System.Runtime.InteropServices;
using PTerm.Shared;

// Opt in on an interactive Windows desktop. Opens and closes only test viewers.
internal static class WindowFocusChecks
{
    public static async Task RunAsync()
    {
        await DaemonClient.EnsureDaemonRunningAsync();
        foreach (var shell in new[] { "powershell", "git-bash" })
        {
            var created = await DaemonClient.CreateSessionAsync(shell, "focus-check");
            var session = created.Session ?? throw new InvalidOperationException(created.Error);
            try
            {
                // Deliberately reuse the initial snapshot with zero attached viewers.
                await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => DaemonClient.OpenTerminalWindowAsync(session)));
                await WaitForCountAsync(session.Id, 1);
                var window = FindWindowW(null, session.WindowTitle);
                if (window == IntPtr.Zero) throw new Exception($"Missing {shell} window");

                // Simulate a TUI replacing the entire title, including the session ID.
                if (!SetWindowTextW(window, "Custom application title")) throw new Exception("Cannot set test title");
                if (!WindowFocuser.TryFocusSessionWindow(session.Id))
                    throw new Exception($"{shell} viewer was not registered independently of its title");
                ShowWindow(window, 6); // SW_MINIMIZE
                for (int i = 0; i < 3; i++)
                    await DaemonClient.OpenTerminalWindowAsync(session);
                await Task.Delay(500);
                if (GetForegroundWindow() != window || IsIconic(window))
                    throw new Exception($"{shell} viewer was not restored and focused");
                await WaitForCountAsync(session.Id, 1);

                await DaemonClient.OpenTerminalWindowAsync(session, forceNewWindow: true);
                await WaitForCountAsync(session.Id, 2);
                var stale = (await DaemonClient.ListSessionsAsync()).Sessions.Single(s => s.Id == session.Id);
                await DaemonClient.DetachClientsAsync(session.Id);
                await WaitForCountAsync(session.Id, 0);
                await Task.Delay(500);
                await DaemonClient.OpenTerminalWindowAsync(stale);
                await WaitForCountAsync(session.Id, 1);
                Console.WriteLine($"PASS {shell} startup, focus, restore, explicit New Viewer and reopen after detach");
            }
            finally
            {
                await DaemonClient.KillSessionAsync(session.Id);
            }
        }
    }

    private static async Task WaitForCountAsync(string id, int expected)
    {
        for (int i = 0; i < 50; i++)
        {
            var session = (await DaemonClient.ListSessionsAsync()).Sessions.Single(s => s.Id == id);
            if (session.AttachedCount == expected) return;
            await Task.Delay(100);
        }
        throw new Exception($"Expected {expected} viewer(s) for {id}");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? className, string title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowTextW(IntPtr window, string text);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}
