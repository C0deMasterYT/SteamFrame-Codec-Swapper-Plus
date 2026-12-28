# Stream profiles on Windows

## Build the current branch

Close Codec Swapper and SteamVR. Use a checkout of `feature/av1-stock-7.2-probe` with .NET 9, CMake and the Visual Studio x64 C++ build tools. Run these commands in PowerShell from the repository root. On a clean checkout the build prepares the isolated Python runtime from python.org and verifies the pinned checksum. A complete -CodecLabSource can be used for an offline runtime.

~~~powershell
.\Package-CodecSwapper.ps1 -BuildBackend -Verify
~~~

For ZIP builds, a short extraction path such as `C:\cs` also leaves room for the .NET and packaging steps. Native builds use a fresh short temporary directory when the output path exceeds 120 characters or a CMake cache refers to a different checkout. Finished binaries and stage logs stay under `Native\build`. If configuration fails, check the first CMake error in `Native\build\configure.log`. Later stages use `build.log` and `tests.log`. Run `.\Native\tests\Test-NativeBuildPath.ps1` to exercise the Windows build wrapper with a temporary CMake project and no SteamVR installation.

If the default runtime directory exists but is incomplete, inspect it before running `.\Tools\Prepare-CodecLab.ps1` to replace it. The build itself leaves existing runtime folders and custom sources alone.

The verification switch runs four .NET suites and CPU-only native tests. It also checks that the bundled Python runtime loads the slider helper. If the local OpenVR paths identify a Steam Link schema, the helper checks it in memory. The build does not install driver changes or start a headset session.

To exercise the optional driver round trip, set the environment variable SLVR_PATCHER_LOCAL_FIXTURE to the full path of a supported unmodified driver_vrlink.dll before running the tests. The test uses a temporary copy and compares the restored bytes after each install.

Use the fresh output directory printed by the script. The normal first slot is **artifacts\CodecSwapper**. Do not copy only the executable onto an older package. The AV1 client, supervisor, native encoder and settings protocol must agree. Use the PowerShell switch `-IncludeStock72AV1:$false` to omit AV1. The integrated controls require the stock 7.2 package. Explicit legacy builds retain the separate fixed 8-bit trial in the desktop Frame menu.

## First launch and upgrades

Open **Setup and driver patches** in the desktop window. The connection wizard opens automatically on a manual launch with missing pairing or local prerequisites. Choose **Set up or check Frame** to run it again. **Refresh status** checks installed files and saved configuration without contacting the headset.

1. Enable Developer Mode and set a user password on the Frame. Connect the dongle or Wi-Fi, wake the headset and verify the address. The wizard shows the address that actually responded if it fell back to the dongle.
2. Review the host key and follow the login prompts. After successful pairing, **Continue to drivers** returns to the setup tab. Saved pairing alone does not establish current reachability.
3. Close SteamVR. Choose **Install or update** under the Codec Swapper driver for H.264 and HEVC encoder controls. The optional Steam Link patches have their own status, install and restore controls. **Driver details** shows why an override is unavailable. The slider check reads the schema without modifying it.
4. Choose **Go to stream settings**. Returning to setup preserves pending profile edits. If an AV1 session or unresolved recovery blocks driver changes, resolve it before trying to install or restore drivers.

## Desktop and VR dashboard

With SteamVR closed, let Codec Swapper update its registered driver on launch or choose **Drivers → SteamVR driver → Install (or update)**. The update removes the retired Codec Swapper settings resources from its own driver directory. The driver stays registered until the app exits. SteamVR Settings retains the normal Steam Link page.

Launch CodecSwapper.exe to open the main window. The main panel and **Codec Swapper** dashboard tab share pending codec edits, and **Display & HUD** provides display and wrist controls. Use **Apply**, **Restart stream**, **Restart SteamVR**, **Later** or **Discard**. The dashboard works even with the wrist HUD hidden.

The desktop menu groups the former tray operations:

- **App**: start with Windows, restart as administrator, exit.
- **Frame**: pairing, password, restore HEVC, legacy AV1 if packaged.
- **Drivers**: encoder driver registration, bitrate limits, slider installation and driver details.
- **Monitoring**: stream monitor, benchmark, logs recording and dropped-frame counters.
- **VR HUD**: visibility, controller side, placement reset.
- **Logs**: logs, supervisor files and AV1 session files.

