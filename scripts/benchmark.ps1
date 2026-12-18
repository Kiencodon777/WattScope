[CmdletBinding()]
param(
    [int]$DurationSeconds = 15,
    [string]$Configuration = "Release",
    [string]$OutputJsonPath = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$serviceBin = Join-Path $repoRoot "src\WattScope.BackgroundService\bin\$Configuration\net8.0-windows"
$uiBin = Join-Path $repoRoot "src\WattScope.UI\bin\$Configuration\net8.0-windows"

if (-not (Test-Path (Join-Path $serviceBin "WattScope.BackgroundService.exe"))) {
    throw "WattScope.BackgroundService.exe not found at '$serviceBin'. Run dotnet build -c $Configuration first."
}
if (-not (Test-Path (Join-Path $uiBin "WattScope.exe"))) {
    throw "WattScope.exe not found at '$uiBin'. Run dotnet build -c $Configuration first."
}

Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

public static class BenchWin32
{
    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS lpIoCounters);

    public static bool TryGetIoBytes(IntPtr handle, out ulong readBytes, out ulong writeBytes)
    {
        readBytes = 0;
        writeBytes = 0;
        if (handle == IntPtr.Zero) return false;
        IO_COUNTERS c;
        if (GetProcessIoCounters(handle, out c))
        {
            readBytes = c.ReadTransferCount;
            writeBytes = c.WriteTransferCount;
            return true;
        }
        return false;
    }

    public static string SendPipeCommand(string pipeName, string command, int timeoutMs)
    {
        using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None))
        {
            client.Connect(timeoutMs);
            var json = "{\"command\":\"" + command + "\",\"correlationId\":\"" + Guid.NewGuid().ToString("N") + "\"}";
            var reqBytes = Encoding.UTF8.GetBytes(json);
            var lenPrefix = BitConverter.GetBytes((int)reqBytes.Length);
            var framed = new byte[4 + reqBytes.Length];
            Buffer.BlockCopy(lenPrefix, 0, framed, 0, 4);
            Buffer.BlockCopy(reqBytes, 0, framed, 4, reqBytes.Length);
            client.Write(framed, 0, framed.Length);
            client.Flush();

            var lenBuf = new byte[4];
            int read = 0;
            while (read < 4)
            {
                int n = client.Read(lenBuf, read, 4 - read);
                if (n == 0) return "";
                read += n;
            }
            int respLen = BitConverter.ToInt32(lenBuf, 0);
            if (respLen <= 0 || respLen > 8 * 1024 * 1024) return "";
            var respBuf = new byte[respLen];
            read = 0;
            while (read < respLen)
            {
                int n = client.Read(respBuf, read, respLen - read);
                if (n == 0) break;
                read += n;
            }
            return Encoding.UTF8.GetString(respBuf, 0, read);
        }
    }
}
"@

