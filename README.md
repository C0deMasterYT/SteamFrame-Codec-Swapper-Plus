## DISCLAIMER:
This forked repository uses AI generated code. I don't like using AI for coding purposes. Unfortunately, the original repository uses AI generated code as well, and it's like trying to read a story in hieroglyphics written by a 3 year old. One wrong move and all of a sudden everything breaks, because AI ain't exactly known for having the best structure when it comes to programming. So yes, I used Codex. I'm new to "vibe-coding", as I just do traditional programming, so don't expect anything fantastic. I'll try and keep things up-to-date, and hopefully I won't need to use Codex for future updates, but we'll see.

# SteamFrame Codec Swapper (Plus!!)

<img width="80%" height="80%" alt="20261104192742_1" src="https://github.com/user-attachments/assets/e05d2c64-16c6-4170-ac62-db10f414b47b" />


**Choose HEVC, H.264 or stock 7.2 AV1 from the desktop or the Codec Swapper tab in the SteamVR dashboard.** This branch is a release candidate for hardware testing. Older release archives may lack these controls.

- Save a separate manual target, bandwidth mode, multi-link preference and NVENC options for each codec.
- Adjust bitrate from 25 to 500 Mbps in 1 Mbps steps or let Steam Link adapt it automatically. The optional driver ceiling is 1,000 Mbps.
- Try 8-bit or 10-bit AV1 output on the supported Steam Frame build. The current AV1 session uses a 90 Hz stream at 1024 × 4096 with a 480 Mbps encoder limit.
- Inspect encoder output in the stream monitor. Change display and wrist HUD settings from the dashboard.

## What you need

- Windows built-in **OpenSSH Client** (the app uses it to talk to your Frame)
- An NVIDIA graphics card
- SteamVR, set up to stream to your Steam Frame
- Your Steam Frame in **Developer Mode** with a user password set

## Install

1. **On the Frame:** turn on Developer Mode and set a user password (Developer → Set User Password).
2. **Build this branch** using the [Windows build instructions](docs/stream-profiles.md) or extract the whole matching package. Keep the CodecLab and Native folders beside CodecSwapper.exe.
3. **Run CodecSwapper.exe** from that folder. Local builds are unsigned. Check the source and location before launching.
4. Open **Setup and driver patches → Set up or check Frame**. The connection wizard also opens on the first manual launch if pairing is missing. Wake the headset, confirm the address and review the fingerprint. Enter the Frame user password when prompted. A successful connection check returns you to the driver controls when you choose **Continue to drivers**.
5. Close SteamVR. Under **Codec Swapper SteamVR driver**, select **Install or update** for H.264 and HEVC encoder options. The separate Steam Link bitrate and slider patches are optional. Use **Refresh status** to check installed files.
6. Choose **Go to stream settings** or open the **Codec Swapper** dashboard tab. SteamVR Settings keeps the Steam Link page. Select a codec and adjust the settings. Choose **Apply**, **Restart stream** or **Restart SteamVR** when ready. **Later** keeps the draft in memory. **Discard** cancels it.

The desktop opens on launch. Minimize it to the taskbar to keep codec management and the VR dashboard running. Closing the window or choosing **App → Exit** restores Steam Link. If SteamVR is using the files, exit SteamVR normally and keep the Frame connected until cleanup finishes. You can cancel the wait to keep playing. The app restores the verified driver and slider backups, removes its external driver and undoes its recorded stream settings. Reinstall any wanted driver changes next session. Pairing and saved profiles stay on the PC. There is no system tray menu. The dashboard remains available even with the wrist HUD hidden.

## Bitrate and multi-link

Manual and Auto control Steam Link's bandwidth policy. The expanded slider is available in Codec Swapper and can also be installed in Steam Link's own settings. Auto remembers the manual slider value and lets Steam Link choose its target. Choose **Allow** to permit the dongle and router together, **Off** to disable multi-link or **Follow Steam Link** to leave the existing setting alone. Permission to use two links does not confirm traffic on both.

For higher limits on supported drivers, close SteamVR and open **Drivers → Steam Link driver limits** in the desktop window. Choose **Install 500 Mbps driver ceiling** or **Install 1,000 Mbps driver ceiling** and confirm. The second option also sets the built-in Steam Link target slider to 25–500 Mbps on recognized settings layouts. It leaves the Auto toggle intact. On wildcard menus it adds an explicit slider and keeps the dynamic controls. Check for a duplicate slider on your SteamVR version. For a separate slider install, choose **Set Steam Link slider to 500 Mbps**. The app restores a verified 500 Mbps override before upgrading it. Use **Restore original driver** to restore the driver and **Restore Steam Link slider** to undo the separate slider change. Recheck after SteamVR updates.

