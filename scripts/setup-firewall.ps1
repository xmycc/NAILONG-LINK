#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'

Write-Host "正在为 NAILONG LINK 添加 Windows 防火墙放行规则（专用/公用/域网络全放行，兼容 Clash TUN）..." -ForegroundColor Cyan

$rules = @(
    @{ Name = 'NAILONG LINK Control (TCP 24800)'; Protocol = 'TCP'; LocalPort = 24800 },
    @{ Name = 'NAILONG LINK Media (UDP 24801)';   Protocol = 'UDP'; LocalPort = 24801 }
)

foreach ($r in $rules) {
    Get-NetFirewallRule -DisplayName $r.Name -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
    New-NetFirewallRule `
        -DisplayName $r.Name `
        -Direction Inbound `
        -Action Allow `
        -Protocol $r.Protocol `
        -LocalPort $r.LocalPort `
        -Profile Any | Out-Null
    Write-Host "  [OK] $($r.Name)" -ForegroundColor Green
}

Write-Host "防火墙配置完成！按任意键关闭..." -ForegroundColor Green
$null = $Host.UI.RawUI.ReadKey('NoEcho,IncludeKeyDown')
