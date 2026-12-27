[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$SkipTests,
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$distDir = Join-Path $repoRoot "dist"
$appDir = Join-Path $distDir "app"
$installerDir = Join-Path $repoRoot "src\WattScope.Installer"
$installerProj = Join-Path $installerDir "WattScope.Installer.csproj"
$payloadZip = Join-Path $installerDir "payload.zip"
$portableZip = Join-Path $distDir "WattScope-Portable.zip"

if (-not $SkipBuild) {
    $buildScript = Join-Path $PSScriptRoot "build-release.ps1"
    if ($SkipTests) {
        & $buildScript -SkipTests -Configuration $Configuration -Runtime $Runtime
    } else {
        & $buildScript -Configuration $Configuration -Runtime $Runtime
    }
}

if (-not (Test-Path (Join-Path $appDir "WattScope.exe"))) {
    throw "dist\app\WattScope.exe not found. Run build-release.ps1 first."
}

# 1. Create Portable ZIP in temp staging folder
Write-Host "[1/3] Creating WattScope-Portable.zip..."
$portableStage = Join-Path $env:TEMP ("WattScopePortableStage_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $portableStage -Force | Out-Null
try {
    Copy-Item -Path (Join-Path $appDir "*") -Destination $portableStage -Recurse -Force
    Set-Content -Path (Join-Path $portableStage "portable.flag") -Value "portable=true" -Encoding ASCII
    @"
WattScope - PC Energy Monitor (Portable Edition v2.1.0)
=======================================================
1. Run WattScope.exe (it automatically starts WattScope.BackgroundService.exe in --user-mode --portable).
2. All telemetry database (wattscope.db), logs, backups, and cache stay inside .\data\ next to WattScope.exe.
3. Requires .NET 8 Desktop Runtime (x64) on Windows 10/11 64-bit.
4. No kernel drivers disabled; non-Admin compatible (CPU RAPL via Windows Energy Meter + NVML/DXGI/DDC-CI/WMI).
"@ | Set-Content -Path (Join-Path $portableStage "README.txt") -Encoding UTF8

    if (Test-Path $portableZip) {
        Remove-Item -Path $portableZip -Force
    }
    Compress-Archive -Path (Join-Path $portableStage "*") -DestinationPath $portableZip -CompressionLevel Optimal
}
finally {
    if (Test-Path $portableStage) {
        Remove-Item -Path $portableStage -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 2. Embed app\ payload.zip inside WattScopeSetup.exe and publish single-file installer
Write-Host "[2/3] Embedding release payload and publishing standalone WattScopeSetup.exe..."
try {
    if (Test-Path $payloadZip) {
        Remove-Item -Path $payloadZip -Force
    }
    Compress-Archive -Path (Join-Path $appDir "*") -DestinationPath $payloadZip -CompressionLevel Optimal

    dotnet publish $installerProj -c $Configuration -r $Runtime --no-self-contained -p:PublishSingleFile=true -o $distDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish Installer failed." }
}
finally {
    if (Test-Path $payloadZip) {
        Remove-Item -Path $payloadZip -Force -ErrorAction SilentlyContinue
    }
}

Get-ChildItem -Path $distDir -Filter "*.pdb" -File | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "[3/3] Packaging summary:"
Get-ChildItem -Path $distDir -File | Select-Object Name, @{Name="SizeMB";Expression={[Math]::Round($_.Length / 1MB, 2)}} | Format-Table -AutoSize
