# Stage 20 — headless eval runner (the old repo's accoreconsole self-test, for this executor).
#
#   .\eval\run-eval.ps1                # blank drawing from the AutoCAD template → full suite
#   .\eval\run-eval.ps1 -Dwg my.dwg    # run against a COPY of a specific drawing
#
# Loads load\CarsonCore.dll into accoreconsole, runs CCEVAL, greps the verdict line.
# Exit code 0 = green (build->test->fix loop friendly). Works on Windows PowerShell 5.1.

param(
    [string]$AcCoreConsole = "",
    [string]$Dwg = "",
    [string]$Dll = ""
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot

if (-not $Dll) { $Dll = Join-Path $repo "load\CarsonCore.dll" }
if (-not (Test-Path $Dll)) {
    Write-Host "FAIL: $Dll not found - build first (dotnet build src\CarsonCore\CarsonCore.csproj)"
    exit 1
}

if (-not $AcCoreConsole) {
    $candidates = @(
        "C:\Program Files\Autodesk\AutoCAD 2024\accoreconsole.exe",
        "C:\Program Files\Autodesk\AutoCAD 2025\accoreconsole.exe",
        "C:\Program Files\Autodesk\AutoCAD 2023\accoreconsole.exe"
    )
    foreach ($c in $candidates) { if (Test-Path $c) { $AcCoreConsole = $c; break } }
}
if (-not $AcCoreConsole -or -not (Test-Path $AcCoreConsole)) {
    Write-Host "FAIL: accoreconsole.exe not found - pass -AcCoreConsole <path>"
    exit 1
}

$work = Join-Path $env:TEMP "cceval"
New-Item -ItemType Directory -Force -Path $work | Out-Null

# Seed drawing: a COPY, never the original. Default: a blank drawing from the shipped template
# (a .dwt is a .dwg inside), so the harness builds its synthetic model and the FULL suite runs.
$runDwg = Join-Path $work "cceval-run.dwg"
if ($Dwg) {
    if (-not (Test-Path $Dwg)) { Write-Host "FAIL: $Dwg not found"; exit 1 }
    Copy-Item $Dwg $runDwg -Force
} else {
    $acadDir = Split-Path -Parent $AcCoreConsole
    $tpl = Get-ChildItem (Join-Path $acadDir "UserDataCache") -Recurse -Filter "acadiso.dwt" -ErrorAction SilentlyContinue |
           Select-Object -First 1
    if (-not $tpl) {
        $tpl = Get-ChildItem $acadDir -Recurse -Filter "acadiso.dwt" -ErrorAction SilentlyContinue |
               Select-Object -First 1
    }
    if (-not $tpl) { Write-Host "FAIL: no acadiso.dwt template found - pass -Dwg <blank drawing>"; exit 1 }
    Copy-Item $tpl.FullName $runDwg -Force
}

# Script: NETLOAD the plugin, run the suite, quit.
$scr = Join-Path $work "cceval.scr"
$lines = @(
    "_.NETLOAD `"$Dll`"",
    "_.CCEVAL",
    "_.QUIT"
)
$lines -join "`r`n" | Out-File $scr -Encoding ascii

Write-Host "accoreconsole : $AcCoreConsole"
Write-Host "drawing       : $runDwg"
Write-Host "plugin        : $Dll"
Write-Host ""

# accoreconsole writes UTF-16 output and can LINGER after _.QUIT (all work done, process
# doesn't exit) - so: redirect to a log, wait with a deadline, kill a straggler, judge by
# the log's verdict line.
$log = Join-Path $work "cceval-out.log"
Remove-Item $log -Force -ErrorAction SilentlyContinue
$p = Start-Process -FilePath $AcCoreConsole `
        -ArgumentList "/i", "`"$runDwg`"", "/s", "`"$scr`"", "/l", "en-US" `
        -RedirectStandardOutput $log -NoNewWindow -PassThru
if (-not $p.WaitForExit(180000)) {
    try { Stop-Process -Id $p.Id -Force -Confirm:$false } catch {}
    Start-Sleep -Milliseconds 500   # let the redirect flush
}
$out = ""
try { $out = Get-Content $log -Encoding Unicode -Raw } catch {}

# Show the interesting lines (per-case results + verdict).
$out -split "`r?`n" | Where-Object { $_ -match "^(PASS|FAIL|SKIP)\s|CCEVAL RESULT|Glenley Core loaded" } |
    ForEach-Object { Write-Host $_ }

if ($out -match "CCEVAL RESULT: PASS") {
    Write-Host ""
    Write-Host "HEADLESS EVAL: GREEN"
    exit 0
}
Write-Host ""
Write-Host "HEADLESS EVAL: RED (full output below)"
Write-Host $out
exit 1
