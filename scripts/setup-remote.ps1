$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = Split-Path -Parent $PSScriptRoot
$etDir = Join-Path $root 'dist\easytier'
$androidDir = Join-Path $root 'dist\android'
$tmpDir = Join-Path $root '.toolchain\downloads\easytier'
New-Item -ItemType Directory -Force -Path $etDir, $androidDir, $tmpDir | Out-Null

Write-Host "=== [1/5] 查询 EasyTier 最新正式版 ===" -ForegroundColor Cyan
$headers = @{ 'User-Agent' = 'NAILONG-LINK-Setup' }
$release = Invoke-RestMethod -Uri 'https://api.github.com/repos/EasyTier/EasyTier/releases/latest' -Headers $headers -TimeoutSec 30
Write-Host "最新版本: $($release.tag_name)" -ForegroundColor Green

$winAsset = $release.assets | Where-Object { $_.name -match 'windows-x86_64.*\.zip$' -and $_.name -notmatch 'gui' } | Select-Object -First 1
if (-not $winAsset) { $winAsset = $release.assets | Where-Object { $_.name -match 'windows-x86_64.*\.zip$' } | Select-Object -First 1 }
$apkAsset = $release.assets | Where-Object { $_.name -match 'arm64.*\.apk$' } | Select-Object -First 1
if (-not $apkAsset) { $apkAsset = $release.assets | Where-Object { $_.name -match '\.apk$' } | Select-Object -First 1 }

if (-not $winAsset) { throw "未在 $($release.tag_name) 中找到 Windows x86_64 zip 包" }
Write-Host "Windows 包: $($winAsset.name) ($([math]::Round($winAsset.size/1MB,2)) MB)"
if ($apkAsset) { Write-Host "Android APK: $($apkAsset.name) ($([math]::Round($apkAsset.size/1MB,2)) MB)" }

Write-Host "=== [2/5] 下载并解压 EasyTier ===" -ForegroundColor Cyan
$winZip = Join-Path $tmpDir $winAsset.name
if (!(Test-Path $winZip) -or (Get-Item $winZip).Length -ne $winAsset.size) {
    & curl.exe -fL --retry 3 --connect-timeout 25 -o $winZip $winAsset.browser_download_url
    if ($LASTEXITCODE -ne 0) { throw "下载 Windows EasyTier 失败 ($LASTEXITCODE)" }
}

$extractTmp = Join-Path $tmpDir 'extract'
if (Test-Path $extractTmp) { Remove-Item -Recurse -Force $extractTmp }
[System.IO.Compression.ZipFile]::ExtractToDirectory($winZip, $extractTmp)
$coreExe = Get-ChildItem -Recurse $extractTmp -Filter 'easytier-core.exe' | Select-Object -First 1
if (-not $coreExe) { throw "压缩包中未找到 easytier-core.exe" }
Copy-Item -Force (Join-Path $coreExe.DirectoryName '*') $etDir
Remove-Item -Recurse -Force $extractTmp

$apkOut = Join-Path $androidDir 'EasyTier-arm64.apk'
if ($apkAsset) {
    if (!(Test-Path $apkOut) -or (Get-Item $apkOut).Length -ne $apkAsset.size) {
        & curl.exe -fL --retry 3 --connect-timeout 25 -o $apkOut $apkAsset.browser_download_url
        if ($LASTEXITCODE -ne 0) { Write-Warning "下载 Android EasyTier APK 失败 ($LASTEXITCODE)，可稍后从 $($apkAsset.browser_download_url) 手动下载。" }
    }
}

Write-Host "=== [3/5] 生成/更新本机私有组网配置 ===" -ForegroundColor Cyan
$dataDir = Join-Path $env:LOCALAPPDATA 'NailongLink'
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
$settingsPath = Join-Path $dataDir 'settings.json'

$settings = @{}
if (Test-Path $settingsPath) {
    try {
        $rawObj = Get-Content $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($prop in $rawObj.PSObject.Properties) { $settings[$prop.Name] = $prop.Value }
    } catch {
        Write-Warning "读取现有 settings.json 失败，将写入新配置。"
    }
}

