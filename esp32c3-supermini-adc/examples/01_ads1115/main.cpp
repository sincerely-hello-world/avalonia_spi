#include <Arduino.h>
#include <Wire.h>
#include <Adafruit_ADS1X15.h>

constexpr uint8_t kAddress = 0x48;  // ADDR 接 GND
constexpr uint32_t kPeriodMs = 1000 / 20;

Adafruit_ADS1115 ads;

void setup() {
  Serial.begin(115200);  // USB-C CDC，采样日志输出
  Serial0.begin(115200, SERIAL_8N1, 20, 21);  // UART0 RX=20, TX=21

  // SDA=8, SCL=9。ADS1115 和 ESP32-C3 均用 3.3 V 供电，I2C 上拉至 3.3 V。
  while (!Wire.begin(8, 9, 100000)) {
    Serial.println("I2C initialization failed, retrying...");
    delay(1000);
  }
  while (!ads.begin(kAddress, &Wire)) {
    Serial.println("ADS1115 not found at 0x48, retrying...");
    delay(1000);
  }

  // OPT101 OUT 接 A0。单端输入范围为 0～3.3 V，受 ADS1115 供电限制。
  ads.setGain(GAIN_ONE);  // ±4.096 V，125 µV/LSB
  // 单次转换约需 7.8 ms，每 50 ms 启动一次采样。
  ads.setDataRate(RATE_ADS1115_128SPS);
}

void loop() {
  const uint32_t start = millis();
  const int16_t raw = ads.readADC_SingleEnded(0);  // ADS1115 A0 对 GND
  Serial.printf("A0: %d, %.6f V\n", raw, ads.computeVolts(raw));

  // 扣除转换和打印耗时，保持 20 Hz 采样节奏。
  const uint32_t elapsed = millis() - start;
  if (elapsed < kPeriodMs) {
    delay(kPeriodMs - elapsed);
  }
}
