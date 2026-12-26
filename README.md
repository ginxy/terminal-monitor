# Global Terminal Monitor (`terminal-monitor`)

Persistent Windows terminal sessions decoupled from terminal GUI windows, managed through a lightweight OS-level Windows System Tray monitor.

## Why This Exists

On Windows, standard terminal windows (`wt.exe`, PowerShell console, etc.) own the `ConPTY` handle directly. Closing a terminal window accidentally kills the entire child process tree — wiping out a 10-hour job or an active interactive TUI session (`agy`, builds, training loops, etc.).

**Terminal Monitor** adds a single clean persistence layer without forcing multiplexer keybinding chords, split-pane chrome, or shell customization:

- Closing any terminal window (`X`) **detaches cleanly** while your process keeps running undisturbed in the background.
- Closing the dashboard GUI (`X`) **minimizes to the bottom-right Windows System Tray**.
- Clicking any running session opens a standalone Windows Terminal window (`wt.exe -w new`) attached to that session — or brings its existing window to the foreground — with full scrollback and live TUI screen state restored.
- Sessions only terminate when you type `exit` at an idle shell or explicitly confirm **Terminate Session** in the monitor.

## Architecture

1. **Headless Session Daemon (`daemon/server.js`)** — Node.js background server owning each session's ConPTY via `node-pty` (using bundled modern `OpenConsole.exe` / `conpty.dll`) and mirroring output into an in-memory `@xterm/headless` + `@xterm/addon-serialize` virtual screen buffer over Windows Named Pipe `\\.\pipe\terminal-monitor-v1` (zero TCP ports).
2. **Unified CLI & Raw-VT Attach Bridge (`bin/pterm.exe`)** — .NET 8 console bridge attaching `wt.exe` (or any Windows terminal) to a persistent session over a 5-byte binary-framed Named Pipe stream with raw VT I/O and live resize syncing.
3. **System Tray & Process Monitor GUI (`bin/TerminalMonitor.exe`)** — .NET 8 WPF + WinForms `NotifyIcon` tray controller with pure Win32 process-tree inspection (active descendant workloads, CPU %, RAM, uptime), live terminal tail preview, and optional Windows sign-in autostart.

## Prerequisites

- Windows 10/11 (x64)
- [Node.js](https://nodejs.org/) 20+ (uses `node-pty` prebuilt `win32-x64` binaries — no Visual Studio / C++ compiler required)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- [Windows Terminal](https://apps.microsoft.com/detail/9n0dx20hk701) (`wt.exe`, optional — falls back to console host if absent)
- [Git for Windows](https://git-scm.com/) (for Git Bash, the default native Windows Bash shell)

## Build & Shortcuts

```powershell
.\build.ps1
.\install-shortcut.ps1
```

- `.\build.ps1` installs `daemon/` dependencies and publishes `bin\TerminalMonitor.exe` and `bin\pterm.exe`.
- `.\install-shortcut.ps1` creates Start Menu and Desktop shortcuts (`Global Terminal Monitor.lnk`) with matching Windows `AppUserModelID` and registers the **Windows Taskbar Right-Click Jump List**:
  - **New Git Bash Session** — launches a persistent `pterm` Git Bash session directly
  - **New PowerShell Session** — launches a persistent `pterm` PowerShell session directly
  - **New WSL Bash Session** — launches a persistent `pterm` WSL Bash session directly
  - **Open Terminal Monitor** — opens or focuses the monitor dashboard

Pin `Global Terminal Monitor` to the Windows Taskbar once (*right-click shortcut -> Pin to taskbar*) to keep the right-click persistent terminal launcher permanently on your taskbar even while the monitor is minimized to the system tray.

## Usage

### System Tray GUI
Launch `start-terminal-monitor.cmd` or `bin\TerminalMonitor.exe`.

- **Shell selector:** **Git Bash** *(default)*, **PowerShell**, and **WSL Bash** (enabled when a WSL Linux distro is installed).
- **Click a session name** or select a row and press **F2** to rename it. All viewers of the session share the name. Double-click elsewhere on the row to open or focus its window.
- **Open / Focus Terminal** restores the existing window even when an application changes its title. Choose **New Viewer** to open an additional window for the same session.
- Select one or more rows with **Ctrl** or **Shift**, then choose **Move to group → New group…**. Pick an existing group to regroup the selection, or **Ungrouped** to remove it from a group.
- Click the arrow beside a group to collapse or expand it. **Rename group…** changes the heading for all its sessions. Empty groups disappear automatically.
- Groups also appear in the tray menu. The monitor saves assignments in `%LOCALAPPDATA%\TerminalMonitor\groups.json` for as long as the sessions exist. You can quit and reopen the monitor without losing them.
- Enable **Launch Tray Monitor at Windows sign-in** in the footer to keep it running automatically in the system tray.

### CLI (`bin\pterm.exe`)
```powershell
.\bin\pterm.exe                                        # Open or focus the System Tray GUI
.\bin\pterm.exe new                                    # Start a persistent Git Bash session in current directory
.\bin\pterm.exe new --shell powershell --name build    # Start a persistent PowerShell session
.\bin\pterm.exe new --bg --cmd "python train.py"       # Start detached directly in background
.\bin\pterm.exe list                                   # List active persistent sessions
.\bin\pterm.exe attach <id-or-name>                    # Attach current terminal directly to a session
.\bin\pterm.exe kill <id-or-name>                      # Terminate a session and its descendant process tree
```

## Automated End-to-End Verification

```powershell
dotnet run --project .\tests\OrganizationChecks.csproj
node .\tests\verify_e2e.js
```

Verifies daemon auto-start, single-instance guard, Git Bash CWD preservation (`CHERE_INVOKING=1`), abrupt client disconnect & reattach survival with serialized screen restoration, live peek preview, PowerShell sessions, WSL graceful detection, and full process-tree termination.

On an interactive Windows desktop, run `dotnet run --project .\tests\OrganizationChecks.csproj -- --windows` after building to test window focus. This opens temporary PowerShell and Git Bash viewers, changes their titles, minimizes and restores them, and checks viewer counts.

## License

[PolyForm Noncommercial License 1.0.0](LICENSE)
