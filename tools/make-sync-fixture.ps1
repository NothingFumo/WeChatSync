# Synthetic zero-sync fixture (no real WeChat data).
param([string]$Root = (Join-Path $env:TEMP 'ch-zero-sync-root'))
$ErrorActionPreference = 'Stop'
if (Test-Path $Root) { Remove-Item -Recurse -Force $Root }
$account = Join-Path $Root 'wxid_bench0001'
$msg = Join-Path $account 'message'
foreach ($n in @('file','image','video','attach')) {
  New-Item -ItemType Directory -Force -Path (Join-Path $msg $n) | Out-Null
}
$old = (Get-Date).ToUniversalTime().AddDays(-30)
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()

function Save-Bytes([string]$p, [byte[]]$b, [int]$sec) {
  [System.IO.File]::WriteAllBytes($p, $b)
  [System.IO.File]::SetLastWriteTimeUtc($p, $old.AddSeconds($sec))
}

for ($i = 0; $i -lt 600; $i++) {
  $b = New-Object byte[] 4096
  for ($j = 0; $j -lt $b.Length; $j++) { $b[$j] = [byte](($i + $j * 31) -band 0xFF) }
  $name = 'f{0:D4}.dat' -f $i
  Save-Bytes (Join-Path (Join-Path $msg 'file') $name) $b ($i + 1)
}
for ($i = 0; $i -lt 200; $i++) {
  $b = New-Object byte[] 32768
  $rng.GetBytes($b)
  $name = 'img{0:D4}.dat' -f $i
  Save-Bytes (Join-Path (Join-Path $msg 'image') $name) $b ($i + 7)
}
for ($i = 0; $i -lt 8; $i++) {
  $b = New-Object byte[] (1024 * 1024)
  $rng.GetBytes($b)
  $name = 'v{0}.mp4' -f $i
  Save-Bytes (Join-Path (Join-Path $msg 'video') $name) $b $i
}
for ($i = 0; $i -lt 2; $i++) {
  $b = New-Object byte[] (12 * 1024 * 1024)
  $rng.GetBytes($b)
  $name = 'a{0}.bin' -f $i
  Save-Bytes (Join-Path (Join-Path $msg 'attach') $name) $b $i
}
$rng.Dispose()
$files = Get-ChildItem $account -Recurse -File
$total = ($files | Measure-Object Length -Sum).Sum
Write-Output "Root=$Root Files=$($files.Count) Bytes=$total MB=$([math]::Round($total / 1MB, 2))"
