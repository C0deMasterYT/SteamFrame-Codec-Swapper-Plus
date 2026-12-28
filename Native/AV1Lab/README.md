# Experimental AV1 / Main10 encoder lab

This is an isolated NVIDIA NVENC 12.1 backend. It does not replace or load into the production SDK 11.1 H.264/HEVC helper, and it is not exposed as a regular tray-menu codec.

## What is implemented

- AV1 Main encoding using the NVENC 12.1 API.
- 8-bit BGRA and NV12 input.
- 10-bit AV1 output from 8-bit input where the GPU advertises the required conversion capability.
- Native 10-bit P010 input to 10-bit AV1 output.
- Runtime AV1 dimensions and 10-bit capability checks; unsupported configurations fail closed.
- Low-delay P2 ULL configuration, no B-frames/lookahead/padding, keyframe control and bitrate reconfiguration.
- A separate SDK 11.1-facing SteamVR function-table bridge for the experimental 8-bit paired AV1 trial.

The 10-bit path is implemented in the direct backend: it sets the AV1 output bit depth and, for P010 input, the input bit depth independently. It also selects the matching NVENC input buffer format rather than treating a P010 surface as ordinary NV12.

## Build

From the repository root in Windows PowerShell:

```powershell
.\Native\AV1Lab\build.ps1
```

