# Runs the priority spike. Must be an Administrator PowerShell.
# Example: powershell -ExecutionPolicy Bypass -File .\run.ps1 --app msedge=high --app curl=low
Set-Location $PSScriptRoot
& .\out\FloodgatePrioritySpike.exe @args
Write-Host "Exit code: $LASTEXITCODE"
