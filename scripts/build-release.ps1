[CmdletBinding()]
param(
    [switch]$SkipTests,
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$slnPath = Join-Path $repoRoot "WattScope.sln"
$distDir = Join-Path $repoRoot "dist"
$appDir = Join-Path $distDir "app"
$svcProj = Join-Path $repoRoot "src\WattScope.BackgroundService\WattScope.BackgroundService.csproj"
$uiProj = Join-Path $repoRoot "src\WattScope.UI\WattScope.UI.csproj"

Write-Host "[1/4] Building WattScope.sln ($Configuration)..."
dotnet build $slnPath -c $Configuration
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }

if (-not $SkipTests) {
    Write-Host "[2/4] Running automated test suite..."
    dotnet test $slnPath -c $Configuration --no-build
    if ($LASTEXITCODE -ne 0) { throw "dotnet test failed." }
}

Write-Host "[3/4] Publishing WattScope.BackgroundService & WattScope.UI into dist\app\..."
if (Test-Path $appDir) {
    Remove-Item -Path $appDir -Recurse -Force
}
New-Item -ItemType Directory -Path $appDir -Force | Out-Null

dotnet publish $svcProj -c $Configuration -r $Runtime --no-self-contained -o $appDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish BackgroundService failed." }

dotnet publish $uiProj -c $Configuration -r $Runtime --no-self-contained -o $appDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish UI failed." }

# Remove PDB debug symbols from release payload to keep distribution lean
Get-ChildItem -Path $appDir -Filter "*.pdb" -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "[4/4] Publishing single-file executables to dist\..."
dotnet publish $svcProj -c $Configuration -r $Runtime --no-self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $distDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish single-file BackgroundService failed." }

dotnet publish $uiProj -c $Configuration -r $Runtime --no-self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $distDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish single-file UI failed." }

Get-ChildItem -Path $distDir -Filter "*.pdb" -File | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "Release build completed in: $distDir"
