#pragma once
#include <cstddef>
#include <cstdint>

// Read only Main-profile high_bitdepth from a low-overhead AV1 sequence OBU.
// This observer neither validates the entire bitstream nor changes it.
namespace av1_sequence {
struct Bits {
 const uint8_t* data;
 size_t size,pos=0;
 bool valid=true;
 uint32_t read(unsigned n){
  uint32_t v=0;
  if(!valid||n>32||pos>size*8||n>size*8-pos){valid=false;return 0;}
  while(n--){v=(v<<1)|((data[pos/8]>>(7-pos%8))&1u);++pos;}
  return v;
 }
 void skip(unsigned n){while(n>32){read(32);n-=32;}read(n);}
 void skip_uvlc(){unsigned z=0;while(valid&&!read(1)){if(++z==32)return;}skip(z);}
};
inline unsigned main_depth(const uint8_t* p,size_t n){
 if(!p||!n||n>4096)return 0;
 Bits b{p,n};
 if(b.read(3)!=0)return 0;
 const auto still=b.read(1),reduced=b.read(1);
 if(reduced&&!still)return 0;
 if(reduced)b.skip(5);
 else{
  unsigned delay_bits=0;
  if(b.read(1)){
   b.skip(64);if(b.read(1))b.skip_uvlc();
   if(b.read(1)){delay_bits=b.read(5)+1;b.skip(42);}
  }
  const auto display_delay=b.read(1),ops=b.read(5)+1;
  for(unsigned i=0;i<ops&&b.valid;++i){
   b.skip(12);const auto level=b.read(5);if(level>7)b.skip(1);
   if(delay_bits&&b.read(1))b.skip(2*delay_bits+1);
   if(display_delay&&b.read(1))b.skip(4);
  }
 }
 const auto wb=b.read(4)+1,hb=b.read(4)+1;
 b.skip(wb+hb);
 if(!reduced&&b.read(1))b.skip(7);
 b.skip(3);
 if(!reduced){
  b.skip(4);const auto order=b.read(1);if(order)b.skip(2);
  const auto screen=b.read(1)?2u:b.read(1);
  if(screen&&!b.read(1))b.skip(1);
  if(order)b.skip(3);
 }
 b.skip(3);
 const auto depth=b.read(1)?10u:8u;
 return b.valid?depth:0;
}
inline unsigned observe(const void* raw,size_t size){
 if(!raw||!size)return 0;
 auto p=static_cast<const uint8_t*>(raw);
 for(unsigned i=0;i<64&&size;++i){
  const unsigned h=*p++;--size;
  if((h&0x81)||!(h&2))return 0;
  if(h&4){if(!size)return 0;++p;--size;}
  uint64_t payload=0;bool done=false;
  for(unsigned j=0;j<8&&size;++j){
   const unsigned byte=*p++;--size;payload|=uint64_t(byte&127)<<(7*j);
   if(!(byte&128)){done=true;break;}
  }
  if(!done||payload>size)return 0;
  if(((h>>3)&15)==1)return main_depth(p,static_cast<size_t>(payload));
  p+=static_cast<size_t>(payload);size-=static_cast<size_t>(payload);
 }
 return 0;
}
}
