# POLYGLOT BRIDGE — build everything and launch a full local mesh.
#
#   .\dev.ps1                 build + launch 3 workers, scheduler, WPF app
#   .\dev.ps1 -Workers 5      more Rust muscle
#   .\dev.ps1 -Conformance    run the cross-language conformance suite first
#   .\dev.ps1 -NoLaunch       build only
#
# Workers and the scheduler open in their own console windows ON PURPOSE:
# closing a worker window mid-job is the resilience demo (see README).
param(
    [int]$Workers = 3,
    [switch]$Conformance,
    [switch]$NoLaunch
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

Write-Host '== building rust worker ==' -ForegroundColor Cyan
Push-Location "$root\apps\worker-rust"
# cmd-level stderr redirect: cargo logs progress to stderr, which Windows
# PowerShell 5.1 would wrap into ErrorRecords under -ErrorAction Stop
cmd /c 'cargo build --release 2>nul'
if ($LASTEXITCODE -ne 0) { cmd /c 'cargo build --release 2>&1'; Pop-Location; throw 'rust build failed' }
Pop-Location

Write-Host '== building java bridge + scheduler ==' -ForegroundColor Cyan
Push-Location "$root\bridge-java"
javac --release 21 -d out src\bridge\*.java
if ($LASTEXITCODE -ne 0) { Pop-Location; throw 'java bridge build failed' }
Pop-Location
Push-Location "$root\apps\scheduler-java"
javac --release 21 -cp ..\..\bridge-java\out -d out src\scheduler\*.java
if ($LASTEXITCODE -ne 0) { Pop-Location; throw 'scheduler build failed' }
Pop-Location

Write-Host '== building c# frontend ==' -ForegroundColor Cyan
dotnet build "$root\apps\frontend-wpf\Frontend.csproj" -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'frontend build failed' }

if ($Conformance) {
    Write-Host '== conformance ==' -ForegroundColor Cyan
    & "$root\conformance\run.ps1"
    if ($LASTEXITCODE -ne 0) { throw 'conformance failed' }
}

if ($NoLaunch) { Write-Host 'build complete.' -ForegroundColor Green; exit 0 }

Write-Host "== launching mesh: $Workers worker(s) + scheduler + frontend ==" -ForegroundColor Cyan
for ($i = 1; $i -le $Workers; $i++) {
    Start-Process -FilePath "$root\apps\worker-rust\target\release\worker.exe" `
        -ArgumentList "--name", "worker-$i"
}
Start-Process -FilePath "java" -ArgumentList "-cp", "`"$root\bridge-java\out;$root\apps\scheduler-java\out`"", "scheduler.Scheduler"
Start-Process -FilePath "$root\apps\frontend-wpf\bin\Release\net8.0-windows\PolyglotBridge.exe"
Write-Host 'mesh is up. Kill a worker window mid-job and watch the map heal.' -ForegroundColor Green
