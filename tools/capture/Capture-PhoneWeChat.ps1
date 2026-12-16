param(
  [string]$OutputDir = (Join-Path $PSScriptRoot "..\..\captures\phone"),
  [ValidateSet("current", "batch")]
  [string]$Mode = "current",
  [int]$TapX = 350,
  [int]$FirstRowY = 450,
  [int]$RowHeight = 158,
  [int]$RowCount = 8,
  [int]$WaitMs = 800,
  [switch]$DryRun
)
# 采集手机微信真实截图（adb）。前置：USB 已连接、亮屏解锁、微信在前台。
# 注意：batch 模式用 adb input tap 点会话列表并返回（返回键），打开会话会将其标为已读。
$ErrorActionPreference = "Stop"
$adb = (Get-Command adb -ErrorAction SilentlyContinue).Source
if (-not $adb) { Write-Error "adb 不可用，请确认 platform-tools 在 PATH"; exit 1 }

$outputRoot = [System.IO.Path]::GetFullPath($OutputDir)
New-Item -ItemType Directory -Force -Path $outputRoot | Out-Null
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$remote = "/sdcard/wcs_cap_tmp.png"

function Save-PhoneShot([string]$path) {
  & $adb shell screencap -p $remote | Out-Null
  & $adb pull $remote $path | Out-Null
  & $adb shell rm -f $remote | Out-Null
}

if ($Mode -eq "current") {
  $file = Join-Path $outputRoot "phone-current-$stamp.png"
  Save-PhoneShot $file
  Write-Output "已保存 $file"
  exit 0
}

$rows = @()
for ($i = 0; $i -lt $RowCount; $i++) {
  $rows += [pscustomobject]@{ X = $TapX; Y = $FirstRowY + $i * $RowHeight }
}
if ($DryRun) {
  $rows | ForEach-Object { Write-Output "DRYRUN tap $($_.X),$($_.Y)" }
  exit 0
}

$index = 0
foreach ($row in $rows) {
  & $adb shell input tap $row.X $row.Y | Out-Null
  Start-Sleep -Milliseconds $WaitMs
  $file = Join-Path $outputRoot ("phone-batch-{0:00}-{1}.png" -f $index, $stamp)
  Save-PhoneShot $file
  Write-Output "已保存 $file tap=$($row.X),$($row.Y)"
  & $adb shell input keyevent 4 | Out-Null
  Start-Sleep -Milliseconds 400
  $index++
}
