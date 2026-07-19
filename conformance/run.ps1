# Conformance harness (PROTOCOL.md §8): builds all three implementations,
# runs each one's conformance CLI over spec/vectors, and diffs every output
# against expected.txt. Passing means C#, Java, and Rust provably emit and
# accept the same bytes.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$vectors = Join-Path $root 'spec\vectors'
$expected = Get-Content (Join-Path $vectors 'expected.txt')

Write-Host '== regenerating vectors from spec ==' -ForegroundColor Cyan
python (Join-Path $root 'spec\gen_vectors.py')

Write-Host '== building ==' -ForegroundColor Cyan
Push-Location (Join-Path $root 'bridge-rust')
cargo build --release --quiet 2>$null
if ($LASTEXITCODE -ne 0) { Pop-Location; throw 'rust build failed' }
Pop-Location
Push-Location (Join-Path $root 'bridge-java')
javac --release 21 -d out src\bridge\*.java
if ($LASTEXITCODE -ne 0) { Pop-Location; throw 'java build failed' }
Pop-Location
dotnet build (Join-Path $root 'bridge-cs\Bridge.Conformance') -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'c# build failed' }

$impls = [ordered]@{
    'rust' = { & (Join-Path $root 'bridge-rust\target\release\conformance.exe') $vectors }
    'java' = { java -cp (Join-Path $root 'bridge-java\out') bridge.Conformance $vectors }
    'c#'   = { dotnet (Join-Path $root 'bridge-cs\Bridge.Conformance\bin\Release\net8.0\Bridge.Conformance.dll') $vectors }
}

$fail = $false
foreach ($name in $impls.Keys) {
    $out = & $impls[$name]
    if ($LASTEXITCODE -ne 0) { Write-Host "FAIL $name (exit $LASTEXITCODE)" -ForegroundColor Red; $fail = $true; continue }
    $diff = Compare-Object $expected $out
    if ($null -eq $diff) {
        Write-Host ("PASS {0,-4} {1} vectors byte-identical" -f $name, $expected.Count) -ForegroundColor Green
    } else {
        Write-Host "FAIL $name" -ForegroundColor Red
        $diff | Format-Table -AutoSize | Out-String | Write-Host
        $fail = $true
    }
}
if ($fail) { exit 1 }
Write-Host 'all implementations speak the same wire format' -ForegroundColor Green
