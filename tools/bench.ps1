# Benchmark matrix: tiles/sec by worker count and effect, on one machine.
# Usage: tools\bench.ps1 [-Sizes 2048] [-Workers 1,2,4] [-Effects 1,3]
param(
    [int[]]$Workers = @(1, 2, 4),
    [int[]]$Effects = @(1, 3),
    [int]$Size = 2048,
    [int]$Repeat = 3
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$workerExe = Join-Path $root 'apps\worker-rust\target\release\worker.exe'
$cp = "$root\bridge-java\out;$root\apps\scheduler-java\out"

$effectNames = @{1 = 'blur'; 2 = 'edge'; 3 = 'pixelsort'; 4 = 'halftone' }
$results = @()
foreach ($n in $Workers) {
    $procs = @()
    for ($i = 1; $i -le $n; $i++) {
        $procs += Start-Process -FilePath $workerExe -ArgumentList "--name", "bench-w$i" `
            -PassThru -WindowStyle Hidden -RedirectStandardError "$env:TEMP\bench_w$i.log"
    }
    foreach ($e in $Effects) {
        Write-Host "workers=$n effect=$($effectNames[$e]) ..." -NoNewline
        # cmd-level stderr redirect: PowerShell 5.1 would otherwise wrap the
        # scheduler's log lines into ErrorRecords and abort under -ErrorAction Stop
        $out = cmd /c "java -cp `"$cp`" scheduler.Scheduler --bench $n --size $Size --effect $e --repeat $Repeat 2>nul"
        $line = $out | Select-String 'BENCH'
        $tps = [regex]::Match($line, 'tiles_per_sec=([\d.]+)').Groups[1].Value
        Write-Host " $tps tiles/s"
        $results += [pscustomobject]@{ workers = $n; effect = $effectNames[$e]; tiles_per_sec = $tps }
    }
    $procs | Stop-Process -Force
    Start-Sleep 1
}
Write-Host "`n| workers | effect | tiles/sec |"
Write-Host '|--------:|--------|----------:|'
foreach ($r in $results) {
    Write-Host ("| {0} | {1} | {2} |" -f $r.workers, $r.effect, $r.tiles_per_sec)
}
