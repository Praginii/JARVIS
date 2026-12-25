# Launches JARVIS with standard Windows Administrator elevation (UAC prompt).
# JarvisCore inherits elevated privileges from JarvisSpatial automatically.
$ErrorActionPreference = "Stop"
$exe = Join-Path $env:LOCALAPPDATA "Programs\JARVIS\app\JarvisSpatial.exe"
if (-not (Test-Path $exe)) {
    Write-Error "JARVIS is not installed at $exe"
    exit 1
}
Stop-Process -Name JarvisCore,JarvisSpatial,Jarvis,JarvisSettings -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 700
Start-Process -FilePath $exe -Verb RunAs -WorkingDirectory (Split-Path $exe -Parent)