function New-RandomToken {
    param([int]$Length, [string]$Alphabet)
    $bytes = New-Object byte[] $Length
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $sb = New-Object System.Text.StringBuilder
    foreach ($b in $bytes) { [void]$sb.Append($Alphabet[$b % $Alphabet.Length]) }
    return $sb.ToString()
}

if ([string]::IsNullOrWhiteSpace($settings['EasyTierNetworkName'])) {
    $settings['EasyTierNetworkName'] = 'nailong-' + (New-RandomToken -Length 8 -Alphabet 'abcdef0123456789')
}
if ([string]::IsNullOrWhiteSpace($settings['EasyTierNetworkSecret'])) {
    $settings['EasyTierNetworkSecret'] = New-RandomToken -Length 24 -Alphabet 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789'
}
$settings['EasyTierExePath'] = Join-Path $etDir 'easytier-core.exe'
$settings['EasyTierPeer'] = 'tcp://et1.fuis.top:11010,tcp://easytier.weiai.org.cn:11010,tcp://183.230.36.171:11010'
$settings['EasyTierAutoStart'] = $true
$settings['EasyTierNoTun'] = $true

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$jsonOut = $settings | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText($settingsPath, $jsonOut, $utf8NoBom)

$netName = $settings['EasyTierNetworkName']
$netSecret = $settings['EasyTierNetworkSecret']
$peerSpec = $settings['EasyTierPeer']
$peerList = $peerSpec -split '[,;\s]+' | Where-Object { $_ }
$peerArgLines = ($peerList | ForEach-Object { "'-p','$_'" }) -join ','
$peerBulletLines = ($peerList | ForEach-Object { "     * $_" }) -join "`r`n"

