# Stream profiles on Windows

## Build the current branch

Close Codec Swapper and SteamVR. Use a checkout of `feature/av1-stock-7.2-probe` with .NET 9, CMake and the Visual Studio x64 C++ build tools. Run these commands in PowerShell from the repository root. The runtime preparation step runs only if the packaged Python runtime is missing.

~~~powershell
if (!(Test-Path .\artifacts\CodecLab\runtime\python.exe)) {
    .\Tools\Prepare-CodecLab.ps1
}
.\Package-CodecSwapper.ps1 -BuildBackend -Verify
~~~

The verification switch runs four .NET suites and CPU-only native tests. It also checks that the bundled Python runtime loads the slider helper. If the local OpenVR paths identify a Steam Link schema, the helper checks it in memory. The build does not install driver changes or start a headset session.

To exercise the optional driver round trip, set the environment variable SLVR_PATCHER_LOCAL_FIXTURE to the full path of a supported unmodified driver_vrlink.dll before running the tests. The test uses a temporary copy and compares the restored bytes after each install.

Use the fresh output directory printed by the script. The normal first slot is **artifacts\CodecSwapper**. Do not copy only the executable onto an older package. The AV1 client, supervisor, native encoder and settings protocol must agree. Use the PowerShell switch `-IncludeStock72AV1:$false` to omit AV1. The integrated controls require the stock 7.2 package. Explicit legacy builds retain the separate fixed 8-bit trial in the desktop tray.

## SteamVR Settings

With SteamVR closed, choose **SteamVR driver → Install (or update)** from the tray. This installs the Codec Swapper settings page alongside the driver. The tray checks the settings resources when detecting an outdated driver. Keep the app running. At the first connection it seeds the controls from your current profile. The settings page does not reapply stale actions from a previous SteamVR run.

1. Open **SteamVR Settings → Codec Swapper**. Turn on AV1 for its depth and keyframe controls, or turn it off and choose HEVC or H.264 as the base codec.
2. Adjust rate control, preset, VBV or multipass. These edits open a pending change on the dashboard when it is visible, or in the desktop editor otherwise. You can also use **Review pending stream changes**.
3. Use **Apply**, **Restart stream**, **Restart SteamVR**, **Later** or **Discard** in the review panel. Editing a SteamVR value never starts a codec session on its own. HUD, logging and counter controls are immediate.
4. Keep using the Steam Link page for built-in settings. Codec Swapper adds no second set of network controls to its driver page.

## What to expect

| Setting | Effect |
| --- | --- |
| Manual | 25–500 Mbps in 1 Mbps steps. A request above the installed driver limit can be clipped. |
| Auto | Lets Steam Link vary the target. The slider remembers your last manual choice. A separate driver override is available under **Steam Link driver limits** on the desktop. |
| Multi-link | **Allow** or **Off** writes the Steam Link preference. **Follow Steam Link** leaves the current value alone, including a value previously set by this app. |
| HEVC | Supports manual or automatic width. Auto releases the app's fixed rate. The 1,000 Mbps driver ceiling is an upper bound. |
| H.264 | Up to 500 Mbps, maximum width 1024. Requires the current Codec Swapper SteamVR driver. |
| AV1 | Main profile at 90 Hz, 1024 × 4096, up to 480 Mbps, 8-bit input with 8-bit or 10-bit output. GOP length is 1–3 seconds. |
| Encoder | VBR or CBR, NVENC P1–P7, 1–16 VBV frames, multipass off, quarter resolution or full resolution. Presets here describe NVENC quality and speed. |
| Display & HUD | Live sharpening, strength, graphs, QoS, wrist placement side, visibility, automatic display, recording and counter reset. |
| Apply and restart | The main action reflects the pending edits. Bitrate changes apply live in supported AV1 sessions. Starting AV1 or changing its encoder requires a SteamVR restart and can close the active game. A stream restart briefly interrupts video. |

The desktop and SteamVR dashboard share the same draft. Choose **Later** to hold it until this app exits. Apply it before editing another codec. Password entry, setup, driver changes and recovery remain desktop actions. Existing Steam Link controls remain available in Valve's own UI. This package adds a dashboard tab without editing Valve's settings web files.

