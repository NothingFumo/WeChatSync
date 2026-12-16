<#
客户端降占用基线测量：
  以 Release WcsSyncHost.exe 的隔离状态目录启动（不写真实 checkpoint/密钥），
  通过环境变量 WECHATSYNC_SERVER_URL 指向不可达地址模拟服务离线、WECHATSYNC_WECHAT_ROOT 可指定观测目录。
  采样 WorkingSet、PrivateBytes、CPU 时间差、线程数、句柄数，输出到 stdout 与 CSV。
用法：
  powershell -ExecutionPolicy Bypass -File tools/measure-client-baseline.ps1 -DurationSeconds 20
  powershell -ExecutionPolicy Bypass -File tools/measure-client-baseline.ps1 -DurationSeconds 20 -WechatRoot D:\empty -Ghosted
#>
param(
  [int]$DurationSeconds = 20,
  [string]$WechatRoot = '',
  [string]$OutCsv = '',
  [switch]$Ghosted
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Release\WcsSyncHost.exe'
if (-not (Test-Path $exe)) { throw "missing $exe (build Release first)" }

$state = Join-Path $env:TEMP ("ch-baseline-state-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $state | Out-Null
try {
  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName = $exe
  $psi.Arguments = if ($Ghosted) { '--ghosted' } else { '' }
  $psi.UseShellExecute = $false
  $psi.CreateNoWindow = $true
  $psi.WorkingDirectory = Split-Path -Parent $exe
  $psi.EnvironmentVariables['WECHATSYNC_STATE_DIR'] = $state
  $psi.EnvironmentVariables['WECHATSYNC_SERVER_URL'] = 'http://127.0.0.1:59999'
  if ($WechatRoot) { $psi.EnvironmentVariables['WECHATSYNC_WECHAT_ROOT'] = $WechatRoot }

  $p = [System.Diagnostics.Process]::Start($psi)
  Start-Sleep -Milliseconds 900
  $p.Refresh()
  $prevCpu = $p.TotalProcessorTime
  $started = [DateTime]::UtcNow
  $samples = @()
  $watch = [System.Diagnostics.Stopwatch]::StartNew()
  Write-Host "pid=$($p.Id) exe=$exe"
  while ($watch.Elapsed.TotalSeconds -lt $DurationSeconds) {
    Start-Sleep -Milliseconds 2000
    if ($p.HasExited) { Write-Host "process exited code=$($p.ExitCode)"; break }
    $p.Refresh()
    $nowCpu = $p.TotalProcessorTime
    $deltaMs = [int]($nowCpu - $prevCpu).TotalMilliseconds
    $prevCpu = $nowCpu
    $ws = $p.WorkingSet64
    if ($ws -lt 16MB -or $ws -gt 8GB) { Write-Host "discard transient sample (ws=$([math]::Round($ws/1MB,2))MB)"; continue }
    $row = [pscustomobject]@{
      t_s            = [math]::Round($watch.Elapsed.TotalSeconds, 1)
      working_set_mb = [math]::Round($ws / 1MB, 2)
      private_mb     = [math]::Round($p.PrivateMemorySize64 / 1MB, 2)
      cpu_total_ms   = [int]$nowCpu.TotalMilliseconds
      cpu_delta_ms   = $deltaMs
      cpu_pct        = [math]::Round($deltaMs / 2000.0 * 100.0, 1)
      threads        = $p.Threads.Count
      handles        = $p.HandleCount
    }
    $samples += $row
    Write-Host ("t={0:n1}s WS={1}MB Priv={2}MB cpuTotal={3}ms delta={4}ms cpu%={5} threads={6} handles={7}" -f $row.t_s, $row.working_set_mb, $row.private_mb, $row.cpu_total_ms, $row.cpu_delta_ms, $row.cpu_pct, $row.threads, $row.handles)
  }
  if (-not $p.HasExited) { $p.Kill(); $null = $p.WaitForExit(5000) }
  $csv = if ($OutCsv) { $OutCsv } else { Join-Path $root ("docs\baseline-client-" + [DateTime]::Now.ToString('yyyyMMdd-HHmmss') + ".csv") }
  $samples | Export-Csv -Path $csv -NoTypeInformation -Encoding UTF8
  Write-Host "csv=$csv"
} finally {
  Remove-Item -Recurse -Force $state -ErrorAction SilentlyContinue
}
