using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using PTerm.Shared;
using WinForms = System.Windows.Forms;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfMessageBox = System.Windows.MessageBox;

namespace TerminalMonitor;

public partial class MainWindow : Window
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "TerminalMonitor";

    private readonly App _app;
    private readonly ProcessTreeInspector _inspector = new();
    private readonly ObservableCollection<SessionRowViewModel> _rows = new();
    private readonly DispatcherTimer _refreshTimer;

    private bool _allowClose;
    private bool _isRefreshing;
    private bool _suppressAutostartEvent;
    private bool _pruneGroups = true;

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();

        SessionsGrid.ItemsSource = _rows;
        var grouping = new PropertyGroupDescription(nameof(SessionRowViewModel.Group));
        grouping.SortDescriptions.Add(new SortDescription("Name.Name", ListSortDirection.Ascending));
        SessionsGrid.Items.GroupDescriptions.Add(grouping);
        CwdInput.Text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        ShellCombo.SelectedIndex = 0; // Git Bash pre-selected as default

        LoadAutostartCheckboxState();

        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _refreshTimer.Tick += async (_, _) => await RefreshNowAsync();

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _refreshTimer.Start();
                _ = RefreshNowAsync();
            }
            else
            {
                _refreshTimer.Stop();
            }
        };

        UpdateActionButtons();
    }

    public void AllowClose() => _allowClose = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            _app.NotifyMinimizedToTray();
            return;
        }
        _refreshTimer.Stop();
        base.OnClosing(e);
    }

    public async Task RefreshNowAsync()
    {
        if (_isRefreshing) return;
        _isRefreshing = true;
        try
        {
            var resp = await DaemonClient.ListSessionsAsync();
            if (!resp.Ok)
            {
                FooterStatusText.Text = $"Daemon error: {resp.Error}";
                return;
            }

            var sessions = resp.Sessions;
            _app.UpdateTrayFromSessions(sessions);

            var pids = sessions.Where(s => s.IsRunning && s.Pid > 0).Select(s => s.Pid).ToList();
            var metricsMap = await Task.Run(() => _inspector.InspectTrees(pids));

            SyncRows(sessions, metricsMap);

            int running = sessions.Count(s => s.IsRunning);
            int attached = sessions.Count(s => s.IsRunning && s.AttachedCount > 0);
            int bg = running - attached;
            int exited = sessions.Count - running;

            HeaderSummaryText.Text = running == 0 && exited == 0
                ? "No persistent sessions yet — launch a Git Bash, PowerShell, or WSL session below."
                : $"{running} running ({attached} attached, {bg} in background)" + (exited > 0 ? $" · {exited} exited" : string.Empty);

            FooterStatusText.Text = $"● Daemon active (PID {resp.DaemonPid}) · ConPTY OpenConsole · Pipe \\\\.\\pipe\\{DaemonClient.PipeName}";
            ClearExitedBtn.IsEnabled = exited > 0;

            UpdateActionButtons();
            await RefreshSelectedPreviewAsync();
        }
        catch (Exception ex)
        {
            FooterStatusText.Text = $"Daemon unreachable: {ex.Message}";
            HeaderSummaryText.Text = "Reconnecting to background daemon...";
            try { await DaemonClient.EnsureDaemonRunningAsync(); } catch { }
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void SyncRows(List<SessionSummary> sessions, Dictionary<int, ProcessTreeMetrics> metricsMap)
    {
        var byId = sessions.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        bool selectFirst = _rows.Count == 0 || SelectedRow != null;

        for (int i = _rows.Count - 1; i >= 0; i--)
        {
            if (!byId.ContainsKey(_rows[i].Id))
            {
                _rows.RemoveAt(i);
                _pruneGroups = true;
            }
        }

        if (_pruneGroups)
        {
            _pruneGroups = false;
            try { _app.Groups.Prune(sessions); }
            catch (Exception ex)
            {
                WpfMessageBox.Show(this, ex.Message, "Could not clean up session groups", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        var existingById = _rows.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var s in sessions)
        {
            metricsMap.TryGetValue(s.Pid, out var metrics);
            if (existingById.TryGetValue(s.Id, out var row))
            {
                row.Update(s, metrics);
            }
            else
            {
                var newRow = new SessionRowViewModel(s, metrics, _app.Groups.For(s));
                _rows.Add(newRow);
            }
        }

        if (selectFirst && SessionsGrid.SelectedItems.Count == 0)
        {
            SessionsGrid.SelectedItem = SessionsGrid.Items.Cast<SessionRowViewModel>().FirstOrDefault(r => r.Group.IsExpanded);
        }
    }

    private async Task RefreshSelectedPreviewAsync()
    {
        var selected = SelectedRow;
        if (selected == null)
        {
            int count = SessionsGrid.SelectedItems.Count;
            PreviewHeaderText.Text = count > 1 ? $"{count} sessions selected" : "Live Session Tail — Select a session to preview output";
            AltScreenBadge.Visibility = Visibility.Collapsed;
            PreviewBox.Text = count > 1 ? "Choose Move to group to organize these sessions together." : "No session selected.";
            return;
        }

        try
        {
            var peek = await DaemonClient.PeekSessionAsync(selected.Id, 14);
            if (selected != SelectedRow) return;
            if (!peek.Ok)
            {
                PreviewHeaderText.Text = $"Live Session Tail — {selected.Summary.Name} ({selected.Id})";
                AltScreenBadge.Visibility = Visibility.Collapsed;
                PreviewBox.Text = peek.Error ?? "(preview unavailable)";
                return;
            }

            PreviewHeaderText.Text = $"Live Session Tail — {selected.Summary.Name} ({selected.Id})";
            AltScreenBadge.Visibility = peek.IsAlternate ? Visibility.Visible : Visibility.Collapsed;
            PreviewBox.Text = peek.Lines.Count > 0
                ? string.Join(Environment.NewLine, peek.Lines)
                : "(waiting for terminal output...)";
            PreviewBox.ScrollToEnd();
        }
        catch
        {
            // Ignore transient preview errors
        }
    }

    private SessionRowViewModel? SelectedRow => SessionsGrid.SelectedItems.Count == 1
        ? SessionsGrid.SelectedItem as SessionRowViewModel : null;

    private void UpdateActionButtons()
    {
        var row = SelectedRow;
        bool hasSel = row != null;
        OpenTerminalBtn.IsEnabled = hasSel;
        OpenNewViewerBtn.IsEnabled = hasSel;
        DetachBtn.IsEnabled = row != null && row.Summary.AttachedCount > 0;
        RenameBtn.IsEnabled = hasSel;
        MoveGroupBtn.IsEnabled = SessionsGrid.SelectedItems.Count > 0;
        KillBtn.IsEnabled = hasSel;
    }

    private string SelectedShellTag()
    {
        if (ShellCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            return tag;
        return "git-bash";
    }

    private async void StartSessionBtn_Click(object sender, RoutedEventArgs e)
    {
        StartSessionBtn.IsEnabled = false;
        try
        {
            await DaemonClient.EnsureDaemonRunningAsync();
            string shell = SelectedShellTag();
            string? label = string.IsNullOrWhiteSpace(LabelInput.Text) ? null : LabelInput.Text.Trim();
            string cwd = string.IsNullOrWhiteSpace(CwdInput.Text)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : CwdInput.Text.Trim();

            if (!Directory.Exists(cwd))
            {
                WpfMessageBox.Show($"Directory does not exist:\n{cwd}", "Invalid Working Directory", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var resp = await DaemonClient.CreateSessionAsync(shell: shell, name: label, cwd: cwd);
            if (!resp.Ok || resp.Session == null)
            {
                WpfMessageBox.Show(resp.Error ?? "Could not start session.", "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            LabelInput.Clear();
            if (OpenNowCheck.IsChecked == true)
            {
                DaemonClient.OpenTerminalWindow(resp.Session);
            }

            await RefreshNowAsync();
            var match = _rows.FirstOrDefault(r => r.Id == resp.Session.Id);
            if (match != null)
            {
                match.Group.IsExpanded = true;
                SessionsGrid.SelectedItem = match;
                SessionsGrid.ScrollIntoView(match);
            }
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(ex.Message, "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            StartSessionBtn.IsEnabled = true;
        }
    }

    private void BrowseCwdBtn_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new WinForms.FolderBrowserDialog
        {
            Description = "Choose starting directory for persistent session",
            UseDescriptionForTitle = true,
            InitialDirectory = Directory.Exists(CwdInput.Text)
                ? CwdInput.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dialog.ShowDialog() == WinForms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            CwdInput.Text = dialog.SelectedPath;
        }
    }

    private void SessionsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateActionButtons();
        _ = RefreshSelectedPreviewAsync();
    }

    private void SessionsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedRow != null && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(SessionsGrid, source) is DataGridRow)
        {
            OpenSelectedSession(forceNew: false);
        }
    }

    private void SessionsGrid_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.F2 || SelectedRow == null) return;
        e.Handled = true;
        _ = RenameSessionAsync();
    }

    private void SessionName_Click(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || SelectedRow == null ||
            ((TextBlock)sender).DataContext != SelectedRow) return;
        e.Handled = true;
        _ = RenameSessionAsync();
    }

    private void OpenTerminalBtn_Click(object sender, RoutedEventArgs e) => OpenSelectedSession(forceNew: false);

    private void OpenNewViewerBtn_Click(object sender, RoutedEventArgs e) => OpenSelectedSession(forceNew: true);

    private void OpenSelectedSession(bool forceNew)
    {
        var row = SelectedRow;
        if (row == null) return;
        try
        {
            DaemonClient.OpenTerminalWindow(row.Summary, forceNewWindow: forceNew);
            _ = Task.Delay(500).ContinueWith(_ => Dispatcher.BeginInvoke(() => _ = RefreshNowAsync()));
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(ex.Message, "Could not open terminal", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void DetachBtn_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row == null) return;
        try
        {
            await DaemonClient.DetachClientsAsync(row.Id);
            await RefreshNowAsync();
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(ex.Message, "Detach Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void RenameBtn_Click(object sender, RoutedEventArgs e) => await RenameSessionAsync();

    private async Task RenameSessionAsync()
    {
        var row = SelectedRow;
        if (row == null) return;

        string? newName = PromptForInput("Rename Session", "Session name", row.Summary.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName == row.Summary.Name) return;

        try
        {
            var resp = await DaemonClient.RenameSessionAsync(row.Id, newName);
            if (!resp.Ok)
            {
                WpfMessageBox.Show(resp.Error ?? "Rename failed.", "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            await RefreshNowAsync();
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(ex.Message, "Rename Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Group_Collapsed(object sender, RoutedEventArgs e)
    {
        if (((Expander)sender).DataContext is not CollectionViewGroup { Name: SessionGroup group }) return;
        foreach (var row in SessionsGrid.SelectedItems.Cast<SessionRowViewModel>().Where(r => r.Group == group).ToList())
            SessionsGrid.SelectedItems.Remove(row);
    }

    private void MoveGroupBtn_Click(object sender, RoutedEventArgs e)
    {
        var rows = SessionsGrid.SelectedItems.Cast<SessionRowViewModel>().ToList();
        if (rows.Count == 0) return;
        var menu = new ContextMenu { PlacementTarget = MoveGroupBtn, Placement = PlacementMode.Bottom };
        var create = new MenuItem { Header = "New group…" };
        create.Click += (_, _) =>
        {
            var name = PromptForGroupName();
            if (name != null) MoveRows(rows, new SessionGroup(name));
        };
        menu.Items.Add(create);
        menu.Items.Add(new Separator());

        var groups = _rows.Select(r => r.Group).Where(g => g.IsNamed).Distinct().OrderBy(g => g.Name);
        foreach (var group in groups.Append(_app.Groups.Ungrouped))
        {
            bool current = rows.All(r => r.Group == group);
            var item = new MenuItem { Header = group.Name.Replace("_", "__"), IsChecked = current, IsEnabled = !current };
            item.Click += (_, _) => MoveRows(rows, group);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void RenameGroup_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not CollectionViewGroup { Name: SessionGroup group }) return;
        var name = PromptForGroupName(group);
        if (name == null || name == group.Name) return;
        MoveRows(_rows.Where(r => r.Group == group).ToList(), new SessionGroup(name) { IsExpanded = group.IsExpanded });
    }

    private string? PromptForGroupName(SessionGroup? current = null) =>
        PromptForInput(current == null ? "New Group" : "Rename Group", "Group name", current?.Name ?? "", name =>
        {
            if (name.Equals(SessionGroup.DefaultName, StringComparison.OrdinalIgnoreCase))
                return "Choose a name other than Ungrouped.";
            if (_rows.Any(r => r.Group != current && r.Group.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return "This group already exists. Use Move to group to join it.";
            return null;
        });

    private void MoveRows(List<SessionRowViewModel> rows, SessionGroup destination)
    {
        // A session may have been removed while the name dialog was open.
        rows.RemoveAll(r => !_rows.Contains(r));
        if (rows.Count == 0) return;
        try
        {
            _app.Groups.Move(rows.Select(r => r.Summary), destination);
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(this, ex.Message, "Could not save session groups", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var selected = SessionsGrid.SelectedItems.Cast<SessionRowViewModel>().ToList();
        if (selected.Any(rows.Contains)) destination.IsExpanded = true;
        foreach (var row in rows) row.Group = destination;
        CollectionViewSource.GetDefaultView(_rows).Refresh();
        foreach (var row in selected)
            if (!SessionsGrid.SelectedItems.Contains(row)) SessionsGrid.SelectedItems.Add(row);
        if (selected.Count > 0) SessionsGrid.ScrollIntoView(selected[0]);
    }

    private async void KillBtn_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        if (row == null) return;

        if (row.Summary.IsRunning)
        {
            string warning = row.Metrics?.HasActiveWorkload == true
                ? $"Session '{row.Summary.Name}' ({row.Id}) is actively running:\n\n" +
                  $"  Workload: {row.Metrics.ActiveWorkloadSummary}\n" +
                  $"  Uptime:   {row.UptimeDisplay}\n\n" +
                  "Terminate this session and kill its entire descendant process tree?"
                : $"Terminate running session '{row.Summary.Name}' ({row.Id}, uptime {row.UptimeDisplay}) and close its shell?";

            var confirm = WpfMessageBox.Show(
                warning,
                "Confirm Terminate Session",
                MessageBoxButton.YesNo,
                row.Metrics?.HasActiveWorkload == true ? MessageBoxImage.Warning : MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes) return;
        }

        try
        {
            await DaemonClient.KillSessionAsync(row.Id);
            await RefreshNowAsync();
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(ex.Message, "Terminate Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ClearExitedBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await DaemonClient.ClearExitedAsync();
            await RefreshNowAsync();
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(ex.Message, "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e) => await RefreshNowAsync();

    private void LoadAutostartCheckboxState()
    {
        _suppressAutostartEvent = true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, false);
            var val = key?.GetValue(RunValueName) as string;
            AutostartCheck.IsChecked = !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            AutostartCheck.IsChecked = false;
        }
        finally
        {
            _suppressAutostartEvent = false;
        }
    }

    private void AutostartCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressAutostartEvent) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, true)
                ?? Registry.CurrentUser.CreateSubKey(RunRegistryPath, true);
            if (AutostartCheck.IsChecked == true)
            {
                string exePath = DaemonClient.ResolveTrayExecutable();
                key.SetValue(RunValueName, $"\"{exePath}\" --tray");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show($"Could not update Windows sign-in startup setting:\n{ex.Message}", "Terminal Monitor", MessageBoxButton.OK, MessageBoxImage.Warning);
            LoadAutostartCheckboxState();
        }
    }

    private string? PromptForInput(string title, string prompt, string defaultValue, Func<string, string?>? validate = null)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(WpfColor.FromRgb(248, 250, 252))
        };

        var stack = new StackPanel { Margin = new Thickness(16) };
        stack.Children.Add(new TextBlock { Text = prompt, Margin = new Thickness(0, 0, 0, 8), Foreground = WpfBrushes.Black });
        var tb = new System.Windows.Controls.TextBox { Text = defaultValue, Height = 28, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 6, 0) };
        tb.SelectAll();
        stack.Children.Add(tb);
        var error = new TextBlock { Foreground = WpfBrushes.Firebrick, TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(error);

        var btns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var cancelBtn = new System.Windows.Controls.Button { Content = "Cancel", Width = 78, Height = 28, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var okBtn = new System.Windows.Controls.Button { Content = "Save", Width = 78, Height = 28, IsDefault = true };
        okBtn.Click += (_, _) =>
        {
            string name = tb.Text.Trim();
            string? message = name.Length == 0 ? "Enter a name."
                : name.Any(char.IsControl) ? "Remove control characters from the name."
                : validate?.Invoke(name);
            if (message == null) dlg.DialogResult = true;
            else
            {
                error.Text = message;
                tb.Focus();
            }
        };
        btns.Children.Add(cancelBtn);
        btns.Children.Add(okBtn);
        stack.Children.Add(btns);

        dlg.Content = stack;
        dlg.Loaded += (_, _) => tb.Focus();
        return dlg.ShowDialog() == true ? tb.Text.Trim() : null;
    }
}

public sealed class SessionRowViewModel : INotifyPropertyChanged
{
    private static readonly WpfBrush AttachedBrush = new SolidColorBrush(WpfColor.FromRgb(5, 150, 105));
    private static readonly WpfBrush BackgroundBrush = new SolidColorBrush(WpfColor.FromRgb(217, 119, 6));
    private static readonly WpfBrush ExitedBrush = new SolidColorBrush(WpfColor.FromRgb(100, 116, 139));

    public string Id { get; }
    public SessionSummary Summary { get; private set; }
    public ProcessTreeMetrics? Metrics { get; private set; }

    public SessionGroup Group { get; set; }

    public SessionRowViewModel(SessionSummary summary, ProcessTreeMetrics? metrics, SessionGroup group)
    {
        Group = group;
        Id = summary.Id;
        Summary = summary;
        Metrics = metrics;
    }

    public void Update(SessionSummary summary, ProcessTreeMetrics? metrics)
    {
        Summary = summary;
        Metrics = metrics;
        OnPropertyChanged(string.Empty);
    }

    public string StateDisplay => Summary.IsRunning
        ? (Summary.AttachedCount > 0 ? $"● Attached ({Summary.AttachedCount})" : "◐ Background")
        : $"○ Exited ({Summary.ExitCode ?? 0})";

    public WpfBrush StateBrush => Summary.IsRunning
        ? (Summary.AttachedCount > 0 ? AttachedBrush : BackgroundBrush)
        : ExitedBrush;

    public string SessionDisplay => $"{Summary.Name}  ({Summary.Id})";
    public string ShellDisplay => Summary.ShellDisplayName;
    public string WorkloadDisplay => Summary.IsRunning ? (Metrics?.ActiveWorkloadSummary ?? "Running") : "Exited";
    public string CpuDisplay => Summary.IsRunning && Metrics != null ? $"{Metrics.CpuPercent:F1}%" : "—";
    public string RamDisplay => Summary.IsRunning && Metrics != null ? ProcessTreeMetrics.FormatBytes(Metrics.TotalWorkingSetBytes) : "—";
    public string UptimeDisplay => SessionSummary.FormatUptime(Summary.GetUptime());
    public string Cwd => Summary.Cwd;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