The driver ceiling is independent of throughput and encoder limits. H.264 remains capped at 500 Mbps. With AV1, a manual request of 500 Mbps allows up to 480 Mbps at the encoder. HEVC Auto can accept higher requests where the driver and encoder support them. No mode forces Steam Link to saturate the network.

## AV1 on stock SteamOS 7.2

AV1 requires a supported NVIDIA AV1 encoder and matching kernel, Iris module, firmware and Frame client fingerprints. In **Frame connection**, pair the dongle address (`10.35.78.1`) or a reachable Wi-Fi address for the same headset. Stock 7.2 AV1 checks that SSH connection before asking for the Frame password. Steam Link manages the streaming links separately. A SteamVR restart can close a running game.

AV1 uses the stock decoder with a temporary Frame client mount. The 10-bit option controls AV1 output from the existing 8-bit input. This does not turn on HDR. Returning to HEVC or exiting SteamVR restores the client and session-owned settings. The session retains its 90-minute warning and later automatic recovery. If recovery is unconfirmed, stop and inspect the [session status and recovery checks](docs/stream-profiles.md) before retrying.

## Troubleshooting

| What you see | What to do |
|---|---|
| Windows warns about the app | It is unsigned. *More info → Run anyway*. |
| The app can't reach the Frame | Check the address (`frame` on Wi-Fi, `10.35.78.1` with the dongle), that Developer Mode is on and the password is set. Your codec choice is applied when the Frame comes back. |
| Check recovery after an SSH handshake failure | Wake the Frame and open **Check Frame** in the main window. A successful read-only check archives the failed startup record. Review the profile before restarting. If the button is absent or verification fails, keep the session files and follow the [recovery checks](docs/stream-profiles.md#recovery-evidence). |
| H.264 is refused | The Frame's client changed in a way the app does not recognise. Default (HEVC) keeps working; look for a new version on the Releases page. |
| Driver not recognised or override unavailable | Open **Steam Link driver limits → Driver details** and check the DLL path, build and verification result. This checks the optional bitrate override separately from codec setup. Keep the backups and receipts. If both limits already show a custom value, use the original patcher's restore option before installing a different override. |
| After a SteamVR update H.264 or the high bitrate stops working | Install the SteamVR driver and the bitrate patch again, or choose Default (HEVC). |
| The streaming width does not affect H.264 | Expected: H.264 is limited to 1024 px width. HEVC can be set up to 2048 px. |
| AV1 capability query reports 10-bit unsupported | The installed NVIDIA driver/GPU does not advertise the required NVENC AV1 capability; the Main10 test will fail closed. |
| PC-side AV1 encodes but Frame playback fails | The PC backend test does not validate the Frame's AV1 decoder or client. Keep the stock HEVC path and do not install unverified headset binaries. |

Logs are in `%LOCALAPPDATA%\CodecSwapper` (**Logs → Open logs folder**). Attach `tray.log` when you report an issue.

## Learn more

Start with the [stream profile guide](docs/stream-profiles.md). The [technical guide](docs/technical-guide.md) covers the original app and the [AV1 lab guide](docs/av1-lab.md) describes earlier backend testing.

## Credits

This project was **forked** from **[SteamFrame-Advanced-Options](https://github.com/elliotttate/SteamFrame-Advanced-Options)** by **[elliotttate](https://github.com/elliotttate)**, released under the MIT license. The original project provided the foundation this work started from: the SteamVR/Steam Link settings access, the bitrate patcher, the NVENC encoder probe, the streaming-health readers and the research notes under `docs/`.

After forking it was **heavily modified**: the tray app, the H.264 hook and Frame client patcher, the supervisor, the SteamVR driver, live H.264 ↔ HEVC switching with a kept session, the shared Frame debugger channel, dongle / Wi-Fi / multilink support, the encoder-option plumbing (including the HEVC overrides), the stream monitor changes and the in-VR HUD were built on top of it. The experimental AV1 lab is isolated from the original production hook. Bugs in this fork are not the original author's.

Third-party components keep their own licenses: MinHook/HDE and the NVIDIA Video Codec SDK headers under `Native/vendor`, and OpenVR's headers/API. The MIT license in [LICENSE](LICENSE) carries the original copyright notice.

## Contributing

Changes go through pull requests with user-facing release notes: see [CONTRIBUTING.md](CONTRIBUTING.md).
