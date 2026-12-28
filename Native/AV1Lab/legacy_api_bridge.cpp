#define AV1_BACKEND_BUILD
#define NOMINMAX
#include <windows.h>
#include <algorithm>
#include <cstring>
#include <mutex>
#include <unordered_map>
#include <vector>
#include "nvEncodeAPI12.h"
#include "legacy_api_bridge.h"
#include "legacy_picture.h"
#include "av1_sequence_depth.h"

namespace {
constexpr uint32_t old_common=0x7101000b,old_table=0x7102000b;
constexpr uint32_t old_init=0xf105000b,old_config=0xf107000b,old_preset=0xf104000b;
constexpr uint32_t old_reconfigure=0xf101000b,old_register=0x7103000b,old_map=0x7104000b;
static_assert(sizeof(NV_ENCODE_API_FUNCTION_LIST)==2552);
static_assert(sizeof(NV_ENC_INITIALIZE_PARAMS)==1808);
static_assert(sizeof(NV_ENC_CONFIG)==3584);
static_assert(sizeof(NV_ENC_REGISTER_RESOURCE)==1536);
static_assert(sizeof(NV_ENC_MAP_INPUT_RESOURCE)==1544);
static_assert(sizeof(NV_ENC_CREATE_BITSTREAM_BUFFER)==776);
static_assert(sizeof(NV_ENC_EVENT_PARAMS)==1544);
static_assert(sizeof(NV_ENC_SEQUENCE_PARAM_PAYLOAD)==1544);
NV_ENCODE_API_FUNCTION_LIST api{};
HMODULE module=nullptr;
std::mutex mutex;
uint32_t requested_average=100000000,requested_peak=115000000;
bool requested_fixed=false;
uint32_t requested_fps=120;
uint32_t requested_gop_seconds=1;
uint32_t requested_codec=1;
uint32_t requested_output_depth=8;
uint32_t encoder_preset=2,vbv_frames=1,multipass=0,cbr=0;
GUID preset_guid(){
 const GUID presets[]={NV_ENC_PRESET_P1_GUID,NV_ENC_PRESET_P2_GUID,NV_ENC_PRESET_P3_GUID,NV_ENC_PRESET_P4_GUID,
                       NV_ENC_PRESET_P5_GUID,NV_ENC_PRESET_P6_GUID,NV_ENC_PRESET_P7_GUID};
 return presets[encoder_preset-1];
}
bool valid_budget(uint32_t average,uint32_t peak){
 const uint32_t average_limit=requested_codec==2?500000000u:AV1_LEVEL61_HIGH_MAX_BPS;
 const uint32_t peak_limit=requested_codec==2?500000000u:AV1_LEVEL61_HIGH_MAX_BPS;
 return average>=1000000&&average<=average_limit&&peak>=average&&peak<=peak_limit;
}
GUID codec_guid(){return requested_codec==2?NV_ENC_CODEC_H264_GUID:NV_ENC_CODEC_AV1_GUID;}
Av1BridgeStats stats{sizeof(Av1BridgeStats),AV1_BRIDGE_STATS_VERSION};
struct State {
 uint32_t width=0,height=0;
 std::unordered_map<void*,std::vector<int8_t>> maps;
 // The host reconfigures before every frame; the codec preset is fixed per session.
 bool baseline_ready=false;
 NV_ENC_CONFIG baseline{};
 NV_ENC_INITIALIZE_PARAMS active_init{};
 NV_ENC_CONFIG active_config{};
};
std::unordered_map<void*,State> sessions;

// First failure is immutable for this trial. Capture the immediate driver
// error string before another API call overwrites it. Never record pointers.
void failure_locked(void* encoder,const char* operation,NVENCSTATUS status,const char* local_reason=nullptr,
                    const Av1LegacyPicture* pic=nullptr,uint32_t translated_entries=0,
                    const NV_ENC_RECONFIGURE_PARAMS* reinit=nullptr){
 ++stats.errors;stats.last_status=status;
 if(stats.failure_api[0])return;
 stats.failure_status=status;strncpy_s(stats.failure_api,operation,_TRUNCATE);
 const char* detail=local_reason;
 if(!detail&&api.nvEncGetLastErrorString)detail=api.nvEncGetLastErrorString(encoder);
 if(detail)strncpy_s(stats.failure_detail,detail,_TRUNCATE);
 if(pic){stats.failure_width=pic->width;stats.failure_height=pic->height;stats.failure_pitch=pic->pitch;
  stats.failure_flags=pic->flags;stats.failure_frame_index=pic->frame_index;stats.failure_buffer_format=pic->buffer_format;
  stats.failure_source_map_entries=pic->hevc_map_entries;stats.failure_translated_map_entries=translated_entries;}
 if(reinit){const auto& rate=reinit->reInitEncodeParams;stats.failure_width=rate.encodeWidth;stats.failure_height=rate.encodeHeight;
  stats.failure_rate_num=rate.frameRateNum;stats.failure_rate_den=rate.frameRateDen;
  stats.failure_reset=reinit->resetEncoder;stats.failure_force_idr=reinit->forceIDR;}
}
void remember_config(State& state,const NV_ENC_INITIALIZE_PARAMS& init,const NV_ENC_CONFIG& config){
 state.active_init=init;state.active_init.encodeConfig=nullptr;state.active_config=config;
}
bool unchanged_config(const State& state,NV_ENC_INITIALIZE_PARAMS init,const NV_ENC_CONFIG& config){
 // Compare the normalized effective parameters, not the legacy host's
 // variable measured frame rate or the address of a temporary config.
 init.encodeConfig=nullptr;
 return memcmp(&state.active_init,&init,sizeof(init))==0&&memcmp(&state.active_config,&config,sizeof(config))==0;
}

template<class T> bool upgrade(const T* source,T& copy,uint32_t old,uint32_t modern){
 if(!source||source->version!=old)return false;
 copy=*source;copy.version=modern;return true;
}

NVENCSTATUS NVENCAPI open(NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS* source,void** output){
 NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS copy{};
 if(!output||!upgrade(source,copy,old_common,NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER))return NV_ENC_ERR_INVALID_VERSION;
 if(copy.deviceType!=NV_ENC_DEVICE_TYPE_DIRECTX)return NV_ENC_ERR_UNSUPPORTED_DEVICE;
 copy.apiVersion=NVENCAPI_VERSION;
 const auto status=api.nvEncOpenEncodeSessionEx(&copy,output);
 {std::lock_guard<std::mutex> lock(mutex);stats.last_status=status;
  if(status==NV_ENC_SUCCESS){sessions.emplace(*output,State{});++stats.opens;}else ++stats.errors;}
 return status;
}
NVENCSTATUS NVENCAPI caps(void* encoder,GUID codec,NV_ENC_CAPS_PARAM* source,int* output){
 NV_ENC_CAPS_PARAM copy{};
 if(!upgrade(source,copy,old_common,NV_ENC_CAPS_PARAM_VER))return NV_ENC_ERR_INVALID_VERSION;
 // SteamVR still calls this SDK-11 table as a HEVC encoder and requires its
 // constrained-slice capability. Preserve that legacy capability view; our
 // codec-specific initializer separately validates the actual H.264/AV1
 // configuration. AV1 does not expose HEVC's constrained-slice cap.
 const auto result=api.nvEncGetEncodeCaps(encoder,codec,&copy,output);
 if(result==NV_ENC_SUCCESS&&output&&(copy.capsToQuery==NV_ENC_CAPS_SUPPORT_10BIT_ENCODE||
    copy.capsToQuery==NV_ENC_CAPS_NUM_MAX_BFRAMES||copy.capsToQuery==NV_ENC_CAPS_SUPPORT_LOOKAHEAD))*output=0;
 // SteamVR initializes at the advertised maximum before choosing the packed
 // stream layout. Bound that allocation to the exact paired decoder trial.
 if(result==NV_ENC_SUCCESS&&output&&copy.capsToQuery==NV_ENC_CAPS_WIDTH_MAX)*output=std::min(*output,requested_codec==2?1024:1536);
 if(result==NV_ENC_SUCCESS&&output&&copy.capsToQuery==NV_ENC_CAPS_HEIGHT_MAX)*output=std::min(*output,requested_codec==2?4096:6144);
 return result;
}
NVENCSTATUS preset_common(void* encoder,GUID codec,GUID preset,NV_ENC_TUNING_INFO tuning,NV_ENC_PRESET_CONFIG* source,bool extended){
 if(!source||source->version!=old_preset||source->presetCfg.version!=old_config)return NV_ENC_ERR_INVALID_VERSION;
 NV_ENC_PRESET_CONFIG copy{};copy.version=NV_ENC_PRESET_CONFIG_VER;copy.presetCfg.version=NV_ENC_CONFIG_VER;
 auto status=extended?api.nvEncGetEncodePresetConfigEx(encoder,codec,preset,tuning,&copy):
                      api.nvEncGetEncodePresetConfig(encoder,codec,preset,&copy);
 if(status==NV_ENC_SUCCESS){copy.version=old_preset;copy.presetCfg.version=old_config;
  copy.presetCfg.rcParams.version=old_common;*source=copy;}
 return status;
}
NVENCSTATUS NVENCAPI preset_ex(void* e,GUID c,GUID p,NV_ENC_TUNING_INFO t,NV_ENC_PRESET_CONFIG* s){return preset_common(e,c,p,t,s,true);}
NVENCSTATUS NVENCAPI preset(void* e,GUID c,GUID p,NV_ENC_PRESET_CONFIG* s){return preset_common(e,c,p,NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY,s,false);}

bool session_baseline(void* encoder,NV_ENC_CONFIG& output){
 {std::lock_guard<std::mutex> lock(mutex);auto found=sessions.find(encoder);
  if(found!=sessions.end()&&found->second.baseline_ready){output=found->second.baseline;return true;}}
 NV_ENC_PRESET_CONFIG baseline{};baseline.version=NV_ENC_PRESET_CONFIG_VER;baseline.presetCfg.version=NV_ENC_CONFIG_VER;
 if(api.nvEncGetEncodePresetConfigEx(encoder,codec_guid(),preset_guid(),
    NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY,&baseline)!=NV_ENC_SUCCESS)return false;
 output=baseline.presetCfg;
 std::lock_guard<std::mutex> lock(mutex);auto found=sessions.find(encoder);
 if(found!=sessions.end()){found->second.baseline=output;found->second.baseline_ready=true;}
 return true;
}
bool configure(void* encoder,const NV_ENC_INITIALIZE_PARAMS& source,NV_ENC_INITIALIZE_PARAMS& init,NV_ENC_CONFIG& config){
 if(source.version!=old_init||!source.encodeConfig||source.encodeConfig->version!=old_config||
    !source.frameRateDen||uint64_t(source.frameRateNum)!=uint64_t(source.frameRateDen)*requested_fps||
    source.encodeWidth<128||source.encodeHeight<128||source.encodeWidth>(requested_codec==2?1024u:1536u)||source.encodeHeight>(requested_codec==2?4096u:6144u))return false;
 NV_ENC_CONFIG baseline{};
 if(!session_baseline(encoder,baseline))return false;
 init=source;config=baseline;
 init.version=NV_ENC_INITIALIZE_PARAMS_VER;config.version=NV_ENC_CONFIG_VER;
 init.encodeGUID=codec_guid();init.presetGUID=preset_guid();
 init.tuningInfo=NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY;init.enablePTD=1;init.enableMEOnlyMode=0;
 // The legacy HEVC caller may enable external motion-estimation hints
 // and supply 16x16/8x8 candidates. AV1 expects a different superblock
 // hint representation, and our picture translation deliberately does
 // not forward the HEVC hint buffers. Disable the matching initialization
 // flag and zero all candidate counts on both init and reconfigure.
 // Leave the independently tested H.264 route unchanged.
 if(requested_codec==1){
  init.enableExternalMEHints=0;
  memset(init.maxMEHintCountsPerBlock,0,sizeof(init.maxMEHintCountsPerBlock));
 }

 init.encodeConfig=&config;config.profileGUID=requested_codec==2?NV_ENC_H264_PROFILE_HIGH_GUID:NV_ENC_AV1_PROFILE_MAIN_GUID;
 config.frameIntervalP=1;config.gopLength=requested_fps*(requested_codec==1?requested_gop_seconds:1);
 auto& rc=config.rcParams;rc.version=NV_ENC_RC_PARAMS_VER;rc.rateControlMode=cbr?NV_ENC_PARAMS_RC_CBR:NV_ENC_PARAMS_RC_VBR;
 rc.averageBitRate=requested_fixed?requested_average:std::min(source.encodeConfig->rcParams.averageBitRate,requested_average);
 if(rc.averageBitRate<1000000)rc.averageBitRate=requested_average;
 rc.maxBitRate=requested_fixed?requested_peak:std::min(std::max(source.encodeConfig->rcParams.maxBitRate,rc.averageBitRate),requested_peak);
 if(cbr)rc.maxBitRate=rc.averageBitRate;
 rc.vbvBufferSize=static_cast<uint32_t>(uint64_t(rc.averageBitRate)*vbv_frames/requested_fps);rc.vbvInitialDelay=0;
 rc.enableLookahead=0;rc.lookaheadDepth=0;rc.enableAQ=0;rc.enableTemporalAQ=0;
 rc.enableMinQP=0;rc.enableMaxQP=0;rc.enableInitialRCQP=0;
 rc.multiPass=static_cast<NV_ENC_MULTI_PASS>(multipass);rc.zeroReorderDelay=1;rc.qpMapMode=NV_ENC_QP_MAP_DELTA;
 if(requested_codec==2){
  auto& h264=config.encodeCodecConfig.h264Config;
  h264.level=requested_average>200000000?NV_ENC_LEVEL_AUTOSELECT:NV_ENC_LEVEL_H264_52;
  h264.idrPeriod=requested_fps;h264.chromaFormatIDC=1;
  // Advertise the actual small DPB. Without VUI bitstream restrictions, the
  // Frame driver derives 18 capture buffers from level 6.1; VRLink has only
  // 16 backing surfaces and repeatedly fails QBUF at index 16.
  h264.maxNumRefFrames=3;h264.h264VUIParameters.bitstreamRestrictionFlag=1;
  // At high bitrates CABAC entropy decoding stalls before pixel throughput
  // is exhausted. CAVLC passed the paired 400-Mbps/90-Hz hardware test.
  if(requested_average>200000000)h264.entropyCodingMode=NV_ENC_H264_ENTROPY_CODING_MODE_CAVLC;
  h264.repeatSPSPPS=1;h264.disableSPSPPS=0;h264.outputAUD=1;h264.enableFillerDataInsertion=0;
  h264.sliceMode=3;h264.sliceModeData=1;
 }else{
  auto& av1=config.encodeCodecConfig.av1Config;
  av1.level=NV_ENC_LEVEL_AV1_61;av1.tier=NV_ENC_TIER_AV1_1;av1.idrPeriod=config.gopLength;
  av1.repeatSeqHdr=1;av1.enableBitstreamPadding=0;av1.inputPixelBitDepthMinus8=0;av1.pixelBitDepthMinus8=requested_output_depth-8;
 }
 return true;
}
NVENCSTATUS NVENCAPI initialize(void* encoder,NV_ENC_INITIALIZE_PARAMS* source){
 if(!source)return NV_ENC_ERR_INVALID_PTR;
 {std::lock_guard<std::mutex> lock(mutex);++stats.initialize_attempts;
  stats.width=source->encodeWidth;stats.height=source->encodeHeight;
  stats.source_fps_num=source->frameRateNum;stats.source_fps_den=source->frameRateDen;
  stats.source_async=source->enableEncodeAsync;stats.source_external_me_hints=source->enableExternalMEHints;}
 NV_ENC_INITIALIZE_PARAMS copy{};NV_ENC_CONFIG config{};
 if(requested_codec==1&&requested_output_depth==10){
  NV_ENC_CAPS_PARAM capability{};capability.version=NV_ENC_CAPS_PARAM_VER;capability.capsToQuery=NV_ENC_CAPS_SUPPORT_10BIT_ENCODE;int supported=0;
  if(!api.nvEncGetEncodeCaps||api.nvEncGetEncodeCaps(encoder,NV_ENC_CODEC_AV1_GUID,&capability,&supported)!=NV_ENC_SUCCESS||!supported){
   std::lock_guard<std::mutex> lock(mutex);stats.initialize_status=NV_ENC_ERR_UNSUPPORTED_PARAM;
   strcpy_s(stats.initialize_error,"AV1 10-bit encode capability unavailable");
   failure_locked(encoder,"bridge_initialize",NV_ENC_ERR_UNSUPPORTED_PARAM,stats.initialize_error);return NV_ENC_ERR_UNSUPPORTED_PARAM;
  }
 }
 if(!configure(encoder,*source,copy,config)){
  std::lock_guard<std::mutex> lock(mutex);stats.initialize_status=NV_ENC_ERR_INVALID_PARAM;
  strcpy_s(stats.initialize_error,"Source layout/rate/dimensions or paired-codec preset rejected");
  failure_locked(encoder,"bridge_initialize",NV_ENC_ERR_INVALID_PARAM,stats.initialize_error);
  return NV_ENC_ERR_INVALID_PARAM;
 }
 {std::lock_guard<std::mutex> lock(mutex);stats.effective_external_me_hints=copy.enableExternalMEHints;}
 const auto status=api.nvEncInitializeEncoder(encoder,&copy);
 {std::lock_guard<std::mutex> lock(mutex);stats.last_status=status;
  stats.initialize_status=status;stats.initialize_error[0]=0;
  if(status!=NV_ENC_SUCCESS&&api.nvEncGetLastErrorString){const auto* error=api.nvEncGetLastErrorString(encoder);
   if(error)strncpy_s(stats.initialize_error,error,_TRUNCATE);}
  if(status==NV_ENC_SUCCESS){auto found=sessions.find(encoder);if(found==sessions.end())return NV_ENC_ERR_INVALID_ENCODERDEVICE;
   found->second.width=copy.encodeWidth;found->second.height=copy.encodeHeight;remember_config(found->second,copy,config);
   ++stats.initializes;stats.width=copy.encodeWidth;stats.height=copy.encodeHeight;
   stats.input_bit_depth=8;stats.output_bit_depth=requested_codec==1?requested_output_depth:8;stats.bitstream_bit_depth=0;
   stats.average_bps=config.rcParams.averageBitRate;stats.peak_bps=config.rcParams.maxBitRate;}else failure_locked(encoder,"nvEncInitializeEncoder",status,stats.initialize_error);}
 return status;
}
NVENCSTATUS NVENCAPI reconfigure(void* encoder,NV_ENC_RECONFIGURE_PARAMS* source){
 NV_ENC_RECONFIGURE_PARAMS copy{};NV_ENC_CONFIG config{};
 {std::lock_guard<std::mutex> lock(mutex);++stats.reconfigures;}
 auto reject=[&](NVENCSTATUS status,const char* detail){std::lock_guard<std::mutex> lock(mutex);
  ++stats.reconfigure_errors;failure_locked(encoder,"bridge_reconfigure",status,detail,nullptr,0,source&&source->version==old_reconfigure?source:nullptr);return status;};
 if(!upgrade(source,copy,old_reconfigure,NV_ENC_RECONFIGURE_PARAMS_VER))
  return reject(NV_ENC_ERR_INVALID_VERSION,"Unsupported legacy reconfigure structure");
 // Preserve the nominal stream rate instead of treating measured
 // throughput samples as requested codec frame-rate changes.
 auto requested=source->reInitEncodeParams;
 bool valid=false;
 {std::lock_guard<std::mutex> lock(mutex);auto found=sessions.find(encoder);
  valid=found!=sessions.end()&&found->second.width&&requested.frameRateDen&&
     uint64_t(requested.frameRateNum)>=uint64_t(requested.frameRateDen)&&
     uint64_t(requested.frameRateNum)<=uint64_t(requested.frameRateDen)*1000;}
 if(!valid)return reject(NV_ENC_ERR_INVALID_PARAM,"Uninitialized session or invalid measured cadence");
 requested.frameRateNum=requested_fps;requested.frameRateDen=1;
 if(!configure(encoder,requested,copy.reInitEncodeParams,config))
  return reject(NV_ENC_ERR_INVALID_PARAM,"Normalized encoder configuration rejected by bridge");
 std::lock_guard<std::mutex> lock(mutex);
 stats.reconfigure_source_external_me_hints=source->reInitEncodeParams.enableExternalMEHints;
 stats.reconfigure_effective_external_me_hints=copy.reInitEncodeParams.enableExternalMEHints;
 if(copy.forceIDR)++stats.reconfigure_force_idr_requests;
 if(copy.resetEncoder)++stats.reconfigure_reset_requests;
 auto found=sessions.find(encoder);
 if(found==sessions.end()){++stats.reconfigure_errors;failure_locked(encoder,"bridge_reconfigure",NV_ENC_ERR_INVALID_ENCODERDEVICE,"Encoder session disappeared",nullptr,0,source);return NV_ENC_ERR_INVALID_ENCODERDEVICE;}
 // SteamVR sends a throughput update before almost every frame. AV1 need
 // not reinitialize an identical effective config. Preserve all real rate,
 // layout, forced-keyframe and encoder-reset changes.
 if(requested_codec==1&&!copy.resetEncoder&&!copy.forceIDR&&unchanged_config(found->second,copy.reInitEncodeParams,config)){
  ++stats.reconfigure_skips;stats.last_status=NV_ENC_SUCCESS;return NV_ENC_SUCCESS;
 }
 ++stats.reconfigure_driver_calls;
 const auto status=api.nvEncReconfigureEncoder(encoder,&copy);
 stats.last_status=status;
 if(status!=NV_ENC_SUCCESS){++stats.reconfigure_errors;failure_locked(encoder,"nvEncReconfigureEncoder",status,nullptr,nullptr,0,source);}
 else {stats.width=copy.reInitEncodeParams.encodeWidth;stats.height=copy.reInitEncodeParams.encodeHeight;
  found->second.width=stats.width;found->second.height=stats.height;
  remember_config(found->second,copy.reInitEncodeParams,config);
  stats.average_bps=config.rcParams.averageBitRate;stats.peak_bps=config.rcParams.maxBitRate;}
 return status;
}
NVENCSTATUS NVENCAPI create_output(void* encoder,NV_ENC_CREATE_BITSTREAM_BUFFER* source){
 NV_ENC_CREATE_BITSTREAM_BUFFER copy{};
 if(!upgrade(source,copy,old_common,NV_ENC_CREATE_BITSTREAM_BUFFER_VER))return NV_ENC_ERR_INVALID_VERSION;
 const auto status=api.nvEncCreateBitstreamBuffer(encoder,&copy);
 if(status==NV_ENC_SUCCESS)source->bitstreamBuffer=copy.bitstreamBuffer;
 return status;
}
NVENCSTATUS NVENCAPI register_resource(void* encoder,NV_ENC_REGISTER_RESOURCE* source){
 NV_ENC_REGISTER_RESOURCE copy{};
 if(!upgrade(source,copy,old_register,NV_ENC_REGISTER_RESOURCE_VER))return NV_ENC_ERR_INVALID_VERSION;
 const auto status=api.nvEncRegisterResource(encoder,&copy);
 if(status==NV_ENC_SUCCESS)source->registeredResource=copy.registeredResource;
 return status;
}
NVENCSTATUS NVENCAPI map_resource(void* encoder,NV_ENC_MAP_INPUT_RESOURCE* source){
 NV_ENC_MAP_INPUT_RESOURCE copy{};
 if(!upgrade(source,copy,old_map,NV_ENC_MAP_INPUT_RESOURCE_VER))return NV_ENC_ERR_INVALID_VERSION;
 const auto status=api.nvEncMapInputResource(encoder,&copy);
 if(status==NV_ENC_SUCCESS){source->mappedResource=copy.mappedResource;source->mappedBufferFmt=copy.mappedBufferFmt;}
 return status;
}
NVENCSTATUS event_common(void* encoder,NV_ENC_EVENT_PARAMS* source,bool registration){
 NV_ENC_EVENT_PARAMS copy{};
 if(!upgrade(source,copy,old_common,NV_ENC_EVENT_PARAMS_VER))return NV_ENC_ERR_INVALID_VERSION;
 return registration?api.nvEncRegisterAsyncEvent(encoder,&copy):api.nvEncUnregisterAsyncEvent(encoder,&copy);
}
NVENCSTATUS NVENCAPI register_event(void* e,NV_ENC_EVENT_PARAMS* p){return event_common(e,p,true);}
NVENCSTATUS NVENCAPI unregister_event(void* e,NV_ENC_EVENT_PARAMS* p){return event_common(e,p,false);}
NVENCSTATUS NVENCAPI sequence(void* encoder,NV_ENC_SEQUENCE_PARAM_PAYLOAD* source){
 NV_ENC_SEQUENCE_PARAM_PAYLOAD copy{};
 if(!upgrade(source,copy,old_common,NV_ENC_SEQUENCE_PARAM_PAYLOAD_VER))return NV_ENC_ERR_INVALID_VERSION;
 return api.nvEncGetSequenceParams(encoder,&copy);
}
NVENCSTATUS NVENCAPI encode(void* encoder,NV_ENC_PIC_PARAMS* source){
 Av1LegacyPicture view{sizeof(Av1LegacyPicture),1};
 if(Av1ReadLegacyPicture(source,3344,&view)){std::lock_guard<std::mutex> lock(mutex);++stats.encodes;++stats.encode_errors;
  failure_locked(encoder,"bridge_encode",NV_ENC_ERR_INVALID_VERSION,"Unsupported legacy picture structure");return NV_ENC_ERR_INVALID_VERSION;}
 NV_ENC_PIC_PARAMS copy{};copy.version=NV_ENC_PIC_PARAMS_VER;
 copy.inputWidth=view.width;copy.inputHeight=view.height;copy.inputPitch=view.pitch;
 copy.encodePicFlags=view.flags;copy.frameIdx=view.frame_index;copy.inputTimeStamp=view.timestamp;copy.inputDuration=view.duration;
 copy.inputBuffer=view.input;copy.outputBitstream=view.output;copy.completionEvent=view.completion_event;
 copy.bufferFmt=static_cast<NV_ENC_BUFFER_FORMAT>(view.buffer_format);copy.pictureStruct=static_cast<NV_ENC_PIC_STRUCT>(view.picture_structure);
 std::lock_guard<std::mutex> lock(mutex);
 ++stats.encodes;
 if(!(view.flags&NV_ENC_PIC_FLAG_EOS)){
  stats.last_source_buffer_format=view.buffer_format;
  if(requested_codec==1&&requested_output_depth==10&&copy.bufferFmt!=NV_ENC_BUFFER_FORMAT_NV12&&copy.bufferFmt!=NV_ENC_BUFFER_FORMAT_ARGB&&copy.bufferFmt!=NV_ENC_BUFFER_FORMAT_ABGR){
   ++stats.encode_errors;failure_locked(encoder,"bridge_encode",NV_ENC_ERR_UNSUPPORTED_PARAM,"10-bit experiment requires 8-bit NV12/ARGB/ABGR source",&view);return NV_ENC_ERR_UNSUPPORTED_PARAM;
  }
 }
 if(copy.encodePicFlags&NV_ENC_PIC_FLAG_FORCEIDR)++stats.picture_force_idr_requests;
 auto found=sessions.find(encoder);if(found==sessions.end()){++stats.encode_errors;failure_locked(encoder,"bridge_encode",NV_ENC_ERR_INVALID_ENCODERDEVICE,"Encoder session not found",&view);return NV_ENC_ERR_INVALID_ENCODERDEVICE;}
 if(view.hevc_delta_map&&!(view.flags&NV_ENC_PIC_FLAG_EOS)){
  const unsigned width=(view.width+31)/32,height=(view.height+31)/32;
  if(!width||!height||view.hevc_map_entries!=width*height){++stats.encode_errors;failure_locked(encoder,"bridge_qp_map",NV_ENC_ERR_INVALID_PARAM,"Unexpected HEVC QP map geometry",&view);return NV_ENC_ERR_INVALID_PARAM;}
  const unsigned block=requested_codec==2?16:64;
  const unsigned columns=(view.width+block-1)/block,rows=(view.height+block-1)/block;
  auto& map=found->second.maps[view.output];map.resize(columns*rows);
  for(unsigned y=0;y<rows;++y)for(unsigned x=0;x<columns;++x){
   if(requested_codec==2){
    map[y*columns+x]=static_cast<int8_t>(std::clamp(int(view.hevc_delta_map[(y/2)*width+x/2]),-51,51));
   }else{
    int minimum=31;
    for(unsigned yy=y*2;yy<std::min(y*2+2,height);++yy)for(unsigned xx=x*2;xx<std::min(x*2+2,width);++xx)
     minimum=std::min(minimum,int(view.hevc_delta_map[yy*width+xx]));
    map[y*columns+x]=static_cast<int8_t>(std::clamp(minimum*4,-128,124));
   }
  }
  // Retain the HEVC 32x32 timing tile at high quality: every H.264 macroblock
  // it covers, or the larger AV1 superblock that contains it.
  if(requested_codec==2){
   for(unsigned y=2*(height-1);y<rows;++y)for(unsigned x=0;x<std::min(2u,columns);++x)map[y*columns+x]=-51;
  }else map[(rows-1)*columns]=-128;
  copy.qpDeltaMap=map.data();copy.qpDeltaMapSize=static_cast<uint32_t>(map.size());
 }
 const auto status=api.nvEncEncodePicture(encoder,&copy);stats.last_status=status;
 if(status!=NV_ENC_SUCCESS&&status!=NV_ENC_ERR_NEED_MORE_INPUT){++stats.encode_errors;failure_locked(encoder,"nvEncEncodePicture",status,nullptr,&view,copy.qpDeltaMapSize);}
 return status;
}
NVENCSTATUS NVENCAPI lock_output(void* encoder,NV_ENC_LOCK_BITSTREAM* source){
 if(!source||source->version!=old_common){std::lock_guard<std::mutex> lock(mutex);++stats.lock_errors;failure_locked(encoder,"bridge_lock",NV_ENC_ERR_INVALID_VERSION,"Unsupported legacy bitstream lock structure");return NV_ENC_ERR_INVALID_VERSION;}
 // Only the audited common request/result prefix is accessed in the legacy
 // object; never copy/write the 1552-byte modern struct into its 1544 bytes.
 NV_ENC_LOCK_BITSTREAM copy{};copy.version=NV_ENC_LOCK_BITSTREAM_VER;
 copy.doNotWait=source->doNotWait;copy.outputBitstream=source->outputBitstream;copy.sliceOffsets=source->sliceOffsets;
 const auto status=api.nvEncLockBitstream(encoder,&copy);
 if(status==NV_ENC_SUCCESS){
  source->frameIdx=copy.frameIdx;source->hwEncodeStatus=copy.hwEncodeStatus;
  source->numSlices=copy.numSlices;source->bitstreamSizeInBytes=copy.bitstreamSizeInBytes;
  source->outputTimeStamp=copy.outputTimeStamp;source->outputDuration=copy.outputDuration;
  source->bitstreamBufferPtr=copy.bitstreamBufferPtr;source->pictureType=copy.pictureType;
  if(copy.pictureType==NV_ENC_PIC_TYPE_I)source->pictureType=NV_ENC_PIC_TYPE_IDR;
  source->pictureStruct=copy.pictureStruct;source->frameAvgQP=copy.frameAvgQP;source->frameSatd=copy.frameSatd;
 }
 {std::lock_guard<std::mutex> lock(mutex);stats.last_status=status;
  if(status==NV_ENC_SUCCESS){
   ++stats.locks;stats.bytes+=copy.bitstreamSizeInBytes;
   if(requested_codec==1){const auto depth=av1_sequence::observe(copy.bitstreamBufferPtr,copy.bitstreamSizeInBytes);if(depth)stats.bitstream_bit_depth=depth;}
   stats.last_picture_type=copy.pictureType;stats.last_frame_avg_qp=copy.frameAvgQP;stats.last_frame_bytes=copy.bitstreamSizeInBytes;
   // Count successful bitstream locks tagged as intra/IDR; count locks,
   // not timestamps, so dropped input frames do not distort the interval.
   if(copy.pictureType==NV_ENC_PIC_TYPE_I||copy.pictureType==NV_ENC_PIC_TYPE_IDR){
    if(stats.keyframe_locks)stats.last_keyframe_interval_locks=stats.locks-stats.last_keyframe_lock;
    ++stats.keyframe_locks;stats.last_keyframe_lock=stats.locks;
   }
  }else if(status!=NV_ENC_ERR_LOCK_BUSY||!copy.doNotWait){++stats.lock_errors;failure_locked(encoder,"nvEncLockBitstream",status);}}
 return status;
}
NVENCSTATUS NVENCAPI destroy(void* encoder){
 const auto status=api.nvEncDestroyEncoder(encoder);
 if(status==NV_ENC_SUCCESS){std::lock_guard<std::mutex> lock(mutex);sessions.erase(encoder);}
 return status;
}
}

