# Stock Steam Frame 7.2 AV1: functional decoder test and guarded paired trial

The old paired trial remains pinned to its original 6.18 build. The stock 7.2 route is separate, uses the existing driver, and never loads or unloads any kernel module. The new paired package is gated on the exact tested stock module fingerprint. No live PCVR trial has yet been completed.

## Observed device and client

- Kernel: `7.2.0-g72c2485b7cd2`.
- Stock module: `qcom_iris`, installed as `kernel/drivers/media/platform/qcom/iris/qcom-iris.ko`. Tester-reported stock module SHA256: `cfebf91d498c1732353492cf0188e1ff4841cc702b954a8ec846604aa25fa0f8`.
- Existing firmware SHA256: `7b829fc1c8ce7cca836d10e898b99c5bcbd86e22073b690147168c9d0a5de378`.
- Stock VRLink SHA256: `8ccabd2192c6988cd939be8e9adaefd7fa96b240cfe4fa7e0809fda6ec4cc92f`.
- User's decoder `/dev/video-dec0` enumerates AV01 and NV12/Q08C/P010/Q10C, AV1 Main profile, level up to 6.1. Enumeration alone does not demonstrate successful decoding or guarantee every coded-input/capture-format combination.

The supplied stripped AArch64 VRLink executable has an unconditional HEVC FourCC in OutputSetup immediately before VIDIOC_S_FMT for VIDEO_OUTPUT_MPLANE. Two instructions at ELF VAs 0x35bd4 and 0x35be0 construct it. The offline patch changes only these instructions to AV01; candidate SHA256 is `3ed23485e6e187866e3f84eaaa3b0dfbd171f99d23396c7768b2a87c8e8f537a`. Other client code recognizes P010 and Q10C for capture configuration, but no 10-bit AV1 render/presentation result has been observed.

## 1. Validate the stock decoder first

Close the PCVR stream and leave the stock client, module, and firmware installed. These steps need an ordinary SSH account with decoder access, a C++ compiler on the Frame, and FFmpeg with libaom-av1 on the PC. Do not install packages or change system permissions if any prerequisite is unavailable; report what is missing.

From the Windows repository root (PowerShell):

```powershell
ffmpeg -y -f lavfi -i testsrc2=size=512x512:rate=90 -frames:v 90 -c:v libaom-av1 -cpu-used 8 -lag-in-frames 0 -auto-alt-ref 0 -g 90 -pix_fmt yuv420p -f ivf av1-8.ivf
ffmpeg -y -f lavfi -i testsrc2=size=512x512:rate=90 -frames:v 90 -c:v libaom-av1 -cpu-used 8 -lag-in-frames 0 -auto-alt-ref 0 -g 90 -pix_fmt yuv420p10le -f ivf av1-10.ivf
ffmpeg -y -i av1-8.ivf -frames:v 1 -pix_fmt nv12 -f rawvideo golden.nv12
ssh frame 'mkdir -p ~/av1-stock-test'
scp Frame/AV1/stock72/hardware_decode.cpp av1-8.ivf av1-10.ivf golden.nv12 frame:av1-stock-test/
ssh frame
```

On the Frame (with SteamVR disconnected):

```bash
cd ~/av1-stock-test
command -v g++
sha256sum "$(modinfo -n qcom_iris)"
g++ -std=c++17 -O2 -pthread hardware_decode.cpp -o hardware_decode
./hardware_decode --inspect av1-8.ivf
./hardware_decode --inspect av1-10.ivf
timeout 30s ./hardware_decode /dev/video-dec0 av1-8.ivf golden.nv12
timeout 30s ./hardware_decode /dev/video-dec0 av1-8.ivf ubwc
timeout 30s ./hardware_decode /dev/video-dec0 av1-10.ivf ubwc10
```

Stop at a missing compiler, failed build, or unexpected error rather than changing the system. Return all JSON and error messages. The first run requests linear NV12 and compares the first visible decoded image against the software-decoded reference. The compressed capture runs request Q08C and Q10C (reported as QC08C/QC10C by the helper); those check frame count, errors, identity and drain completion, **not** pixel accuracy. No software fallback is used by the hardware test. A 90-frame sample tests function, not sustained VR refresh or performance.

The helper is adapted from elliotttate/SteamFrame-Advanced-Options at pinned commit 845c5ac00f0ce73f0a95ab1d15c984b754919c5b, with MIT license retained. The minimal change permits an AV1 Main 10-bit compressed capture trial; that change is not proof the decoder supports it.

## 2. Reproduce the offline client candidate (optional)

Copy the stock executable to a scratch directory on your PC via SCP. Do not target installed files.

