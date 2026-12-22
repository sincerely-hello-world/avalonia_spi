#include <AdcProtocol.h>
#include <cassert>
using namespace AdcProtocol;

int main() {
  const Frame sample = {0xA5,0x5A,1,0,0,0,42,0,0x0F,0x42,0x40,0x30,0x39,0x1C,0x65,13};
  Frame f;
  encode(f, {Sample,42,1000000,12345});
  assert(!memcmp(f,sample,sizeof(f)));
  Message m{};
  Parser parser;
  const uint16_t rates[] = {128,250,475,860};
  const uint16_t crc[] = {0xB847,0x5BC6,0xD307,0xD146};
  for (int i=0; i<4; ++i) {
    encode(f,{SetRate,1,0,rates[i]});
    assert((f[13] | (f[14]<<8)) == crc[i]);
    for (int j=0;j<16;++j) assert(parser.push(f[j],m)==(j==15));
    assert(m.type==SetRate && m.id==1 && !m.timeOrStatus && m.value==rates[i]);
  }
  encode(f,{RateReply,1,Ok,250});
  assert(f[13]==0x6F && f[14]==0x99);
  for (int i=0;i<16;++i) {
    f[i]^=1;
    assert(!decode(f,m));
    f[i]^=1;
  }
  encode(f,{Sample,0xA55A0D00,0xFFFFFFFF,0xFFFE});
  for(int n=1;n<16;++n) {
    assert(!parser.push(0xA5,m));
    for(int j=0;j<n;++j) assert(!parser.push(f[j],m));
    for(int j=0;j<16;++j) assert(parser.push(f[j],m)==(j==15));
    assert(m.id==0xA55A0D00 && m.timeOrStatus==0xFFFFFFFF && int16_t(m.value)==-2);
  }
}
