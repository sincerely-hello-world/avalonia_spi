#include <Arduino.h>

constexpr uint8_t kAdcPin = 0;  // ESP32-C3 GPIO0 (ADC1_CH0)
constexpr uint32_t kPeriodMs = 1000 / 50;  // 50 Hz，每 20 ms 采样一次

void setup() {
  Serial.begin(115200);  // USB-C CDC
  analogReadResolution(12);  // 原始值范围 0～4095
  // 3.3 V 供电时，最大衰减档可测约 0～2.5 V。
  // 若信号可达 3.3 V，可用信号端 10 kΩ、接地端 20 kΩ 分压后接 GPIO0。
  analogSetPinAttenuation(kAdcPin, ADC_11db);
}

void loop() {
  // 按固定周期唤醒，避免采样和打印耗时累积。
  static TickType_t lastWake = xTaskGetTickCount();
  const uint16_t raw = analogRead(kAdcPin);
  Serial.printf("GPIO0: %u\n", static_cast<unsigned>(raw));
  vTaskDelayUntil(&lastWake, pdMS_TO_TICKS(kPeriodMs));
}
