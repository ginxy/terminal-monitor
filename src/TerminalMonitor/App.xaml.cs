using System.Drawing;
using System.IO;
using System.Windows;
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

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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

        bool startMinimized = e.Args.Any(a =>
            string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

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

        Dispatcher.BeginInvoke(() =>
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

        var activeSessions = _lastSessions.Where(s => s.IsRunning).ToList();
        if (activeSessions.Count > 0)
        {
            _trayMenu.Items.Add(new WinForms.ToolStripSeparator());
            foreach (var s in activeSessions)
            {
                string dot = s.AttachedCount > 0 ? "●" : "◐";
                var item = new WinForms.ToolStripMenuItem($"{dot} [{s.ShellDisplayName}] {s.Name} ({s.Id})");
                var captured = s;
                item.Click += (_, _) =>
                {
                    try { DaemonClient.OpenTerminalWindow(captured); }
                    catch (Exception ex)
                    {
                        Dispatcher.BeginInvoke(() =>
                            WpfMessageBox.Show(ex.Message, "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Error));
                    }
                };
                _trayMenu.Items.Add(item);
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
                Dispatcher.BeginInvoke(() =>
                    WpfMessageBox.Show(resp.Error ?? "Failed to create session.", "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Warning));
                return;
            }
            DaemonClient.OpenTerminalWindow(resp.Session);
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
