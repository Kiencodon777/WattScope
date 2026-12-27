#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Upgrades installed WattScope to v2.2.0 (Hybrid Native Rust BackgroundService ~10-15 MB RAM 24/7 + WPF Liquid Glass UI)
    and safely compacts a bloated ProgramData\WattScope\wattscope.db without losing any
    energy history, rollups, tariffs, or settings.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = "C:\Program Files\WattScope",
    [string]$DataDir = "C:\ProgramData\WattScope",
    [int]$AppRawKeepDays = 3,
    [switch]$SkipInstall
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$setupExe = Join-Path $repoRoot "dist\WattScopeSetup.exe"
$dbPath = Join-Path $DataDir "wattscope.db"

function Get-DbSizeMb([string]$Path) {
    $sum = 0L
    foreach ($p in @($Path, "$Path-wal", "$Path-shm")) {
        if (Test-Path $p) { $sum += (Get-Item $p).Length }
    }
    return [math]::Round($sum / 1MB, 2)
}

Write-Host "=== 1. Stopping WattScope UI & Windows Service ===" -ForegroundColor Cyan
Get-Process -Name "WattScope" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
$svc = Get-Service -Name "WattScopeService" -ErrorAction SilentlyContinue
if ($null -ne $svc -and $svc.Status -ne "Stopped") {
    Stop-Service -Name "WattScopeService" -Force -ErrorAction SilentlyContinue
    $svc.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15))
}
Get-Process -Name "WattScope.BackgroundService" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

# Remove legacy external RAM trim Scheduled Task if present (v2.1.0 trims natively in-process)
if (Get-ScheduledTask -TaskName "WattScope_RAM_Trim" -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName "WattScope_RAM_Trim" -Confirm:$false -ErrorAction SilentlyContinue
    Write-Host "Removed legacy Scheduled Task 'WattScope_RAM_Trim' (now built natively into v2.1.0)." -ForegroundColor Yellow
}

if (Test-Path $dbPath) {
    $beforeMb = Get-DbSizeMb $dbPath
    Write-Host "`n=== 2. Backing Up & Compacting SQLite DB ($beforeMb MB) ===" -ForegroundColor Cyan
    $backupDir = Join-Path $DataDir "backups"
    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
    $stamp = Get-Date -Format "yyyyMMdd_HHmmss"
    $backupPath = Join-Path $backupDir "pre_v21_compact_$stamp.db"

    $pyCmd = Get-Command python -ErrorAction SilentlyContinue
    if ($null -ne $pyCmd) {
        $pyScript = @"
import sqlite3, shutil, time, os

db_path = r"$dbPath"
backup_path = r"$backupPath"
app_keep_days = int($AppRawKeepDays)

conn = sqlite3.connect(db_path, timeout=30)
conn.execute("PRAGMA wal_checkpoint(TRUNCATE);")
# Safe online backup before pruning
bconn = sqlite3.connect(backup_path)
conn.backup(bconn)
bconn.close()
print("Backup created:", backup_path)

cur = conn.cursor()
# Ensure rollups cover all existing rows before pruning raw component/app bloat
row = cur.execute("SELECT value_json FROM settings_kv WHERE key='rollup_watermark_utc_ms'").fetchone()
wm_ms = int(row[0]) if row and row[0].isdigit() else 0
app_row = cur.execute("SELECT value_json FROM settings_kv WHERE key='app_rollup_watermark_utc_ms'").fetchone()
app_wm_ms = int(app_row[0]) if app_row and app_row[0].isdigit() else 0

now_ms = int(time.time() * 1000)
hour_ms = 3600 * 1000
day_ms = 86400 * 1000

# 1. Materialize any remaining component_samples_raw <= wm_ms (already in component_rollups_day) and prune > 1h old
comp_cutoff = min(wm_ms, now_ms - hour_ms) if wm_ms > 0 else 0
if comp_cutoff > 0:
    cur.execute("DELETE FROM component_samples_raw WHERE timestamp_unix_ms <= ?", (comp_cutoff,))
    print(f"Pruned materialized component_samples_raw rows: {cur.rowcount:,}")

# 2. Prune already-materialized app_energy_samples older than app_keep_days (aligned to UTC day boundary)
app_cutoff = ((now_ms - app_keep_days * day_ms) // day_ms) * day_ms
if app_wm_ms > 0:
    effective_app_cutoff = min(app_cutoff, (app_wm_ms // day_ms) * day_ms)
    if effective_app_cutoff > 0:
        cur.execute("DELETE FROM app_energy_samples WHERE timestamp_unix_ms < ?", (effective_app_cutoff,))
        print(f"Pruned materialized app_energy_samples rows: {cur.rowcount:,}")

conn.commit()
conn.execute("PRAGMA auto_vacuum = INCREMENTAL;")
print("Running VACUUM (reclaiming disk space)...")
conn.execute("VACUUM;")
conn.execute("PRAGMA wal_checkpoint(TRUNCATE);")
check = conn.execute("PRAGMA integrity_check;").fetchone()[0]
print("PRAGMA integrity_check:", check)
conn.close()
"@
        $pyScript | python -
        $afterMb = Get-DbSizeMb $dbPath
        Write-Host "Database compacted: $beforeMb MB -> $afterMb MB (backup: $backupPath)" -ForegroundColor Green
    } else {
        Write-Warning "Python not found on PATH; WattScope v2.1.0 BackgroundService will automatically compact the DB on its next hourly retention cycle."
    }
}

if (-not $SkipInstall) {
    if (-not (Test-Path $setupExe)) {
        throw "Installer not found at '$setupExe'. Run scripts\package.ps1 first."
    }
    Write-Host "`n=== 3. Installing WattScope v2.2.0 (Rust Collector + WPF UI) to '$InstallDir' ===" -ForegroundColor Cyan
    & $setupExe --install --dir "$InstallDir" --service --silent
    if ($LASTEXITCODE -ne 0) { throw "WattScopeSetup.exe failed with exit code $LASTEXITCODE" }
}

Write-Host "`n=== 4. Verifying Running Service & RAM Footprint ===" -ForegroundColor Cyan
Start-Sleep -Seconds 5
Get-Process -Name "WattScope", "WattScope.BackgroundService" -ErrorAction SilentlyContinue |
    Select-Object Name, Id,
        @{n='WorkingSet_MB';e={[math]::Round($_.WorkingSet64/1MB, 1)}},
        @{n='PrivateMem_MB';e={[math]::Round($_.PrivateMemorySize64/1MB, 1)}} |
    Format-Table -AutoSize

if (Test-Path $dbPath) {
    Write-Host "Current DB total size (db + wal + shm): $(Get-DbSizeMb $dbPath) MB" -ForegroundColor Green
}
