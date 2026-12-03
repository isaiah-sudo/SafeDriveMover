param(
    [switch]$UpdateInstalled,
    [switch]$FrameworkDependent,
    [switch]$SkipSmokeScan
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
Push-Location $root

try {
    $selfContained = if ($FrameworkDependent) { "false" } else { "true" }
    $modeLabel = if ($FrameworkDependent) { "framework-dependent" } else { "self-contained" }

    Write-Host "=== 1. Generating Icons ===" -ForegroundColor Cyan
    powershell -ExecutionPolicy Bypass -File (Join-Path $root "scripts\generate-icon.ps1")

    Write-Host "=== 2. Building Solution (Release) ===" -ForegroundColor Cyan
    dotnet build SafeDriveMover.sln -c Release
    if ($LASTEXITCODE -ne 0) { throw "Solution build failed!" }

    Write-Host "=== 3. Running Automated Safety & Integration Tests ===" -ForegroundColor Cyan
    dotnet run --project src\SafeDriveMover.Tests\SafeDriveMover.Tests.csproj -c Release --no-build
    if ($LASTEXITCODE -ne 0) { throw "Automated tests failed!" }

    if (-not $SkipSmokeScan) {
        Write-Host "=== 4. Running Read-Only C: Drive Smoke Scan ===" -ForegroundColor Cyan
        dotnet run --project src\SafeDriveMover.Tests\SafeDriveMover.Tests.csproj -c Release --no-build -- --smoke-scan
        if ($LASTEXITCODE -ne 0) { throw "Smoke scan failed!" }
    }

    Write-Host "=== 5. Publishing SafeDriveMover.exe (win-x64 single-file, $modeLabel) ===" -ForegroundColor Cyan
    $appPub = Join-Path $root "build\app-publish"
    if (Test-Path $appPub) { Remove-Item $appPub -Recurse -Force }
    dotnet publish src\SafeDriveMover.App\SafeDriveMover.App.csproj -c Release -r win-x64 --self-contained $selfContained `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o $appPub
    if ($LASTEXITCODE -ne 0) { throw "App publish failed!" }

    Write-Host "=== 6. Packaging Installer Payload ===" -ForegroundColor Cyan
    Get-ChildItem -Path $appPub -Filter "*.pdb" -Recurse | Remove-Item -Force
    $payloadDir = Join-Path $root "src\SafeDriveMover.Installer\Payload"
    if (-not (Test-Path $payloadDir)) { New-Item -ItemType Directory -Path $payloadDir -Force | Out-Null }
    $payloadZip = Join-Path $payloadDir "SafeDriveMoverPayload.zip"
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        try {
            if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
            Compress-Archive -Path (Join-Path $appPub "*") -DestinationPath $payloadZip -CompressionLevel Fastest -Force
            break
        }
        catch {
            if ($attempt -eq 5) { throw }
            Write-Host "Payload archive locked (attempt $attempt/5), retrying in 2s..." -ForegroundColor Yellow
            Start-Sleep -Seconds 2
        }
    }

    Write-Host "=== 7. Publishing SafeDriveMover-Setup.exe (win-x64 single-file, $modeLabel) ===" -ForegroundColor Cyan
    $instPub = Join-Path $root "build\installer-publish"
    if (Test-Path $instPub) { Remove-Item $instPub -Recurse -Force }
    dotnet publish src\SafeDriveMover.Installer\SafeDriveMover.Installer.csproj -c Release -r win-x64 --self-contained $selfContained `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o $instPub
    if ($LASTEXITCODE -ne 0) { throw "Installer publish failed!" }

    Write-Host "=== 8. Copying Final Deliverables to dist\ ===" -ForegroundColor Cyan
    $distDir = Join-Path $root "dist"
    if (-not (Test-Path $distDir)) { New-Item -ItemType Directory -Path $distDir -Force | Out-Null }
    $appOut = Join-Path $distDir "SafeDriveMover.exe"
    $setupOut = Join-Path $distDir "SafeDriveMover-Setup.exe"
    Copy-Item (Join-Path $appPub "SafeDriveMover.exe") $appOut -Force
    Copy-Item (Join-Path $instPub "SafeDriveMover-Setup.exe") $setupOut -Force

    $appSize = (Get-Item $appOut).Length
    $setupSize = (Get-Item $setupOut).Length
    if ($setupSize -le $appSize) {
        throw "Installer size ($setupSize bytes) is not larger than app size ($appSize bytes); embedded payload may be missing."
    }

    $setupHash = (Get-FileHash $setupOut -Algorithm SHA256).Hash.ToLowerInvariant()
    $sumsFile = Join-Path $distDir "SHA256SUMS.txt"
    "$setupHash  SafeDriveMover-Setup.exe" | Set-Content -Path $sumsFile -Encoding ASCII

    Get-Item (Join-Path $distDir "*.exe") | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
    Get-FileHash (Join-Path $distDir "*.exe") -Algorithm SHA256 | Select-Object Path, Hash | Format-Table -AutoSize

    if ($UpdateInstalled) {
        Write-Host "=== 9. Launching In-Place Updater ===" -ForegroundColor Cyan
        Start-Process -FilePath $setupOut -ArgumentList "/update" -Verb RunAs
    }

    Write-Host "BUILD & PACKAGING SUCCEEDED!" -ForegroundColor Green
}
finally {
    Pop-Location
}