Requires Windows x64, Visual Studio C++ Build Tools, a Windows SDK, and an NVIDIA driver with NVENC. Output is written to `artifacts\AV1Lab\backend\`.

For the standalone CMake project:

```powershell
cmake -S Native/AV1Lab -B Native/AV1Lab/build
cmake --build Native/AV1Lab/build --config Release
ctest --test-dir Native/AV1Lab/build -C Release --output-on-failure
```

## Test the GPU capabilities

```powershell
.\artifacts\AV1Lab\backend\codec_caps.exe
```

The capability utility queries H.264, HEVC and AV1, including maximum dimensions and 10-bit encode support. The value is read from the active encoder/driver, not guessed from the GPU name.

## Test Main10

`backend_test.exe` renders a moving BGRA8 test texture and requests a 10-bit AV1 output bitstream:

```powershell
.\artifacts\AV1Lab\backend\backend_test.exe 1920 1080 600 file 10 100
```

`surface_test.exe` exercises planar NV12 or P010 input surfaces:

```powershell
.\artifacts\AV1Lab\backend\surface_test.exe p010
```

The P010 test submits genuine 10-bit input pixels and requests 10-bit AV1 output. It writes `surface-p010.ivf` and prints completion/error counts. The unpaced surface test is an encoder/API check; it is not a real-time 120 Hz result. Decode the generated clip independently to check the bitstream on your playback stack.

## Experimental SteamVR bridge

The legacy bridge translates the audited SDK 11.1 caller structures to NVENC 12.1 and uses a separate encoder session. It is intentionally isolated because the production helper uses different structure sizes and QP-map offsets. It defaults to 8-bit AV1 Main. The stock 7.2 experiment can request 10-bit AV1 Main output from 8-bit SteamVR input; this does not establish native 10-bit input or presentation.

The Frame-side decoder/client work is not automatically installed by this backend. Do not replace Frame kernel modules or client files based only on a successful PC encode. A real headset trial needs a matching Frame build, explicit rollback, exact decoder/client negotiation, 10-bit capture/format tests, and sustained stream/presentation validation.

### Stock 7.2 paired-profile GPU smoke tests (no headset required)

After running `Native/AV1Lab/build.ps1`, run these from the repository root with SteamVR closed:

```powershell
.\artifacts\AV1Lab\backend\legacy_gpu_test.exe async stock72 90
.\artifacts\AV1Lab\backend\legacy_gpu_test.exe async stock72-bgra 90
```

Each submits 120 asynchronous AV1 frames at 1024x4096, nominal 90 FPS, using a 100 Mbps ceiling, NV12 or BGRA input, the translated HEVC QP map, and per-frame measured-throughput reconfiguration requests with real bitrate changes. They also deliberately request legacy HEVC external motion hints and sequence-header output on subsequent pictures. The AV1 translator must disable the hint flag and candidate counts at initialization and reconfiguration, since it does not forward the HEVC-specific hint buffers. They run without injection or any Frame changes. The test is not a paced throughput or VR presentation guarantee. The first failing NVENC API, immediate driver diagnostic, and relevant frame/map fields are reported; identical effective reconfigure requests are skipped without suppressing real changes or forced IDRs.
### Optional keyframe-interval A/B test

The successful 100 Mbps/90 FPS stock72 profile retains its one-second GOP by default. Launch the Windows tray application from a PowerShell session with `$env:CODECSWAPPER_AV1_GOP_SECONDS = '3'` to request a three-second (270-frame at 90 FPS) GOP for the stock AV1 session only. Remove that environment variable and relaunch for the baseline. No VBV, bitrate, QP-map, or network policy change accompanies this experiment. The identity response verifies the requested GOP, and live stats count intra/IDR output and explicit forced-keyframe requests. Longer GOPs can increase loss-recovery time if no explicit recovery request arrives.

Test the alternative independently before trying the Frame:

```powershell
.\artifacts\AV1Lab\backend\legacy_gpu_test.exe async stock72 90 av1 3
```

This sends 300 unpaced frames, with the same HEVC hint isolation and actual bitrate reconfiguration checks. The keyframe counters are observations, not a guarantee that the host will not request earlier IDRs.
## Known constraints

- The backend's average/peak budget and AV1 level are validated independently; the configured target is not a guaranteed delivered bitrate.
- The known-good packed Steam Frame trial profile is 8-bit; 10-bit output remains experimental.
- The existing SteamVR patch is hash-pinned and still capped at 500 Mbps. No 1 Gbps patch is included.
- AV1 quality-map translation from the legacy HEVC foveation map remains provisional; it is not a calibrated quality equivalence.
- The direct P010/10-bit encoder path is not the same as end-to-end 10-bit Frame capture, decode, display or transport.

See [the AV1 lab guide](../../docs/av1-lab.md) for the exact scope and test commands.
 
### Stock72 bitrate ceiling A/B (superseded by Level 6.1 bounds below)

The tray's stock 7.2 AV1 menu now offers 100, 150 and 200 Mbps ceilings (200 selected on launch). Legacy AV1 still starts at 100 Mbps. Select 100 for the previously confirmed baseline. The 90 FPS, 1024x4096 profile, 1-second default GOP, 1-frame VBV policy and dynamic downward rate adjustment remain unchanged. The encoder identity must report the requested average and peak budgets before the service reports ready. The higher ceilings are experiments, not verified transport or decoder throughput.

Before attempting 200 Mbps on the headset, run `legacy_gpu_test.exe async stock72 90 av1 1 200` (or substitute 150 or 100). This exercises the selected ceiling and reconfiguration at 80% of it; it is not a paced link test.

### Stock 7.2 Level 6.1 and 10-bit output trial

The stock decoder advertises AV1 Main through level 6.1. Its High-tier bitrate maximum is 480 Mbps (AV1 specification Annex A); 500 Mbps would require a higher level. The tray now defaults to the user-confirmed 200 Mbps / 8-bit / 90 Hz baseline. Select 300, 400 or 480 Mbps separately from 8/10-bit output. No higher bitrate is verified on the device yet. The legacy AV1 installation remains limited to 200 Mbps and 8-bit.

The legacy bridge keeps SteamVR's 8-bit input allocation, preserves the HEVC-facing 10-bit cap suppression, checks the actual NVENC AV1 10-bit encode capability, sets input depth 8 and independently sets output depth 10. It rejects unexpected source formats for the 10-bit experiment, preserves the one-frame VBV, hint isolation, QP-map and GOP behavior, and records the depth actually signalled in Main-profile sequence OBUs without saving stream content. It does not create a native P010 source or promise a 10-bit display. Upsampling 8-bit input cannot recover lost source gradations.

Run the GPU smoke test independently with SteamVR closed after building:

```powershell
.\artifacts\AV1Lab\backend\legacy_gpu_test.exe async stock72 90 av1 1 480 8
.\artifacts\AV1Lab\backend\legacy_gpu_test.exe async stock72 90 av1 1 200 10
```

The latter should report input_bit_depth=8, output_bit_depth=10, bitstream_bit_depth=10. It writes a local IVF suitable for independent ffprobe inspection. These are unpaced synthetic tests, not proof of live transport. The live 10-bit trial also checks the stock capture capabilities and uses a read-only VIDIOC_G_FMT on a duplicated, verified VRLink decoder fd when accessible. A known 8-bit capture context waits for source change; an inaccessible context is labelled unverified rather than asserted to be 10-bit.
