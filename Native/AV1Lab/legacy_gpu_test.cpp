#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <wrl/client.h>
#include <array>
#include <cstring>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>
#include "nvEncodeAPI11.h"
#include "legacy_api_bridge.h"
using Microsoft::WRL::ComPtr;
void check(NVENCSTATUS n,const char* action){if(n!=NV_ENC_SUCCESS)throw std::runtime_error(std::string(action)+": "+std::to_string(n));}
int main(int argc,char** argv){
 const bool async=argc>1&&std::string(argv[1])=="async";
 const std::string budget=argc>2?argv[2]:"";
 const bool stock72=budget=="stock72"||budget=="stock72-bgra";
 const bool bgra=budget=="stock72-bgra";
 const bool fixed=budget=="fixed100"||budget=="fixed200"||budget=="fixed400"||budget=="fixed500";
 const std::string stock_rate=argc>6?argv[6]:"100";
 const std::string depth_arg=argc>7?argv[7]:"8";
 if(argc>8||(argc>6&&(!stock72||(stock_rate!="100"&&stock_rate!="150"&&stock_rate!="200"&&stock_rate!="300"&&stock_rate!="400"&&stock_rate!="480")))||(depth_arg!="8"&&depth_arg!="10")||(depth_arg=="10"&&!stock72)){
  std::cerr<<"Stock72 ceiling accepts 100, 150, 200, 300, 400 or 480 Mbps and output depth 8 or 10\n";return 1;}
 const uint32_t stock_target=uint32_t(std::stoul(stock_rate))*1000000u;
 const uint32_t target=stock72?stock_target:budget=="fixed100"?100000000:budget=="fixed400"?400000000:budget=="fixed500"?500000000:200000000;
 const uint32_t fps=argc>3&&std::string(argv[3])=="90"?90:120;
 const bool h264=argc>4&&std::string(argv[4])=="h264";
 const std::string gop_arg=argc>5?argv[5]:"1";
 if((gop_arg!="1"&&gop_arg!="2"&&gop_arg!="3")||(gop_arg!="1"&&(!stock72||h264))){
  std::cerr<<"GOP test accepts 1, 2 or 3 seconds for stock72 AV1 only\n";return 1;}
 const uint32_t gop_seconds=uint32_t(gop_arg[0]-'0');
 const uint32_t output_depth=depth_arg=="10"?10u:8u;
 const uint32_t frame_count=stock72?gop_seconds*fps+30:120;

 const uint32_t width=stock72?1024:fixed?(h264?1024:1536):512,height=stock72?4096:fixed?(h264?4096:6144):512;
 if(stock72&&(!async||fps!=90||h264)){std::cerr<<"stock72 profile requires async stock72 90 (AV1)\n";return 1;}
 NV_ENCODE_API_FUNCTION_LIST api{};api.version=NV_ENCODE_API_FUNCTION_LIST_VER;void* encoder=nullptr;
 NV_ENC_OUTPUT_PTR output=nullptr;NV_ENC_REGISTERED_PTR registered=nullptr;HANDLE event=nullptr;bool event_registered=false;
 try{
  if(Av1ConfigureLegacyBudget(480000001,480000001,1)==0||Av1ConfigureLegacyBudget(480000000,479999999,1)==0||Av1ConfigureLegacyBudget(480000000,480000001,1)==0||Av1ConfigureLegacyBudget(480000000,480000000,2)==0)throw std::runtime_error("Budget guard failed");
  const uint32_t average=(fixed||stock72)?target:100000000,peak=(fixed||stock72)?target:115000000;
  if(Av1ConfigureLegacyCodec(3)==0||Av1ConfigureLegacyCodec(h264?2:1))throw std::runtime_error("Codec guard failed");
  if(h264&&(Av1ConfigureLegacyBudget(500000000,500000000,1)||Av1ConfigureLegacyBudget(500000001,500000001,1)==0))throw std::runtime_error("H.264 budget guard failed");
  if(Av1ConfigureLegacyRate(91)==0||Av1ConfigureLegacyRate(fps))throw std::runtime_error("Rate guard failed");
  if(Av1ConfigureLegacyGopSeconds(0)==0||Av1ConfigureLegacyGopSeconds(4)==0||Av1ConfigureLegacyGopSeconds(gop_seconds))
   throw std::runtime_error("GOP guard failed");
  if(Av1ConfigureLegacyOutputDepth(9)==0||Av1ConfigureLegacyOutputDepth(output_depth))throw std::runtime_error("Depth guard failed");
  Av1TrialIdentity requested{sizeof(requested),AV1_TRIAL_IDENTITY_VERSION};
  if(Av1GetLegacyIdentity(&requested)||requested.gop_seconds!=gop_seconds||requested.gop_frames!=fps*gop_seconds||requested.input_bit_depth!=8||requested.output_bit_depth!=output_depth)
   throw std::runtime_error("GOP identity mismatch");

  if(Av1ConfigureLegacyBudget(average,peak,fixed?1:0))throw std::runtime_error("Budget configuration failed");
  if(Av1GetLegacyIdentity(&requested)||requested.average_bps!=average||requested.peak_bps!=peak)
   throw std::runtime_error("Bitrate ceiling identity mismatch");
  if(Av1CreateLegacyFunctionTable(&api,sizeof(api)-1,100000000,115000000)==0)throw std::runtime_error("Table size guard failed");
  if(Av1CreateLegacyFunctionTable(&api,sizeof(api),average,peak))throw std::runtime_error("Legacy table creation failed");
  ComPtr<ID3D11Device> device;ComPtr<ID3D11DeviceContext> context;
  if(FAILED(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,nullptr,0,D3D11_SDK_VERSION,&device,nullptr,&context)))throw std::runtime_error("D3D device failed");
  NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS open{};open.version=NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
  open.device=device.Get();open.deviceType=NV_ENC_DEVICE_TYPE_DIRECTX;open.apiVersion=NVENCAPI_VERSION;
  const auto original_open=open;check(api.nvEncOpenEncodeSessionEx(&open,&encoder),"open");
  if(Av1ConfigureLegacyBudget(average,peak,fixed?1:0)==0)throw std::runtime_error("Active budget mutation accepted");
  if(Av1ConfigureLegacyRate(fps)==0)throw std::runtime_error("Active rate mutation accepted");
  if(Av1ConfigureLegacyGopSeconds(gop_seconds)==0)throw std::runtime_error("Active GOP mutation accepted");
  if(Av1ConfigureLegacyCodec(h264?2:1)==0)throw std::runtime_error("Active codec mutation accepted");
  if(Av1ConfigureLegacyOutputDepth(output_depth)==0)throw std::runtime_error("Active depth mutation accepted");
  NV_ENC_CAPS_PARAM required{};required.version=NV_ENC_CAPS_PARAM_VER;required.capsToQuery=NV_ENC_CAPS_SUPPORT_CONSTRAINED_ENCODING;
  int constrained=0;check(api.nvEncGetEncodeCaps(encoder,NV_ENC_CODEC_HEVC_GUID,&required,&constrained),"legacy constrained capability");
  if(!constrained)throw std::runtime_error("SteamVR legacy constrained capability was lost");
  if(memcmp(&open,&original_open,sizeof(open)))throw std::runtime_error("Caller open parameters changed");
  NV_ENC_PRESET_CONFIG preset{};preset.version=NV_ENC_PRESET_CONFIG_VER;preset.presetCfg.version=NV_ENC_CONFIG_VER;
  check(api.nvEncGetEncodePresetConfigEx(encoder,NV_ENC_CODEC_HEVC_GUID,NV_ENC_PRESET_P2_GUID,NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY,&preset),"legacy preset");
  NV_ENC_CONFIG config=preset.presetCfg;config.rcParams.averageBitRate=stock72?target:5000000;config.rcParams.maxBitRate=stock72?target:6000000;
  NV_ENC_INITIALIZE_PARAMS init{};init.version=NV_ENC_INITIALIZE_PARAMS_VER;init.encodeGUID=NV_ENC_CODEC_HEVC_GUID;init.presetGUID=NV_ENC_PRESET_P2_GUID;
  init.encodeWidth=init.maxEncodeWidth=init.darWidth=width;init.encodeHeight=init.maxEncodeHeight=init.darHeight=height;
  init.frameRateNum=fps;init.frameRateDen=1;init.enablePTD=1;init.encodeConfig=&config;init.tuningInfo=NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY;
  init.enableEncodeAsync=async?1u:0u;
  if(stock72){
   // Reproduce a HEVC caller that requests external ME hints. The bridge
   // must disable them for AV1 because it does not forward HEVC hint data.
   init.enableExternalMEHints=1;
   init.maxMEHintCountsPerBlock[0].numCandsPerBlk16x16=1;
   init.maxMEHintCountsPerBlock[0].numCandsPerBlk8x8=1;
  }

  const auto original_init=init;const auto original_config=config;
  const auto initialized=api.nvEncInitializeEncoder(encoder,&init);
  if(initialized!=NV_ENC_SUCCESS)throw std::runtime_error(std::string("legacy initialize: ")+std::to_string(initialized)+"; "+api.nvEncGetLastErrorString(encoder));
  Av1BridgeStats accepted{sizeof(accepted),AV1_BRIDGE_STATS_VERSION};
  if(Av1GetLegacyBridgeStats(&accepted)||accepted.average_bps!=((fixed||stock72)?target:5000000u)||accepted.peak_bps!=((fixed||stock72)?target:6000000u))throw std::runtime_error("Accepted budget differs");
  if(memcmp(&init,&original_init,sizeof(init))||memcmp(&config,&original_config,sizeof(config)))throw std::runtime_error("Caller init/config changed");
  if(stock72&&(!accepted.source_external_me_hints||accepted.effective_external_me_hints))
   throw std::runtime_error("HEVC motion hints were not disabled at AV1 initialization");

  if(async){
   event=CreateEventW(nullptr,FALSE,FALSE,nullptr);if(!event)throw std::runtime_error("Completion event failed");
   NV_ENC_EVENT_PARAMS registration{};registration.version=NV_ENC_EVENT_PARAMS_VER;registration.completionEvent=event;
   check(api.nvEncRegisterAsyncEvent(encoder,&registration),"legacy event registration");event_registered=true;
  }
  D3D11_TEXTURE2D_DESC desc{};desc.Width=width;desc.Height=height;desc.MipLevels=desc.ArraySize=1;desc.Format=bgra?DXGI_FORMAT_B8G8R8A8_UNORM:DXGI_FORMAT_NV12;
  desc.SampleDesc.Count=1;desc.Usage=D3D11_USAGE_DEFAULT;desc.BindFlags=D3D11_BIND_SHADER_RESOURCE;
  ComPtr<ID3D11Texture2D> texture;if(FAILED(device->CreateTexture2D(&desc,nullptr,&texture)))throw std::runtime_error("Texture failed");
  std::vector<uint8_t> pixels(bgra?width*height*4:width*height*3/2,128);
  if(bgra){for(unsigned i=0;i<width*height;++i){pixels[i*4]=uint8_t(i%251);pixels[i*4+1]=uint8_t((i/width)%251);pixels[i*4+2]=uint8_t((i%width)%251);pixels[i*4+3]=255;}}
  else for(unsigned i=0;i<width*height;++i)pixels[i]=uint8_t(16+(i%width)%220);
  context->UpdateSubresource(texture.Get(),0,nullptr,pixels.data(),bgra?width*4:width,0);context->Flush();
  NV_ENC_REGISTER_RESOURCE resource{};resource.version=NV_ENC_REGISTER_RESOURCE_VER;resource.resourceType=NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
  resource.resourceToRegister=texture.Get();resource.width=width;resource.height=height;resource.bufferFormat=bgra?NV_ENC_BUFFER_FORMAT_ARGB:NV_ENC_BUFFER_FORMAT_NV12;resource.bufferUsage=NV_ENC_INPUT_IMAGE;
  check(api.nvEncRegisterResource(encoder,&resource),"legacy register");registered=resource.registeredResource;
  NV_ENC_CREATE_BITSTREAM_BUFFER create{};create.version=NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
  check(api.nvEncCreateBitstreamBuffer(encoder,&create),"legacy output");output=create.bitstreamBuffer;
  std::ofstream file(h264?"legacy-bridge.h264":"legacy-bridge.ivf",std::ios::binary);std::array<uint8_t,32> header{};
  memcpy(header.data(),"DKIF",4);header[6]=32;memcpy(header.data()+8,"AV01",4);
  uint16_t ivfWidth=static_cast<uint16_t>(width),ivfHeight=static_cast<uint16_t>(height);uint32_t rate=fps,scale=1,count=frame_count;
  memcpy(header.data()+12,&ivfWidth,2);memcpy(header.data()+14,&ivfHeight,2);memcpy(header.data()+16,&rate,4);memcpy(header.data()+20,&scale,4);memcpy(header.data()+24,&count,4);if(!h264)file.write(reinterpret_cast<char*>(header.data()),32);
  std::vector<int8_t> map(((width+31)/32)*((height+31)/32),8);map[map.size()-(width+31)/32]=0;
  // Buffers of the legacy HEVC layout are intentionally not interpreted
  // as AV1 superblock motion hints by the translator.
  std::vector<NVENC_EXTERNAL_ME_HINT> hevc_hints(stock72?((width+15)/16)*((height+15)/16)*5:0);

  for(uint64_t i=0;i<frame_count;++i){
   if(stock72){
    // Mirror measured-rate reconfigure requests before each live frame,
    // including actual bitrate changes and repeated equivalent requests.
    config.rcParams.averageBitRate=config.rcParams.maxBitRate=(i/30)%2?target/5*4:target;
    NV_ENC_RECONFIGURE_PARAMS change{};change.version=NV_ENC_RECONFIGURE_PARAMS_VER;change.reInitEncodeParams=init;
    change.reInitEncodeParams.frameRateNum=i%2?65u:300u;
    const auto unchanged=change;
    check(api.nvEncReconfigureEncoder(encoder,&change),"stock72 per-frame reconfigure");
    if(memcmp(&change,&unchanged,sizeof(change)))throw std::runtime_error("Caller reconfigure changed");
   }
   NV_ENC_MAP_INPUT_RESOURCE mapped{};mapped.version=NV_ENC_MAP_INPUT_RESOURCE_VER;mapped.registeredResource=registered;
   check(api.nvEncMapInputResource(encoder,&mapped),"legacy map");
   struct Guarded{std::array<uint8_t,32> before;NV_ENC_PIC_PARAMS p;std::array<uint8_t,32> after;} guarded{};
   guarded.before.fill(0xa7);guarded.after.fill(0xa7);auto& picture=guarded.p;picture.version=NV_ENC_PIC_PARAMS_VER;
   picture.inputWidth=width;picture.inputHeight=height;picture.inputBuffer=mapped.mappedResource;picture.bufferFmt=mapped.mappedBufferFmt;
   picture.pictureStruct=NV_ENC_PIC_STRUCT_FRAME;picture.outputBitstream=output;picture.frameIdx=uint32_t(i);picture.inputTimeStamp=i*1000000/fps;
   picture.completionEvent=event;
   picture.qpDeltaMap=map.data();picture.qpDeltaMapSize=uint32_t(map.size());if(!i)picture.encodePicFlags=NV_ENC_PIC_FLAG_FORCEIDR|NV_ENC_PIC_FLAG_OUTPUT_SPSPPS;
   if(stock72){
    picture.meExternalHints=hevc_hints.data();
    picture.meHintCountsPerBlock[0]=init.maxMEHintCountsPerBlock[0];
    // Live failure had flags=4 (output sequence/picture headers) on a
    // noninitial frame, so exercise the same request in the smoke test.
    if(i)picture.encodePicFlags=NV_ENC_PIC_FLAG_OUTPUT_SPSPPS;
   }

   const auto original=guarded;check(api.nvEncEncodePicture(encoder,&picture),"legacy encode");
   if(memcmp(&guarded,&original,sizeof(guarded)))throw std::runtime_error("Picture/canaries changed");
   if(async&&WaitForSingleObject(event,2000)!=WAIT_OBJECT_0)throw std::runtime_error("Async completion did not signal");
   struct Locked{NV_ENC_LOCK_BITSTREAM p;std::array<uint8_t,32> after;} locked{};locked.after.fill(0xb6);
   locked.p.version=NV_ENC_LOCK_BITSTREAM_VER;locked.p.outputBitstream=output;
   check(api.nvEncLockBitstream(encoder,&locked.p),"legacy lock");
   for(auto byte:locked.after)if(byte!=0xb6)throw std::runtime_error("Lock canary changed");
   if(locked.p.outputTimeStamp!=i*1000000/fps)throw std::runtime_error("Timestamp mismatch");
   if(!h264){file.write(reinterpret_cast<char*>(&locked.p.bitstreamSizeInBytes),4);file.write(reinterpret_cast<char*>(&i),8);}file.write(static_cast<char*>(locked.p.bitstreamBufferPtr),locked.p.bitstreamSizeInBytes);
   check(api.nvEncUnlockBitstream(encoder,output),"legacy unlock");check(api.nvEncUnmapInputResource(encoder,mapped.mappedResource),"legacy unmap");
   if(!stock72&&(i==30||i==60||i==90)){NV_ENC_RECONFIGURE_PARAMS change{};change.version=NV_ENC_RECONFIGURE_PARAMS_VER;change.reInitEncodeParams=init;
    change.reInitEncodeParams.frameRateNum=i==30?65u:i==60?300u:fps;
    const auto unchanged=change;
    check(api.nvEncReconfigureEncoder(encoder,&change),"legacy measured-throughput reconfigure");
    if(memcmp(&change,&unchanged,sizeof(change)))throw std::runtime_error("Caller reconfigure changed");
   }
  }
  file.close();check(api.nvEncDestroyBitstreamBuffer(encoder,output),"destroy output");output=nullptr;
  check(api.nvEncUnregisterResource(encoder,registered),"unregister");registered=nullptr;
  if(event_registered){NV_ENC_EVENT_PARAMS p{};p.version=NV_ENC_EVENT_PARAMS_VER;p.completionEvent=event;check(api.nvEncUnregisterAsyncEvent(encoder,&p),"legacy event unregister");event_registered=false;}
  if(event){CloseHandle(event);event=nullptr;}
  check(api.nvEncDestroyEncoder(encoder),"destroy");encoder=nullptr;
  Av1BridgeStats completed{sizeof(completed),AV1_BRIDGE_STATS_VERSION};
  if(Av1GetLegacyBridgeStats(&completed)||completed.errors||completed.reconfigures!=(stock72?frame_count:3u)||completed.source_fps_num!=fps||completed.source_fps_den!=1)
   throw std::runtime_error("Measured-throughput reconfigure did not preserve nominal cadence");
  if(stock72&&(!completed.reconfigure_skips||!completed.reconfigure_driver_calls||completed.reconfigure_skips+completed.reconfigure_driver_calls!=frame_count))
   throw std::runtime_error("Stock72 repeated and changed reconfigure paths were not both exercised");
  if(stock72&&(!completed.reconfigure_source_external_me_hints||completed.reconfigure_effective_external_me_hints))
   throw std::runtime_error("Legacy ME hints leaked through reconfiguration");
  if(!h264&&(completed.input_bit_depth!=8||completed.output_bit_depth!=output_depth||completed.bitstream_bit_depth!=output_depth))throw std::runtime_error("AV1 bitstream sequence depth not confirmed");

  std::cout<<"{\"caller_sdk\":\"11.1\",\"codec\":\""<<(h264?"H.264":"AV1")<<"\",\"frames\":"<<frame_count<<",\"fps\":"<<fps<<",\"width\":"<<width<<",\"height\":"<<height<<",\"stock72_profile\":"<<(stock72?"true":"false")<<",\"input_format\":\""<<(bgra?"BGRA":"NV12")<<"\",\"reconfigure_driver_calls\":"<<completed.reconfigure_driver_calls<<",\"reconfigure_skips\":"<<completed.reconfigure_skips<<",\"source_external_me_hints\":"<<completed.source_external_me_hints<<",\"effective_external_me_hints\":"<<completed.effective_external_me_hints<<",\"reconfigure_source_external_me_hints\":"<<completed.reconfigure_source_external_me_hints<<",\"reconfigure_effective_external_me_hints\":"<<completed.reconfigure_effective_external_me_hints<<",\"input_bit_depth\":"<<completed.input_bit_depth<<",\"output_bit_depth\":"<<completed.output_bit_depth<<",\"bitstream_bit_depth\":"<<completed.bitstream_bit_depth<<",\"ceiling_mbps\":"<<average/1000000<<",\"gop_seconds\":"<<gop_seconds<<",\"gop_frames\":"<<gop_seconds*fps<<",\"keyframe_locks\":"<<completed.keyframe_locks<<",\"last_keyframe_interval_locks\":"<<completed.last_keyframe_interval_locks<<",\"caller_preserved\":true,\"pic_lock_canaries_preserved\":true,\"reconfigure\":true,\"measured_rate_updates\":[65,300],\"async\":"<<(async?"true":"false")<<",\"injected\":false}\n";
  return 0;
 }catch(const std::exception& error){std::cerr<<error.what()<<"\n";
  Av1BridgeStats failed{sizeof(failed),AV1_BRIDGE_STATS_VERSION};
  if(!Av1GetLegacyBridgeStats(&failed))std::cerr<<"first failure: "<<failed.failure_api<<" status "<<failed.failure_status<<" "<<failed.failure_detail
   <<"; encode errors="<<failed.encode_errors<<", reconfigure errors="<<failed.reconfigure_errors<<", lock errors="<<failed.lock_errors
   <<", frame="<<failed.failure_frame_index<<", flags="<<failed.failure_flags<<", format="<<failed.failure_buffer_format
   <<", source QP map="<<failed.failure_source_map_entries<<", translated QP map="<<failed.failure_translated_map_entries<<"\n";
  if(encoder){if(output)api.nvEncDestroyBitstreamBuffer(encoder,output);if(registered)api.nvEncUnregisterResource(encoder,registered);
   if(event_registered){NV_ENC_EVENT_PARAMS p{};p.version=NV_ENC_EVENT_PARAMS_VER;p.completionEvent=event;api.nvEncUnregisterAsyncEvent(encoder,&p);}api.nvEncDestroyEncoder(encoder);}
  if(event)CloseHandle(event);return 1;}
}


