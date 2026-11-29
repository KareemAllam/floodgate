# Builds the priority spike into .\out and copies WinDivert's 64-bit files from the first spike's .\out folder.
# Run the first spike's setup.ps1 once before this (it downloads WinDivert).
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$src = Join-Path $PSScriptRoot '..\windivert-limiter\out'
if (-not (Test-Path (Join-Path $src 'WinDivert64.sys'))) { throw "Run spikes\windivert-limiter\setup.ps1 first (needs WinDivert64.sys in its out folder)." }
Write-Host "1/2 Building..."
dotnet build -c Release -o out
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed. Copy the error text and send it to Claude." }
Write-Host "2/2 Copying WinDivert files..."
Copy-Item (Join-Path $src 'WinDivert.dll'), (Join-Path $src 'WinDivert64.sys') -Destination (Join-Path $PSScriptRoot 'out')
Write-Host "Done. Next: Administrator PowerShell here, then:  powershell -ExecutionPolicy Bypass -File .\run.ps1 --app msedge=high --app curl=low"
