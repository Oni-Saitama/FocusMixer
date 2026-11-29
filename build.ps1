# Builds FocusMixer.exe with the C# compiler that ships with every Windows 10/11 (.NET Framework 4.x).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path (Join-Path $fw 'csc.exe'))) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$csc = Join-Path $fw 'csc.exe'
if (-not (Test-Path $csc)) {
    Write-Host '.NET Framework 4.x (csc.exe) not found.' -ForegroundColor Red
    exit 1
}

$out = Join-Path $root 'FocusMixer.exe'
$ico = Join-Path $root 'src\app.ico'

$running = Get-Process FocusMixer -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $out }
if ($running) {
    Write-Host 'Focus Mixer is running - please quit it via the tray icon first.' -ForegroundColor Yellow
    exit 1
}

$src = Get-ChildItem (Join-Path $root 'src\*.cs') | ForEach-Object FullName
$cscArgs = @('/nologo', '/target:winexe', '/optimize+', '/platform:anycpu', '/codepage:65001',
             "/win32manifest:$(Join-Path $root 'src\app.manifest')",
             "/resource:$(Join-Path $root 'ui\index.html'),index.html", "/resource:$(Join-Path $root 'ui\i18n.js'),i18n.js",
             '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
             "/r:$(Join-Path $fw 'System.Web.Extensions.dll')")

if (-not (Test-Path $ico)) {
    # First pass: build once so the program can draw its own icon
    & $csc @cscArgs "/out:$out" @src
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    Start-Process -FilePath $out -ArgumentList '--write-icon', "`"$ico`"" -Wait
}

& $csc @cscArgs "/win32icon:$ico" "/out:$out" @src
if ($LASTEXITCODE) { exit $LASTEXITCODE }
Write-Host "Done: $out" -ForegroundColor Green