```powershell
scp frame:/opt/steamvr/tools/vrlink/bin/linuxarm64/vrlink .\vrlink-7.2.0
python Frame/AV1/stock72/stage_client.py .\vrlink-7.2.0 .\vrlink-7.2.0-av1-candidate
```

This checks the executable SHA, AArch64 ELF executable load ranges, original instructions and final SHA. It refuses in-place changes or existing output. Only a local candidate is written; do not copy it back to the installed path or launch it. The uploaded executable and candidate are not redistributed in the repository.

## 3. Device results (reported by the tester)

All three hardware test runs on stock `iris_driver` completed successfully. Input: 90 coded frames at 512x512, nominal 90 fps, unpaced.

| Input and capture | Functional | Decoded / expected | Errors, missing, empty, identity errors | P99 latency (ms) |
| --- | --- | ---: | ---: | ---: |
| AV1 8-bit / NV12 | Pass, first-frame pixel match | 90/90 | 0 | 5.56069 |
| AV1 8-bit / Q08C | Pass, pixels not checked | 90/90 | 0 | 4.09581 |
| AV1 10-bit / Q10C | Pass, pixels not checked | 90/90 | 0 | 9.19641 |

All runs drained cleanly. Q10C capture reported padded width 576 and stride 768 (coded width 512). The two compressed runs did not compare pixels, and none of the runs was paced or measured at headset resolution or 120 Hz. These are functional results, not a live VR throughput or display test.

## 4. Guarded paired trial (first live test, 8-bit only)

The tester's exact stock module SHA is now pinned in `root_stock72.py`. On the Windows PC, use this distinct package switch:

```powershell
.\Tools\Prepare-CodecLab.ps1
.\Package-CodecSwapper.ps1 -BuildBackend -IncludeStock72AV1
```

Do not use the legacy `-IncludeExperimentalAV1` switch for 7.2. The stock package contains no replacement module or module-source archive. Do not override a failed fingerprint gate. For the first test, exit previous H.264/AV1 sessions, select Experimental AV1 in the tray and select the 100 Mbps baseline / 90 Hz, dedicated dongle only, with a conservative 1024 stream width; the service saves and restores the previous settings. The root helper sends no kernel lifecycle commands. It stages a verified copy in /run, temporarily bind-mounts it over the installed client, checks the correct executable actually opened the decoder, and restores the stock path on normal close or helper EOF/expiry. A changed hash, unexpected mount or busy decoder refuses activation. The host input adapter remains 8-bit. No 6 GHz multilink or 1 Gbps is enabled.

If a trial is interrupted, choose Restore HEVC now when the UI is still live. If restoration is unconfirmed, stop SteamVR, reboot the Frame to clear the temporary mount, and verify the stock VRLink SHA before retrying. Do not edit SteamOS files or force an unmount. Check the host session status and saved SteamVR settings before subsequent attempts. Temporary mount and rollback have not yet been tested on a real Frame.

## Validation and next steps

Locally verified the candidate against the user's uploaded executable, including refusal of mismatched input and existing output. Only six bytes across the two instructions change. Compiled the helper on a Linux x86-64 host, encoded 90-frame 512x512 AV1 Main 8-bit and Main 10-bit IVF clips using libaom, and verified the helper's input inspection; no Frame hardware device was opened there.

The tester demonstrated all three stock hardware decoding paths. The tester has supplied the exact stock module SHA and the helper now enforces it; packaging is unlocked for this build. The paired root and Windows supervisor lifecycle were covered by local mock tests; Windows build and live client mount, rollback, host encoder handshake, and presentation remain untested. No live 10-bit or 1 Gbps support is enabled.

After a successful baseline, Experimental AV1 > AV1 bitrate ceiling offers 100, 150 and 200 Mbps, with 200 selected on launch. Higher rates are unverified and remain limited to the dedicated dongle and 90 Hz; use the 100 Mbps selection if they produce problems. Restore HEVC before changing the experimental rate. Default GOP is unchanged at one second, and the temporary mount, exact fingerprint and rollback checks are unchanged.

### Expanded independent experiments

The 200 Mbps / 90 Hz / 8-bit profile was reported to eliminate the quality pulse. The stock tray defaults to that known-good profile and separately permits bitrate selections through 480 Mbps (AV1 Main High tier level 6.1) and 10-bit **output** from 8-bit source. No firmware, kernel, stock VRLink fingerprint, or mount/rollback policy has changed. Begin at 200 Mbps for the first 10-bit test rather than changing both variables at once. The same client binary patch changes only the output FourCC. Capture P010 or Q10C is probed read-only on the verified client context when permitted; enumeration alone is not proof of the active format, and bitstream/decoder capture verification does not prove rendered pixel precision. The 480 Mbps and 10-bit paired trials remain experimentally unverified on the headset.
