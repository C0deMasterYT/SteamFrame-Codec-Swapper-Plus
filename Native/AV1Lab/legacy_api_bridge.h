#pragma once
#include "av1_backend.h"
#ifdef __cplusplus
extern "C" {
#endif
// Isolated SDK 11.1 -> 12.1 function table. Not an installed/injected hook.
// Paired trial: HEVC-facing queries, AV1 Main output from 8-bit host surfaces.
AV1_API int AV1_CALL Av1CreateLegacyFunctionTable(void* sdk11_table, uint32_t bytes,
                                                uint32_t average_bps, uint32_t peak_bps);
// Explicit lab target; immutable while any encoder session is open. No filler.
AV1_API int AV1_CALL Av1ConfigureLegacyBudget(uint32_t average_bps, uint32_t peak_bps,
                                            uint32_t fixed_target);
AV1_API int AV1_CALL Av1ConfigureLegacyRate(uint32_t fps);
AV1_API int AV1_CALL Av1ConfigureLegacyCodec(uint32_t codec); // 1 AV1, 2 H.264
AV1_API int AV1_CALL Av1ConfigureLegacyGopSeconds(uint32_t seconds);
AV1_API int AV1_CALL Av1ConfigureLegacyOutputDepth(uint32_t bit_depth);
#define AV1_LEVEL61_HIGH_MAX_BPS 480000000u
#define AV1_TRIAL_CONFIG_VERSION 6u
#define AV1_TRIAL_IDENTITY_VERSION 4u
typedef struct Av1TrialConfig {
 uint32_t size,version,average_bps,peak_bps,fixed_target,fps,codec,gop_seconds,output_bit_depth;
 uint32_t preset,vbv_frames,multipass,cbr;
} Av1TrialConfig;
AV1_API int AV1_CALL Av1ConfigureEncoderOptions(const Av1TrialConfig* config);
typedef struct Av1TrialIdentity { uint32_t size,version,codec,fps,average_bps,peak_bps,gop_seconds,gop_frames,input_bit_depth,output_bit_depth,preset,vbv_frames,multipass,cbr; } Av1TrialIdentity;
AV1_API int AV1_CALL Av1GetLegacyIdentity(Av1TrialIdentity*);
#define AV1_BRIDGE_STATS_VERSION 5u
typedef struct Av1BridgeStats {
 uint32_t size,version;
 uint64_t tables,opens,initializes,encodes,locks,bytes,errors,reconfigures;
 uint32_t width,height,average_bps,peak_bps,last_status;
 uint32_t initialize_attempts,initialize_status,source_fps_num,source_fps_den,source_async;
 char initialize_error[192];
 uint64_t encode_errors,reconfigure_errors,lock_errors,reconfigure_driver_calls,reconfigure_skips;
 uint32_t failure_status,failure_width,failure_height,failure_pitch,failure_flags,failure_frame_index,
          failure_buffer_format,failure_source_map_entries,failure_translated_map_entries,
          failure_rate_num,failure_rate_den,failure_reset,failure_force_idr;
 char failure_api[48],failure_detail[256];
 uint32_t source_external_me_hints,effective_external_me_hints,
          reconfigure_source_external_me_hints,reconfigure_effective_external_me_hints;
 uint64_t keyframe_locks,last_keyframe_lock,last_keyframe_interval_locks,picture_force_idr_requests,
          reconfigure_force_idr_requests,reconfigure_reset_requests;
 uint32_t last_picture_type,last_frame_avg_qp,last_frame_bytes;
 uint32_t input_bit_depth,output_bit_depth,bitstream_bit_depth,last_source_buffer_format;
} Av1BridgeStats;
AV1_API int AV1_CALL Av1GetLegacyBridgeStats(Av1BridgeStats*);
#ifdef __cplusplus
}
#endif


