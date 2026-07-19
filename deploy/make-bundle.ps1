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

$zip = Join-Path $out "GlenleyCore-$version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $bundle -DestinationPath $zip

$dllCount = (Get-ChildItem $contents -Recurse -Filter *.dll).Count
Write-Host "OK: $zip  (bundle v$version, $dllCount DLLs)"
