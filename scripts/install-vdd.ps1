#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

Write-Host "=== NAILONG LINK: Parsec VDD 虚拟显示器驱动安装与 16:10 分辨率注册 ===" -ForegroundColor Cyan

# 1. 注册 MatePad Pro MRR-W29 专用 16:10 分辨率档位 (HKLM\SOFTWARE\Parsec\vdd)
$baseKey = 'HKLM:\SOFTWARE\Parsec\vdd'
if (!(Test-Path $baseKey)) { New-Item -Path $baseKey -Force | Out-Null }

$modes = @(
    @{ Slot = '0'; W = 2560; H = 1600; Hz = 60 },
    @{ Slot = '1'; W = 1920; H = 1200; Hz = 60 },
    @{ Slot = '2'; W = 1600; H = 1000; Hz = 60 },
    @{ Slot = '3'; W = 1280; H = 800;  Hz = 60 }
)
foreach ($m in $modes) {
    $k = Join-Path $baseKey $m.Slot
    if (!(Test-Path $k)) { New-Item -Path $k -Force | Out-Null }
    Set-ItemProperty -Path $k -Name 'width'  -Value $m.W  -Type DWord
    Set-ItemProperty -Path $k -Name 'height' -Value $m.H  -Type DWord
    Set-ItemProperty -Path $k -Name 'hz'     -Value $m.Hz -Type DWord
    Write-Host "  [OK] 注册分辨率槽位 $($m.Slot): $($m.W)x$($m.H)@$($m.Hz)Hz" -ForegroundColor Green
}

# 2. 检查是否已安装 Parsec Virtual Display Adapter
$existing = Get-PnpDevice -FriendlyName '*Parsec Virtual Display*' -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "检测到已安装 Parsec Virtual Display Adapter，状态: $($existing.Status)" -ForegroundColor Green
    Write-Host "分辨率已更新完成！若驱动已在运行，下次连接平板即可生效。" -ForegroundColor Green
    Start-Sleep -Seconds 3
    exit 0
}

# 3. 下载官方已签名 Parsec VDD 安装包并静默启动
$tmpDir = Join-Path $env:TEMP 'nailong-parsec-vdd'
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
$installer = Join-Path $tmpDir 'parsec-vdd-setup.exe'
$urls = @(
    'https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe',
    'https://github.com/nomi-san/parsec-vdd/releases/download/v0.45.1/ParsecVDisplay-v0.45-setup.exe'
)

$downloaded = $false
foreach ($u in $urls) {
    try {
        Write-Host "正在下载驱动: $u" -ForegroundColor Yellow
        & curl.exe -fL --retry 2 --connect-timeout 20 -o $installer $u
        if ($LASTEXITCODE -eq 0 -and (Test-Path $installer) -and (Get-Item $installer).Length -gt 100000) {
            $downloaded = $true
            break
        }
    } catch {}
}

if ($downloaded) {
    Write-Host "正在运行已签名驱动安装程序，请按提示完成安装..." -ForegroundColor Cyan
    Start-Process -FilePath $installer -Wait
    Write-Host "安装流程结束，请回到 NAILONG LINK 点击“刷新状态”确认。" -ForegroundColor Green
} else {
    Write-Host "自动下载失败，请手动访问 https://github.com/nomi-san/parsec-vdd/releases 安装 Parsec VDD 驱动。" -ForegroundColor Yellow
}

Write-Host "按任意键关闭..."
$null = $Host.UI.RawUI.ReadKey('NoEcho,IncludeKeyDown')
