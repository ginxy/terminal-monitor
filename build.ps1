$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$DaemonDir = Join-Path $Root "daemon"
$BinDir = Join-Path $Root "bin"

Write-Host "[1/3] Installing headless daemon dependencies..."
Push-Location $DaemonDir
try {
    npm install
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} finally {
    Pop-Location
}

Write-Host "[2/3] Publishing pterm CLI..."
dotnet publish (Join-Path $Root "src\PTermCli\PTermCli.csproj") -c Release -o $BinDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[3/3] Publishing TerminalMonitor System Tray GUI..."
dotnet publish (Join-Path $Root "src\TerminalMonitor\TerminalMonitor.csproj") -c Release -o $BinDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Build complete -> $BinDir"
