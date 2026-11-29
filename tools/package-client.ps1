<#
生成客户端部署包（C1 打包内置）：
  1. 写入 deploy.config（server / token）
  2. Release 编译 WcsSyncHost.exe（配置作为嵌入资源编入）
  3. 打包 dist/client.zip（exe + sqlcipher.dll）
用法：
  powershell -ExecutionPolicy Bypass -File tools/package-client.ps1 -Server https://sync.example.com -Token <bearer>
#>
param(
  [Parameter(Mandatory = $true)][string]$Server,
  [Parameter(Mandatory = $true)][string]$Token
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$msbuild = 'D:\Microsoft Visual Studio\18\Enterprise\MSBuild\Current\Bin\MSBuild.exe'
if (-not (Test-Path $msbuild)) {
  $vswhere = 'C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe'
  $msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
}

$config = Join-Path $root 'deploy.config'
"server=$Server`ntoken=$Token" | Set-Content -Path $config -Encoding UTF8
try {
  & $msbuild (Join-Path $root 'WeChatSync.csproj') /p:Configuration=Release /v:m /nologo
  if ($LASTEXITCODE -ne 0) { throw "build failed: $LASTEXITCODE" }

  $dist = Join-Path $root 'dist'
  New-Item -ItemType Directory -Force -Path $dist | Out-Null
  $release = Join-Path $root 'bin\Release'
  Compress-Archive -Path (Join-Path $release 'WcsSyncHost.exe'), (Join-Path $release 'sqlcipher.dll') `
    -DestinationPath (Join-Path $dist 'client.zip') -Force
  Write-Host "client.zip -> $dist\client.zip"
} finally {
  Remove-Item $config -Force -ErrorAction SilentlyContinue
}