extern "C" int AV1_CALL Av1CreateLegacyFunctionTable(void* raw,uint32_t bytes,uint32_t average,uint32_t peak){
 if(!raw||bytes!=2552||*static_cast<uint32_t*>(raw)!=old_table)return -1;
 std::lock_guard<std::mutex> lock(mutex);
 if(!valid_budget(average,peak))return -1;
 if(!sessions.empty()&&(average!=requested_average||peak!=requested_peak))return -2;
 if(!module){
  module=LoadLibraryExW(L"nvEncodeAPI64.dll",nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32);if(!module)return -3;
  using Create=NVENCSTATUS(NVENCAPI*)(NV_ENCODE_API_FUNCTION_LIST*);
  auto create=reinterpret_cast<Create>(GetProcAddress(module,"NvEncodeAPICreateInstance"));
  api.version=NV_ENCODE_API_FUNCTION_LIST_VER;if(!create||create(&api)!=NV_ENC_SUCCESS)return -4;
 }
 requested_average=average;requested_peak=peak;
 auto table=api;table.version=old_table;
 table.nvEncOpenEncodeSessionEx=open;table.nvEncGetEncodeCaps=caps;
 table.nvEncGetEncodePresetConfig=preset;table.nvEncGetEncodePresetConfigEx=preset_ex;
 table.nvEncInitializeEncoder=initialize;table.nvEncReconfigureEncoder=reconfigure;
 table.nvEncCreateBitstreamBuffer=create_output;table.nvEncRegisterResource=register_resource;
 table.nvEncMapInputResource=map_resource;table.nvEncRegisterAsyncEvent=register_event;
 table.nvEncUnregisterAsyncEvent=unregister_event;table.nvEncGetSequenceParams=sequence;
 table.nvEncEncodePicture=encode;table.nvEncLockBitstream=lock_output;table.nvEncDestroyEncoder=destroy;
 memcpy(raw,&table,sizeof(table));++stats.tables;return 0;
}