## Built-in Steam Link slider

Codec Swapper checks the user's `automaticBandwidth` setting first. When SteamVR leaves it out, the app inherits the installed Steam Link driver's default. Auto preserves the last manual target when the live rate changes. A factory target of 200 Mbps sets the starting value and leaves the slider maximum independent. The build's `-Verify` check reports the installed defaults separately when it can read them. It tests slider changes in memory and leaves `default.vrsettings` untouched.

With SteamVR closed, choose **Steam Link driver limits → Install 1,000 Mbps driver ceiling**. This also attempts to set the built-in manual slider to 25–500 Mbps. To change just the control, choose **Set Steam Link slider to 500 Mbps**. The helper recognizes two layouts. A schema with an explicit 350 Mbps slider gets only its maximum changed. A single wildcard page has no maximum to edit. The helper inserts a 25–500 Mbps slider for the existing target key before the original wildcard. It keeps the Auto condition and all dynamic settings. Check the result in SteamVR. Some versions may show the original control as well or ignore the new one. If so, restore the slider and use the desktop or dashboard control. Unrecognized layouts and custom ranges stay intact. The desktop slider remains available independently.

The installer checks the selected SteamVR installation's drivers/vrlink/resources/settings/settingsschema.vrsettings. It preserves formatting, comments, Auto and every other control. A content-specific backup stays beside the original. Use **Restore Steam Link slider** to undo this change separately from the driver. SteamVR updates may replace either file. If the schema changed after installation the helper refuses to overwrite it.

## Hardware checks before release

1. Start with HEVC. Confirm the driver settings page appears after updating. Verify the tab works with the wrist HUD hidden. Change an encoder option in SteamVR Settings, discard it in review and confirm it reverts on the settings page. Check the built-in Steam Link slider reaches 500 and is disabled in Auto. Try 327 Mbps, toggle Auto, then return to manual. Confirm 327 reappears. Compare the desktop and VR controls.
2. With SteamVR closed, install the higher ceiling and verify the indicated limit. Test Auto on HEVC with a busy scene. Track actual encoder output, packet loss, frame holds and latency separately. A rate above 500 Mbps is possible only if Steam Link requests it and the full path can sustain it.
3. Connect the dedicated dongle and Wi-Fi access point. Choose **Allow** and complete any restart. Check actual traffic or Steam Link diagnostics for each adapter. The displayed preference alone cannot prove simultaneous use. Compare one link at a time under the same scene load.
4. Verify H.264 switching and width restoration. Change an encoder setting and cancel the restart. Confirm the running stream is unaffected. Repeat and confirm the restart.
5. Start AV1 at 90 Hz, 100 Mbps and 10-bit output. Raise it to 480 Mbps in Steam Link, then try Auto. Confirm that the same stream stays active. Verify advancing frame and byte counts, 10-bit sequence depth, zero new encoder errors and stable headset presentation. Check gradients and high-motion textures. Confirm the session restores HEVC after close and after a failed start.

## Recovery evidence

Open the session directory on the PC with PowerShell.

~~~powershell
$session = Join-Path $env:LOCALAPPDATA 'CodecSwapper\AV1TrialSession'
Get-Content (Join-Path $session 'status.json') -Raw
Get-Content (Join-Path $session 'stream-verification.json') -Raw
~~~

The verification file is a startup snapshot. Use the current status and live monitor for ongoing output. After a clean close expect **closed**, **HEVC** and **restoration_confirmed** set to true. A failed attempt can restore cleanly. Check the last result separately.

If recovery is unconfirmed, close SteamVR, avoid further switches and inspect the Frame from its shell.

~~~sh
file=/opt/steamvr/tools/vrlink/bin/linuxarm64/vrlink
findmnt -rn -M "$file"
sha256sum "$file"
~~~

On the supported build expect no temporary file mount and the stock digest `8ccabd2192c6988cd939be8e9adaefd7fa96b240cfe4fa7e0809fda6ec4cc92f`. Keep host-original.json for inspection. Do not delete the session directory or overwrite settings to bypass an unresolved recovery warning.
