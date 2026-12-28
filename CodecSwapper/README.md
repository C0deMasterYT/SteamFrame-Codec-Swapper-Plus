# SteamFrame Codec Swapper desktop app

Open **Setup and driver patches** to pair a Frame, check the Codec Swapper SteamVR driver, and manage optional Steam Link bitrate and slider changes. Use **Stream settings** or the Codec Swapper dashboard tab for HEVC, H.264 and stock 7.2 AV1 profiles. Minimize the window to keep the app running.

From the repository root on Windows, run `.\Package-CodecSwapper.ps1 -BuildBackend -Verify` to build the entire package. A clean checkout prepares its own pinned Python runtime. Start the executable from the output folder printed by the script and keep its CodecLab and Native folders alongside it.

See the [project README](../README.md) and [stream profile guide](../docs/stream-profiles.md) for setup, current AV1 limits and recovery. App data lives in `%LOCALAPPDATA%\CodecSwapper`.
