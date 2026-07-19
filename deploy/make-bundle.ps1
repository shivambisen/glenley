# Builds the Release plugin and assembles the AutoCAD autoloader bundle + a versioned zip:
#   deploy\out\GlenleyCore.bundle\            (PackageContents.xml + Contents\Windows\*.dll)
#   deploy\out\GlenleyCore-<version>.zip      (the publishable artifact)
# Windows PowerShell 5.1 compatible.

$ErrorActionPreference = "Stop"
$deployDir = $PSScriptRoot
$repo = Split-Path -Parent $deployDir
$csproj = Join-Path $repo "src\CarsonCore\CarsonCore.csproj"

Write-Host "Building Release..."
dotnet build $csproj -c Release -v q
if ($LASTEXITCODE -ne 0) { Write-Host "FAIL: Release build failed"; exit 1 }

# Version from the csproj (single source of truth for the bundle manifest + zip name).
$version = ([xml](Get-Content $csproj)).Project.PropertyGroup |
    ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { Write-Host "FAIL: no <Version> in $csproj"; exit 1 }

$targetDir = Join-Path $repo "src\CarsonCore\bin\Release"
if (-not (Test-Path (Join-Path $targetDir "CarsonCore.dll"))) {
    Write-Host "FAIL: build output not found at $targetDir"; exit 1
}

$out = Join-Path $deployDir "out"
$bundle = Join-Path $out "GlenleyCore.bundle"
$contents = Join-Path $bundle "Contents\Windows"
if (Test-Path $bundle) { Remove-Item $bundle -Recurse -Force }
New-Item -ItemType Directory -Force -Path $contents | Out-Null

# The whole dependency closure, exactly like the NETLOAD load\ folder: managed DLLs at the root,
# plus WebView2's native loader at runtimes\win-x64\native (the SDK probes that relative path).
Copy-Item (Join-Path $targetDir "*.dll") $contents
$runtimes = Join-Path $targetDir "runtimes"
if (Test-Path $runtimes) { Copy-Item $runtimes (Join-Path $contents "runtimes") -Recurse }

$template = Get-Content (Join-Path $deployDir "PackageContents.template.xml") -Raw
$template.Replace("{{VERSION}}", $version) |
    Out-File (Join-Path $bundle "PackageContents.xml") -Encoding utf8

# The zip is the complete tester handoff: bundle + installer + a plain-text how-to, so
# "send one file" is the whole distribution story. install.cmd/uninstall.cmd are double-click
# launchers — Windows opens a bare .ps1 in Notepad instead of running it, which is the #1
# tester-onboarding snag; the .cmd wrapper is the actual click target.
$readme = @"
Glenley Core $version — AutoCAD 2024 plugin (dev build)

INSTALL
  1. Close AutoCAD.
  2. Extract this whole zip to any folder.
  3. Double-click install.cmd in that folder (a console window opens — that's expected).
     Windows may show "Windows protected your PC" or an "Open File" security prompt first —
     click More info -> Run anyway (this is a dev build, not yet code-signed).
  4. Start AutoCAD 2024 — Glenley loads automatically (type CCPING to check).
  5. Type CCAGENT to open the AI palette, click SIGN IN, use your Google account.

Your Google account must be enabled by the Glenley team before sign-in works.
Uninstall: double-click uninstall.cmd

(If double-clicking does nothing, run from a terminal instead:
  powershell -ExecutionPolicy Bypass -File .\install.ps1)
"@
$readme | Out-File (Join-Path $out "README.txt") -Encoding utf8
Copy-Item (Join-Path $deployDir "install.ps1") $out
Copy-Item (Join-Path $deployDir "uninstall.ps1") $out
Copy-Item (Join-Path $deployDir "install.cmd") $out
Copy-Item (Join-Path $deployDir "uninstall.cmd") $out

$zip = Join-Path $out "GlenleyCore-$version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
$parts = @($bundle,
           (Join-Path $out "install.ps1"),
           (Join-Path $out "uninstall.ps1"),
           (Join-Path $out "install.cmd"),
           (Join-Path $out "uninstall.cmd"),
           (Join-Path $out "README.txt"))
Compress-Archive -Path $parts -DestinationPath $zip

$dllCount = (Get-ChildItem $contents -Recurse -Filter *.dll).Count
Write-Host "OK: $zip  (bundle v$version, $dllCount DLLs, installer + README included)"
