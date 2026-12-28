param(
    # A CodecLab folder that supplies runtime\ (isolated Python; Tools\Prepare-CodecLab.ps1 builds it) and Backend\ (the PC hook binaries, or use -BuildBackend).
    [string]$CodecLabSource = (Join-Path $PSScriptRoot 'artifacts\CodecLab'),
    # Leave empty to let the script choose: artifacts\CodecSwapper, or when a CodecSwapper.exe is running from there (a test in progress) the next free
    # slot, artifacts\CodecSwapper-2, -3 ... The first slot nothing is running from is replaced, so folders only pile up while older builds are still in use.
    [string]$OutputDirectory = '',
    # Rebuild the PC hook binaries from Native\H264Hook instead of taking them from CodecLabSource.
    [switch]$BuildBackend,
    # Run .NET and CPU-only native checks, then inspect the installed slider in memory if available.
    [switch]$Verify,
    # Include the separately gated, exact-build 8-bit AV1 paired trial (requires a validated Frame module/source archive).
    [switch]$IncludeExperimentalAV1,
    # Stock 7.2 AV1 (default with -BuildBackend, opt out with -IncludeStock72AV1:$false): no replacement module or GPL module source archive.
    [switch]$IncludeStock72AV1,
    # Bundle the .NET runtime so users need nothing installed (larger download). Pass -SelfContained:$false for a small build.
    [bool]$SelfContained = $true,
    # Also write CodecSwapper.zip next to the output folder.
    [bool]$Zip = $true,
    # Overrides the version in CodecSwapper.csproj (the release workflow passes the release tag's number, so the exe and the tag match).
    [string]$Version = ''
)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if ($BuildBackend -and !$IncludeExperimentalAV1 -and !$PSBoundParameters.ContainsKey('IncludeStock72AV1')) { $IncludeStock72AV1 = $true }
    if ($IncludeExperimentalAV1 -and $IncludeStock72AV1) { throw 'Choose a single AV1 trial package.' }
    if ($IncludeStock72AV1) {
        $stock72Helper = Join-Path $PSScriptRoot 'Frame\AV1\stock72\root_stock72.py'
        if (-not (Select-String -LiteralPath $stock72Helper -Pattern "^MODULE_SHA = '[0-9a-f]{64}'$" -Quiet)) {
            throw 'The stock 7.2 module fingerprint is not pinned yet. Do not enable the trial until the exact tested module is recorded.'
        }
    }
    $source = [IO.Path]::GetFullPath($CodecLabSource)
    $runtime = Join-Path $source 'runtime'
    if ($BuildBackend -and !$PSBoundParameters.ContainsKey('CodecLabSource') -and !(Test-Path -LiteralPath $runtime)) {
        # On a clean checkout, prepare the pinned embeddable Python before testing and publishing.
        # Never replace a partial runtime or modify an explicitly supplied source directory.
        $prepare = Join-Path $PSScriptRoot 'Tools\Prepare-CodecLab.ps1'
        if (!(Test-Path -LiteralPath $prepare -PathType Leaf)) { throw "Incomplete checkout. Missing $prepare." }
        Write-Host 'Preparing the isolated Python runtime from python.org and verifying its checksum...'
        & $prepare -OutputDirectory $source
    }
    if (!(Test-Path -LiteralPath (Join-Path $runtime 'python.exe') -PathType Leaf)) {
        throw "Missing runtime\python.exe in $source. Run .\Tools\Prepare-CodecLab.ps1 to prepare the default runtime or supply a complete -CodecLabSource."
    }
    if ($Verify) {
        foreach ($project in @('CodecSwapperTests', 'PatcherTests', 'CoreTests', 'StreamingHealthTests')) {
            & dotnet test (Join-Path $PSScriptRoot "Tests\$project") --nologo
            if ($LASTEXITCODE -ne 0) { throw "Windows verification failed in $project." }
        }
    }
    function Test-InUse([string]$directory) {
        $prefix = [IO.Path]::GetFullPath($directory).TrimEnd([char]92) + [char]92
        [bool](Get-Process -Name CodecSwapper -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) })
    }
    if ($OutputDirectory) { $out = [IO.Path]::GetFullPath($OutputDirectory) }
    else {
        $out = $null
        foreach ($slot in 1..9) {
            $candidate = Join-Path $PSScriptRoot ('artifacts' + [char]92 + $(if ($slot -eq 1) { 'CodecSwapper' } else { "CodecSwapper-$slot" }))
            if (-not (Test-InUse $candidate)) { $out = [IO.Path]::GetFullPath($candidate); break }
        }
        if (-not $out) { throw 'Nine builds are running; exit one of them first.' }
    }
    if (Test-InUse $out) { throw 'That CodecSwapper is running; exit it (App > Exit) or leave -OutputDirectory out so a free folder is chosen.' }

    $probe = Join-Path $PSScriptRoot 'Native\build\SteamFrameEncoderProbe.dll'
    if (-not ((Test-Path -LiteralPath $probe) -and (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'Native\build\SteamFrameBenchmark.exe')))) { & (Join-Path $PSScriptRoot 'Native\build.ps1') -SkipTests }

    # Start clean so files from an earlier layout (loose runtime DLLs, language folders) cannot linger.
    if (Test-Path -LiteralPath $out) { Get-ChildItem -LiteralPath $out -Force | Remove-Item -Recurse -Force }

    # CodecLabSource is pointed at nothing so publish does not copy a second, partial CodecLab.
    # Single-file keeps the .NET runtime inside CodecSwapper.exe, so the package root is just the exe, CodecLab and Native.
    & dotnet publish (Join-Path $PSScriptRoot 'CodecSwapper\CodecSwapper.csproj') -c Release -r win-x64 --self-contained $($SelfContained.ToString().ToLower()) "-p:CodecLabSource=$(Join-Path $out '_none_')" -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=false -p:DebugType=none $(if ($Version) { "-p:Version=$Version" }) -o $out --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

    # Single-file publish bundles the probe DLL into the exe; the tray needs it as a real file under Native\.
    $native = Join-Path $out 'Native'
    New-Item -ItemType Directory -Path $native -Force | Out-Null
    Copy-Item -LiteralPath $probe -Destination $native -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Native\build\SteamFrameBenchmark.exe') -Destination $native -Force

    $lab = Join-Path $out 'CodecLab'
    if (Test-Path -LiteralPath $lab) { Remove-Item -LiteralPath $lab -Recurse -Force }
    New-Item -ItemType Directory -Path $lab, (Join-Path $lab 'Backend') | Out-Null
    Copy-Item -LiteralPath (Join-Path $source 'runtime') -Destination $lab -Recurse
    if (Test-Path -LiteralPath (Join-Path $source 'Assets')) { Copy-Item -LiteralPath (Join-Path $source 'Assets') -Destination $lab -Recurse }
    foreach ($helper in @('session_supervisor.py', 'link_slider.py', 'root_session.py', 'frame_cef_stdio.py', 'frame_cef_server.py', 'start_stream.js', 'stop_stream.js')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Frame\Codec\$helper") -Destination $lab
    }
    if ($BuildBackend -or $IncludeStock72AV1) {
        $scratch = Join-Path ([IO.Path]::GetTempPath()) ('av1lab-' + [guid]::NewGuid().ToString('N'))
        try {
            & (Join-Path $PSScriptRoot 'Native\H264Hook\build.ps1') -OutputDirectory $scratch
            if ($Verify) {
                foreach ($test in @('picture_abi_test.exe', 'hevc_options_test.exe')) {
                    & (Join-Path $scratch $test)
                    if ($LASTEXITCODE -ne 0) { throw "Native check failed in $test." }
                }
            }
            foreach ($file in @('SteamFrameH264Hook.dll', 'hook_control.exe')) { Copy-Item -LiteralPath (Join-Path $scratch $file) -Destination (Join-Path $lab 'Backend') }
        } finally { if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force } }
    } else {
        foreach ($file in @('SteamFrameH264Hook.dll', 'hook_control.exe')) {
            $path = Join-Path $source "Backend\$file"
            if (-not (Test-Path -LiteralPath $path)) { throw "Backend\$file is missing from the CodecLab source; pass -BuildBackend to compile it." }
            Copy-Item -LiteralPath $path -Destination (Join-Path $lab 'Backend')
        }
    }

    if ($IncludeExperimentalAV1 -or $IncludeStock72AV1) {
        if ($IncludeExperimentalAV1) {
            $av1Assets = Join-Path $PSScriptRoot 'artifacts\AV1Lab\Frame'
            $av1Module = Join-Path $av1Assets 'steam-frame-av1-lab.ko'
            $av1Source = Join-Path $av1Assets 'decoder-source.zip'
            if (-not (Test-Path -LiteralPath $av1Module) -or -not (Test-Path -LiteralPath $av1Source)) {
                throw 'Experimental AV1 needs artifacts\AV1Lab\Frame\steam-frame-av1-lab.ko and decoder-source.zip. Build and fingerprint the exact Frame candidate first; see Frame\AV1\README.md.'
            }
            $moduleHash = (Get-FileHash -LiteralPath $av1Module -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($moduleHash -ne 'c83ea764512488af7e9c3a357d78c21a4f32d4d193c39de01bb075226d440339') {
                throw "Frame AV1 module fingerprint is not the independently validated reference ($moduleHash). No AV1 package was created."
            }
        }
        $av1BackendBuild = Join-Path ([IO.Path]::GetTempPath()) ('av1lab-' + [guid]::NewGuid().ToString('N'))
        $av1 = Join-Path $lab 'AV1'
        $av1Backend = Join-Path $av1 'Backend'
        $av1PackageAssets = Join-Path $av1 'Assets'
        New-Item -ItemType Directory -Path $av1Backend, $av1PackageAssets -Force | Out-Null
        try {
            & (Join-Path $PSScriptRoot 'Native\AV1Lab\build.ps1') -OutputDirectory $av1BackendBuild
            if ($LASTEXITCODE -ne 0) { throw 'The AV1 NVENC backend build failed.' }
            if ($Verify) {
                foreach ($test in @('legacy_picture_test.exe', 'abi11.exe', 'abi12.exe')) {
                    & (Join-Path $av1BackendBuild $test)
                    if ($LASTEXITCODE -ne 0) { throw "Native check failed in $test." }
                }
            }
            foreach ($file in @('SteamFrameAV1Backend.dll', 'trial_control.exe')) {
                $built = Join-Path $av1BackendBuild $file
                if (-not (Test-Path -LiteralPath $built)) { throw "AV1 backend build did not produce $file." }
                Copy-Item -LiteralPath $built -Destination $av1Backend
            }
        } finally {
            if (Test-Path -LiteralPath $av1BackendBuild) { Remove-Item -LiteralPath $av1BackendBuild -Recurse -Force }
        }
        foreach ($file in @('codec_supervisor.py', 'frame_cef_stdio.py', 'frame_rate_remote.py', 'start_stream.js', 'stop_stream.js')) {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Frame\AV1\$file") -Destination $av1
        }
        if ($IncludeStock72AV1) {
            Copy-Item -LiteralPath $stock72Helper -Destination $av1
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Frame\AV1\stock72\README.md') -Destination $av1
        } else {
            foreach ($file in @('root_session.py', 'README.md', 'decoder-build.md', 'GPL-2.0-only.txt')) {
                Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Frame\AV1\$file") -Destination $av1
            }
            Copy-Item -LiteralPath $av1Module -Destination $av1PackageAssets
            Copy-Item -LiteralPath $av1Source -Destination $av1PackageAssets
        }
    }
    # The same hook DLL doubles as the optional SteamVR driver (the tray's "SteamVR driver" menu installs it).
    $driverPackage = Join-Path $lab 'Backend\Driver'
    New-Item -ItemType Directory -Path (Join-Path $driverPackage 'bin\win64') -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $lab 'Backend\SteamFrameH264Hook.dll') -Destination (Join-Path $driverPackage 'bin\win64\driver_steamframe.dll')
    Set-Content -LiteralPath (Join-Path $driverPackage 'driver.vrdrivermanifest') -Encoding ASCII -Value '{"alwaysActivate": true, "name": "steamframe", "directory": "", "resourceOnly": false, "hmd_presence": []}'
    foreach ($file in @('CodecSwapper.exe', 'CodecLab\session_supervisor.py', 'CodecLab\link_slider.py', 'CodecLab\runtime\python.exe', 'CodecLab\Backend\hook_control.exe', 'CodecLab\Backend\SteamFrameH264Hook.dll', 'Native\SteamFrameEncoderProbe.dll', 'Native\SteamFrameBenchmark.exe')) {
        if (-not (Test-Path -LiteralPath (Join-Path $out $file))) { throw "Package is incomplete: $file is missing." }
    }
    if ($IncludeExperimentalAV1 -or $IncludeStock72AV1) {
        $av1Required = @('CodecLab\AV1\codec_supervisor.py', 'CodecLab\AV1\Backend\SteamFrameAV1Backend.dll',
                         'CodecLab\AV1\Backend\trial_control.exe')
        if ($IncludeStock72AV1) { $av1Required += 'CodecLab\AV1\root_stock72.py' }
        else { $av1Required += @('CodecLab\AV1\root_session.py', 'CodecLab\AV1\Assets\steam-frame-av1-lab.ko', 'CodecLab\AV1\Assets\decoder-source.zip') }
        foreach ($file in $av1Required) {
            if (-not (Test-Path -LiteralPath (Join-Path $out $file))) { throw "AV1 package is incomplete: $file is missing." }
        }
    }
    if ($Verify) {
        $runtimePython = Join-Path $lab 'runtime\python.exe'
        & $runtimePython -I -B -c "import link_slider; print('Packaged Steam Link helper imported successfully.')"
        if ($LASTEXITCODE -ne 0) { throw 'The packaged runtime could not load the Steam Link slider helper.' }
        $openVrPaths = Join-Path $env:LOCALAPPDATA 'openvr\openvrpaths.vrpath'
        $runtimePath = $null
        if (Test-Path -LiteralPath $openVrPaths) {
            $runtimePath = (Get-Content -LiteralPath $openVrPaths -Encoding UTF8 -Raw | ConvertFrom-Json).runtime |
                Where-Object { $_ -and (Test-Path -LiteralPath (Join-Path $_ 'drivers\vrlink\resources\settings\settingsschema.vrsettings')) } |
                Select-Object -First 1
        }
        if ($runtimePath) {
            & $runtimePython -I -B (Join-Path $lab 'link_slider.py') check $runtimePath
            if ($LASTEXITCODE -ne 0) { Write-Warning 'Installed Steam Link schema not recognized. Use the Codec Swapper slider.' }
        } else {
            Write-Warning 'No installed Steam Link schema found. Built-in slider check skipped.'
        }
    }
    if ($Zip) {
        $archive = "$out.zip"
        if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
        Compress-Archive -Path (Join-Path $out '*') -DestinationPath $archive -CompressionLevel Optimal
        Write-Host "Zip: $archive"
    }
    Write-Host "SteamFrame Codec Swapper is ready: $(Join-Path $out 'CodecSwapper.exe')"
} finally { Pop-Location }

