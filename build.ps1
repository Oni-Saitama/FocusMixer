# Builds FocusMixer.exe (WinUI 3, one self-contained file) with the .NET SDK: https://dotnet.microsoft.com/download
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'FocusMixer.exe'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host '.NET SDK not found (dotnet). Install the .NET 10 SDK or newer.' -ForegroundColor Red
    exit 1
}

$running = Get-Process FocusMixer -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $out }
if ($running) {
    Write-Host 'Focus Mixer is running - please quit it via the tray icon first.' -ForegroundColor Yellow
    exit 1
}

$pub = Join-Path $root 'publish'
dotnet publish (Join-Path $root 'FocusMixer.csproj') -c Release -o $pub -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true
if ($LASTEXITCODE) { exit $LASTEXITCODE }
Copy-Item (Join-Path $pub 'FocusMixer.exe') $out -Force
Write-Host "Done: $out" -ForegroundColor Green
