$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'pc\NailongCore'
$build = Join-Path $src 'build'
$vs = 'C:\Program Files\Microsoft Visual Studio\18\Community'
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
$cmake = Join-Path $vs 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
$ninja = Join-Path $vs 'Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe'

if (Test-Path $build) { Remove-Item -Recurse -Force $build }
$cmd = "`"$vcvars`" && `"$cmake`" -S `"$src`" -B `"$build`" -G Ninja -DCMAKE_MAKE_PROGRAM=`"$ninja`" -DCMAKE_BUILD_TYPE=Release -DCMAKE_POLICY_DEFAULT_CMP0141=NEW -DCMAKE_MSVC_DEBUG_INFORMATION_FORMAT=Embedded -DCMAKE_CXX_FLAGS_DEBUG=`"/Od /RTC1`" && `"$cmake`" --build `"$build`" --config Release"
cmd.exe /c $cmd
if ($LASTEXITCODE -ne 0) { throw "CMake/Ninja build failed ($LASTEXITCODE)" }

Copy-Item -Force (Join-Path $build 'NailongCore.dll') (Join-Path $root 'dist\pc\NailongCore.dll')
Write-Output "Built and copied NailongCore.dll to dist\pc\"
