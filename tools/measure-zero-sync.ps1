param(
    [string]$Bench = 'D:\AWeflows\WeChatSync\.scratch\sync-bench',
    [string]$ServerUrl = 'http://127.0.0.1:18080',
    [string]$Token = 'bench-token-12345',
    [int]$MaxSeconds = 420,
    [int]$Concurrency = 0,
    [string]$Label = 'zero-sync',
    [string]$OutCsv = ''
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'bin\Release\WcsSyncHost.exe'
if (-not (Test-Path $exe)) { throw 'missing Release WcsSyncHost.exe' }
$wxRoot = Join-Path $Bench 'wxroot'
$mirror = Join-Path $Bench 'server-data\accounts\wxid_bench0001\mirror'
if (Test-Path $mirror) {
    $pre = @(Get-ChildItem $mirror -Recurse -File -ErrorAction SilentlyContinue)
    if ($pre.Count -gt 0) { throw "server mirror is not empty: $($pre.Count) files" }
}
$files = @(Get-ChildItem $wxRoot -Recurse -File | Where-Object { $_.FullName -notmatch '\\db_storage\\' -and $_.FullName -notmatch '\\cache\\' })
$expectedCount = $files.Count
$expectedBytes = ($files | Measure-Object Length -Sum).Sum

$state = Join-Path $env:TEMP ('ch-zero-state-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $state | Out-Null
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $exe
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.WorkingDirectory = Split-Path -Parent $exe
$psi.EnvironmentVariables['WECHATSYNC_STATE_DIR'] = $state
$psi.EnvironmentVariables['WECHATSYNC_SERVER_URL'] = $ServerUrl
$psi.EnvironmentVariables['WECHATSYNC_SERVER_TOKEN'] = $Token
$psi.EnvironmentVariables['WECHATSYNC_WECHAT_ROOT'] = $wxRoot
$psi.EnvironmentVariables['WECHATSYNC_DISABLE_KEY_EXTRACTION'] = '1'
if ($Concurrency -gt 0) { $psi.EnvironmentVariables['WECHATSYNC_UPLOAD_CONCURRENCY'] = "$Concurrency" }
$p = [System.Diagnostics.Process]::Start($psi)
$prevCpu = $p.TotalProcessorTime
$watch = [System.Diagnostics.Stopwatch]::StartNew()
$samples = New-Object System.Collections.ArrayList
$completed = 0
$lastCount = 0
$lastBytes = 0
Write-Output "started pid=$($p.Id) expected_files=$expectedCount expected_bytes=$expectedBytes state=$state"
while ($watch.Elapsed.TotalSeconds -lt $MaxSeconds) {
    Start-Sleep -Milliseconds 1000
    if ($p.HasExited) { Write-Output "process exited code=$($p.ExitCode)"; break }
    $p.Refresh()
    $nowCpu = $p.TotalProcessorTime
    $deltaMs = [int]($nowCpu - $prevCpu).TotalMilliseconds
    $prevCpu = $nowCpu
    $mf = 0
    $mb = 0
    if (Test-Path $mirror) {
        $mi = @(Get-ChildItem $mirror -Recurse -File -ErrorAction SilentlyContinue)
        $mf = $mi.Count
        if ($mf -gt 0) { $mb = ($mi | Measure-Object Length -Sum).Sum } else { $mb = 0 }
    }
    $lastCount = $mf
    $lastBytes = $mb
    $row = [pscustomobject]@{
        t_s = [math]::Round($watch.Elapsed.TotalSeconds, 1)
        working_set_mb = [math]::Round($p.WorkingSet64 / 1MB, 2)
        private_mb = [math]::Round($p.PrivateMemorySize64 / 1MB, 2)
        cpu_delta_ms = $deltaMs
        cpu_total_ms = [int]$nowCpu.TotalMilliseconds
        threads = $p.Threads.Count
        handles = $p.HandleCount
        mirror_files = $mf
        mirror_bytes = $mb
    }
    [void]$samples.Add($row)
    if (($samples.Count % 5) -eq 0 -or $samples.Count -le 3 -or ($mf -ge $expectedCount -and $mb -ge $expectedBytes)) {
        Write-Output ("t={0:N0}s WS={1}MB Priv={2}MB cpu+={3}ms th={4} hd={5} files={6}/{7} mirrorMB={8}" -f $row.t_s, $row.working_set_mb, $row.private_mb, $row.cpu_delta_ms, $row.threads, $row.handles, $mf, $expectedCount, [math]::Round($mb / 1MB, 2))
    }
    if ($mf -ge $expectedCount -and $mb -ge $expectedBytes) {
        $completed++
        if ($completed -ge 2) { break }
    } else {
        $completed = 0
    }
}
$elapsed = $watch.Elapsed.TotalSeconds
if (-not $p.HasExited) {
    try { $p.Kill() } catch {}
    try { [void]$p.WaitForExit(5000) } catch {}
}
$maxWs = ($samples | Measure-Object working_set_mb -Maximum).Maximum
$avgWs = ($samples | Measure-Object working_set_mb -Average).Average
$maxPriv = ($samples | Measure-Object private_mb -Maximum).Maximum
$maxTh = ($samples | Measure-Object threads -Maximum).Maximum
$maxHd = ($samples | Measure-Object handles -Maximum).Maximum
$totalCpu = ($samples | Measure-Object cpu_delta_ms -Sum).Sum
$maxDelta = ($samples | Measure-Object cpu_delta_ms -Maximum).Maximum
$done = ($lastCount -ge $expectedCount -and $lastBytes -ge $expectedBytes)
Write-Output ("RESULT label={0} done={1} elapsed_s={2:N1} samples={3} max_ws={4}MB avg_ws={5:N1}MB max_priv={6}MB max_threads={7} max_handles={8} cpu_total={9}ms max_delta={10}ms mirror_files={11}/{12} mirror_bytes={13}/{14}" -f $Label, $done, $elapsed, $samples.Count, $maxWs, $avgWs, $maxPriv, $maxTh, $maxHd, $totalCpu, $maxDelta, $lastCount, $expectedCount, $lastBytes, $expectedBytes)
if ($OutCsv) { $samples | Export-Csv -Path $OutCsv -NoTypeInformation -Encoding UTF8; Write-Output "csv=$OutCsv" }
Remove-Item -Recurse -Force $state -ErrorAction SilentlyContinue
