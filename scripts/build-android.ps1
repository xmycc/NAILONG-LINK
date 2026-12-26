param([switch]$Offline)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$env:JAVA_HOME = Join-Path $root '.toolchain\jdk-17'
$env:ANDROID_HOME = Join-Path $root '.toolchain\android-sdk'
$env:ANDROID_SDK_ROOT = Join-Path $root '.toolchain\android-sdk'
$env:GRADLE_USER_HOME = Join-Path $root '.toolchain\gradle-home'
$gradle = Join-Path $root '.toolchain\gradle-8.7\bin\gradle.bat'

Push-Location (Join-Path $root 'android')
try {
    $argsList = @('testDebugUnitTest', 'assembleRelease', '--no-daemon')
    if ($Offline) { $argsList += '--offline' }
    & $gradle @argsList
    if ($LASTEXITCODE -ne 0) { throw "Gradle build failed ($LASTEXITCODE)" }
} finally {
    Pop-Location
}

$apkSrc = Join-Path $root 'android\app\build\outputs\apk\release\app-release.apk'
$apkDst = Join-Path $root 'dist\android\NAILONG-LINK.apk'
Copy-Item -Force $apkSrc $apkDst
Write-Output "Copied signed APK to $apkDst"