extern "C" int AV1_CALL Av1ConfigureLegacyBudget(uint32_t average,uint32_t peak,uint32_t fixed){
 std::lock_guard<std::mutex> lock(mutex);
 if(!valid_budget(average,peak)||fixed>1)return -1;
 if(!sessions.empty())return -2;
 requested_average=average;requested_peak=peak;requested_fixed=fixed!=0;return 0;
}

extern "C" int AV1_CALL Av1ConfigureLegacyRate(uint32_t fps){
 if(fps!=90&&fps!=120)return -1;
 std::lock_guard<std::mutex> lock(mutex);
 if(!sessions.empty())return -2;
 requested_fps=fps;return 0;
}

extern "C" int AV1_CALL Av1ConfigureLegacyCodec(uint32_t codec){
 if(codec!=1&&codec!=2)return -1;
 std::lock_guard<std::mutex> lock(mutex);
 if(!sessions.empty())return -2;
 encoder_preset=2;vbv_frames=1;multipass=cbr=0;
 requested_codec=codec;requested_output_depth=8;return 0;
}
extern "C" int AV1_CALL Av1ConfigureLegacyGopSeconds(uint32_t seconds){
 std::lock_guard<std::mutex> lock(mutex);
 if(seconds<1||seconds>3||(requested_codec!=1&&seconds!=1))return -1;
 if(!sessions.empty())return -2;
 requested_gop_seconds=seconds;return 0;
}
extern "C" int AV1_CALL Av1ConfigureLegacyOutputDepth(uint32_t bit_depth){
 std::lock_guard<std::mutex> lock(mutex);
 if((bit_depth!=8&&bit_depth!=10)||(requested_codec!=1&&bit_depth!=8))return -1;
 if(!sessions.empty())return -2;
 requested_output_depth=bit_depth;return 0;
}
extern "C" int AV1_CALL Av1ConfigureEncoderOptions(const Av1TrialConfig* p){
 if(!p||p->version!=AV1_TRIAL_CONFIG_VERSION||p->size!=sizeof(*p)||p->preset<1||p->preset>7||
    p->vbv_frames<1||p->vbv_frames>16||p->multipass>2||p->cbr>1)return -1;
 std::lock_guard<std::mutex> lock(mutex);
 if(!sessions.empty())return -2;
 if(requested_codec!=1&&(p->preset!=2||p->vbv_frames!=1||p->multipass||p->cbr))return -1;
 encoder_preset=p->preset;vbv_frames=p->vbv_frames;multipass=p->multipass;cbr=p->cbr;return 0;
}
extern "C" int AV1_CALL Av1GetLegacyIdentity(Av1TrialIdentity* output){
 if(!output||output->size!=sizeof(Av1TrialIdentity)||output->version!=AV1_TRIAL_IDENTITY_VERSION)return -1;
 std::lock_guard<std::mutex> lock(mutex);
 const auto seconds=requested_codec==1?requested_gop_seconds:1;
 *output={sizeof(Av1TrialIdentity),AV1_TRIAL_IDENTITY_VERSION,requested_codec,requested_fps,requested_average,requested_peak,seconds,seconds*requested_fps,8,requested_codec==1?requested_output_depth:8,encoder_preset,vbv_frames,multipass,cbr};return 0;
}

extern "C" int AV1_CALL Av1GetLegacyBridgeStats(Av1BridgeStats* output){
 if(!output||output->size!=sizeof(Av1BridgeStats)||output->version!=AV1_BRIDGE_STATS_VERSION)return -1;
 std::lock_guard<std::mutex> lock(mutex);*output=stats;return 0;
}


