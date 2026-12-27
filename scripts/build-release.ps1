[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$UseDotNetCollector,
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$slnPath = Join-Path $repoRoot "WattScope.sln"
$distDir = Join-Path $repoRoot "dist"
$appDir = Join-Path $distDir "app"
$svcProj = Join-Path $repoRoot "src\WattScope.BackgroundService\WattScope.BackgroundService.csproj"
$rustDir = Join-Path $repoRoot "src\WattScope.BackgroundService.Rs"
$rustExe = Join-Path $rustDir "target\release\wattscope_background_service.exe"
$uiProj = Join-Path $repoRoot "src\WattScope.UI\WattScope.UI.csproj"

$useRust = (-not $UseDotNetCollector) -and (Test-Path (Join-Path $rustDir "Cargo.toml")) -and ($null -ne (Get-Command cargo -ErrorAction SilentlyContinue))

if ($useRust) {
    Write-Host "[1/5] Building native Rust WattScope.BackgroundService (Release)..."
    Push-Location $rustDir
    try {
        cargo build --release
        if ($LASTEXITCODE -ne 0) { throw "cargo build --release failed." }
        if (-not $SkipTests) {
            cargo test --release
            if ($LASTEXITCODE -ne 0) { throw "cargo test --release failed." }
        }
    }
    finally {
        Pop-Location
    }
    if (-not (Test-Path $rustExe)) { throw "Expected Rust binary not found at $rustExe" }
} else {
    Write-Host "[1/5] Skipping Rust collector (using .NET 8 BackgroundService fallback)."
}

Write-Host "[2/5] Building WattScope.sln ($Configuration)..."
dotnet build $slnPath -c $Configuration
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }

if (-not $SkipTests) {
    Write-Host "[3/5] Running automated test suite..."
    dotnet test $slnPath -c $Configuration --no-build
    if ($LASTEXITCODE -ne 0) { throw "dotnet test failed." }
}

Write-Host "[4/5] Publishing WattScope.UI & BackgroundService into dist\app\..."
if (Test-Path $appDir) {
    Remove-Item -Path $appDir -Recurse -Force
}
New-Item -ItemType Directory -Path $appDir -Force | Out-Null

dotnet publish $uiProj -c $Configuration -r $Runtime --no-self-contained -o $appDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish UI failed." }

if ($useRust) {
    # Drop-in native Rust collector (~2.2 MB single binary, ~10-15 MB RAM 24/7)
    Copy-Item -Path $rustExe -Destination (Join-Path $appDir "WattScope.BackgroundService.exe") -Force
    Copy-Item -Path $rustExe -Destination (Join-Path $distDir "WattScope.BackgroundService.exe") -Force
} else {
    dotnet publish $svcProj -c $Configuration -r $Runtime --no-self-contained -o $appDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish BackgroundService failed." }
    dotnet publish $svcProj -c $Configuration -r $Runtime --no-self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $distDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish single-file BackgroundService failed." }
}

# Remove PDB debug symbols from release payload to keep distribution lean
Get-ChildItem -Path $appDir -Filter "*.pdb" -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "[5/5] Publishing single-file WattScope.exe to dist\..."
dotnet publish $uiProj -c $Configuration -r $Runtime --no-self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $distDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish single-file UI failed." }

Get-ChildItem -Path $distDir -Filter "*.pdb" -File | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "Release build completed in: $distDir (Collector: $(if ($useRust) { 'Native Rust v2.2.0' } else { '.NET 8' }))"
