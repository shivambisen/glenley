# Removes the Glenley Core autoloader bundle for the current user (close AutoCAD first).
$ErrorActionPreference = "Stop"
if (Get-Process acad -ErrorAction SilentlyContinue) {
    Write-Host "FAIL: AutoCAD is running - close it first."
    exit 1
}
$dest = Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\GlenleyCore.bundle"
if (Test-Path $dest) {
    Remove-Item $dest -Recurse -Force
    Write-Host "OK: removed $dest"
} else {
    Write-Host "Nothing to remove ($dest not found)."
}
