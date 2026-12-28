#include "av1_sequence_depth.h"
#include <cassert>
#include <iostream>

// Sequence OBUs from locally generated libaom Main-profile 128x128 testsrc2
// clips (ffprobe: yuv420p and yuv420p10le respectively).
int main() {
 const uint8_t eight[]={0x0a,0x0a,0x00,0x00,0x00,0x03,0x37,0xff,0xe6,0xd7,0xc8,0x02};
 const uint8_t ten[]={0x12,0x00,0x0a,0x0a,0x00,0x00,0x00,0x03,0x37,0xff,0xe6,0xd7,0xca,0x02};
 const uint8_t malformed[]={0x0a,0xff,0xff,0xff,0xff};
 assert(av1_sequence::observe(eight,sizeof eight)==8);
 assert(av1_sequence::observe(ten,sizeof ten)==10);
 for(size_t n=0;n<sizeof ten;++n)assert(av1_sequence::observe(ten,n)==0);
 assert(av1_sequence::observe(malformed,sizeof malformed)==0);
 assert(av1_sequence::observe(nullptr,100)==0);
 std::cout<<"AV1 sequence depth observer tests passed\n";
}
