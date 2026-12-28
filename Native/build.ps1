param([string]$VisualStudioRoot, [string]$WindowsSdkRoot, [switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$nativeRoot = $PSScriptRoot
if (-not $VisualStudioRoot) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere)) { throw 'Install Visual Studio Build Tools with Desktop development with C++, or pass -VisualStudioRoot.' }
    $VisualStudioRoot = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
}
if (-not $VisualStudioRoot) { throw 'No Visual Studio C++ toolchain found.' }
$toolset = Get-ChildItem -LiteralPath (Join-Path $VisualStudioRoot 'VC\Tools\MSVC') -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $toolset) { throw 'No MSVC toolset found.' }
if (-not $WindowsSdkRoot) { $WindowsSdkRoot = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots').KitsRoot10 }
$sdk = Get-ChildItem -LiteralPath (Join-Path $WindowsSdkRoot 'Include') -Directory |
    Where-Object { (Test-Path -LiteralPath (Join-Path $_.FullName 'um\Windows.h')) -and (Test-Path -LiteralPath (Join-Path $_.FullName 'ucrt\stdio.h')) } |
    Sort-Object { $_.Name -like '10.0.26100*' }, { [version]$_.Name } -Descending | Select-Object -First 1 # SDK 26100 first: the newest preview SDK breaks the NVENC policy tests
if (-not $sdk) { throw 'No complete Windows SDK found.' }
$compilerDirectory = Join-Path $toolset.FullName 'bin\Hostx64\x64'
$compiler = Join-Path $compilerDirectory 'cl.exe'
$cmakeCommand = Get-Command cmake -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$ninjaCommand = Get-Command ninja -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$cmake = if ($cmakeCommand) { $cmakeCommand.Source } else { Join-Path $VisualStudioRoot 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe' }
$ninja = if ($ninjaCommand) { $ninjaCommand.Source } else { Join-Path $VisualStudioRoot 'Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe' }
foreach ($executable in @($compiler, $cmake, $ninja)) { if (-not (Test-Path -LiteralPath $executable)) { throw "Required build tool missing: $executable" } }
# PowerShell 5.1 can turn redirected native stderr (even warnings) into
# terminating errors under Stop. Keep both streams and use the process exit code.
function Invoke-CodecNativeStep {
    param([string]$Stage, [string]$Tool, [string[]]$ToolArgs)
    $log = Join-Path $outputDirectory "$Stage.log"
    $ErrorActionPreference = 'Continue'
    $PSNativeCommandUseErrorActionPreference = $false
    if (!(Test-Path -LiteralPath $Tool -PathType Leaf)) { throw "Required tool missing: $Tool" }
    $global:LASTEXITCODE = -1
    & $Tool @ToolArgs 2>&1 | ForEach-Object { $_.ToString() } |
        Tee-Object -LiteralPath $log -ErrorAction Stop | Out-Host
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        $detail = Get-Content -LiteralPath $log -Tail 30 -ErrorAction SilentlyContinue
        throw "Native $Stage failed (exit $code). Full output in $log`n$($detail -join [Environment]::NewLine)"
    }
}

$outputDirectory = Join-Path $nativeRoot 'build'
[IO.Directory]::CreateDirectory($outputDirectory) | Out-Null
$buildDirectory = $outputDirectory
$temporaryBuild = $null
# Leave room for CMakeFiles/CMakeScratch/TryCompile-*/CMakeFiles/.../*.obj
# and Ninja's compiler checks. Never reuse a cache from a moved source tree.
$cache = Join-Path $outputDirectory 'CMakeCache.txt'
$moved = $false
if (Test-Path -LiteralPath $cache -PathType Leaf) {
    $homeEntry = Select-String -LiteralPath $cache -Pattern '^CMAKE_HOME_DIRECTORY:INTERNAL=' | Select-Object -First 1
    $moved = !$homeEntry -or (($homeEntry.Line -split '=', 2)[1].Replace('/', '\') -ne $nativeRoot)
}
if ($outputDirectory.Length -gt 120 -or $moved) {
    $short = Join-Path ([IO.Path]::GetTempPath()) ('cs-' + [guid]::NewGuid().ToString('N').Substring(0, 16))
    if ($short.Length -gt 120) {
        throw 'Both the checkout and TEMP paths are too long. Extract the source directly into a short folder such as C:\cs and retry.'
    }
    New-Item -ItemType Directory -Path $short -ErrorAction Stop | Out-Null
    $temporaryBuild = $short
    $buildDirectory = $short
    Write-Host "Using a fresh short CMake build directory at $short"
}

$previousPath = $env:PATH; $previousInclude = $env:INCLUDE; $previousLib = $env:LIB
try {
    $sdkBinaries = Join-Path $WindowsSdkRoot "bin\$($sdk.Name)\x64"
    $env:PATH = "$compilerDirectory;$sdkBinaries;$(Split-Path $ninja);$previousPath"
    $env:INCLUDE = "$($toolset.FullName)\include;$($sdk.FullName)\ucrt;$($sdk.FullName)\shared;$($sdk.FullName)\um;$($sdk.FullName)\winrt"
    $env:LIB = "$($toolset.FullName)\lib\x64;$WindowsSdkRoot\Lib\$($sdk.Name)\ucrt\x64;$WindowsSdkRoot\Lib\$($sdk.Name)\um\x64"
    $cmakeCompiler = $compiler.Replace('\', '/')
    $cmakeSdkBinaries = $sdkBinaries.Replace('\', '/')
    $configureArgs = @(
        '-S', $nativeRoot, '-B', $buildDirectory, '-G', 'Ninja',
        "-DCMAKE_MAKE_PROGRAM=$($ninja.Replace('\', '/'))",
        "-DCMAKE_C_COMPILER=$cmakeCompiler", "-DCMAKE_CXX_COMPILER=$cmakeCompiler",
        "-DCMAKE_RC_COMPILER=$cmakeSdkBinaries/rc.exe", "-DCMAKE_MT=$cmakeSdkBinaries/mt.exe",
        '-DCMAKE_BUILD_TYPE=Release'
    )
    Invoke-CodecNativeStep -Stage configure -Tool $cmake -ToolArgs $configureArgs
    Invoke-CodecNativeStep -Stage build -Tool $cmake -ToolArgs @('--build', $buildDirectory)
    if (-not $SkipTests) {
        $ctest = Join-Path (Split-Path -LiteralPath $cmake) 'ctest.exe'
        Invoke-CodecNativeStep -Stage tests -Tool $ctest -ToolArgs @('--test-dir', $buildDirectory, '--output-on-failure')
    }
    if ($temporaryBuild) {
        foreach ($required in 'SteamFrameEncoderProbe.dll', 'SteamFrameBenchmark.exe') {
            if (!(Test-Path -LiteralPath (Join-Path $buildDirectory $required) -PathType Leaf)) {
                throw "Native build did not produce $required."
            }
        }
        # Preserve the package, managed tests and standalone probe output paths.
        Get-ChildItem -LiteralPath $buildDirectory -File |
            Where-Object { $_.Extension -in '.exe', '.dll', '.lib', '.pdb' } |
            ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $outputDirectory -Force }
    }
} finally {
    $env:PATH = $previousPath; $env:INCLUDE = $previousInclude; $env:LIB = $previousLib
    if ($temporaryBuild) { Remove-Item -LiteralPath $temporaryBuild -Recurse -Force -ErrorAction Continue }
}
