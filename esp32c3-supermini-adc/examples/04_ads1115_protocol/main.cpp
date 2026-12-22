#include <Arduino.h>
#include <AdcProtocol.h>
#include <Wire.h>
#include <esp_timer.h>
#include "hal/usb_serial_jtag_ll.h"
namespace proto = AdcProtocol;

constexpr uint8_t kAddress = 0x48;  // ADDR 接 GND
// 上电默认值，可通过 0x11 命令临时修改。
#define ADS_TIMER_SPS 250

// Config 寄存器：A0 对 GND，±4.096 V，连续转换，禁用比较器。DR 位为 [7:5]。
#define ADS_CONFIG_128_SPS 0xC283  // DR = 100
#define ADS_CONFIG_250_SPS 0xC2A3  // DR = 101
#define ADS_CONFIG_475_SPS 0xC2C3  // DR = 110
#define ADS_CONFIG_860_SPS 0xC2E3  // DR = 111

constexpr uint16_t configFor(uint16_t rate) {
  switch (rate) {
    case 128: return ADS_CONFIG_128_SPS;
    case 250: return ADS_CONFIG_250_SPS;
    case 475: return ADS_CONFIG_475_SPS;
    case 860: return ADS_CONFIG_860_SPS;
    default: return 0;
  }
}
static_assert(configFor(ADS_TIMER_SPS) != 0, "Unsupported ADS rate");

// 可选硬件同步：ALERT/RDY 上拉至 3.3 V 并接 GPIO4，改为 4，默认 860 SPS。
constexpr int kReadyPin = -1;
uint16_t rate = kReadyPin >= 0 ? 860 : ADS_TIMER_SPS;
bool running = false;
uint32_t sequence = 0;
proto::Parser parser;
proto::Frame reply;
bool pending = false;

TaskHandle_t reader;
esp_timer_handle_t timer;

void onTimer(void *) {
  xTaskNotifyGive(reader);
}

void ARDUINO_ISR_ATTR onReady() {
  BaseType_t wake = pdFALSE;
  vTaskNotifyGiveFromISR(reader, &wake);
  if (wake) portYIELD_FROM_ISR();
}

bool writeRegister(uint8_t reg, uint16_t value) {
  Wire.beginTransmission(kAddress);
  Wire.write(reg);
  Wire.write(uint8_t(value >> 8));
  Wire.write(uint8_t(value));
  return Wire.endTransmission() == 0;
}

bool configureADC(uint16_t sps) {
  // 高阈值最高位为 1，低阈值最高位为 0，启用转换完成脉冲。
  if (kReadyPin >= 0 &&
      (!writeRegister(0x02, 0x0000) || !writeRegister(0x03, 0x8000))) {
    return false;
  }
  uint16_t config = configFor(sps);
  if (kReadyPin >= 0) config &= 0xFFFC;  // COMP_QUE=00
  if (!writeRegister(0x01, config)) return false;

  // 固定指向转换寄存器，后续每次只读两个字节。
  Wire.beginTransmission(kAddress);
  Wire.write(uint8_t(0x00));
  return Wire.endTransmission() == 0;
}

void setup() {
  // 原生 USB Serial/JTAG 由 HWCDC 中断发送，波特率仅用于匹配监视器设置。
  Serial.setTxBufferSize(sizeof(proto::Frame));  // 单帧中转
  Serial.begin(460800);
  Serial.setTxTimeoutMs(0);  // 不等待发送锁或缓冲区腾出空间
  while (!Wire.begin(8, 9, 400000)) delay(500);  // SDA=8，SCL=9
  reader = xTaskGetCurrentTaskHandle();
  if (kReadyPin >= 0) {
    pinMode(kReadyPin, INPUT_PULLUP);
    attachInterrupt(kReadyPin, onReady, FALLING);
  } else {
    esp_timer_create_args_t args = {};
    args.callback = onTimer;
    args.name = "a0";
    ESP_ERROR_CHECK(esp_timer_create(&args, &timer));
  }
}

bool startSampling(uint16_t sps) {
  running = false;
  if (timer && esp_timer_is_active(timer)) ESP_ERROR_CHECK(esp_timer_stop(timer));
  if (!configureADC(sps)) return false;
  // ADS1115 先完成旧转换。按最慢旧档 128 SPS 加新档各一周期并留余量。
  delay(10 + (1200 + sps - 1) / sps);
  ulTaskNotifyTake(pdTRUE, 0);
  if (timer) ESP_ERROR_CHECK(esp_timer_start_periodic(timer, (1000000UL + sps / 2) / sps));
  rate = sps;
  running = true;
  return true;
}

bool trySend(const proto::Frame &frame) {
  // 唯一的 USB 写入者。硬件忙时不排队。
  return usb_serial_jtag_ll_txfifo_writable() &&
         Serial.availableForWrite() >= int(sizeof(frame)) &&
         Serial.write(frame, sizeof(frame)) == sizeof(frame);
}

void serviceCommands() {
  // 每次限制解析量，避免连续输入饿死采样。上位机收到应答后再发下一条。
  for (int n = 0; n < 64 && !pending; ++n) {
    const int b = Serial.read();
    if (b < 0) break;
    proto::Message m;
    if (!parser.push(uint8_t(b), m) || m.type != proto::SetRate) continue;
    proto::Status status = proto::Ok;
    if (m.timeOrStatus != 0) status = proto::BadReserved;
    else if (!configFor(m.value)) status = proto::BadRate;
    else if ((!running || rate != m.value) && !startSampling(m.value))
      status = proto::AdcError;
    proto::encode(reply, {proto::RateReply, m.id, status, uint16_t(running ? rate : 0)});
    pending = true;
  }
  if (pending && trySend(reply)) pending = false;
}

void sampleOnce() {
  serviceCommands();
  if (!running && !startSampling(rate)) {
    delay(50);
    return;
  }
  if (!ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(50)) ||
      Wire.requestFrom(kAddress, size_t(2)) != 2) {
    running = false;
    return;
  }
  const uint32_t stamp = uint32_t(esp_timer_get_time());
  const uint16_t high = Wire.read();
  const uint16_t raw = (high << 8) | Wire.read();
  ++sequence;
  if (pending) return;  // 应答优先，跳过本次采样的发送
  proto::Frame frame;
  proto::encode(frame, {proto::Sample, sequence, stamp, raw});
  trySend(frame);
}

void loop() {
  // 等待通知时已让出 CPU，避免单核 Arduino 外层循环周期性额外延时。
  for (;;) sampleOnce();
}
