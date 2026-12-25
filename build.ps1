$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$DaemonDir = Join-Path $Root "daemon"
$BinDir = Join-Path $Root "bin"
$OldDir = Join-Path $BinDir ".old"

Write-Host "[1/3] Installing headless daemon dependencies..."
Push-Location $DaemonDir
try {
    npm install
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} finally {
    Pop-Location
}

# Safely move any running/locked executables & DLLs aside so live pterm windows stay undisturbed during rebuilds
if (Test-Path $OldDir) {
    Get-ChildItem $OldDir -File -ErrorAction SilentlyContinue | ForEach-Object {
        try { Remove-Item $_.FullName -Force -ErrorAction Stop } catch {}
    }
}
if (Test-Path $BinDir) {
    $stamp = Get-Date -Format "yyyyMMddHHmmss"
    foreach ($name in @("pterm.exe", "pterm.dll", "pterm.pdb", "TerminalMonitor.exe", "TerminalMonitor.dll", "TerminalMonitor.pdb", "PTerm.Shared.dll", "PTerm.Shared.pdb")) {
        $fp = Join-Path $BinDir $name
        if (Test-Path $fp) {
            try {
                $fs = [System.IO.File]::Open($fp, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
                $fs.Close()
            } catch {
                New-Item -ItemType Directory -Force -Path $OldDir | Out-Null
                Move-Item -LiteralPath $fp -Destination (Join-Path $OldDir "$name.$stamp.old") -Force
            }
        }
    }
}

Write-Host "[2/3] Publishing pterm CLI..."
dotnet publish (Join-Path $Root "src\PTermCli\PTermCli.csproj") -c Release -o $BinDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[3/3] Publishing TerminalMonitor System Tray GUI..."
dotnet publish (Join-Path $Root "src\TerminalMonitor\TerminalMonitor.csproj") -c Release -o $BinDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Build complete -> $BinDir"
