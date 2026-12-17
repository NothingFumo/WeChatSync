param(
    [string]$OutCsv = 'D:\AWeflows\WeChatSync\.scratch\sync-bench\real-sync.csv',
    [string]$MirrorRoot = 'D:\AWeflows\WeChatSync\.scratch\sync-bench\server-data\accounts',
    [string]$ProcessName = 'CacheHelper',
    [int]$MaxSeconds = 300,
    [int]$QuietStopSeconds = 20,
    [int]$IntervalSeconds = 2
)
# Real-environment sampler for an installed CacheHelper.exe.
# It only reads process counters and mirror directory metadata; no file contents.
$ErrorActionPreference = 'Stop'
$samples = New-Object System.Collections.ArrayList
$watch = [System.Diagnostics.Stopwatch]::StartNew()
$prevCpuTicks = $null
$lastFiles = -1
$lastChange = 0.0
while ($watch.Elapsed.TotalSeconds -lt $MaxSeconds) {
    $p = Get-CimInstance Win32_Process -Filter ("Name='" + $ProcessName + ".exe'") -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $p) { Write-Output ("process not found at t=" + [math]::Round($watch.Elapsed.TotalSeconds, 1)); break }
    # KernelModeTime/UserModeTime are in 100ns ticks. Win32_Process.PageFileUsage is in KiB.
    $cpuTicks = [long]$p.KernelModeTime + [long]$p.UserModeTime
    $deltaMs = if ($null -eq $prevCpuTicks) { 0 } else { [int](($cpuTicks - $prevCpuTicks) / 10000) }
    $prevCpuTicks = $cpuTicks
    $files = 0
    $bytes = 0
    if (Test-Path -LiteralPath $MirrorRoot) {
        $mi = @(Get-ChildItem -LiteralPath $MirrorRoot -Recurse -File -ErrorAction SilentlyContinue)
        $files = $mi.Count
        if ($files -gt 0) { $bytes = ($mi | Measure-Object Length -Sum).Sum }
    }
    $t = [math]::Round($watch.Elapsed.TotalSeconds, 1)
    if ($files -ne $lastFiles) { $lastFiles = $files; $lastChange = $t }
    $row = [pscustomobject]@{
        t_s = $t
        working_set_mb = [math]::Round([double]$p.WorkingSetSize / 1MB, 2)
        pagefile_usage_mb = [math]::Round([double]$p.PageFileUsage / 1024, 2)
        cpu_delta_ms = $deltaMs
        cpu_total_ms = [int]($cpuTicks / 10000)
        threads = [int]$p.ThreadCount
        handles = [int]$p.HandleCount
        mirror_files = $files
        mirror_mb = [math]::Round($bytes / 1MB, 2)
    }
    [void]$samples.Add($row)
    if (($samples.Count % 5) -eq 1 -or ($t - $lastChange) -ge $QuietStopSeconds) {
        Write-Output ("t={0}s WS={1}MB PF={2}MB cpu+={3}ms th={4} hd={5} files={6} mirrorMB={7}" -f $row.t_s, $row.working_set_mb, $row.pagefile_usage_mb, $row.cpu_delta_ms, $row.threads, $row.handles, $row.mirror_files, $row.mirror_mb)
    }
    if ($t -gt $QuietStopSeconds -and ($t - $lastChange) -ge $QuietStopSeconds -and $files -gt 0) {
        Write-Output ("mirror stable for " + $QuietStopSeconds + "s at t=" + $t)
        break
    }
    Start-Sleep -Seconds $IntervalSeconds
}
if ($samples.Count -gt 0) {
    $samples | Export-Csv -Path $OutCsv -NoTypeInformation -Encoding UTF8
    $maxWs = ($samples | Measure-Object working_set_mb -Maximum).Maximum
    $avgWs = [math]::Round(($samples | Measure-Object working_set_mb -Average).Average, 2)
    $maxPf = ($samples | Measure-Object pagefile_usage_mb -Maximum).Maximum
    $avgPf = [math]::Round(($samples | Measure-Object pagefile_usage_mb -Average).Average, 2)
    $maxTh = ($samples | Measure-Object threads -Maximum).Maximum
    $maxHd = ($samples | Measure-Object handles -Maximum).Maximum
    $cpuSum = ($samples | Measure-Object cpu_delta_ms -Sum).Sum
    Write-Output ("RESULT samples={0} dur_s={1} max_ws={2} avg_ws={3} max_pagefile={4} avg_pagefile={5} max_threads={6} max_handles={7} cpu_delta_sum={8}ms first_cpu_total={9}ms last_cpu_total={10}ms final_files={11} final_mb={12}" -f $samples.Count, $samples[-1].t_s, $maxWs, $avgWs, $maxPf, $avgPf, $maxTh, $maxHd, $cpuSum, $samples[0].cpu_total_ms, $samples[-1].cpu_total_ms, $samples[-1].mirror_files, $samples[-1].mirror_mb)
    Write-Output ("csv=" + $OutCsv)
} else { Write-Output 'no samples' }
