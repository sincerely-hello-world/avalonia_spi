#pragma once

#include <Arduino.h>
#include <Adafruit_ADS1X15.h>
#include <cstdint>
#include <cstring>

namespace SlaveConfig {

// ======================= 硬件接线与串口参数 =======================
constexpr uint8_t kModbusSlaveId = 1;
constexpr uint32_t kSerialBaudRate = 115200;

constexpr int kI2cSdaPin = 8;
constexpr int kI2cSclPin = 9;
constexpr uint32_t kI2cClockHz = 400000;

constexpr uint8_t kAdsI2cAddr = 0x48;  // ADDR 接 GND
constexpr adsGain_t kAdsGain = GAIN_ONE;  // ±4.096 V -> 0.125 mV/LSB (与上位机 VoltsPerLsb=0.000125 一致)
constexpr uint16_t kAdsMuxSingle0 = ADS1X15_REG_CONFIG_MUX_SINGLE_0;  // AIN0 对 GND

// ======================= Modbus 协议常量 =======================
constexpr uint16_t kSpsHoldingRegAddr = 0x0000;      // 指令① (0x06) 目标保持寄存器
constexpr uint16_t kDefaultRateCode = 5;             // 默认 250 SPS (DR=101)
constexpr uint8_t kSampleMeanFunctionCode = 0x41;    // 指令② 自定义功能码
constexpr uint8_t kSampleMeanByteCount = 4;          // 32-bit IEEE-754 float 大端序
constexpr uint32_t kRtuReceiveTimeoutMs = 2000;      // RTU 接收等待周期（超时静默重启接收）
constexpr uint32_t kHighSpeedYieldIntervalMs = 10;   // 860 SPS 长突发采样让出 CPU 周期（防单核 TWDT）

// ======================= ADS1115 8 档速率映射 =======================
struct AdsRateSpec {
  uint16_t regBits;
  uint16_t sps;
  uint32_t singleConvTimeoutMs;  // max(10ms, ceil(singlePointMs * 3 + 15ms))
  bool useTickYield;             // 低速档每次轮询让出 tick；860 SPS 按时间片让出
};

constexpr AdsRateSpec kAdsRates[8] = {
    {RATE_ADS1115_8SPS,   8,   390, true},   // code 0: 125.00 ms/点
    {RATE_ADS1115_16SPS,  16,  203, true},   // code 1:  62.50 ms/点
    {RATE_ADS1115_32SPS,  32,  109, true},   // code 2:  31.25 ms/点
    {RATE_ADS1115_64SPS,  64,   62, true},   // code 3:  15.63 ms/点
    {RATE_ADS1115_128SPS, 128,  39, true},   // code 4:   7.81 ms/点
    {RATE_ADS1115_250SPS, 250,  27, true},   // code 5:   4.00 ms/点（默认）
    {RATE_ADS1115_475SPS, 475,  22, true},   // code 6:   2.11 ms/点
    {RATE_ADS1115_860SPS, 860,  19, false},  // code 7:   1.16 ms/点
};

constexpr size_t kAdsRateCount = sizeof(kAdsRates) / sizeof(kAdsRates[0]);

constexpr bool isValidRateCode(uint16_t code) {
  return code < kAdsRateCount;
}

inline uint32_t packFloat32BigEndianBits(float value) {
  static_assert(sizeof(float) == sizeof(uint32_t), "float 必须为 32 位 IEEE-754");
  uint32_t bits = 0;
  std::memcpy(&bits, &value, sizeof(bits));
  return bits;
}

}  // namespace SlaveConfig
