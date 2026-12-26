using System.Runtime.InteropServices;
using System.Text;

namespace PTerm.Shared;

public static class WindowFocuser
{
    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;
    private const uint GW_OWNER = 4;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private static string SessionProperty(string id) => $"PTerm.Session.{id}";

    // The console belongs to the viewer, even when several Windows Terminal
    // windows share the same host process. Its title can change at any time.
    public static IDisposable? RegisterViewer(string sessionId)
    {
        var console = GetConsoleWindow();
        var key = SessionProperty(sessionId);
        return console != IntPtr.Zero && SetPropW(console, key, Environment.ProcessId)
            ? new ViewerRegistration(console, key) : null;
    }

    private sealed class ViewerRegistration(IntPtr console, string key) : IDisposable
    {
        public void Dispose() => RemovePropW(console, key);
    }

    internal static IntPtr FindSessionWindow(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return IntPtr.Zero;
        var key = SessionProperty(sessionId);
        var marker = $"({sessionId})";
        IntPtr registered = IntPtr.Zero, titled = IntPtr.Zero;

        EnumWindows((hWnd, _) =>
        {
            if (GetPropW(hWnd, key) != IntPtr.Zero)
            {
                var host = GetWindow(hWnd, GW_OWNER);
                if (host == IntPtr.Zero) host = hWnd; // classic console host
                if (IsWindowVisible(host))
                {
                    registered = host;
                    return false;
                }
            }

            if (titled != IntPtr.Zero || !IsWindowVisible(hWnd)) return true;
            int len = GetWindowTextLengthW(hWnd);
            if (len <= 0) return true;

            var sb = new StringBuilder(len + 1);
            GetWindowTextW(hWnd, sb, sb.Capacity);
            var title = sb.ToString();
            if (title.Contains("[PTerm] ", StringComparison.Ordinal) &&
                title.EndsWith(marker, StringComparison.OrdinalIgnoreCase))
                titled = hWnd;
            return true;
        }, IntPtr.Zero);

        return registered != IntPtr.Zero ? registered : titled;
    }

    // Already running viewers from before registration was introduced were
    // launched as "pterm.exe attach <id>". Resolve their individual console
    // owners, never the shared WindowsTerminal.exe process's main window.
    internal static IntPtr FindLegacyViewer(string sessionId)
    {
        try
        {
            dynamic wmi = Marshal.BindToMoniker(@"winmgmts:\\.\root\cimv2");
            foreach (dynamic viewer in wmi.ExecQuery("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='pterm.exe'"))
            {
                string? command = viewer.Properties_.Item("CommandLine").Value;
                if (command?.EndsWith($" attach {sessionId}", StringComparison.OrdinalIgnoreCase) != true) continue;
                uint pid = Convert.ToUInt32(viewer.Properties_.Item("ProcessId").Value);
                IntPtr found = IntPtr.Zero;
                EnumWindows((window, _) =>
                {
                    GetWindowThreadProcessId(window, out uint processId);
                    if (processId != pid) return true;
                    var owner = GetWindow(window, GW_OWNER);
                    if (owner == IntPtr.Zero || !IsWindowVisible(owner)) return true;
                    found = owner;
                    return false;
                }, IntPtr.Zero);
                if (found != IntPtr.Zero) return found;
            }
        }
        catch (COMException) { } // WMI can be unavailable.
        return IntPtr.Zero;
    }

    public static bool TryFocusSessionWindow(string sessionId)
    {
        var found = FindSessionWindow(sessionId);
        if (found == IntPtr.Zero) return false;

        BringToFront(found);
        return true;
    }

    public static void BringToFront(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return;

        if (IsIconic(hWnd))
            ShowWindow(hWnd, SW_RESTORE);
        else
            ShowWindow(hWnd, SW_SHOW);

        IntPtr fgWnd = GetForegroundWindow();
        uint currentTid = GetCurrentThreadId();
        uint fgTid = fgWnd != IntPtr.Zero ? GetWindowThreadProcessId(fgWnd, out _) : 0;
        uint targetTid = GetWindowThreadProcessId(hWnd, out _);

        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgTid != 0 && fgTid != currentTid)
                attachedFg = AttachThreadInput(currentTid, fgTid, true);
            if (targetTid != 0 && targetTid != currentTid)
                attachedTarget = AttachThreadInput(currentTid, targetTid, true);

            SetForegroundWindow(hWnd);
            BringWindowToTop(hWnd);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(currentTid, targetTid, false);
            if (attachedFg) AttachThreadInput(currentTid, fgTid, false);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetPropW(IntPtr hWnd, string key, IntPtr value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetPropW(IntPtr hWnd, string key);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr RemovePropW(IntPtr hWnd, string key);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
