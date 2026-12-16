param(
  [string]$OutputDir = (Join-Path $PSScriptRoot "..\..\captures\pc"),
  [ValidateSet("current", "batch")]
  [string]$Mode = "current",
  [int]$RowHeight = 72,
  [int]$FirstRowY = 135,
  [int]$RowCount = 6,
  [int]$ClickX = 140,
  [int]$WaitMs = 900,
  [switch]$DryRun
)
# 采集本机 PC 微信窗口截图（真实像素，用于仿原生渲染的对照素材）。
# 前置：Weixin.exe 已登录并运行。
# 注意：会恢复并前置微信窗口、抢焦点；batch 模式会点击会话列表（可能将对应会话标记为已读）。
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public class WxCaptureNative {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
  public struct RECT { public int L, T, R, B; }
  public static IntPtr Find() {
    IntPtr best = IntPtr.Zero; int bestArea = 0;
    EnumWindows((h, l) => {
      var t = new StringBuilder(256); GetWindowText(h, t, 256);
      var c = new StringBuilder(256); GetClassName(h, c, 256);
      if (c.ToString().Contains("TrayIcon")) return true;
      if (t.ToString() == "微信" || c.ToString().Contains("Qt51514QWindowIcon")) {
        RECT r; GetWindowRect(h, out r);
        int a = Math.Abs((r.R - r.L) * (r.B - r.T));
        if (a > bestArea) { bestArea = a; best = h; }
      }
      return true;
    }, IntPtr.Zero);
    return best;
  }
}
"@
$outputRoot = [System.IO.Path]::GetFullPath($OutputDir)
New-Item -ItemType Directory -Force -Path $outputRoot | Out-Null

$h = [WxCaptureNative]::Find()
if ($h -eq [IntPtr]::Zero) { Write-Error "未找到微信窗口（Weixin.exe 是否已登录运行？）"; exit 1 }
[WxCaptureNative]::ShowWindow($h, 9) | Out-Null
[WxCaptureNative]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 500

$r = New-Object WxCaptureNative+RECT
[WxCaptureNative]::GetWindowRect($h, [ref]$r) | Out-Null
$w = $r.R - $r.L; $hh = $r.B - $r.T
if ($w -le 0 -or $hh -le 0) { Write-Error "微信窗口尺寸异常：$w x $hh"; exit 1 }
Write-Output "微信窗口: $($r.L),$($r.T) ${w}x${hh}"

function Save-WindowShot([string]$path) {
  $bmp = New-Object System.Drawing.Bitmap($w, $hh)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $hdc = $g.GetHdc()
  $ok = [WxCaptureNative]::PrintWindow($h, $hdc, 2)
  $g.ReleaseHdc($hdc); $g.Dispose()
  $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
  $bmp.Dispose()
  return $ok
}

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
if ($Mode -eq "current") {
  $file = Join-Path $outputRoot "pc-current-$stamp.png"
  $ok = Save-WindowShot $file
  Write-Output "已保存 $file (PrintWindow=$ok)"
  exit 0
}

# batch：顺序点击会话列表的可见行，每行截一张；坐标以当前窗口为基准（不同布局可调参数）。
$plan = @()
for ($i = 0; $i -lt $RowCount; $i++) {
  $x = $r.L + $ClickX
  $y = $r.T + $FirstRowY + $i * $RowHeight
  $plan += [pscustomobject]@{ X = $x; Y = $y }
}
if ($DryRun) {
  $plan | ForEach-Object { Write-Output "DRYRUN click $($_.X),$($_.Y)" }
  exit 0
}
$index = 0
foreach ($p in $plan) {
  [WxCaptureNative]::SetCursorPos($p.X, $p.Y) | Out-Null
  [WxCaptureNative]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
  [WxCaptureNative]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds $WaitMs
  $file = Join-Path $outputRoot ("pc-batch-{0:00}-{1}.png" -f $index, $stamp)
  $ok = Save-WindowShot $file
  Write-Output "已保存 $file (PrintWindow=$ok) click=$($p.X),$($p.Y)"
  $index++
}
