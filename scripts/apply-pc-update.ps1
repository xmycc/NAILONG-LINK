$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'dist\pc_updated'
$dst = Join-Path $root 'dist\pc'

if (!(Test-Path (Join-Path $src 'NailongLink.Host.exe'))) {
    throw "未找到新版构建目录: $src"
}

Write-Host "正在关闭旧版 NAILONG LINK..." -ForegroundColor Cyan
Get-Process -Name 'NailongLink.Host' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

Write-Host "正在覆盖更新 dist\pc\..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $dst | Out-Null
Copy-Item -Force -Recurse (Join-Path $src '*') $dst

Write-Host "正在启动新版 NAILONG LINK (v1.0.1)..." -ForegroundColor Green
Start-Process (Join-Path $dst 'NailongLink.Host.exe')
