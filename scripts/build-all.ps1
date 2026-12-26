$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

Write-Host "=== [1/4] Building NailongCore.dll (C++20 / DXGI / NVENC) ===" -ForegroundColor Cyan
& (Join-Path $PSScriptRoot 'build-core.ps1')

Write-Host "=== [2/4] Testing NailongLink.Host (xUnit) ===" -ForegroundColor Cyan
dotnet test (Join-Path $root 'pc\NailongLink.Tests\NailongLink.Tests.csproj') -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw "PC unit tests failed ($LASTEXITCODE)" }

Write-Host "=== [3/4] Publishing NailongLink.Host -> dist\pc ===" -ForegroundColor Cyan
dotnet publish (Join-Path $root 'pc\NailongLink.Host\NailongLink.Host.csproj') -c Release -r win-x64 --no-restore -o (Join-Path $root 'dist\pc')
if ($LASTEXITCODE -ne 0) { throw "PC publish failed ($LASTEXITCODE)" }
Copy-Item -Force (Join-Path $root 'pc\NailongCore\build\NailongCore.dll') (Join-Path $root 'dist\pc\NailongCore.dll')
New-Item -ItemType Directory -Force -Path (Join-Path $root 'dist\pc\scripts') | Out-Null
Copy-Item -Force (Join-Path $PSScriptRoot 'setup-firewall.ps1'), (Join-Path $PSScriptRoot 'install-vdd.ps1') (Join-Path $root 'dist\pc\scripts\')

Write-Host "=== [4/4] Building & Testing NAILONG-LINK.apk ===" -ForegroundColor Cyan
& (Join-Path $PSScriptRoot 'build-android.ps1')

Write-Host "=== ALL DONE ===" -ForegroundColor Green
Write-Host "PC Host:     $root\dist\pc\NailongLink.Host.exe"
Write-Host "Android APK: $root\dist\android\NAILONG-LINK.apk"
