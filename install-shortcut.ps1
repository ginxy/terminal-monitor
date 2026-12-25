$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Exe = Join-Path $Root "bin\TerminalMonitor.exe"

if (!(Test-Path -LiteralPath $Exe)) {
    Write-Host "TerminalMonitor.exe not found — running build.ps1 first..."
    & (Join-Path $Root "build.ps1")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$proc = Start-Process -FilePath $Exe -ArgumentList "--install-shortcuts" -Wait -PassThru
if ($proc.ExitCode -ne 0) {
    throw "TerminalMonitor.exe --install-shortcuts exited with code $($proc.ExitCode)"
}

Write-Host "Installed Global Terminal Monitor shortcuts (Start Menu + Desktop) and registered Windows Taskbar Jump List."
Write-Host "Tip: Right-click 'Global Terminal Monitor' on your Desktop/Start Menu (or on the Taskbar while open) -> 'Pin to taskbar' to keep the 3-terminal right-click launcher permanently pinned on your Windows Taskbar."