# 一键启动脚本（免管理员无 TUN 模式，兼容 365VPN / Clash，零 UAC 弹窗）
$startScript = @"
`$ErrorActionPreference = 'Stop'
`$dir = Split-Path -Parent `$MyInvocation.MyCommand.Path
`$core = Join-Path `$dir 'easytier-core.exe'
`$cli  = Join-Path `$dir 'easytier-cli.exe'

Write-Host "正在启动 NAILONG LINK 专属 EasyTier 远程组网（免管理员无 TUN 模式）..." -ForegroundColor Cyan
Write-Host "本机虚拟 IP: 10.144.144.1 | 网络名: $netName | 引导节点: $peerSpec" -ForegroundColor Green

Get-Process -Name 'easytier-core' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300

`$etArgs = @(
    '--ipv4','10.144.144.1',
    '--network-name','$netName',
    '--network-secret','$netSecret',
    '--latency-first','true',
    '--bind-device','false',
    '--no-tun','true',
    '--use-smoltcp','true',
    '-l','tcp://0.0.0.0:11010',
    '-l','udp://0.0.0.0:11010',
    $peerArgLines
)
Start-Process -FilePath `$core -ArgumentList `$etArgs -WorkingDirectory `$dir -WindowStyle Hidden
Start-Sleep -Seconds 3

if (Test-Path `$cli) {
    Write-Host "`n=== EasyTier 节点状态 ===" -ForegroundColor Cyan
    & `$cli node
    Write-Host "`n=== EasyTier 已连接对等节点 ===" -ForegroundColor Cyan
    & `$cli peer
}
Write-Host "`n已启动！保持后台运行即可，按任意键关闭此窗口（不会停止服务）..." -ForegroundColor Green
`$null = `$Host.UI.RawUI.ReadKey('NoEcho,IncludeKeyDown')
"@
[System.IO.File]::WriteAllText((Join-Path $etDir 'start-remote.ps1'), $startScript, [System.Text.Encoding]::UTF8)

# 平板配对参数说明
$note = @"
=== NAILONG LINK 远程组网参数（MatePad Pro 专用，请勿公开分享）===

【电脑端状态】已全部自动配好，无需手动修改 365VPN！
- 电脑正在运行 NAILONG LINK v1.0.2，启动时会自动在后台拉起 EasyTier（免管理员无 TUN 模式，零 UAC 弹窗）。
- 电脑的 365VPN 当前为规则模式（mode=rule），国内中继节点会自动直连，无需任何 VPN 配置改动。
- 电脑虚拟 IP 固定为：10.144.144.1

【平板端 2 分钟操作步骤】
1. 安装 APK：
   将以下两个安装包传到 HUAWEI MatePad Pro MRR-W29 并安装（并存）：
   - dist\android\NAILONG-LINK.apk
   - dist\android\EasyTier-arm64.apk

2. 打开平板上的 EasyTier，新建网络并填入：
   - 网络名称 (network-name)：$netName
   - 网络密钥 (network-secret)：$netSecret
   - 节点/服务器 (peer，可填一个或多个，推荐按顺序填)：
$peerBulletLines
   - IPv4：启用 DHCP，或手动填写 10.144.144.2/24
   - 建议开启「延迟优先 (latency-first)」

3. 连接使用：
   - 先打开平板 EasyTier 开关（看到列表里出现 10.144.144.1 即代表连通！）；
   - 再打开平板上的 NAILONG LINK，扫描电脑屏幕二维码（或直接点已配对电脑档案 / 手动填 10.144.144.1）即可异地直连！
   - 远程连接会自动启用 ABR 动态码率 + XOR FEC 抗丢包 + 1180B MTU。
"@
[System.IO.File]::WriteAllText((Join-Path $etDir '平板远程配对参数.txt'), $note, [System.Text.Encoding]::UTF8)

Write-Host "=== [4/5] 验证 EasyTier 版本与多节点连通性 ===" -ForegroundColor Cyan
$verOut = & (Join-Path $etDir 'easytier-core.exe') --version 2>&1
Write-Host "easytier-core --version => $verOut" -ForegroundColor Green

foreach ($p in $peerList) {
    $tcpOk = $false
    $ms = -1
    if ($p -match '^[a-zA-Z0-9]+://([^:/]+):(\d+)') {
        $pHost = $Matches[1]
        $pPort = [int]$Matches[2]
        try {
            $sw = [Diagnostics.Stopwatch]::StartNew()
            $client = New-Object System.Net.Sockets.TcpClient
            $iar = $client.BeginConnect($pHost, $pPort, $null, $null)
            if ($iar.AsyncWaitHandle.WaitOne(4000, $false) -and $client.Connected) {
                $tcpOk = $true
                $ms = $sw.ElapsedMilliseconds
            }
            $client.Close()
        } catch {}
        Write-Host "引导节点 $p => $(if ($tcpOk) { "TCP 可达 (${ms}ms)" } else { '不可达' })" -ForegroundColor $(if ($tcpOk) { 'Green' } else { 'Yellow' })
    }
}

$pubV6 = Get-NetIPAddress -AddressFamily IPv6 -ErrorAction SilentlyContinue |
    Where-Object { $_.IPAddress -match '^[23]' -and $_.SuffixOrigin -ne 'Random' -and $_.PrefixOrigin -ne 'WellKnown' } |
    Select-Object -ExpandProperty IPAddress -First 3
if ($pubV6) {
    Write-Host "检测到本机公网 IPv6 => $($pubV6 -join ', ')" -ForegroundColor Green
} else {
    Write-Host "未检测到本机公网 IPv6（将完全依赖 EasyTier P2P 组网）" -ForegroundColor Yellow
}

Write-Host "=== [5/5] 远程配置就绪 ===" -ForegroundColor Green
Write-Host "settings.json: $settingsPath"
Write-Host "Windows EasyTier: $(Join-Path $etDir 'easytier-core.exe')"
if (Test-Path $apkOut) { Write-Host "Android EasyTier APK: $apkOut ($([math]::Round((Get-Item $apkOut).Length/1MB,2)) MB)" }
Write-Host "网络名: $netName"
Write-Host "参数文件: $(Join-Path $etDir '平板远程配对参数.txt')"
