# Stock Steam Frame 7.2 AV1 investigation (offline only)

This is an isolated diagnostic path, **not** a replacement for the old paired AV1 trial. The old trial remains pinned to its original 6.18 build; do not override its checks.

## Observed device and client

- Kernel: `7.2.0-g72c2485b7cd2`.
- Stock module: `qcom_iris`, installed as `kernel/drivers/media/platform/qcom/iris/qcom-iris.ko`.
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

## Validation and next steps

Locally verified the candidate against the user's uploaded executable, including refusal of mismatched input and existing output. Only six bytes across the two instructions change. Compiled the helper on a Linux x86-64 host, encoded 90-frame 512x512 AV1 Main 8-bit and Main 10-bit IVF clips using libaom, and verified the helper's input inspection; no Frame hardware device was opened there.

The stock driver must actually decode before working on the paired session: collect the driver fingerprint, test 8-bit and 10-bit decode/capture separately, evaluate temporary client binding and restore, and test host bridge/Frame presentation. The existing paired host adapter is 8-bit only. Keep live AV1 disabled on 7.2 until that review passes. No 1 Gbps streaming or live 10-bit support is enabled by this change.
