#include <Arduino.h>
#include <Wire.h>
#include <esp_timer.h>
#include "hal/usb_serial_jtag_ll.h"

constexpr uint8_t kAddress = 0x48;  // ADDR 接 GND
// 定时模式只需修改这一行，可选 128、250、475、860。
#define ADS_TIMER_SPS 128

// Config 寄存器：A0 对 GND，±4.096 V，连续转换，禁用比较器。DR 位为 [7:5]。
#define ADS_CONFIG_128_SPS 0xC283  // DR = 100
#define ADS_CONFIG_250_SPS 0xC2A3  // DR = 101
#define ADS_CONFIG_475_SPS 0xC2C3  // DR = 110
#define ADS_CONFIG_860_SPS 0xC2E3  // DR = 111

#if ADS_TIMER_SPS == 128
constexpr uint16_t kTimerConfig = ADS_CONFIG_128_SPS;
#elif ADS_TIMER_SPS == 250
constexpr uint16_t kTimerConfig = ADS_CONFIG_250_SPS;
#elif ADS_TIMER_SPS == 475
constexpr uint16_t kTimerConfig = ADS_CONFIG_475_SPS;
#elif ADS_TIMER_SPS == 860
constexpr uint16_t kTimerConfig = ADS_CONFIG_860_SPS;
#else
#error "ADS_TIMER_SPS must be 128, 250, 475 or 860"
#endif

constexpr uint32_t kPeriodUs = (1000000UL + ADS_TIMER_SPS / 2) / ADS_TIMER_SPS;
// 首次转换预留 20% 时间余量，向上取整到毫秒。
constexpr uint32_t kFirstWaitMs = (1200 + ADS_TIMER_SPS - 1) / ADS_TIMER_SPS;

// 高速参考方案：ALERT/RDY 接 GPIO4 并上拉至 3.3 V，改为 4 即启用 860 SPS 中断采样。
constexpr int kReadyPin = -1;
constexpr uint8_t kCR = 0x0D;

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

bool configureADC() {
  // 高阈值最高位为 1，低阈值最高位为 0，启用转换完成脉冲。
  if (kReadyPin >= 0 &&
      (!writeRegister(0x02, 0x0000) || !writeRegister(0x03, 0x8000))) {
    return false;
  }
  // READY 模式固定为 860 SPS，低有效。
  if (!writeRegister(0x01, kReadyPin >= 0 ? 0xC2E0 : kTimerConfig)) return false;

  // 固定指向转换寄存器，后续每次只读两个字节。
  Wire.beginTransmission(kAddress);
  Wire.write(uint8_t(0x00));
  return Wire.endTransmission() == 0;
}

void setup() {
  // 原生 USB Serial/JTAG 由 HWCDC 中断发送，波特率仅用于匹配监视器设置。
  Serial.setTxBufferSize(12);  // HWCDC 中转空间，按 3 字节帧对齐，不用于积压采样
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
    ESP_ERROR_CHECK(esp_timer_start_periodic(timer, kPeriodUs));
  }
}

void loop() {
  while (!configureADC()) delay(500);
  if (kReadyPin < 0) delay(kFirstWaitMs);
  for (;;) {
    // 超时或 I2C 失败时重新配置。积压时只读最新值。
    if (!ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(50))) break;
    if (Wire.requestFrom(kAddress, size_t(2)) != 2) break;
    // 固定三字节帧，原始 int16 大端 + CR，数据本身也可能含 0x0D。
    const uint8_t frame[] = {uint8_t(Wire.read()), uint8_t(Wire.read()), kCR};
    // 仅在 USB IN 端点可写时提交本次读数。忙时跳过，下次直接发送新读数。
    // 本任务是唯一的 USB 写入者，避免混入日志或排队补发旧帧。
    if (usb_serial_jtag_ll_txfifo_writable()) {
      Serial.write(frame, sizeof(frame));
    }
  }
}
