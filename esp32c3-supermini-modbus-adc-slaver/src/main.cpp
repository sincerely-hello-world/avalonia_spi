#include <Arduino.h>
#include <Adafruit_ADS1X15.h>
#include <Logging.h>
#include <ModbusServerRTU.h>
#include <Wire.h>
#include <cstdint>

#include "SlaveConfig.h"

namespace {

// 吞掉所有 eModbus 日志输出的空 Print，防止任何 ASCII 文本污染二进制 Modbus RTU 串口总线。
class NullPrint final : public Print {
 public:
  size_t write(uint8_t) override { return 1; }
  size_t write(const uint8_t *, size_t size) override { return size; }
};

// ADS1115 单次触发（One-Shot）执行器：无连续采集、无后台缓存残留。
// 状态机：静止 -> 收到 0x06 配置速率 -> 回显 -> 静止；
//         静止 -> 收到 0x41(N) 现场采 N 次求均值 -> 清空累加器（硬件自动 power-down）-> 应答 -> 静止。
class Ads1115OneShotSampler {
 public:
  bool begin() {
    Wire.begin(SlaveConfig::kI2cSdaPin, SlaveConfig::kI2cSclPin, SlaveConfig::kI2cClockHz);
    return reinitDevice();
  }

  bool probe() const {
    Wire.beginTransmission(SlaveConfig::kAdsI2cAddr);
    return Wire.endTransmission() == 0;
  }

  bool ensureInitialized() {
    if (initialized_ && probe()) {
      return true;
    }
    return reinitDevice();
  }

  bool setRateCode(uint16_t code) {
    if (!SlaveConfig::isValidRateCode(code)) {
      return false;
    }
    if (!ensureInitialized()) {
      return false;
    }
    rateCode_ = code;
    ads_.setDataRate(SlaveConfig::kAdsRates[code].regBits);
    return true;
  }

  uint16_t currentRateCode() const { return rateCode_; }

  bool sampleMeanOneShot(uint16_t sampleCount, float &outMean) {
    if (sampleCount < 1) {
      return false;
    }
    if (!ensureInitialized()) {
      return false;
    }

    const SlaveConfig::AdsRateSpec &spec = SlaveConfig::kAdsRates[rateCode_];
    ads_.setGain(SlaveConfig::kAdsGain);
    ads_.setDataRate(spec.regBits);

    int64_t sum = 0;
    uint32_t lastYieldMs = millis();

    for (uint16_t i = 0; i < sampleCount; ++i) {
      // continuous=false：每次转换完成后 ADS1115 自动进入 power-down 静止状态，无残留采样。
      ads_.startADCReading(SlaveConfig::kAdsMuxSingle0, /*continuous=*/false);

      const uint32_t convStartMs = millis();
      while (!ads_.conversionComplete()) {
        if (millis() - convStartMs >= spec.singleConvTimeoutMs) {
          // 中止并清零局部状态，交由上层返回 SERVER_DEVICE_FAILURE。
          sum = 0;
          initialized_ = probe();
          return false;
        }

        if (spec.useTickYield) {
          vTaskDelay(1);
        } else {
          delayMicroseconds(150);
          const uint32_t nowMs = millis();
          if (nowMs - lastYieldMs >= SlaveConfig::kHighSpeedYieldIntervalMs) {
            vTaskDelay(1);
            lastYieldMs = millis();
          }
        }
      }

      const int16_t raw = ads_.getLastConversionResults();
      sum += raw;

      // 在极长突发采样（如 860 SPS、N 很大）时确保定期让出 CPU，避免单核 ESP32-C3 TWDT 复位。
      if (!spec.useTickYield) {
        const uint32_t nowMs = millis();
        if (nowMs - lastYieldMs >= SlaveConfig::kHighSpeedYieldIntervalMs) {
          vTaskDelay(1);
          lastYieldMs = millis();
        }
      }
    }

    // 采集结束后再次探测 I2C ACK，防止中途断线导致浮空 SDA 读出 0xFFFF 误判为转换完成。
    if (!probe()) {
      sum = 0;
      initialized_ = false;
      return false;
    }

    const double meanDouble = static_cast<double>(sum) / static_cast<double>(sampleCount);
    outMean = static_cast<float>(meanDouble);
    sum = 0;  // 显式清空本次累加缓存
    return true;
  }

