$ErrorActionPreference = "Stop"
powershell -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "build.ps1") -UpdateInstalled