Minimize the window to keep the app active. A second launch focuses the existing instance. Close or choose Exit to request supervised codec restoration and shut down. Start with Windows launches minimized.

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

## Closing the app

Minimize to keep the session active. Closing the window and **App → Exit** run the same cleanup. If SteamVR has files open, exit SteamVR normally. Leave the Frame connected until the app closes. **Keep Codec Swapper open** cancels the wait. Restarting as administrator hands the session to the elevated instance.

Cleanup waits for the codec supervisors to finish, then restores recorded Steam Link preferences, including values that were originally absent. It skips settings that have since changed to a different value in Steam Link. It restores the slider schema and driver_vrlink.dll only from matching, verified backups. It unregisters the Codec Swapper driver and removes its installed files and active HEVC options. Install the driver or optional patches again when you need them next session. Verified patches from an earlier build are also eligible for removal. Older settings without an original record cannot be reconstructed.

The app retains pairing, profiles, logs and recovery backups. On a warning choose **No** to keep the app open, resolve the reported issue and retry closing. An abrupt process kill, Windows shutdown or loss of power can interrupt cleanup. Keep the recovery records, including `%LOCALAPPDATA%\CodecSwapper\steam-link-restore.json`, and reopen the same installation to retry. Check any unconfirmed Frame recovery before streaming again.

## Hardware checks before release

1. Check first launch with a fresh installation and then with existing pairing. Confirm driver status and restore availability, including when SteamVR is running. Start with HEVC. Confirm the retired settings page is gone after updating, Steam Link is unchanged, and no system tray icon is created. Verify the dashboard works with the wrist HUD hidden. Change an encoder option in the dashboard and discard it in the desktop; repeat in reverse. Minimize and reopen the desktop. Check the built-in Steam Link slider reaches 500 and is disabled in Auto. Try 327 Mbps, toggle Auto, then return to manual. Confirm 327 reappears. Compare the desktop and VR controls.
2. With SteamVR closed, install the higher ceiling and verify the indicated limit. Test Auto on HEVC with a busy scene. Track actual encoder output, packet loss, frame holds and latency separately. A rate above 500 Mbps is possible only if Steam Link requests it and the full path can sustain it.
3. Connect the dedicated dongle and Wi-Fi access point. Choose **Allow** and complete any restart. Check actual traffic or Steam Link diagnostics for each adapter. The displayed preference alone cannot prove simultaneous use. Compare one link at a time under the same scene load.
4. Verify H.264 switching and width restoration. Change an encoder setting and cancel the restart. Confirm the running stream is unaffected. Repeat and confirm the restart.
5. Start AV1 at 90 Hz, 100 Mbps and 10-bit output. Raise it to 480 Mbps in Steam Link, then try Auto. Confirm that the same stream stays active. Verify advancing frame and byte counts, 10-bit sequence depth, zero new encoder errors and stable headset presentation. Check gradients and high-motion textures. Confirm the session restores HEVC after close and after a failed start.
6. Before installing patches, record the SHA-256 hashes of driver_vrlink.dll and settingsschema.vrsettings and the original Steam Link values. Test both exit routes with each codec. Cancel the wait once, exit again and shut SteamVR down normally. Confirm it stays closed, the hashes match, the external driver is absent, unrelated settings survive and the headset uses stock VRLink. Test a missing backup on a disposable copy and confirm the app warns without replacing the file.

## Recovery evidence

For a failure at **Frame administrator handshake**, use **Frame → Frame connection** in the desktop window to verify the paired SSH address. The stock 7.2 package uses the same trusted address for setup, activation and recovery. Keep that connection available during the whole session. Steam Link chooses which network paths carry video independently.

If offered, **Check Frame** in the stream settings uses a read-only SSH session without an administrator password. It checks the stock kernel, Iris driver, firmware, decoder binding and VRLink fingerprint and requires no temporary client mount. The app also checks that the prior supervisor exited and the Windows settings journal has no pending changes. On success it archives the failed startup status as `failed-handshake-*.json`. This never starts a new session. Select the codec and review the settings before retrying.

The button is restricted to a confirmed early startup failure. A failed activation or rollback, missing evidence or an unreadable journal needs inspection. Keep the status, original settings and backups intact.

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
