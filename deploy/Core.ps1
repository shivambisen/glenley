# Installs Glenley Core into AutoCAD 2024 for the CURRENT USER (no admin needed):
#   - copies deploy\out\GlenleyCore.bundle → %APPDATA%\Autodesk\ApplicationPlugins\
#     (AutoCAD's autoloader picks it up at the next start — no NETLOAD)
#   - configures the gateway sign-in env vars (skip with -SkipEnv)
#   - checks the WebView2 runtime the palette needs
# Run from a repo clone (builds the bundle if missing) or next to an extracted release zip.
# Windows PowerShell 5.1 compatible.

param(
    [string]$GatewayUrl = "http://www.glenley.in",
    [string]$GoogleClientId = "274426832608-0npao8hrv9r8kccan2q4uftg675b3h2m.apps.googleusercontent.com",
    [string]$GoogleClientSecret = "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",
    [switch]$SkipEnv
)

$ErrorActionPreference = "Stop"

if (Get-Process acad -ErrorAction SilentlyContinue) {
    Write-Host "FAIL: AutoCAD is running - close it first (it locks the plugin DLLs)."
    exit 1
}

# Bundle source: prefer a built deploy\out, else build it (repo clone), else a bundle folder
# sitting next to this script (extracted release zip).
$src = Join-Path $PSScriptRoot "out\GlenleyCore.bundle"
if (-not (Test-Path $src)) {
    $sibling = Join-Path $PSScriptRoot "GlenleyCore.bundle"
    if (Test-Path $sibling) {
        $src = $sibling
    } elseif (Test-Path (Join-Path $PSScriptRoot "make-bundle.ps1")) {
        & (Join-Path $PSScriptRoot "make-bundle.ps1")
        if ($LASTEXITCODE -ne 0) { exit 1 }
    } else {
        Write-Host "FAIL: GlenleyCore.bundle not found next to this script and no make-bundle.ps1 to build it."
        exit 1
    }
}

$dest = Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\GlenleyCore.bundle"
if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
Copy-Item $src $dest -Recurse
# Files extracted from a downloaded zip carry the mark-of-the-web; .NET refuses to NETLOAD
# flagged DLLs. Unblock everything we just installed so AutoCAD loads it cleanly.
Get-ChildItem $dest -Recurse -File | Unblock-File
Write-Host "OK: installed $dest"

if (-not $SkipEnv) {
    setx CARSON_GATEWAY_URL $GatewayUrl | Out-Null
    setx CARSON_GOOGLE_CLIENT_ID $GoogleClientId | Out-Null
    setx CARSON_GOOGLE_CLIENT_SECRET $GoogleClientSecret | Out-Null
    Write-Host "OK: gateway env vars set (gateway: $GatewayUrl)"
}

# The palette needs the WebView2 Evergreen runtime (preinstalled on Win11 / current Win10).
$wv2 = "HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
$wv2User = "HKCU:\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
if (-not (Test-Path $wv2) -and -not (Test-Path $wv2User)) {
    Write-Host "WARN: WebView2 runtime not detected - the AI palette needs it."
    Write-Host "      Install from https://developer.microsoft.com/microsoft-edge/webview2/"
}

Write-Host ""
Write-Host "Start AutoCAD 2024 - Glenley Core loads automatically (check with CCPING)."
Write-Host "Open the AI palette with CCAGENT and click SIGN IN."
Write-Host "NOTE: do NOT also NETLOAD a load\CarsonCore.dll build - duplicate command names"
Write-Host "      abort command registration. Uninstall: deploy\UninstallCore.ps1."
