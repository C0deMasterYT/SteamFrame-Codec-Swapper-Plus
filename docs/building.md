# Building from source

## Requirements

- Windows 11 x64
- .NET 9 SDK
- Visual Studio 2022 or later, or Build Tools, with **Desktop development with C++** and a Windows SDK. The scripts find Visual Studio automatically.
- Python 3 on PATH for the supervisor tests.

## Build and test

```powershell
dotnet build CodecSwapper -c Release
dotnet test Tests\CoreTests
dotnet test Tests\CodecSwapperTests
dotnet test Tests\PatcherTests
dotnet test Tests\StreamingHealthTests
dotnet run --project Tests\CompositorTimingTests -c Release
cd Frame\Codec; python -m unittest
```

Native pieces:

```powershell
.\Native\build.ps1                                   # encoder probe (SteamFrameEncoderProbe.dll) and its tests
.\Native\H264Hook\build.ps1 -OutputDirectory <dir>   # SteamFrameH264Hook.dll, hook_control.exe and the hook tests
dotnet run --project Native\tests\managed -- Native\build\SteamFrameEncoderProbe.dll
```

None of these tests modify your Steam configuration, and none load anything into a running SteamVR.

## Package

Run this command from the repository root to build the PC backend and the stock 7.2 AV1 package, verify it, and produce the self-contained desktop application and ZIP.

```powershell
.\Package-CodecSwapper.ps1 -BuildBackend -Verify
```

The first build prepares the Python runtime automatically if the default runtime directory is absent. To use a prepared runtime, pass `-CodecLabSource` with the path to a folder containing `runtime\python.exe`. The script prints the output path. Keep the Native and CodecLab folders beside the executable. See [first launch and upgrades](stream-profiles.md#first-launch-and-upgrades).

## Source map

| Path | Contents |
| --- | --- |
| `CodecSwapper` | Desktop app, setup wizard, stats window, run log |
| `Core` | Shared UI-free code (see the project layout in the root README) |
| `Native` | C++ NVENC encoder probe, quality-map logic and tests; see [its README](../Native/README.md) |
| `Native\H264Hook` | The H.264 hook DLL, its controller and tests; see [its README](../Native/H264Hook/README.md) |
| `Frame\Codec` | Supervisor, root session, Frame client patcher and debug scripts |
| `Tests` | xUnit projects |
