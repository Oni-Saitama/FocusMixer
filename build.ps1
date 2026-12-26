# Builds FocusMixer-Setup.exe with Rust: https://rustup.rs
# The program is one exe; started under the name FocusMixer-Setup.exe it installs itself.
$ErrorActionPreference = 'Stop'
if (-not (Get-Command cargo -ErrorAction SilentlyContinue)) {
    Write-Host 'Rust not found (cargo). Install it from https://rustup.rs' -ForegroundColor Red
    exit 1
}
Set-Location $PSScriptRoot
cargo build --release --locked
if ($LASTEXITCODE) { exit $LASTEXITCODE }
Copy-Item 'target\release\FocusMixer.exe' 'FocusMixer-Setup.exe' -Force
Write-Host "Done: $PSScriptRoot\FocusMixer-Setup.exe" -ForegroundColor Green
