$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$root = Split-Path -Parent $PSScriptRoot
$tc = Join-Path $root '.toolchain'
$dl = Join-Path $tc 'downloads'
New-Item -ItemType Directory -Force -Path $dl | Out-Null

function Download-File {
    param([string[]]$Urls, [string]$Dest)
    if ((Test-Path $Dest) -and (Get-Item $Dest).Length -gt 0) {
        Write-Output "Already exists: $Dest"
        return
    }
    foreach ($u in $Urls) {
        try {
            Write-Output "Downloading $u -> $Dest"
            & curl.exe -fL --retry 3 --connect-timeout 20 -o $Dest $u
            if ($LASTEXITCODE -eq 0 -and (Test-Path $Dest) -and (Get-Item $Dest).Length -gt 0) {
                Write-Output "OK: $Dest ($((Get-Item $Dest).Length) bytes)"
                return
            }
        } catch {
            Write-Output "Failed URL: $u ($($_.Exception.Message))"
        }
    }
    throw "All URLs failed for $Dest"
}

# 1. nvEncodeAPI.h
$nvDir = Join-Path $tc 'nv-codec-headers'
New-Item -ItemType Directory -Force -Path $nvDir | Out-Null
Download-File -Urls @(
    'https://raw.githubusercontent.com/FFmpeg/nv-codec-headers/n12.2.72.0/include/ffnvcodec/nvEncodeAPI.h',
    'https://cdn.jsdelivr.net/gh/FFmpeg/nv-codec-headers@n12.2.72.0/include/ffnvcodec/nvEncodeAPI.h'
) -Dest (Join-Path $nvDir 'nvEncodeAPI.h')

# 2. parsec-vdd.h
$vddDir = Join-Path $tc 'parsec-vdd'
New-Item -ItemType Directory -Force -Path $vddDir | Out-Null
Download-File -Urls @(
    'https://raw.githubusercontent.com/nomi-san/parsec-vdd/master/core/parsec-vdd.h',
    'https://cdn.jsdelivr.net/gh/nomi-san/parsec-vdd@master/core/parsec-vdd.h'
) -Dest (Join-Path $vddDir 'parsec-vdd.h')

# 3. Portable OpenJDK 17
$jdkDir = Join-Path $tc 'jdk-17'
if (!(Test-Path (Join-Path $jdkDir 'bin\javac.exe'))) {
    $jdkZip = Join-Path $dl 'openjdk17-win-x64.zip'
    Download-File -Urls @(
        'https://api.adoptium.net/v3/binary/latest/17/ga/windows/x64/jdk/hotspot/normal/eclipse?project=jdk',
        'https://mirrors.tuna.tsinghua.edu.cn/Adoptium/17/jdk/x64/windows/OpenJDK17U-jdk_x64_windows_hotspot_17.0.14_7.zip'
    ) -Dest $jdkZip
    $tmpJdk = Join-Path $tc 'jdk-tmp'
    if (Test-Path $tmpJdk) { Remove-Item -Recurse -Force $tmpJdk }
    Expand-Archive -Path $jdkZip -DestinationPath $tmpJdk -Force
    $inner = Get-ChildItem $tmpJdk -Directory | Select-Object -First 1
    if (Test-Path $jdkDir) { Remove-Item -Recurse -Force $jdkDir }
    Move-Item -Path $inner.FullName -Destination $jdkDir
    Remove-Item -Recurse -Force $tmpJdk
    Write-Output "JDK 17 ready at $jdkDir"
}

# 4. Android cmdline-tools
$sdkDir = Join-Path $tc 'android-sdk'
$cmdlineLatest = Join-Path $sdkDir 'cmdline-tools\latest'
if (!(Test-Path (Join-Path $cmdlineLatest 'bin\sdkmanager.bat'))) {
    $ctZip = Join-Path $dl 'commandlinetools-win.zip'
    Download-File -Urls @(
        'https://dl.google.com/android/repository/commandlinetools-win-11076708_latest.zip',
        'https://dl.google.com/android/repository/commandlinetools-win-9477386_latest.zip'
    ) -Dest $ctZip
    $tmpCt = Join-Path $tc 'ct-tmp'
    if (Test-Path $tmpCt) { Remove-Item -Recurse -Force $tmpCt }
    Expand-Archive -Path $ctZip -DestinationPath $tmpCt -Force
    New-Item -ItemType Directory -Force -Path (Join-Path $sdkDir 'cmdline-tools') | Out-Null
    if (Test-Path $cmdlineLatest) { Remove-Item -Recurse -Force $cmdlineLatest }
    Move-Item -Path (Join-Path $tmpCt 'cmdline-tools') -Destination $cmdlineLatest
    Remove-Item -Recurse -Force $tmpCt
    Write-Output "Android cmdline-tools ready at $cmdlineLatest"
}

# 5. Portable Gradle 8.7
$gradleDir = Join-Path $tc 'gradle-8.7'
if (!(Test-Path (Join-Path $gradleDir 'bin\gradle.bat'))) {
    $gZip = Join-Path $dl 'gradle-8.7-bin.zip'
    Download-File -Urls @(
        'https://services.gradle.org/distributions/gradle-8.7-bin.zip',
        'https://mirrors.cloud.tencent.com/gradle/gradle-8.7-bin.zip'
    ) -Dest $gZip
    $tmpG = Join-Path $tc 'gradle-tmp'
    if (Test-Path $tmpG) { Remove-Item -Recurse -Force $tmpG }
    Expand-Archive -Path $gZip -DestinationPath $tmpG -Force
    $innerG = Get-ChildItem $tmpG -Directory | Select-Object -First 1
    if (Test-Path $gradleDir) { Remove-Item -Recurse -Force $gradleDir }
    Move-Item -Path $innerG.FullName -Destination $gradleDir
    Remove-Item -Recurse -Force $tmpG
    Write-Output "Gradle 8.7 ready at $gradleDir"
}

# 6. Install Android SDK components
$env:JAVA_HOME = $jdkDir
$env:ANDROID_HOME = $sdkDir
$env:ANDROID_SDK_ROOT = $sdkDir
$sdkMgr = Join-Path $cmdlineLatest 'bin\sdkmanager.bat'
Write-Output "Accepting Android SDK licenses and installing packages..."
$yesInput = ("y`n" * 30)
$yesInput | & $sdkMgr "--sdk_root=$sdkDir" --licenses | Out-Null
& $sdkMgr "--sdk_root=$sdkDir" 'platform-tools' 'platforms;android-34' 'build-tools;34.0.0'
if ($LASTEXITCODE -ne 0) { throw "sdkmanager failed with exit code $LASTEXITCODE" }

Write-Output "ALL TOOLCHAIN READY"
