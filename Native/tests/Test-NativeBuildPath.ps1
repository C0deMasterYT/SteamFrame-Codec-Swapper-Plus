# Windows regression test for Native/build.ps1. Needs the normal Visual Studio
# build tools, CMake and Ninja. No package, Steam installation or headset needed.
$ErrorActionPreference = 'Stop'
$base = Join-Path ([IO.Path]::GetTempPath()) ('cs-check-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
New-Item -ItemType Directory -Path $base | Out-Null
try {
    $source = Join-Path $base ('extracted ZIP ' + ('x' * [Math]::Max(1, 157 - $base.Length)))
    New-Item -ItemType Directory -Path $source | Out-Null
    $wrapper = Join-Path $source 'build.ps1'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\build.ps1') -Destination $wrapper
    $output = Join-Path $source 'build'
    $log = Join-Path $output 'configure.log'
    $project = Join-Path $source 'CMakeLists.txt'
    @'
cmake_minimum_required(VERSION 3.20)
project(WrapperCheck NONE)
message(FATAL_ERROR "intentional-configure-failure")
'@ | Set-Content -LiteralPath $project -Encoding ASCII
    $failure = ''
    try { & $wrapper -SkipTests } catch { $failure = $_.Exception.Message }
    if ($failure -notmatch 'intentional-configure-failure' -or !(Test-Path -LiteralPath $log)) {
        throw "The wrapper did not retain the CMake failure. $failure"
    }

    @'
cmake_minimum_required(VERSION 3.20)
project(WrapperCheck LANGUAGES C CXX)
string(LENGTH "${CMAKE_BINARY_DIR}" path_length)
if(path_length GREATER 120)
  message(FATAL_ERROR "Expected a short binary directory")
endif()
message(WARNING "intentional-nonfatal-warning")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/probe.c" "__declspec(dllexport) int test(void) {return 1;}")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/bench.cpp" "int main() {return 0;}")
add_library(SteamFrameEncoderProbe SHARED "${CMAKE_CURRENT_BINARY_DIR}/probe.c")
add_executable(SteamFrameBenchmark "${CMAKE_CURRENT_BINARY_DIR}/bench.cpp")
enable_testing()
add_test(NAME run_check COMMAND SteamFrameBenchmark)
'@ | Set-Content -LiteralPath $project -Encoding ASCII
    & $wrapper
    foreach ($file in 'SteamFrameEncoderProbe.dll', 'SteamFrameBenchmark.exe', 'build.log', 'tests.log') {
        if (!(Test-Path -LiteralPath (Join-Path $output $file) -PathType Leaf)) { throw "Missing $file" }
    }
    if (!(Select-String -LiteralPath $log -SimpleMatch 'intentional-nonfatal-warning' -Quiet)) { throw 'Warning missing from log.' }
    if (Test-Path -LiteralPath (Join-Path $output 'CMakeCache.txt')) { throw 'CMake cache leaked into the output directory.' }
    Write-Host 'Native long-path and diagnostic checks passed.'
} finally {
    Remove-Item -LiteralPath $base -Recurse -Force
}