 private:
  bool reinitDevice() {
    if (!probe()) {
      initialized_ = false;
      return false;
    }

    const bool ok = ads_.begin(SlaveConfig::kAdsI2cAddr, &Wire);
    // Adafruit_I2CDevice::begin() 内部会调用 _wire->begin()，需重新恢复 400 kHz I2C 时钟。
    Wire.setClock(SlaveConfig::kI2cClockHz);

    if (!ok || !probe()) {
      initialized_ = false;
      return false;
    }

    ads_.setGain(SlaveConfig::kAdsGain);
    ads_.setDataRate(SlaveConfig::kAdsRates[rateCode_].regBits);
    initialized_ = true;
    return true;
  }

  Adafruit_ADS1115 ads_;
  uint16_t rateCode_ = SlaveConfig::kDefaultRateCode;
  bool initialized_ = false;
};

NullPrint g_nullPrint;
Ads1115OneShotSampler g_sampler;
ModbusServerRTU g_modbusServer(SlaveConfig::kRtuReceiveTimeoutMs);

// 指令①：标准 0x06 写单个保持寄存器（地址 0x0000，值 0..7 对应 ADS1115 8..860 SPS）。
ModbusMessage handleWriteSps(ModbusMessage request) {
  ModbusMessage response;

  if (request.size() != 6) {
    response.setError(request.getServerID(), request.getFunctionCode(), Modbus::ILLEGAL_DATA_VALUE);
    return response;
  }

  uint16_t regAddr = 0;
  uint16_t rateCode = 0;
  request.get(2, regAddr, rateCode);

  if (regAddr != SlaveConfig::kSpsHoldingRegAddr) {
    response.setError(request.getServerID(), request.getFunctionCode(), Modbus::ILLEGAL_DATA_ADDRESS);
    return response;
  }

  if (!SlaveConfig::isValidRateCode(rateCode)) {
    response.setError(request.getServerID(), request.getFunctionCode(), Modbus::ILLEGAL_DATA_VALUE);
    return response;
  }

  if (!g_sampler.setRateCode(rateCode)) {
    response.setError(request.getServerID(), request.getFunctionCode(), Modbus::SERVER_DEVICE_FAILURE);
    return response;
  }

  // 标准 0x06：原样回显请求帧（含 CRC 由 eModbus 自动计算附加）。
  return ECHO_RESPONSE;
}

// 指令②：自定义功能码 0x41（请求 N，现场单次采 N 次求均值，返回 IEEE-754 float32 大端序）。
ModbusMessage handleSampleMean(ModbusMessage request) {
  ModbusMessage response;

  if (request.size() != 4) {
    response.setError(request.getServerID(), request.getFunctionCode(), Modbus::ILLEGAL_DATA_VALUE);
    return response;
  }

  uint16_t sampleCount = 0;
  request.get(2, sampleCount);

  if (sampleCount < 1) {
    response.setError(request.getServerID(), request.getFunctionCode(), Modbus::ILLEGAL_DATA_VALUE);
    return response;
  }

  float meanAdcRaw = 0.0f;
  if (!g_sampler.sampleMeanOneShot(sampleCount, meanAdcRaw)) {
    response.setError(request.getServerID(), request.getFunctionCode(), Modbus::SERVER_DEVICE_FAILURE);
    return response;
  }

  const uint32_t ieeeBits = SlaveConfig::packFloat32BigEndianBits(meanAdcRaw);
  // 响应载荷：[SlaveId][0x41][0x04][Mean float32 BE:4B]，2 字节 CRC16 由 RTUutils::send 自动追加。
  response.add(request.getServerID(),
               SlaveConfig::kSampleMeanFunctionCode,
               SlaveConfig::kSampleMeanByteCount);
  response.add(ieeeBits);
  return response;
}

}  // namespace

void setup() {
  // 彻底静音 eModbus 日志，避免任何文本污染二进制 RTU 字节流。
  MBUlogLvl = -1;
  LOGDEVICE = &g_nullPrint;

  Serial.begin(SlaveConfig::kSerialBaudRate);

  // ADS1115 启动时暂未接好也不阻塞从站启动；每次指令均会自动探测并重初始化。
  g_sampler.begin();

  g_modbusServer.registerWorker(SlaveConfig::kModbusSlaveId, Modbus::WRITE_HOLD_REGISTER, handleWriteSps);
  g_modbusServer.registerWorker(SlaveConfig::kModbusSlaveId, Modbus::USER_DEFINED_41, handleSampleMean);

  // 使用 Stream& 重载以兼容 ESP32-C3 原生 USB Serial/JTAG (HWCDC)。
  g_modbusServer.begin(Serial, SlaveConfig::kSerialBaudRate);
}

void loop() {
  // 所有 Modbus RTU 接收与执行均由 eModbus 服务任务驱动，主循环保持静止休眠。
  vTaskDelay(pdMS_TO_TICKS(1000));
}
