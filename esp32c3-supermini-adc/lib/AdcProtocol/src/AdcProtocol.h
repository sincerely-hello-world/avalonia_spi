#pragma once

#include <stdint.h>
#include <string.h>

namespace AdcProtocol {
constexpr uint8_t Sample = 0x01, SetRate = 0x11, RateReply = 0x91;
enum Status : uint32_t { Ok = 0, BadRate = 1, AdcError = 2, BadReserved = 3 };
using Frame = uint8_t[16];

struct Message {
  uint8_t type;
  uint32_t id;
  uint32_t timeOrStatus;
  uint16_t value;  // 原始位模式，采样帧按有符号 int16 解读
};

inline uint16_t crc16(const uint8_t *data, size_t count) {
  uint16_t crc = 0xFFFF;
  while (count--) {
    crc ^= *data++;
    for (int i = 0; i < 8; ++i)
      crc = (crc >> 1) ^ ((crc & 1) ? 0xA001 : 0);
  }
  return crc;
}

inline void put32(uint8_t *p, uint32_t x) {
  for (int i = 3; i >= 0; --i, x >>= 8) p[i] = uint8_t(x);
}

inline uint32_t get32(const uint8_t *p) {
  return (uint32_t(p[0]) << 24) | (uint32_t(p[1]) << 16) |
         (uint32_t(p[2]) << 8) | p[3];
}

inline void encode(Frame &f, const Message &m) {
  f[0] = 0xA5;
  f[1] = 0x5A;
  f[2] = m.type;
  put32(f + 3, m.id);
  put32(f + 7, m.timeOrStatus);
  f[11] = uint8_t(m.value >> 8);
  f[12] = uint8_t(m.value);
  const uint16_t crc = crc16(f + 2, 11);
  f[13] = uint8_t(crc);
  f[14] = uint8_t(crc >> 8);
  f[15] = 0x0D;
}

inline bool decode(const Frame &f, Message &m) {
  if (f[0] != 0xA5 || f[1] != 0x5A || f[15] != 0x0D ||
      crc16(f + 2, 11) != (f[13] | (f[14] << 8))) return false;
  m = {f[2], get32(f + 3), get32(f + 7), uint16_t((f[11] << 8) | f[12])};
  return true;
}

class Parser {
  Frame buf{};
  size_t used = 0;
 public:
  bool push(uint8_t b, Message &m) {
    buf[used++] = b;
    if (used == sizeof(buf) && decode(buf, m)) {
      used = 0;
      return true;
    }
    // 校验失败后保留可能属于下一帧的前缀，包括末尾单个 A5。
    while (used && (used == sizeof(buf) || buf[0] != 0xA5 ||
                    (used >= 2 && buf[1] != 0x5A))) {
      --used;
      memmove(buf, buf + 1, used);
    }
    return false;
  }
};
}  // namespace AdcProtocol
