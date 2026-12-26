using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Shell;
using PTerm.Shared;
using WinForms = System.Windows.Forms;
using WpfApp = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;

namespace TerminalMonitor;

public partial class App : WpfApp
{
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _listenerCts;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ContextMenuStrip? _trayMenu;
    private Icon? _activeIcon;
    private Icon? _idleIcon;
    private MainWindow? _mainWindow;
    private System.Timers.Timer? _bgTrayTimer;
    private bool _hasShownMinimizeTip;
    private List<SessionSummary> _lastSessions = new();
    internal SessionGroups Groups { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TerminalMonitor", "groups.json"));

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string AppID);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Must be called before creating any window or JumpList so Windows 11 Taskbar groups & Jump Lists bind reliably.
        SetCurrentProcessExplicitAppUserModelID(ShortcutHelper.AppUserModelId);

        string exePath = ResolveSelfExecutable();

        // Fast-path 1: Install Start Menu & Desktop shortcuts + register Windows Taskbar Jump List
        if (e.Args.Any(a => string.Equals(a, "--install-shortcuts", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                ShortcutHelper.InstallShortcuts(exePath, includeDesktop: true);
                RegisterJumpList(exePath);
                Shutdown(0);
            }
            catch (Exception ex)
            {
                WpfMessageBox.Show($"Failed to install shortcuts:\n\n{ex.Message}", "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
            return;
        }

        // Fast-path 2: Jump List / shortcut direct persistent terminal launch (--new git-bash|powershell|wsl)
        int newIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--new", StringComparison.OrdinalIgnoreCase));
        if (newIdx >= 0)
        {
            string shell = (newIdx + 1 < e.Args.Length && !e.Args[newIdx + 1].StartsWith("--", StringComparison.Ordinal))
                ? e.Args[newIdx + 1]
                : "git-bash";
            bool noWindow = e.Args.Any(a => string.Equals(a, "--no-window", StringComparison.OrdinalIgnoreCase));
            int code = await RunDirectNewSessionAsync(shell, noWindow);
            Shutdown(code);
            return;
        }

        _singleInstanceMutex = new Mutex(true, DaemonClient.MutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(DaemonClient.ShowEventName, out var existingEvt))
                {
                    using (existingEvt)
                    {
                        existingEvt.Set();
                    }
                }
            }
            catch { }
            Shutdown(0);
            return;
        }

        // Ensure Start Menu shortcut & Taskbar Jump List are always registered on startup
        try { ShortcutHelper.InstallShortcuts(exePath, includeDesktop: false); } catch { }
        try { RegisterJumpList(exePath); } catch { }

        bool startMinimized = e.Args.Any(a =>
            string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        try { Groups.Load(); }
        catch (Exception ex)
        {
            WpfMessageBox.Show($"Could not read session groups.\n{ex.Message}", "Terminal Monitor",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        SetupShowEventListener();
        SetupTrayIcon();

        try
        {
            await DaemonClient.EnsureDaemonRunningAsync();
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(
                $"Could not start Terminal Monitor background daemon:\n\n{ex.Message}",
                "Terminal Monitor",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        _mainWindow = new MainWindow(this);
        MainWindow = _mainWindow;

        if (!startMinimized)
        {
            ShowAndActivateMainWindow();
        }

        await RefreshTrayStatusAsync();

        _bgTrayTimer = new System.Timers.Timer(10000);
        _bgTrayTimer.Elapsed += async (_, _) =>
        {
            try
            {
                bool windowVisible = false;
                Dispatcher.Invoke(() => windowVisible = _mainWindow?.IsVisible == true);
                if (!windowVisible)
                {
                    await RefreshTrayStatusAsync();
                }
            }
            catch { }
        };
        _bgTrayTimer.Start();
    }

    private static string ResolveSelfExecutable()
    {
        string resolved = DaemonClient.ResolveTrayExecutable();
        if (File.Exists(resolved)) return resolved;
        return Environment.ProcessPath ?? resolved;
    }

    private static void RegisterJumpList(string exePath)
    {
        string gitIcon = @"C:\Program Files\Git\mingw64\share\git\git-for-windows.ico";
        string psIcon = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";
        string wslIcon = @"C:\Windows\System32\wsl.exe";

        // Leave CustomCategory = null so Windows places items in the standard "Tasks" group,
        // which stays visible even when "Show recently opened items in Jump Lists" is turned off.
        var jumpList = new JumpList
        {
            ShowFrequentCategory = false,
            ShowRecentCategory = false
        };

        jumpList.JumpItems.Add(new JumpTask
        {
            Title = "New Git Bash Session",
            Description = "Start a new persistent Git Bash terminal session via PTerm",
            ApplicationPath = exePath,
            Arguments = "--new git-bash",
            IconResourcePath = File.Exists(gitIcon) ? gitIcon : exePath,
            IconResourceIndex = 0
        });

        jumpList.JumpItems.Add(new JumpTask
        {
            Title = "New PowerShell Session",
            Description = "Start a new persistent PowerShell terminal session via PTerm",
            ApplicationPath = exePath,
            Arguments = "--new powershell",
            IconResourcePath = File.Exists(psIcon) ? psIcon : exePath,
            IconResourceIndex = 0
        });

        jumpList.JumpItems.Add(new JumpTask
        {
            Title = "New WSL Bash Session",
            Description = "Start a new persistent WSL Bash terminal session via PTerm",
            ApplicationPath = exePath,
            Arguments = "--new wsl",
            IconResourcePath = File.Exists(wslIcon) ? wslIcon : exePath,
            IconResourceIndex = 0
        });

        // Horizontal divider in Windows Jump List
        jumpList.JumpItems.Add(new JumpTask());

        jumpList.JumpItems.Add(new JumpTask
        {
            Title = "Open Terminal Monitor",
            Description = "Show the Global Terminal Monitor dashboard",
            ApplicationPath = exePath,
            Arguments = "--show",
            IconResourcePath = exePath,
            IconResourceIndex = 0
        });

        JumpList.SetJumpList(Current, jumpList);
        jumpList.Apply();
    }

    private static async Task<int> RunDirectNewSessionAsync(string shell, bool noWindow)
    {
        try
        {
            await DaemonClient.EnsureDaemonRunningAsync();
            string cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var resp = await DaemonClient.CreateSessionAsync(shell: shell, cwd: cwd);
            if (!resp.Ok || resp.Session == null)
            {
                if (!noWindow)
                {
                    WpfMessageBox.Show(
                        resp.Error ?? $"Failed to start persistent {shell} session.",
                        "Terminal Monitor",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                return 1;
            }

            if (!noWindow)
            {
                await DaemonClient.OpenTerminalWindowAsync(resp.Session);
            }
            return 0;
        }
        catch (Exception ex)
        {
            if (!noWindow)
            {
                WpfMessageBox.Show(ex.Message, "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return 1;
        }
    }

    private void SetupShowEventListener()
    {
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, DaemonClient.ShowEventName);
        _listenerCts = new CancellationTokenSource();
        var token = _listenerCts.Token;

        var thread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _showEvent, token.WaitHandle };
            while (!token.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                {
                    Dispatcher.BeginInvoke(ShowAndActivateMainWindow);
                }
                else
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "TerminalMonitorShowListener"
        };
        thread.Start();
    }

    private void SetupTrayIcon()
    {
        _activeIcon = TrayIconBuilder.CreateIcon(true);
        _idleIcon = TrayIconBuilder.CreateIcon(false);

        _trayMenu = new WinForms.ContextMenuStrip();
        _trayMenu.Opening += (_, _) => RebuildTrayMenu();

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = _idleIcon,
            Text = "Terminal Monitor — Persistent Windows Sessions",
            ContextMenuStrip = _trayMenu,
            Visible = true
        };
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == WinForms.MouseButtons.Left)
            {
                Dispatcher.BeginInvoke(ToggleMainWindow);
            }
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(ShowAndActivateMainWindow);
    }

    public void UpdateTrayFromSessions(List<SessionSummary> sessions)
    {
        _lastSessions = sessions;
        int running = sessions.Count(s => s.IsRunning);
        int attached = sessions.Count(s => s.IsRunning && s.AttachedCount > 0);
        int background = running - attached;

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_trayIcon == null) return;
            _trayIcon.Icon = running > 0 ? _activeIcon : _idleIcon;

            string tip = running == 0
                ? "Terminal Monitor — No active sessions"
                : $"Terminal Monitor — {running} running ({attached} open, {background} background)";
            _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
        });
    }

    private async Task RefreshTrayStatusAsync()
    {
        try
        {
            var resp = await DaemonClient.ListSessionsAsync();
            if (resp.Ok)
            {
                UpdateTrayFromSessions(resp.Sessions);
            }
        }
        catch { }
    }

    private void RebuildTrayMenu()
    {
        if (_trayMenu == null) return;
        _trayMenu.Items.Clear();

        var openItem = new WinForms.ToolStripMenuItem("Open Terminal Monitor")
        {
            Font = new Font(_trayMenu.Font, System.Drawing.FontStyle.Bold)
        };
        openItem.Click += (_, _) => Dispatcher.BeginInvoke(ShowAndActivateMainWindow);
        _trayMenu.Items.Add(openItem);

        _trayMenu.Items.Add(new WinForms.ToolStripSeparator());

        var newGitBash = new WinForms.ToolStripMenuItem("+ New Git Bash Session");
        newGitBash.Click += async (_, _) => await QuickSpawnAsync("git-bash");
        _trayMenu.Items.Add(newGitBash);

        var newPowerShell = new WinForms.ToolStripMenuItem("+ New PowerShell Session");
        newPowerShell.Click += async (_, _) => await QuickSpawnAsync("powershell");
        _trayMenu.Items.Add(newPowerShell);

        var newWsl = new WinForms.ToolStripMenuItem("+ New WSL Bash Session");
        newWsl.Click += async (_, _) => await QuickSpawnAsync("wsl");
        _trayMenu.Items.Add(newWsl);

        var activeGroups = _lastSessions.Where(s => s.IsRunning).GroupBy(Groups.For)
            .OrderBy(g => g.Key.Name).ToList();
        if (activeGroups.Count > 0)
        {
            _trayMenu.Items.Add(new WinForms.ToolStripSeparator());
            foreach (var group in activeGroups)
            {
                var items = _trayMenu.Items;
                if (group.Key.IsNamed)
                {
                    var submenu = new WinForms.ToolStripMenuItem(group.Key.Name.Replace("&", "&&"));
                    items.Add(submenu);
                    items = submenu.DropDownItems;
                }

                foreach (var session in group)
                {
                    string dot = session.AttachedCount > 0 ? "●" : "◐";
                    string label = $"{dot} [{session.ShellDisplayName}] {session.Name} ({session.Id})";
                    var item = new WinForms.ToolStripMenuItem(label.Replace("&", "&&"));
                    item.Click += async (_, _) =>
                    {
                        try { await DaemonClient.OpenTerminalWindowAsync(session); }
                        catch (Exception ex)
                        {
                            _ = Dispatcher.BeginInvoke(() =>
                                WpfMessageBox.Show(ex.Message, "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Error));
                        }
                    };
                    items.Add(item);
                }
            }
        }

        _trayMenu.Items.Add(new WinForms.ToolStripSeparator());

        var quitKeep = new WinForms.ToolStripMenuItem("Quit Tray Monitor (Keep Sessions Running)");
        quitKeep.Click += (_, _) => Dispatcher.BeginInvoke(() => ExitApplication(killSessions: false));
        _trayMenu.Items.Add(quitKeep);

        var quitKillAll = new WinForms.ToolStripMenuItem("Quit && Terminate All Sessions...");
        quitKillAll.Click += (_, _) => Dispatcher.BeginInvoke(() => ExitApplication(killSessions: true));
        _trayMenu.Items.Add(quitKillAll);
    }

    private async Task QuickSpawnAsync(string shell)
    {
        try
        {
            await DaemonClient.EnsureDaemonRunningAsync();
            string cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var resp = await DaemonClient.CreateSessionAsync(shell: shell, cwd: cwd);
            if (!resp.Ok || resp.Session == null)
            {
                _ = Dispatcher.BeginInvoke(() =>
                    WpfMessageBox.Show(resp.Error ?? "Failed to create session.", "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Warning));
                return;
            }
            await DaemonClient.OpenTerminalWindowAsync(resp.Session);
            await RefreshTrayStatusAsync();
            if (_mainWindow?.IsVisible == true)
            {
                await Dispatcher.InvokeAsync(() => _ = _mainWindow.RefreshNowAsync());
            }
        }
        catch (Exception ex)
        {
            _ = Dispatcher.BeginInvoke(() =>
                WpfMessageBox.Show(ex.Message, "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Error));
        }
    }

    public void ToggleMainWindow()
    {
        if (_mainWindow == null) return;
        if (_mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized)
        {
            _mainWindow.Hide();
        }
        else
        {
            ShowAndActivateMainWindow();
        }
    }

    public void ShowAndActivateMainWindow()
    {
        if (_mainWindow == null) return;
        if (!_mainWindow.IsVisible)
            _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
        _ = _mainWindow.RefreshNowAsync();
    }

    public void NotifyMinimizedToTray()
    {
        if (_hasShownMinimizeTip || _trayIcon == null) return;
        _hasShownMinimizeTip = true;
        _trayIcon.ShowBalloonTip(
            3000,
            "Terminal Monitor is still running",
            "Minimized to the system tray. Your persistent terminal sessions remain alive in the background.",
            WinForms.ToolTipIcon.Info);
    }

    public async void ExitApplication(bool killSessions)
    {
        if (killSessions)
        {
            int runningCount = _lastSessions.Count(s => s.IsRunning);
            var result = WpfMessageBox.Show(
                runningCount > 0
                    ? $"Terminate all {runningCount} running persistent terminal session(s) and shut down the background daemon?\n\nAny running tasks inside those terminals will be stopped."
                    : "Shut down the background Terminal Monitor daemon and exit?",
                "Confirm Shutdown",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes) return;

            try { await DaemonClient.ShutdownAllAsync(); } catch { }
        }

        if (_mainWindow != null)
        {
            _mainWindow.AllowClose();
            _mainWindow.Close();
        }
        CleanupResources();
        Shutdown(0);
    }

    private void CleanupResources()
    {
        try { _bgTrayTimer?.Stop(); _bgTrayTimer?.Dispose(); } catch { }
        try { _listenerCts?.Cancel(); _listenerCts?.Dispose(); } catch { }
        try { _showEvent?.Dispose(); } catch { }
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        try { _trayMenu?.Dispose(); } catch { }
        try { _activeIcon?.Dispose(); } catch { }
        try { _idleIcon?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupResources();
        base.OnExit(e);
    }
}
