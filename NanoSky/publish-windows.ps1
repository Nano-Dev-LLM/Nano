param(
    [ValidateSet("win-x64", "win-arm64", "win-x86")]
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$outDir = Join-Path $root "dist\NanoSky-Windows-$Runtime"
$zipPath = Join-Path $root "dist\NanoSky-Windows-$Runtime.zip"

Write-Host "Cleaning previous build outputs..." -ForegroundColor Cyan
foreach ($p in @("NanoSky.Maui\bin", "NanoSky.Maui\obj", "NanoSky.Core\bin", "NanoSky.Core\obj", $outDir, $zipPath)) {
    if (Test-Path $p) { Remove-Item -Recurse -Force $p }
}

Write-Host "Publishing self-contained NanoSky ($Runtime, .NET 10 + Windows App SDK bundled)..." -ForegroundColor Cyan
dotnet publish "NanoSky.Maui\NanoSky.Maui.csproj" `
    -c Release `
    -f net10.0-windows10.0.19041.0 `
    -r $Runtime `
    -p:WindowsPackageType=None `
    -p:SelfContained=true `
    -p:WindowsAppSDKSelfContained=true `
    -p:PublishSingleFile=false `
    -o $outDir

$exe = Join-Path $outDir "NanoSky.Maui.exe"
if (-not (Test-Path $exe)) {
    throw "Publish finished but $exe was not found."
}

Write-Host "Creating distributable archive $zipPath..." -ForegroundColor Cyan
Compress-Archive -Path "$outDir\*" -DestinationPath $zipPath -Force
Write-Host "Done! Self-contained deployable folder: $outDir" -ForegroundColor Green
Write-Host "Done! Distributable zip: $zipPath" -ForegroundColor Green