$benchDir = Join-Path $env:TEMP ("WattScopeBench_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $benchDir -Force | Out-Null
$svcStage = Join-Path $benchDir "app"
New-Item -ItemType Directory -Path $svcStage -Force | Out-Null

$svcProc = $null
$uiProc = $null

try {
    Copy-Item -Path (Join-Path $serviceBin "*") -Destination $svcStage -Recurse -Force
    Copy-Item -Path (Join-Path $uiBin "*") -Destination $svcStage -Recurse -Force
    # Enable portable mode so all DB/logs/cache stay strictly inside $svcStage\data
    New-Item -ItemType File -Path (Join-Path $svcStage "portable.flag") -Force | Out-Null

    $svcExe = Join-Path $svcStage "WattScope.BackgroundService.exe"
    $uiExe = Join-Path $svcStage "WattScope.exe"
    $logicalCores = [Environment]::ProcessorCount

    # 1. Start BackgroundService and measure startup until IPC pipe responds to GetLiveSnapshot
    $svcSw = [System.Diagnostics.Stopwatch]::StartNew()
    $svcProc = Start-Process -FilePath $svcExe -ArgumentList "--user-mode --portable" -WorkingDirectory $svcStage -WindowStyle Hidden -PassThru

    $snapshotJson = ""
    $statusJson = ""
    $pipeReady = $false
    while ($svcSw.Elapsed.TotalSeconds -lt 15) {
        try {
            $resp = [BenchWin32]::SendPipeCommand("WattScope.Telemetry.v1", "GetLiveSnapshot", 500)
            if (-not [string]::IsNullOrWhiteSpace($resp) -and $resp.Contains('"success":true')) {
                $snapshotJson = $resp
                $statusJson = [BenchWin32]::SendPipeCommand("WattScope.Telemetry.v1", "GetServiceStatus", 500)
                $pipeReady = $true
                break
            }
        }
        catch {
            Start-Sleep -Milliseconds 100
        }
    }
    $svcSw.Stop()
    $svcStartupMs = [Math]::Round($svcSw.Elapsed.TotalMilliseconds, 1)
    if (-not $pipeReady) {
        throw "BackgroundService did not answer IPC pipe within 15s."
    }

    # 2. Start UI (WattScope.exe) and measure startup until input idle / main window ready
    $uiSw = [System.Diagnostics.Stopwatch]::StartNew()
    $uiProc = Start-Process -FilePath $uiExe -WorkingDirectory $svcStage -PassThru
    $null = $uiProc.WaitForInputIdle(15000)
    while ($uiSw.Elapsed.TotalSeconds -lt 15) {
        $uiProc.Refresh()
        if ($uiProc.MainWindowHandle -ne [IntPtr]::Zero) {
            break
        }
        Start-Sleep -Milliseconds 50
    }
    $uiSw.Stop()
    $uiStartupMs = [Math]::Round($uiSw.Elapsed.TotalMilliseconds, 1)

    # Warm-up 2s so initial JIT / window creation settles before steady-state window
    Start-Sleep -Seconds 2

    # Prepare GPU Engine counters if available
    $gpuCounterCategoryAvailable = $false
    try {
        $gpuCounterCategoryAvailable = [System.Diagnostics.PerformanceCounterCategory]::Exists("GPU Engine")
    } catch { }

    function Get-GpuUtilPercentForPid([int]$targetPid) {
        if (-not $gpuCounterCategoryAvailable) { return $null }
        try {
            $cat = New-Object System.Diagnostics.PerformanceCounterCategory("GPU Engine")
            $prefix = "pid_${targetPid}_"
            $instances = $cat.GetInstanceNames() | Where-Object { $_.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) }
            if (-not $instances) { return 0.0 }
            $sum = 0.0
            foreach ($inst in $instances) {
                $pc = New-Object System.Diagnostics.PerformanceCounter("GPU Engine", "Utilization Percentage", $inst, $true)
                try { $sum += $pc.NextValue() } finally { $pc.Dispose() }
            }
            return [Math]::Round($sum, 2)
        } catch {
            return $null
        }
    }

    function Sample-ProcessMetrics([System.Diagnostics.Process]$proc, [int]$seconds, [int]$cores) {
        $proc.Refresh()
        $prevCpu = $proc.TotalProcessorTime
        [uint64]$prevR = 0; [uint64]$prevW = 0
        $null = [BenchWin32]::TryGetIoBytes($proc.Handle, [ref]$prevR, [ref]$prevW)
        $sw = [System.Diagnostics.Stopwatch]::StartNew()

        $cpuSamples = @()
        $privMbSamples = @()
        $wsMbSamples = @()
        $threadSamples = @()
        $handleSamples = @()
        $ioReadKbps = @()
        $ioWriteKbps = @()
        $gpuSamples = @()

        for ($i = 0; $i -lt $seconds; $i++) {
            Start-Sleep -Seconds 1
            $proc.Refresh()
            if ($proc.HasExited) { break }

            $elapsed = $sw.Elapsed.TotalSeconds
            $sw.Restart()

            $currCpu = $proc.TotalProcessorTime
            $dCpu = ($currCpu - $prevCpu).TotalSeconds
            $prevCpu = $currCpu
            $cpuPct = if ($elapsed -gt 0) { ($dCpu / ($elapsed * $cores)) * 100.0 } else { 0.0 }
            $cpuSamples += [Math]::Round($cpuPct, 3)

            [uint64]$currR = 0; [uint64]$currW = 0
            if ([BenchWin32]::TryGetIoBytes($proc.Handle, [ref]$currR, [ref]$currW)) {
                $ioReadKbps += [Math]::Round((($currR - $prevR) / 1024.0) / [Math]::Max(0.1, $elapsed), 2)
                $ioWriteKbps += [Math]::Round((($currW - $prevW) / 1024.0) / [Math]::Max(0.1, $elapsed), 2)
                $prevR = $currR; $prevW = $currW
            }

            $privMbSamples += [Math]::Round($proc.PrivateMemorySize64 / 1MB, 2)
            $wsMbSamples += [Math]::Round($proc.WorkingSet64 / 1MB, 2)
            $threadSamples += $proc.Threads.Count
            $handleSamples += $proc.HandleCount

            $gpu = Get-GpuUtilPercentForPid $proc.Id
            if ($null -ne $gpu) { $gpuSamples += $gpu }
        }

        return [ordered]@{
            pid               = $proc.Id
            samples           = $cpuSamples.Count
            cpu_avg_pct       = [Math]::Round(($cpuSamples | Measure-Object -Average).Average, 3)
            cpu_max_pct       = [Math]::Round(($cpuSamples | Measure-Object -Maximum).Maximum, 3)
            private_mem_avg_mb = [Math]::Round(($privMbSamples | Measure-Object -Average).Average, 2)
            private_mem_max_mb = [Math]::Round(($privMbSamples | Measure-Object -Maximum).Maximum, 2)
            working_set_avg_mb = [Math]::Round(($wsMbSamples | Measure-Object -Average).Average, 2)
            working_set_max_mb = [Math]::Round(($wsMbSamples | Measure-Object -Maximum).Maximum, 2)
            gpu_avg_pct       = if ($gpuSamples.Count -gt 0) { [Math]::Round(($gpuSamples | Measure-Object -Average).Average, 2) } else { "N/A" }
            disk_read_avg_kbps = if ($ioReadKbps.Count -gt 0) { [Math]::Round(($ioReadKbps | Measure-Object -Average).Average, 2) } else { 0.0 }
            disk_write_avg_kbps = if ($ioWriteKbps.Count -gt 0) { [Math]::Round(($ioWriteKbps | Measure-Object -Average).Average, 2) } else { 0.0 }
            threads_avg       = [Math]::Round(($threadSamples | Measure-Object -Average).Average, 1)
            handles_avg       = [Math]::Round(($handleSamples | Measure-Object -Average).Average, 0)
        }
    }

    # Measure Service & UI concurrently via background job/runspace or sequential windows
    $svcMetrics = Sample-ProcessMetrics -proc $svcProc -seconds $DurationSeconds -cores $logicalCores
    $uiMetrics = Sample-ProcessMetrics -proc $uiProc -seconds $DurationSeconds -cores $logicalCores

    $dbPath = Join-Path $svcStage "data\wattscope.db"
    $dbSizeKb = if (Test-Path $dbPath) { [Math]::Round((Get-Item $dbPath).Length / 1KB, 1) } else { 0.0 }

    $report = [ordered]@{
        timestamp_utc            = [DateTimeOffset]::UtcNow.ToString("O")
        os                       = [System.Environment]::OSVersion.VersionString
        logical_cores            = $logicalCores
        duration_per_process_sec = $DurationSeconds
        background_service       = [ordered]@{
            startup_ms = $svcStartupMs
            metrics    = $svcMetrics
        }
        ui                       = [ordered]@{
            startup_ms = $uiStartupMs
            metrics    = $uiMetrics
        }
        database_size_kb         = $dbSizeKb
        live_status_json         = $statusJson
        live_snapshot_json       = $snapshotJson
    }

    $jsonOut = $report | ConvertTo-Json -Depth 8
    if (-not [string]::IsNullOrWhiteSpace($OutputJsonPath)) {
        Set-Content -Path $OutputJsonPath -Value $jsonOut -Encoding UTF8
    }
    Write-Output $jsonOut
}
finally {
    if ($null -ne $uiProc -and -not $uiProc.HasExited) {
        try { $uiProc.CloseMainWindow() | Out-Null; Start-Sleep -Milliseconds 400 } catch { }
        if (-not $uiProc.HasExited) { try { $uiProc.Kill($true) } catch { } }
    }
    if ($null -ne $svcProc -and -not $svcProc.HasExited) {
        try { $svcProc.Kill($true) } catch { }
    }
    Start-Sleep -Milliseconds 400
    if (Test-Path $benchDir) {
        try { Remove-Item -Path $benchDir -Recurse -Force } catch { }
    }
}
